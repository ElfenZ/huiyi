using System.Diagnostics;
using System.Runtime.InteropServices;

namespace HuiYi.Speech;

public sealed record ArchiveSegmentPreview(int Index, double Start, double End, TranscriptLine? Line, bool Failed)
{
    /// Every line this clip produced, in order. A decoder that returns one clip with timed pieces
    /// fills several; the others fill one. `Line` is the first of them.
    public IReadOnlyList<TranscriptLine> Lines { get; init; } = Line == null ? [] : [Line];
    /// The clip failed once and is waiting for its automatic retry: it is neither finished nor
    /// given up on, and a preview must say so rather than leave a silent gap.
    public bool Retrying { get; init; }
}
public sealed record ArchiveTranscriptProgress(ArchiveSegmentPreview? Segment, int Completed, int Total, int Failed)
{
    public int Empty { get; init; }
    public int WithTranscript { get; init; }
    /// Clips waiting for an automatic retry right now.
    public int Retrying { get; init; }
}

/// Owns the local VAD clips and the draft for one re-transcription dialog. Nothing is applied to the meeting here.
public sealed class ArchiveTranscription : IDisposable
{
    public const int DefaultConcurrency = 4;
    public const int MaximumConcurrency = 8;
    private const int AutomaticRetries = 2;
    private const int ReachabilityClips = 3;
    private readonly Guid id = Guid.NewGuid();
    private readonly FileStream clips;
    private readonly List<Clip> segments = [];
    private int concurrency;
    private long coolingUntil;
    private bool running;
    private bool started, passCompleted;
    // Only the managed cluster state lives between passes; the native model is released after each pass.
    private VoiceClusterer? voices;
    private ModelStore? voiceModels;
    private readonly string title;
    private double duration;
    private readonly DateTime startedAt = DateTime.UtcNow;

    internal ArchiveTranscription(string title, int maxConcurrency)
    {
        this.title = title;
        concurrency = Math.Clamp(maxConcurrency, 1, MaximumConcurrency);
        // Spool on the local disk so an hour of clips does not have to stay in managed memory.
        clips = new FileStream(Path.Combine(Path.GetTempPath(), $"huiyi-retranscribe-{id:N}.pcm"),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 64 * 1024, FileOptions.DeleteOnClose);
    }

    private sealed record Clip(int Index, long StartSample, int SampleCount, long Offset)
    {
        public ArchiveSegmentPreview? Preview { get; set; }
        /// Attempted and failed, queued for an automatic retry: not yet counted as finished.
        public bool Retrying { get; set; }
        public double Start => StartSample / (double)Recognizer.SampleRate;
        public double End => (StartSample + SampleCount) / (double)Recognizer.SampleRate;
    }

    private sealed record Work(Clip Clip, int Retry, long ReadyAt);
    private sealed record Attempt(Recognized? Recognized, CloudRequestException? Failure);

    internal void AddSegment(long start, float[] samples)
    {
        segments.Add(new Clip(segments.Count, start, samples.Length, clips.Position));
        clips.Write(MemoryMarshal.AsBytes(samples.AsSpan()));
    }

    internal void FinishSegmentation(double estimatedDuration, double fedSeconds)
    {
        clips.Flush();
        duration = MediaImport.ResolveImportedDuration(estimatedDuration, fedSeconds, segments.Count == 0 ? 0 : segments[^1].End);
    }

    private float[] LoadSamples(Clip clip)
    {
        var samples = new float[clip.SampleCount];
        clips.Position = clip.Offset;
        clips.ReadExactly(MemoryMarshal.AsBytes(samples.AsSpan()));
        return samples;
    }

    public int FailedCount => segments.Count(clip => clip.Preview is { Failed: true });
    public int EmptyCount => segments.Count(clip => clip.Preview is { Failed: false, Lines.Count: 0 });
    public int WithTranscriptCount => segments.Count(clip => clip.Preview is { Lines.Count: > 0 });
    /// How many clips this recording was cut into: progress, retries and the requests are counted by
    /// these, never by the lines a clip turns out to make.
    public int SegmentCount => segments.Count;
    /// Address of the Qwen Aligner service if the pass stopped before it could reach it.
    public string? UnreachableService { get; private set; }
    // An interrupted pass can leave successful clips alongside failed or unfinished clips.
    public bool CanRetry => started && !running && (!passCompleted || FailedCount > 0);
    public bool CanAdopt(bool acceptMissing = false) => passCompleted && !running &&
        (acceptMissing || FailedCount == 0) && segments.Any(clip => clip.Preview?.Lines.Count > 0);

    public Task<Session> RunAsync(CloudSpeechRecognizer recognizer, SpeechVocabulary? vocabulary,
        ModelStore models, bool distinguishVoices, bool retryFailed, IProgress<ArchiveTranscriptProgress>? progress,
        CancellationToken token) => RunAsync((samples, stage, ct) => recognizer.RecognizeArchiveSegmentAsync(samples, vocabulary, stage, ct),
            retryFailed, progress, token, models, distinguishVoices, vocabulary,
            // The capability decides the layout, not the shape of one answer: a decoder that also
            // reports token times is not thereby a timed-segment decoder.
            recognizer.Capabilities.HasFlag(SpeechCapabilities.TimedSegments),
            probeAddress: (recognizer as QwenAlignerRecognizer)?.ServiceAddress,
            maxConcurrency: recognizer.MaxConcurrentRequests);

    internal async Task<Session> RunAsync(Func<float[], Action<string>, CancellationToken, Task<Recognized>> decode,
        bool retryFailed, IProgress<ArchiveTranscriptProgress>? progress, CancellationToken token,
        ModelStore? models = null, bool distinguishVoices = false, SpeechVocabulary? vocabulary = null,
        bool timedSegments = false, Func<float[], float[]?>? embed = null, string? probeAddress = null,
        int? maxConcurrency = null)
    {
        if (running || (retryFailed ? !CanRetry : started)) throw new InvalidOperationException();
        token.ThrowIfCancellationRequested();
        // A service with a lower ceiling (the self-hosted aligner takes one clip at a time) is never
        // sent more at once, whatever the caller's concurrency was.
        if (maxConcurrency is { } cap) concurrency = Math.Min(concurrency, Math.Clamp(cap, 1, MaximumConcurrency));
        if (!started && distinguishVoices && (models != null || embed != null))
        {
            voices = new VoiceClusterer();
            voiceModels = models;
        }
        // Only the first pass can enable voices. Subsequent passes use the same cluster IDs.
        using var prints = voices != null && embed == null && voiceModels != null ? new Voiceprints(voiceModels) : null;
        if (prints != null) embed = prints.Embed;
        if (voices == null) embed = null;
        var turns = timedSegments && embed != null && voices != null ? new TurnFinder(embed, voices.Nearest) : null;
        started = running = true;
        passCompleted = false;
        UnreachableService = null;
        // Unattempted clips wait in a plain queue; failed clips wait for their backoff in the retry
        // queue. A retry that is due takes the next free slot before any unattempted clip, so a
        // throttled clip is never starved behind the rest of a long recording.
        var fresh = new Queue<Work>();
        var retries = new PriorityQueue<Work, (long ReadyAt, int Index)>();
        var active = new Dictionary<Task<Attempt>, Work>();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var failed = FailedCount;
        var empty = EmptyCount;
        var withTranscript = WithTranscriptCount;
        var completed = segments.Count(clip => clip.Preview != null) - (retryFailed ? failed : 0);
        var terminal = "failed";
        foreach (var clip in segments.Where(clip => clip.Preview == null || retryFailed && clip.Preview.Failed))
        {
            clip.Retrying = false;
            Enqueue(new Work(clip, 0, 0));
        }
        var probeLimit = probeAddress == null || segments.Any(clip => clip.Preview is { Failed: false })
            ? 0 : Math.Min(ReachabilityClips, pendingCount());
        int pendingCount() => fresh.Count + retries.Count;
        var offline = new List<(Work Work, Attempt Outcome)>();
        Report(null);
        Log.Debug($"retranscribe: task={id:N} segments={segments.Count} concurrency={concurrency} retry_pass={retryFailed}");
        try
        {
            while (active.Count > 0 || pendingCount() > 0)
            {
                token.ThrowIfCancellationRequested();
                // Observe completed requests before filling slots: a known throttle immediately shrinks the window.
                var finished = active.Keys.FirstOrDefault(task => task.IsCompleted);
                if (finished != null)
                {
                    var work = active[finished];
                    active.Remove(finished);
                    var outcome = await finished.ConfigureAwait(false);
                    if (probeLimit > 0)
                    {
                        if (outcome.Failure is { IsConnectFailure: true })
                        {
                            token.ThrowIfCancellationRequested();
                            offline.Add((work, outcome));
                            if (offline.Count < probeLimit) continue;
                            // Leave unattempted clips unfinished so retry includes them without
                            // claiming a request actually failed for each of them.
                            UnreachableService = probeAddress;
                            terminal = "unreachable";
                            foreach (var item in offline) Publish(item.Work, item.Outcome);
                            return BuildSession(token);
                        }
                        // Only unanimous connection failures can stop the pass. Publish the
                        // current outcome first: releasing a held failure can observe cancellation.
                        probeLimit = 0;
                        CompleteOrRetry(work, outcome);
                        foreach (var item in offline) CompleteOrRetry(item.Work, item.Outcome);
                        offline.Clear();
                    }
                    else CompleteOrRetry(work, outcome);
                    continue;
                }

                var now = Stopwatch.GetTimestamp();
                var mayStart = active.Count < concurrency && (probeLimit == 0 || active.Count + offline.Count < probeLimit);
                Work? next = null;
                if (mayStart && retries.TryPeek(out var retry, out _))
                {
                    // A clip waiting to be retried goes next as soon as its wait is over; nothing
                    // unattempted starts while any retry is still waiting, so none can be starved.
                    if (Math.Max(retry.ReadyAt, coolingUntil) <= now)
                    {
                        retries.Dequeue();
                        next = retry;
                    }
                }
                else if (mayStart && coolingUntil <= now && fresh.Count > 0) next = fresh.Dequeue();
                if (next != null)
                {
                    // The spool is accessed only by the scheduler; each asynchronous request owns its buffer.
                    active.Add(Decode(next, LoadSamples(next.Clip)), next);
                    continue;
                }

                // When neither queue may start now, wait for the next due time (or a finishing request).
                var readyAt = long.MaxValue;
                if (mayStart)
                {
                    if (retries.TryPeek(out var waiting, out _)) readyAt = Math.Max(waiting.ReadyAt, coolingUntil);
                    else if (fresh.Count > 0) readyAt = coolingUntil;
                }
                if (readyAt == long.MaxValue)
                    await Task.WhenAny(active.Keys).WaitAsync(token).ConfigureAwait(false);
                else
                {
                    using var wake = CancellationTokenSource.CreateLinkedTokenSource(token);
                    var remaining = Stopwatch.GetElapsedTime(Math.Min(now, readyAt), Math.Max(now, readyAt));
                    var delay = Task.Delay(remaining, wake.Token);
                    await Task.WhenAny(active.Keys.Cast<Task>().Append(delay)).WaitAsync(token).ConfigureAwait(false);
                    wake.Cancel();
                }
            }

            var result = BuildSession(token);
            token.ThrowIfCancellationRequested();
            passCompleted = true;
            terminal = failed == 0 ? "completed" : "incomplete";
            return result;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            terminal = "cancelled";
            throw;
        }
        finally
        {
            stop.Cancel();
            try { await Task.WhenAll(active.Keys).ConfigureAwait(false); }
            catch { /* Observe every in-flight task before releasing the decoder and spool. */ }
            if (terminal == "cancelled")
            {
                // A complete provider response remains usable even when cancellation wins the race
                // to wake the scheduler. Keep those results without making this pass adoptable.
                foreach (var (request, work) in active)
                    if (request.IsCompletedSuccessfully && request.Result is { Failure: null } outcome)
                        Publish(work, outcome);
            }
            running = false;
            Log.Debug($"retranscribe: task={id:N} state={terminal} completed={completed}/{segments.Count} failed={failed}");
        }

        void Enqueue(Work work)
        {
            if (work.Retry > 0) retries.Enqueue(work, (work.ReadyAt, work.Clip.Index));
            else fresh.Enqueue(work);
        }

        void Report(ArchiveSegmentPreview? preview) =>
            progress?.Report(new(preview, completed, segments.Count, failed)
            {
                Empty = empty, WithTranscript = withTranscript,
                Retrying = segments.Count(clip => clip.Retrying),
            });

        void CompleteOrRetry(Work work, Attempt outcome)
        {
            if (outcome.Failure is { } failure)
            {
                token.ThrowIfCancellationRequested();
                if (failure.RateLimited)
                {
                    concurrency = Math.Max(1, concurrency / 2);
                    coolingUntil = Math.Max(coolingUntil, After(TimeSpan.FromSeconds(2 * (1 << work.Retry))));
                    Log.Debug($"retranscribe: task={id:N} concurrency={concurrency} state=backoff");
                }
                if (failure.Retryable && work.Retry < AutomaticRetries)
                {
                    var delay = TimeSpan.FromMilliseconds(500 * (1 << work.Retry));
                    var clip = work.Clip;
                    clip.Retrying = true;
                    // Shown as waiting for retry right away, so a throttled clip never looks lost.
                    Report(new ArchiveSegmentPreview(clip.Index, clip.Start, clip.End, null, Failed: false) { Retrying = true });
                    Enqueue(work with { Retry = work.Retry + 1, ReadyAt = After(delay) });
                    return;
                }
            }
            Publish(work, outcome);
        }

        void Publish(Work work, Attempt outcome)
        {
            var clip = work.Clip;
            clip.Retrying = false;
            if (clip.Preview is { Failed: true }) failed--;
            if (outcome.Failure != null) failed++;
            IReadOnlyList<TranscriptLine> lines = [];
            if (outcome.Recognized is { Text.Length: > 0 } heard)
            {
                // Find voice changes after decoding: local analysis can use the answer, but never requests it again.
                var samples = embed == null ? null : LoadSamples(clip);
                IReadOnlyList<int> points = [];
                if (turns != null && samples != null && heard.Ends != null)
                    points = turns.Points(samples, heard.SentenceEnds());
                lines = MakeLines(clip, heard, vocabulary, timedSegments, points);
                if (samples != null && embed != null && voices != null)
                    Label(clip, lines, samples, embed, voices);
            }
            clip.Preview = new(clip.Index, clip.Start, clip.End, lines.FirstOrDefault(), outcome.Failure != null)
            {
                Lines = lines,
            };
            if (lines.Count > 0) withTranscript++;
            else if (outcome.Failure == null) empty++;
            completed++;
            Report(clip.Preview);
        }

        async Task<Attempt> Decode(Work work, float[] samples)
        {
            var label = $"retranscribe: task={id:N} segment={work.Clip.Index + 1}/{segments.Count} retry={work.Retry}";
            var stage = "request";
            var watch = Stopwatch.StartNew();
            try
            {
                stop.Token.ThrowIfCancellationRequested();
                var result = await decode(samples, current =>
                {
                    stage = current;
                    Log.Debug($"{label} stage={current}");
                }, stop.Token).ConfigureAwait(false);
                Log.Debug($"{label} stage={stage} state=completed elapsed_ms={watch.ElapsedMilliseconds}");
                return new(result, null);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                Log.Debug($"{label} stage={stage} state=cancelled elapsed_ms={watch.ElapsedMilliseconds}");
                throw;
            }
            catch (CloudRequestException failure)
            {
                var state = failure.Kind switch
                {
                    "disconnected" or "closed_before_finished" => "disconnected",
                    "timeout" => "timeout",
                    _ when failure.Status == 408 => "timeout",
                    _ when failure.Status.HasValue => "service_refused",
                    _ => "request_failed",
                };
                Log.Debug($"{label} stage={stage} state={state} kind={failure.Kind} status={failure.Status} elapsed_ms={watch.ElapsedMilliseconds}");
                return new(null, failure);
            }
        }
    }

    private static long After(TimeSpan delay) => Stopwatch.GetTimestamp() + (long)(delay.TotalSeconds * Stopwatch.Frequency);

    private static IReadOnlyList<TranscriptLine> MakeLines(Clip clip, Recognized recognized,
        SpeechVocabulary? vocabulary, bool timedSegments, IReadOnlyList<int> turns)
    {
        var rate = Recognizer.SampleRate;
        // Token times alone are not a line layout (e.g. Soniox).
        var parts = timedSegments ? TimedLines.Split(recognized, clip.SampleCount, rate, vocabulary, turns) : null;
        parts ??= [TimedLines.WholeClip(recognized, clip.SampleCount, rate, timedSegments ? vocabulary : null)];
        return parts.Where(part => part.Text.Any(char.IsLetterOrDigit)).Select(part => new TranscriptLine
        {
            Id = Guid.NewGuid().ToString("N"), T = clip.Start + part.Start, End = clip.Start + part.End,
            Src = part.Text, SrcLang = recognized.Lang, Fixes = part.Fixes?.ToList(),
        }).ToArray();
    }

    private static void Label(Clip clip, IReadOnlyList<TranscriptLine> lines, float[] samples,
        Func<float[], float[]?> embed, VoiceClusterer voices)
    {
        // Don't fold old clusters: their labels have already been published with successful clips.
        foreach (var line in lines)
        {
            if (!SpeakerLabels.Substantive(line.Src)) continue;
            var from = (int)Math.Round((line.T - clip.Start) * Recognizer.SampleRate);
            var to = (int)Math.Round((line.End!.Value - clip.Start) * Recognizer.SampleRate);
            if (embed(samples[from..to]) is { } vector)
                line.Voice = voices.Label(vector, (to - from) / (double)Recognizer.SampleRate);
        }
    }

    private Session BuildSession(CancellationToken token)
    {
        var result = new Session { Title = title, Renamed = true, StartedAt = startedAt, EndedAt = startedAt.AddSeconds(duration) };
        foreach (var clip in segments.OrderBy(clip => clip.StartSample).ThenBy(clip => clip.Index))
        {
            token.ThrowIfCancellationRequested();
            if (clip.Preview is { } preview) result.Lines.AddRange(preview.Lines);
        }
        return result;
    }

    public void Dispose() => clips.Dispose();
}
