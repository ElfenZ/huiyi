using System.Diagnostics;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;

namespace HuiYi.Speech;

/// One channel, one socket, one uninterrupted sample interval. A replacement never replays audio.
internal sealed class SonioxStreamClient : IRealtimeStreamSession
{
    private const int Rate = Recognizer.SampleRate;
    internal const int GapSamples = 300 * Rate / 1000;
    private const int MaxQueuedSamples = 20 * Rate;
    private const int FinalWatermarkToleranceMs = 250;
    private const int MaxDraftChars = 120;
    private const int MaxTranslationDraftChars = 600;
    private static readonly TimeSpan CloseWithin = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan FinalizeSpacing = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan CoalescedWait = TimeSpan.FromMilliseconds(1500);
    private static readonly ReadOnlyMemory<byte> FinalizeFrame = """{"type":"finalize"}"""u8.ToArray();

    private readonly object gate = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly CancellationToken abort;
    private readonly Stopwatch age = Stopwatch.StartNew();
    private readonly Channel<Write> writes = Channel.CreateUnbounded<Write>(new() { SingleReader = true });
    private readonly Queue<Fence> awaiting = new();
    private readonly List<Word> words = [];
    private readonly List<Word> provisional = [];
    private readonly Queue<RealtimeSentence> sentences = new();
    private readonly List<RealtimeSentence> terminalRemainder = [];
    private readonly bool modelEndpointing;
    private RealtimeDraft draft = new("", "", null, 0);
    private long draftRevision;
    private readonly TaskCompletionSource<bool> finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TimeSpan pingEvery;
    private bool ended, closing;
    private long enqueuedThrough, sentThrough, submittedThrough, retiredThrough, discarded, replyTimestamp, acknowledgedThrough;
    private int queuedSamples, finalMs = -1, totalMs = -1, acknowledgedMs = -1;
    private TimeSpan lastFinalize = -FinalizeSpacing;
    private Fence? pendingFence, lastSentFence;

    internal long StartSample { get; }
    public Task<RealtimeStreamExit> Completion { get; }
    internal TimeSpan Age => age.Elapsed;
    internal bool SawReply => Volatile.Read(ref replyTimestamp) != 0;
    internal long SubmittedThrough { get { lock (gate) return submittedThrough; } }

    // Queued audio may still go out while this socket is opening. Never race it with a paid clip.
    internal bool MayHaveAudio(long start, long end)
    {
        lock (gate) return StartSample < end && (ended ? submittedThrough : enqueuedThrough) > start;
    }

    internal long UnassignedTokens { get { lock (gate) return discarded + words.Count; } }
    internal long DiscardedTokens { get { lock (gate) return discarded; } }
    internal (int Final, int Total) Watermarks { get { lock (gate) return (finalMs, totalMs); } }
    internal readonly record struct Segment(Recognized? Result, bool TimedOut = false);
    private sealed record Write(float[]? Samples = null, Fence? Fence = null, bool Close = false);
    private sealed class Fence
    {
        internal TaskCompletionSource<bool> Acknowledged { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal long EnqueuedThrough;
        internal long SentThrough;
        internal bool Delayed;
    }

    internal SonioxStreamClient(SonioxRecognizer recognizer, long startSample, Func<SpeechVocabulary>? vocabulary,
        Func<IReadOnlyList<string>>? recent, TimeSpan? keepAlive = null, bool modelEndpointing = false)
    {
        this.modelEndpointing = modelEndpointing;
        StartSample = enqueuedThrough = sentThrough = submittedThrough = retiredThrough = startSample;
        pingEvery = keepAlive ?? TimeSpan.FromSeconds(5);
        abort = lifetime.Token;
        Completion = Task.Run(() => Run(recognizer, vocabulary, recent));
    }

    /// Do no conversion, wait on no network operation, and never drop a block inside a socket's clock.
    public void Feed(long start, float[] samples)
    {
        lock (gate)
        {
            if (ended || closing || abort.IsCancellationRequested || samples.Length == 0) return;
            if (start != enqueuedThrough || samples.Length > MaxQueuedSamples - queuedSamples)
            {
                // With a hole, server timestamps no longer describe this sample interval.
                _ = lifetime.CancelAsync();
                return;
            }
            enqueuedThrough += samples.Length;
            queuedSamples += samples.Length;
            writes.Writer.TryWrite(new(Samples: samples));
        }
    }

    /// Adjacent segment bounds define the midpoint of each gap. The tolerance is symmetric, so a
    /// word whose timestamp leads VAD slightly can still belong to the line that follows it.
    internal readonly record struct Bounds(long Start, long End, long? PreviousEnd = null, long? NextStart = null)
    {
        internal long From => PreviousEnd is { } previous
            ? Math.Max(Start - GapSamples, previous >= Start ? Start : previous + (Start - previous) / 2 + 1)
            : Start - GapSamples;
        internal long Until => NextStart is { } next
            ? Math.Min(End + GapSamples + 1, next <= End ? End : End + Math.Min(next - End - 1, (next - End) / 2) + 1)
            : End + GapSamples + 1;
    }

    /// A matching <fin> confirms the fence, cross-checked against the server's final audio clock
    /// with frame tolerance. When closing, the server's finished response settles the tail.
    internal Segment ReadSegment(Bounds span, TimeSpan budget, CancellationToken token)
    {
        Fence? fence = null;
        Task<bool> response;
        lock (gate)
        {
            if (span.Start < StartSample || span.End > enqueuedThrough) return default;
            if (closing) response = finished.Task;
            else
            {
                if (ended) return default;
                // A prior fence often already includes the following short utterance. Reuse its
                // marker only when it is still delayed (will enqueue after all fed audio) or was
                // enqueued after span.End; otherwise plan a fresh fence behind the new audio.
                fence = lastSentFence is { } sent && sent.SentThrough >= span.End
                    ? sent
                    : pendingFence is { } pending && (pending.Delayed || pending.EnqueuedThrough >= span.End)
                        ? pending
                        : (pendingFence = PlanFence());
                response = fence.Acknowledged.Task;
                if (fence.Delayed && budget < CoalescedWait) budget = CoalescedWait;
            }
        }
        var timedOut = false;
        bool ok;
        try { ok = response.WaitAsync(budget, token).GetAwaiter().GetResult(); }
        catch (TimeoutException) { ok = false; timedOut = true; }
        if (!ok && fence != null)
        {
            // Pause can close the socket after this read started. A terminal confirmation also
            // settles that in-flight segment, even if its earlier live fence went unanswered.
            lock (gate) if (closing) fence = null;
            if (fence == null)
            {
                try { ok = finished.Task.WaitAsync(CloseWithin, token).GetAwaiter().GetResult(); }
                catch (TimeoutException) { timedOut = true; }
            }
        }
        if (!ok) return new(null, timedOut);
        lock (gate)
        {
            if ((fence?.SentThrough ?? sentThrough) < span.End) return default;
            var from = Math.Max(span.From, retiredThrough);
            var owned = words.Where(w => Sample(w.StartMs!.Value) >= from && Sample(w.StartMs.Value) < span.Until).ToArray();
            var kept = owned.Length;
            if (closing)
            {
                var outsideVad = words.Where(w => Sample(w.StartMs!.Value) < Math.Min(from, span.Until)).ToArray();
                if (WordSentence(outsideVad, Math.Min(from, sentThrough)) is { } tail) terminalRemainder.Add(tail);
                kept += outsideVad.Length;
            }
            RetireThrough(span.Until, kept);
            var text = string.Concat(owned.Select(w => w.Text)).Trim();
            var language = owned.Where(w => w.Language != null).GroupBy(w => w.Language)
                .OrderByDescending(g => g.Sum(w => w.Text!.Count(char.IsLetter))).FirstOrDefault()?.Key;
            // A valid empty result is still complete. It is not another billable clip request.
            return new(new(text, CloudSpeechRecognizer.RecognizedLanguage(language, text),
                owned.Select(w => w.Text!).ToArray(), owned.Select(w => (Sample(w.StartMs!.Value) - span.Start) / (float)Rate).ToArray()));
        }
    }

    // At EOF Silero may not have made a segment for a short phrase. The finished response confirms
    // remaining timed words, but does not give ownership back to words already assigned to a segment.
    internal bool TryTakeRemainingTail(long through, out IReadOnlyList<RealtimeSentence> tail)
    {
        lock (gate)
        {
            tail = [];
            if (!finished.Task.IsCompletedSuccessfully || !finished.Task.Result) return false;
            var limit = Math.Min(through, sentThrough);
            var remaining = words.Where(word => Sample(word.StartMs!.Value) < limit).ToArray();
            if (WordSentence(remaining, limit) is { } last) terminalRemainder.Add(last);
            RetireThrough(limit, remaining.Length);
            tail = terminalRemainder.ToArray();
            terminalRemainder.Clear();
            return true;
        }
    }

    /// Materialize only the latest reply when the listener polls, not every intermediate reply.
    public RealtimeDraft Draft()
    {
        lock (gate)
        {
            if (closing || ended) return new("", "", null, draftRevision);
            if (draft.Revision == draftRevision) return draft;
            if (words.Count + provisional.Count == 0) return draft = new("", "", null, draftRevision);

            Dictionary<string, int>? counts = null;
            Span<char> translation = stackalloc char[MaxTranslationDraftChars];
            var length = 0;
            var boundary = 0;
            foreach (var word in words) AppendWord(word, translation);
            foreach (var word in provisional) AppendWord(word, translation);
            string? language = null;
            var mostLetters = -1;
            if (counts != null)
                foreach (var (lang, letters) in counts)
                    if (letters > mostLetters) (language, mostLetters) = (lang, letters);

            Span<char> tail = stackalloc char[MaxDraftChars];
            var start = tail.Length;
            for (var i = provisional.Count - 1; i >= 0 && start > 0; i--)
                Prepend(provisional[i].Text!, tail, ref start);
            for (var i = words.Count - 1; i >= 0 && start > 0; i--)
                Prepend(words[i].Text!, tail, ref start);
            if (start < tail.Length && char.IsLowSurrogate(tail[start])) start++;
            var text = tail[start..].Trim();
            if (text.IsEmpty) return draft = new("", "", null, draftRevision);
            var value = new string(text);
            if (length > 0 && char.IsHighSurrogate(translation[length - 1])) length--;
            var alignment = translation[..length].Trim();
            var source = alignment.SequenceEqual(text) ? value : new string(alignment);
            return draft = new(value, source, CloudSpeechRecognizer.RecognizedLanguage(language, value), draftRevision);

            void AppendWord(Word word, Span<char> buffer)
            {
                var letters = 0;
                foreach (var ch in word.Text!)
                {
                    if (char.IsLetter(ch)) letters++;
                    if (length == buffer.Length)
                    {
                        if (char.IsWhiteSpace(ch)) continue;
                        // Advance by a whole clause, not one character at a time. An overlong
                        // clause with no break keeps its prefix until the next clause starts.
                        if (boundary == 0)
                        {
                            if (StableDraft.Ends(ch)) boundary = length;
                            continue;
                        }
                        buffer[boundary..length].CopyTo(buffer);
                        length -= boundary;
                        boundary = 0;
                    }
                    if (length == 0 && char.IsWhiteSpace(ch)) continue;
                    buffer[length++] = ch;
                    if (StableDraft.Ends(ch)) boundary = length;
                }
                if (word.Language is not { Length: > 0 } lang) return;
                counts ??= new(StringComparer.Ordinal);
                counts[lang] = counts.GetValueOrDefault(lang) + letters;
            }
        }
    }

    private static void Prepend(string text, Span<char> tail, ref int start)
    {
        var source = text.AsSpan();
        if (start == tail.Length) source = source.TrimEnd();
        var take = Math.Min(source.Length, start);
        start -= take;
        source[^take..].CopyTo(tail[start..]);
    }

    private Fence PlanFence()
    {
        var delay = lastFinalize + FinalizeSpacing - Age;
        var fence = new Fence { Delayed = delay > TimeSpan.Zero };
        if (!fence.Delayed)
        {
            fence.EnqueuedThrough = enqueuedThrough;
            writes.Writer.TryWrite(new(Fence: fence));
        }
        else _ = EnqueueAfterSpacing(fence, delay);
        return fence;
    }

    private async Task EnqueueAfterSpacing(Fence fence, TimeSpan delay)
    {
        try { await Task.Delay(delay, abort).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        lock (gate)
            if (!ended && !closing)
            {
                fence.Delayed = false;
                fence.EnqueuedThrough = enqueuedThrough;
                writes.Writer.TryWrite(new(Fence: fence));
            }
    }

    /// Once the ordinary decoder owns a segment, late stream tokens must not leak into another line.
    internal void DiscardThrough(long sample)
    {
        lock (gate) RetireThrough(sample, kept: 0);
    }

    private void RetireThrough(long sample, int kept)
    {
        retiredThrough = Math.Max(retiredThrough, sample);
        discarded += words.RemoveAll(w => Sample(w.StartMs!.Value) < retiredThrough) - kept;
        // A provisional token with no start cannot be assigned beyond this line.
        provisional.RemoveAll(w => w.StartMs is not >= 0 || Sample(w.StartMs.Value) < retiredThrough);
        draftRevision++;
    }

    private long Sample(int milliseconds) => StartSample + milliseconds * (long)Rate / 1000;

    public void Close()
    {
        lock (gate)
        {
            if (ended || closing || abort.IsCancellationRequested) return;
            closing = true;
            lifetime.CancelAfter(CloseWithin);
            writes.Writer.TryWrite(new(Close: true));
            writes.Writer.TryComplete();
        }
    }

    public void Abort()
    {
        lock (gate)
            if (!ended) _ = lifetime.CancelAsync();
    }

    private async Task<RealtimeStreamExit> Run(SonioxRecognizer recognizer, Func<SpeechVocabulary>? vocabulary,
        Func<IReadOnlyList<string>>? recent)
    {
        ClientWebSocket? socket = null;
        Task? reading = null, sending = null;
        CloudRequestException? failure = null;
        try
        {
            using var opening = CancellationTokenSource.CreateLinkedTokenSource(abort);
            opening.CancelAfter(TimeSpan.FromSeconds(5));
            socket = await recognizer.OpenStream(vocabulary, recent, opening.Token, modelEndpointing).ConfigureAwait(false);
            reading = Read(socket);
            sending = Send(socket);
            var first = await Task.WhenAny(reading, sending).ConfigureAwait(false);
            await first.ConfigureAwait(false);
            if (first == sending) await reading.ConfigureAwait(false);
        }
        catch (CloudRequestException e) { failure = e; }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            if (e is JsonException) failure = new("invalid_response");
            else if (e is OperationCanceledException or WebSocketException or HttpRequestException or IOException or InvalidOperationException)
            {
                if (!abort.IsCancellationRequested || !closing || modelEndpointing)
                    failure = new(e is OperationCanceledException && socket == null ? "connect_timeout" :
                        closing ? "tail_timeout" : "disconnected");
            }
            else failure = new(e.GetType().Name);
        }
        finally
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            socket?.Abort();
            if (sending != null && reading != null)
            {
                try { await Task.WhenAll(sending, reading).ConfigureAwait(false); }
                catch { /* Both sides are observed; the first useful error is enough. */ }
                if (reading.Exception?.InnerException is CloudRequestException rejected) failure = rejected;
            }
            socket?.Dispose();
            lock (gate)
            {
                ended = true;
                provisional.Clear();
                draft = new("", "", null, ++draftRevision);
                writes.Writer.TryComplete();
                while (writes.Reader.TryRead(out var write)) write.Fence?.Acknowledged.TrySetResult(false);
                while (awaiting.TryDequeue(out var fence)) fence.Acknowledged.TrySetResult(false);
                pendingFence?.Acknowledged.TrySetResult(false);
                finished.TrySetResult(false);
                lifetime.Dispose();
            }
        }
        return new(failure);
    }

    private async Task Send(ClientWebSocket socket)
    {
        var ping = 0;
        long firstUnansweredPing = 0;
        var tick = Task.Delay(pingEvery, abort);
        var ready = writes.Reader.WaitToReadAsync(abort).AsTask();
        while (true)
        {
            await Task.WhenAny(ready, tick).ConfigureAwait(false);
            if (tick.IsCompleted)
            {
                await tick.ConfigureAwait(false);
                if (Volatile.Read(ref replyTimestamp) >= firstUnansweredPing) firstUnansweredPing = Stopwatch.GetTimestamp();
                else if (Stopwatch.GetElapsedTime(firstUnansweredPing) >= pingEvery * 2)
                    throw new CloudRequestException("keepalive_timeout");
                var payload = JsonSerializer.SerializeToUtf8Bytes(new { type = "ping", id = ++ping });
                await socket.SendAsync(payload.AsMemory(), WebSocketMessageType.Text, true, abort).ConfigureAwait(false);
                tick = Task.Delay(pingEvery, abort);
            }
            if (!ready.IsCompleted) continue;
            if (!await ready.ConfigureAwait(false)) return;
            if (writes.Reader.TryRead(out var write))
            {
                if (write.Samples is { } samples)
                {
                    var pcm = new byte[samples.Length * 2];
                    CloudSpeechAudio.WritePcm16(samples, pcm);
                    lock (gate) submittedThrough = sentThrough + samples.Length;
                    await socket.SendAsync(pcm.AsMemory(), WebSocketMessageType.Binary, true, abort).ConfigureAwait(false);
                    lock (gate)
                    {
                        sentThrough += samples.Length;
                        queuedSamples -= samples.Length;
                    }
                }
                else
                {
                    // EOF ends this stream; do not spend its close budget on the live rate limit.
                    var delay = lastFinalize + FinalizeSpacing - Age;
                    if (!write.Close && delay > TimeSpan.Zero) await Task.Delay(delay, abort).ConfigureAwait(false);
                    lock (gate)
                    {
                        var fence = write.Fence ?? pendingFence ?? new Fence();
                        if (ReferenceEquals(pendingFence, fence)) pendingFence = null;
                        fence.SentThrough = sentThrough;
                        lastSentFence = fence;
                        lastFinalize = Age;
                        awaiting.Enqueue(fence);
                    }
                    await socket.SendAsync(FinalizeFrame, WebSocketMessageType.Text, true, abort).ConfigureAwait(false);
                    if (write.Close)
                    {
                        await socket.SendAsync(ReadOnlyMemory<byte>.Empty, WebSocketMessageType.Text, true, abort).ConfigureAwait(false);
                        return;
                    }
                }
            }
            ready = writes.Reader.WaitToReadAsync(abort).AsTask();
        }
    }

    private async Task Read(ClientWebSocket socket)
    {
        var bytes = new byte[4096];
        using var message = new MemoryStream();
        while (true)
        {
            message.SetLength(0);
            ValueWebSocketReceiveResult frame;
            do
            {
                frame = await socket.ReceiveAsync(bytes.AsMemory(), abort).ConfigureAwait(false);
                if (frame.MessageType == WebSocketMessageType.Close) throw new CloudRequestException("closed_before_finished");
                if (frame.MessageType != WebSocketMessageType.Text || message.Length + frame.Count > 1024 * 1024)
                    throw new CloudRequestException("invalid_frame");
                message.Write(bytes, 0, frame.Count);
            } while (!frame.EndOfMessage);
            var response = JsonSerializer.Deserialize<Reply>(message.GetBuffer().AsSpan(0, (int)message.Length))
                ?? throw new CloudRequestException("invalid_response");
            if (response.ErrorCode is { } code)
                throw SonioxRecognizer.ServiceError(response.ErrorType, code, classifyQuota: true);
            Volatile.Write(ref replyTimestamp, Stopwatch.GetTimestamp());

            lock (gate)
            {
                finalMs = Math.Max(finalMs, response.FinalMs ?? -1);
                totalMs = Math.Max(totalMs, response.TotalMs ?? -1);
                List<Fence>? acknowledged = null;
                var untimed = false;
                // Control replies (such as pong) are not a replacement token snapshot.
                if (response.Tokens != null)
                {
                    provisional.Clear();
                    draftRevision++;
                }
                foreach (var word in response.Tokens ?? [])
                {
                    if (word.TranslationStatus == "translation" || word.Text is null or "") continue;
                    if (word.Text == "<end>")
                    {
                        if (modelEndpointing && word.IsFinal) FinalizeModelSentence();
                        continue;
                    }
                    if (!word.IsFinal)
                    {
                        if (word.Text != "<fin>" && (word.StartMs is not >= 0 || Sample(word.StartMs.Value) >= retiredThrough))
                            provisional.Add(word);
                        continue;
                    }
                    if (word.Text == "<fin>")
                    {
                        // A stale or extra marker must not consume the next fence or settle an empty line.
                        // An earlier timed-out fence stays in order so a late marker cannot release a later one.
                        if (awaiting.TryPeek(out var fence) && response.FinalMs is >= 0 and var mark &&
                            mark >= (fence.SentThrough - StartSample) * 1000 / Rate - FinalWatermarkToleranceMs &&
                            (mark > acknowledgedMs || fence.SentThrough == acknowledgedThrough))
                        {
                            awaiting.Dequeue();
                            acknowledgedMs = Math.Max(acknowledgedMs, mark);
                            acknowledgedThrough = fence.SentThrough;
                            (acknowledged ??= []).Add(fence);
                            if (modelEndpointing && closing) FinalizeModelSentence();
                        }
                        continue;
                    }
                    if (word.StartMs is not >= 0)
                    {
                        discarded++;
                        if (modelEndpointing) throw new CloudRequestException("untimed_token", retryable: false);
                        untimed = true;
                        continue;
                    }
                    if (Sample(word.StartMs.Value) >= retiredThrough) words.Add(word);
                    else discarded++;
                    if (words.Count > 16384) throw new CloudRequestException("token_backlog");
                }
                if (acknowledged != null)
                    foreach (var fence in acknowledged) fence.Acknowledged.TrySetResult(!untimed);
                if (untimed) throw new CloudRequestException("untimed_token", retryable: false);
                if (response.Finished)
                {
                    if (!closing) throw new CloudRequestException("finished_before_close");
                    if (modelEndpointing) FinalizeModelSentence();
                    finished.TrySetResult(true);
                    return;
                }
            }
        }
    }

    public bool TryTakeSentence(out RealtimeSentence sentence)
    {
        lock (gate) return sentences.TryDequeue(out sentence!);
    }

    // Only the model's endpoint, or a confirmed terminal flush, turns stable words into a sentence.
    private void FinalizeModelSentence()
    {
        if (words.Count == 0) return;
        if (WordSentence(words, submittedThrough) is { } sentence)
        {
            if (sentences.Count >= 64) throw new CloudRequestException("sentence_backlog");
            sentences.Enqueue(sentence);
            retiredThrough = sentence.End;
        }
        words.Clear();
        provisional.Clear();
        draftRevision++;
    }

    private RealtimeSentence? WordSentence(IEnumerable<Word> remaining, long through)
    {
        var owned = remaining.Distinct().OrderBy(word => word.StartMs).ToArray();
        if (owned.Length == 0) return null;
        var start = Sample(owned[0].StartMs!.Value);
        var end = Math.Min(through, owned.Max(word => Math.Max(Sample(word.EndMs ?? 0), Sample(word.StartMs!.Value) + Rate / 1000)));
        if (end <= start) throw new CloudRequestException("invalid_token_clock", retryable: false);
        var text = string.Concat(owned.Select(word => word.Text)).Trim();
        var lang = owned.GroupBy(word => word.Language).OrderByDescending(g => g.Sum(word => word.Text!.Count(char.IsLetter))).First().Key;
        return text.Length == 0 ? null : new(start, end, new(text, CloudSpeechRecognizer.RecognizedLanguage(lang, text)));
    }

    private sealed record Reply(
        [property: JsonPropertyName("tokens")] Word[]? Tokens,
        [property: JsonPropertyName("final_audio_proc_ms")] int? FinalMs,
        [property: JsonPropertyName("total_audio_proc_ms")] int? TotalMs,
        [property: JsonPropertyName("finished")] bool Finished,
        [property: JsonPropertyName("error_code")] int? ErrorCode,
        [property: JsonPropertyName("error_type")] string? ErrorType);

    private sealed record Word(
        [property: JsonPropertyName("text")] string? Text,
        [property: JsonPropertyName("start_ms")] int? StartMs,
        [property: JsonPropertyName("end_ms")] int? EndMs,
        [property: JsonPropertyName("is_final")] bool IsFinal,
        [property: JsonPropertyName("language")] string? Language,
        [property: JsonPropertyName("translation_status")] string? TranslationStatus);
}
