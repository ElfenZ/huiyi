using System.Diagnostics;
using HuiYi.Localization;

namespace HuiYi.Speech;

public sealed partial class ListenEngine
{
    internal bool UsesContinuousStream { get; private set; }
    internal TimeSpan StopTailBudget => channels.Any(c => c.LiveStream is { ModelEndpointing: false })
        ? OpenAiRealtimeSession.ReplyWait + TimeSpan.FromSeconds(1)
        : UsesContinuousStream ? StreamTailWait + TimeSpan.FromSeconds(1) : TimeSpan.FromMilliseconds(250);

    private sealed class LiveStreamPath(bool modelEndpointing, Func<long, IRealtimeStreamSession> open)
    {
        internal bool ModelEndpointing { get; } = modelEndpointing;
        internal Func<long, IRealtimeStreamSession> Open { get; } = open;
        internal IRealtimeStreamSession? Session;
        internal long NextAttempt, LastCommit, OpenedAt, LastDraftRevision = -1;
        internal int Retry, ReportedGap;
        internal bool Disabled;
    }

    private void ConfigureRealtimeChannel(Channel c, RealtimeAsrProfile? profile, string? key,
        SonioxRecognizer? legacySoniox, Func<IReadOnlyList<string>>? recent, int sonioxTimeoutSeconds)
    {
        if (profile is { Protocol: RealtimeAsrProtocol.Soniox })
        {
            // Reuse the established clip fallback only when it is the very same route and key.
            if (recognizer is SonioxRecognizer current && current.MatchesRealtime(profile, key!)) c.RealtimeSoniox = current;
            else
            {
                // The prepared decoder owns the fallback already authorized by the user. A route
                // override may borrow that local decoder, never its cloud endpoint, key or ownership.
                var fallback = (recognizer as CloudSpeechRecognizer)?.LocalFallback;
                c.RealtimeSoniox = new SonioxRecognizer(new Uri(profile.Destination!), key!, profile.Model.Trim(), profile.Language,
                    null, fallback, usedLocal =>
                    {
                        if (usedLocal) OnFailed(L.T("云识别暂不可用，已改用本机识别这一句。"));
                        else RealtimeGap(c, "soniox_unconfirmed");
                    }, sonioxTimeoutSeconds > 0 ? TimeSpan.FromSeconds(sonioxTimeoutSeconds) : null, ownsFallback: false);
                c.OwnsRealtimeSoniox = true;
            }
            var soniox = c.RealtimeSoniox;
            if (profile.Mode == RealtimeAsrMode.ContinuousLocal) c.Soniox = new(soniox, recent) { VadIsQuiet = true, ExplicitProfile = true };
            if (profile.Mode == RealtimeAsrMode.ContinuousModel)
                c.LiveStream = new(true, start => new SonioxStreamClient(soniox, start, c.Vocabulary, recent, modelEndpointing: true));
        }
        else if (profile is { Protocol: RealtimeAsrProtocol.OpenAiRealtime })
        {
            var endpoint = new Uri(profile.Destination!);
            c.LiveStream = new(false, start => new OpenAiRealtimeSession(endpoint, key!, profile.Model.Trim(), profile.Language, start));
        }
        else if (legacySoniox != null && !c.Source.CanWait)
        {
            c.Soniox = new(legacySoniox, recent) { VadIsQuiet = true };
        }
    }

    // New protocols consume finals while capture is idle as well as while it is producing audio.
    private IEnumerable<InputBlock> RealtimeInput(Channel c, CancellationToken token)
    {
        while (!c.Queue.IsCompleted)
        {
            token.ThrowIfCancellationRequested();
            PumpRealtime(c, token);
            if (!c.Queue.TryTake(out var block, 60, token)) continue;
            // Silero consumes this size of window. Do not append a large catch-up capture block
            // before its local boundary has had a chance to issue a commit.
            if (!c.LiveStream!.ModelEndpointing && block.Samples is { Length: > 512 } longChunk)
            {
                for (var at = 0; at < longChunk.Length; at += 512)
                    yield return new(longChunk[at..Math.Min(at + 512, longChunk.Length)], block.StartSample + at);
            }
            else yield return block;
        }
    }

    private void FeedRealtime(Channel c, long start, float[] audio)
    {
        var path = c.LiveStream!;
        if (path.Session == null)
        {
            if (path.Disabled || Stopwatch.GetTimestamp() < path.NextAttempt) return;
            path.Session = path.Open(start);
            path.OpenedAt = Stopwatch.GetTimestamp();
            path.LastCommit = start;
            path.LastDraftRevision = -1;
        }
        path.Session.Feed(start, audio);
    }

    private void PumpRealtime(Channel c, CancellationToken token)
    {
        var path = c.LiveStream!;
        if (path.Session is not { } session) return;
        var reportedGap = DrainRealtimeSentences(c, path, session, token);
        if (session.Completion.IsCompleted)
        {
            // A previously drained session may have delivered another confirmed sentence just before exiting.
            var exit = session.Completion.GetAwaiter().GetResult();
            reportedGap |= DrainRealtimeSentences(c, path, session, token);
            path.Session = null;
            SetStreamingDraft(c, "", "");
            if (exit.Failure is { } failure)
            {
                if (!reportedGap) RealtimeGap(c, failure.Kind);
                path.Disabled = !failure.Retryable;
                var retry = StreamRetry[Math.Min(path.Retry++, StreamRetry.Length - 1)];
                if (failure.Quota != CloudQuotaFailure.None) retry = SonioxCooldown;
                path.NextAttempt = Stopwatch.GetTimestamp() + (long)(retry.TotalSeconds * Stopwatch.Frequency);
            }
            return;
        }
        if (path.ModelEndpointing && Stopwatch.GetElapsedTime(path.OpenedAt) >= SonioxRollAge)
        {
            CloseRealtime(c, token);
            return;
        }
        var draft = session.Draft();
        if (draft.Revision == path.LastDraftRevision) return;
        path.LastDraftRevision = draft.Revision;
        var vocabulary = draft.Text.Length == 0 ? null : c.Vocabulary?.Invoke();
        var text = vocabulary?.Fix(draft.Text).Text ?? draft.Text;
        var translationText = draft.Text == draft.TranslationText ? text : vocabulary?.Fix(draft.TranslationText).Text ?? draft.TranslationText;
        SetStreamingDraft(c, text, draft.Language ?? "", translationText);
    }

    private bool DrainRealtimeSentences(Channel c, LiveStreamPath path, IRealtimeStreamSession session, CancellationToken token)
    {
        var hasGap = false;
        while (session.TryTakeSentence(out var sentence))
        {
            token.ThrowIfCancellationRequested();
            if (sentence.Failure is { } failure)
            {
                RealtimeGap(c, failure);
                hasGap = true;
                continue;
            }
            path.Retry = 0;
            Interlocked.Exchange(ref path.ReportedGap, 0);
            var r = sentence.Result;
            var corrections = c.Vocabulary?.Invoke()?.Fix(r.Text);
            var text = HeardText.Clean(corrections?.Text ?? r.Text);
            if (!HasContent(text)) continue;
            var rate = Recognizer.SampleRate;
            // A model may keep a long turn open beyond the local history window. Its timestamps are
            // still authoritative; pass any recent audio from that same turn to speaker recognition.
            var available = Math.Max(sentence.Start, Math.Max(c.Fed - (long)HistorySeconds * rate, sentence.End - 3L * rate));
            var samples = sentence.Samples ?? c.History.Read(sentence.Start, sentence.End) ?? c.History.Read(available, sentence.End);
            Final?.Invoke(new HeardSegment(text, r.Lang, sentence.Start / (double)rate,
                sentence.End / (double)rate, false, samples, Channel: c.Index,
                Fixes: LineFix.Kept(corrections?.Fixes, text))
            {
                ListeningRun = c.ListeningRun, InputEpoch = c.WorkerEpoch,
                StartsAfterPause = c.StartsAfterPause, KeepSeparate = true,
            });
            c.StartsAfterPause = false;
        }
        return hasGap;
    }

    private void CloseRealtime(Channel c, CancellationToken token, bool abort = false)
    {
        var path = c.LiveStream!;
        if (path.Session is not { } session) return;
        try
        {
            if (abort || token.IsCancellationRequested) session.Abort();
            else
            {
                session.Close();
                var exit = session.Completion.WaitAsync(token).GetAwaiter().GetResult();
                var hasGap = DrainRealtimeSentences(c, path, session, token);
                if (!hasGap && exit.Failure is { } failure) RealtimeGap(c, failure.Kind);
            }
        }
        catch (OperationCanceledException) { session.Abort(); }
        finally
        {
            // Finish tearing down the old socket before any resumed audio can open its successor.
            session.Completion.GetAwaiter().GetResult();
            path.Session = null;
            SetStreamingDraft(c, "", "");
        }
    }

    private bool CommitRealtime(Channel c, long start, float[] audio)
    {
        var path = c.LiveStream!;
        if (path.Session is not IRealtimeCommitSession stream || !stream.Commit(start, audio)) return false;
        path.LastCommit = c.Fed;
        return true;
    }

    private void CommitRealtimeTail(Channel c, long fed)
    {
        var path = c.LiveStream!;
        if (path.Session == null) return;
        var from = Math.Max(path.LastCommit, fed - (long)(maxSpeech * Recognizer.SampleRate));
        if (c.History.Read(from, fed, Recognizer.SampleRate / 10) is { } audio &&
            audio.Any(v => Math.Abs(v) > 1e-5f)) CommitRealtime(c, from, audio);
    }

    private void RunModelStream(Channel c, CancellationToken token)
    {
        try
        {
            foreach (var block in RealtimeInput(c, token))
            {
                var audio = block.Samples;
                if (audio == null || block.StartSample > c.Fed)
                {
                    CloseRealtime(c, token);
                    if (audio == null && !block.SourceGap)
                    {
                        c.WorkerEpoch++;
                        c.StartsAfterPause = true;
                    }
                    else RealtimeGap(c, "capture_gap");
                    if (audio == null) continue;
                }
                Interlocked.Add(ref c.QueuedSamples, -audio.Length);
                Audio?.Invoke(c.Index, audio);
                c.History.Append(block.StartSample, audio);
                Interlocked.Exchange(ref c.Fed, block.StartSample + audio.Length);
                FeedRealtime(c, block.StartSample, audio);
            }
            CloseRealtime(c, token);
            if (c.CapturedSamples > c.Fed) RealtimeGap(c, "capture_gap");
        }
        catch (OperationCanceledException) { }
        catch (Exception e) when (e is not OutOfMemoryException) { RealtimeGap(c, e.GetType().Name); }
        finally { CloseRealtime(c, token, abort: true); }
    }

    private void RealtimeGap(Channel c, string reason)
    {
        Log.Debug($"asr: realtime [{c.Index}] gap ({reason})");
        if (c.LiveStream is { } path && Interlocked.Exchange(ref path.ReportedGap, 1) != 0 ||
            c.Soniox is { } soniox && Interlocked.Exchange(ref soniox.ReportedGap, 1) != 0) return;
        OnFailed(L.T("远程语音识别请求失败，请检查网络或配置") + " " + L.T("这段音频可能未转写。"));
    }
}
