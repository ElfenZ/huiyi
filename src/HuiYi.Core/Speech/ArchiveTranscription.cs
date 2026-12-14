using System.Diagnostics;
using System.Runtime.InteropServices;

namespace HuiYi.Speech;

public sealed record ArchiveSegmentPreview(int Index, double Start, double End, TranscriptLine? Line, bool Failed);
public sealed record ArchiveTranscriptProgress(ArchiveSegmentPreview? Segment, int Completed, int Total, int Failed);

/// Owns the local VAD clips and the draft for one re-transcription dialog. Nothing is applied to the meeting here.
public sealed class ArchiveTranscription : IDisposable
{
    public const int DefaultConcurrency = 4;
    public const int MaximumConcurrency = 8;
    private const int AutomaticRetries = 2;
    private readonly Guid id = Guid.NewGuid();
    private readonly FileStream clips;
    private readonly List<Clip> segments = [];
    private int concurrency;
    private long coolingUntil;
    private bool running;
    private bool started, passCompleted;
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
    // A canceled pass can leave successful clips alongside failed or unfinished clips.
    public bool CanRetry => started && !running && (!passCompleted || FailedCount > 0);
    public bool CanAdopt(bool acceptMissing = false) => passCompleted && !running &&
        (acceptMissing || FailedCount == 0) && segments.Any(clip => clip.Preview?.Line != null);

    public Task<Session> RunAsync(CloudSpeechRecognizer recognizer, SpeechVocabulary? vocabulary,
        ModelStore models, bool distinguishVoices, bool retryFailed, IProgress<ArchiveTranscriptProgress>? progress,
        CancellationToken token) => RunAsync((samples, stage, ct) => recognizer.RecognizeArchiveSegmentAsync(samples, vocabulary, stage, ct),
            retryFailed, progress, token, models, distinguishVoices);

    internal async Task<Session> RunAsync(Func<float[], Action<string>, CancellationToken, Task<Recognized>> decode,
        bool retryFailed, IProgress<ArchiveTranscriptProgress>? progress, CancellationToken token,
        ModelStore? models = null, bool distinguishVoices = false)
    {
        if (running || (retryFailed ? !CanRetry : started)) throw new InvalidOperationException();
        token.ThrowIfCancellationRequested();
        started = running = true;
        passCompleted = false;
        var pending = new PriorityQueue<Work, (long ReadyAt, int Index)>();
        var active = new Dictionary<Task<Attempt>, Work>();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var failed = FailedCount;
        var completed = segments.Count(clip => clip.Preview != null) - (retryFailed ? failed : 0);
        var terminal = "failed";
        foreach (var clip in segments.Where(clip => clip.Preview == null || retryFailed && clip.Preview.Failed))
            Enqueue(new Work(clip, 0, 0));
        progress?.Report(new(null, completed, segments.Count, failed));
        Log.Debug($"retranscribe: task={id:N} segments={segments.Count} concurrency={concurrency} retry_pass={retryFailed}");
        try
        {
            while (active.Count > 0 || pending.Count > 0)
            {
                token.ThrowIfCancellationRequested();
                // Observe completed requests before filling slots: a known throttle immediately shrinks the window.
                var finished = active.Keys.FirstOrDefault(task => task.IsCompleted);
                if (finished != null)
                {
                    var work = active[finished];
                    active.Remove(finished);
                    var outcome = await finished.ConfigureAwait(false);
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
                            Enqueue(work with { Retry = work.Retry + 1, ReadyAt = After(delay) });
                            continue;
                        }
                    }

                    Publish(work, outcome);
                    continue;
                }

                var readyAt = pending.TryPeek(out var next, out _) && active.Count < concurrency
                    ? Math.Max(next.ReadyAt, coolingUntil) : long.MaxValue;
                if (readyAt <= Stopwatch.GetTimestamp())
                {
                    pending.Dequeue();
                    var work = next!;
                    // The spool is accessed only by the scheduler; each asynchronous request owns its buffer.
                    active.Add(Decode(work, LoadSamples(work.Clip)), work);
                    continue;
                }

                if (readyAt == long.MaxValue)
                    await Task.WhenAny(active.Keys).WaitAsync(token).ConfigureAwait(false);
                else
                {
                    using var wake = CancellationTokenSource.CreateLinkedTokenSource(token);
                    var remaining = Stopwatch.GetElapsedTime(Math.Min(Stopwatch.GetTimestamp(), readyAt), readyAt);
                    var delay = Task.Delay(remaining, wake.Token);
                    await Task.WhenAny(active.Keys.Cast<Task>().Append(delay)).WaitAsync(token).ConfigureAwait(false);
                    wake.Cancel();
                }
            }

            var result = BuildSession(models, distinguishVoices, token);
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

        void Enqueue(Work work) => pending.Enqueue(work, (work.ReadyAt, work.Clip.Index));

        void Publish(Work work, Attempt outcome)
        {
            var clip = work.Clip;
            if (clip.Preview is { Failed: true }) failed--;
            if (outcome.Failure != null) failed++;
            clip.Preview = new(clip.Index, clip.Start, clip.End, MakeLine(clip, outcome.Recognized), outcome.Failure != null);
            progress?.Report(new(clip.Preview, ++completed, segments.Count, failed));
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

    private static TranscriptLine? MakeLine(Clip clip, Recognized? recognized)
    {
        if (recognized == null) return null;
        var text = HeardText.Clean(recognized.Text);
        if (!text.Any(char.IsLetter)) return null;
        return new TranscriptLine
        {
            Id = Guid.NewGuid().ToString("N"), T = Math.Max(0, clip.Start), End = Math.Max(clip.Start, clip.End),
            Src = text, SrcLang = recognized.Lang, Fixes = LineFix.Kept(recognized.Fixes, text)?.ToList(),
        };
    }

    private Session BuildSession(ModelStore? models, bool distinguishVoices, CancellationToken token)
    {
        using var prints = distinguishVoices && models != null ? new Voiceprints(models) : null;
        var tagger = new SpeakerTagger(() => prints);
        var result = new Session { Title = title, Renamed = true, StartedAt = startedAt, EndedAt = startedAt.AddSeconds(duration) };
        tagger.Merged += (from, into) =>
        {
            foreach (var line in result.Lines.Where(line => line.Voice == from)) line.Voice = into;
        };
        foreach (var clip in segments.OrderBy(clip => clip.StartSample).ThenBy(clip => clip.Index))
        {
            token.ThrowIfCancellationRequested();
            if (clip.Preview?.Line is not { } line) continue;
            if (prints != null && SpeakerLabels.Substantive(line.Src)) line.Voice = tagger.Voice(LoadSamples(clip));
            result.Lines.Add(line);
        }
        return result;
    }

    public void Dispose() => clips.Dispose();
}
