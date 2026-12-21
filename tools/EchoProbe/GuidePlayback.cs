using System.Collections.Concurrent;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace EchoProbe;

internal record PlaybackMark(string Kind, long Qpc100ns, string? Phase = null, int? SourceSample = null);

internal sealed class PlaybackWorker
{
    private readonly TaskCompletionSource stop = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentQueue<PlaybackMark> marks = new();
    private readonly Task worker;
    private volatile Exception? error;
    public bool IsStopping => stop.Task.IsCompleted;
    public bool IsFinished => worker.IsCompleted;
    public Exception? Error => error;
    public PlaybackMark[] Marks => marks.ToArray();
    public Task StopSignal => stop.Task;
    public Task Completion => worker;

    public PlaybackWorker(Action<PlaybackWorker> run)
    {
        // Both WasapiOut's thread and this worker are background threads. Its native Stop/Join
        // owns only playback resources and is never called by the capture thread or UI thread.
        worker = Task.Factory.StartNew(() =>
        {
            try { if (!IsStopping) run(this); }
            catch (Exception ex) { RecordFailure(ex); }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    public void Record(string kind, string? phase = null, int? sourceSample = null) =>
        marks.Enqueue(new(kind, ProbeClock.Now, phase, sourceSample));

    public void RequestStop()
    {
        Record("stopRequested");
        stop.TrySetResult();
    }

    public bool WaitForStop(TimeSpan timeout) => worker.Wait(timeout);

    public void RecordFailure(Exception failure) => Interlocked.CompareExchange(ref error, failure, null);

    public void ThrowIfFailed()
    {
        if (error is { } failure) throw new InvalidOperationException("内置人声播放中断。", failure);
    }
}

internal static class GuidePlayback
{
    private static readonly object Gate = new();
    private static PlaybackWorker? previous;
    public const string PreviewFile = "SpeakerPreview.wav";
    public const string CalibrationFile = "CalibrationSpeech.wav";
    internal static readonly WaveFormat SpeechFormat = new(16000, 16, 1);
    public static bool PreviousRunStillStopping
    {
        get { lock (Gate) return previous is { IsFinished: false }; }
    }

    public static PlaybackWorker Start(Endpoint endpoint, string path) => StartPlayback(endpoint, path, preview: false);
    public static PlaybackWorker StartPreview(Endpoint endpoint, string path) => StartPlayback(endpoint, path, preview: true);

    private static PlaybackWorker StartPlayback(Endpoint endpoint, string path, bool preview)
    {
        lock (Gate)
        {
            if (previous is { IsFinished: false })
                throw new InvalidOperationException("上一段播放尚未释放。请等候片刻再试；若仍占用，请重开工具。");
            return previous = new(worker =>
            {
                var clip = ReadSpeech(path);
                if (worker.IsStopping) return;
                using var enumerator = new MMDeviceEnumerator();
                using var device = enumerator.GetDevice(endpoint.Id);
                if (device.State != DeviceState.Active || device.DataFlow != DataFlow.Render
                    || !Devices.Allowed(Devices.Describe(device, null), DataFlow.Render))
                    throw new InvalidOperationException("所选播放端点已变化。请刷新设备后重新试听。");
                using var previewSource = preview ? new PreviewProvider(clip) : null;
                using var player = new WasapiOut(device, AudioClientShareMode.Shared, true, 100);
                var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                player.PlaybackStopped += (_, args) =>
                {
                    if (!worker.IsStopping && (args.Exception is not null || previewSource is not { Finished: true }))
                        worker.RecordFailure(new InvalidOperationException("内置人声意外停止。", args.Exception));
                    stopped.TrySetResult();
                };
                try
                {
                    IWaveProvider source = previewSource is null ? new CalibrationProvider(clip, worker) : previewSource;
                    player.Init(source);
                    if (worker.IsStopping) return;
                    worker.Record("playRequested");
                    player.Play();
                    Task.WaitAny(worker.StopSignal, stopped.Task);
                }
                catch (Exception ex) { worker.RecordFailure(ex); }
            });
        }
    }

    internal static byte[] ReadSpeech(string path)
    {
        using var reader = new WaveFileReader(path);
        if (!reader.WaveFormat.Equals(SpeechFormat) || reader.Length <= 0 || reader.Length % SpeechFormat.BlockAlign != 0)
            throw new InvalidDataException("内置校准语音应为 16 kHz 单声道 PCM16。");
        var clip = new byte[checked((int)reader.Length)];
        reader.ReadExactly(clip);
        return clip;
    }

    private sealed class PreviewProvider(byte[] clip) : RawSourceWaveStream(new MemoryStream(clip, writable: false), SpeechFormat)
    {
        public bool Finished => Position == Length;
    }

    private sealed class CalibrationProvider(byte[] clip, PlaybackWorker worker) : IWaveProvider
    {
        private static readonly WaveFormat Format = SpeechFormat;
        private int phaseIndex;
        private int written;
        private int clipOffset;
        private int reportedPhase = -1;
        public WaveFormat WaveFormat => Format;

        public int Read(byte[] buffer, int offset, int count)
        {
            // Keep the render session running with digital silence during non-playback phases.
            // The guide uses QPC and this provider uses playback frames; evaluation trims phase edges.
            if (worker.IsStopping) return 0;
            var total = 0;
            while (count > 0)
            {
                if (phaseIndex >= Guide.Phases.Length)
                {
                    Array.Clear(buffer, offset, count);
                    return total + count;
                }
                var phase = Guide.Phases[phaseIndex];
                if (reportedPhase != phaseIndex)
                {
                    worker.Record("sourceReadBoundary", phase.Id, written / Format.BlockAlign);
                    reportedPhase = phaseIndex;
                }
                var available = phase.End * Format.AverageBytesPerSecond - written;
                var n = Math.Min(count, available);
                var playing = phase.Id is "far" or "double";
                if (playing)
                {
                    n = Math.Min(n, clip.Length - clipOffset);
                    Array.Copy(clip, clipOffset, buffer, offset, n);
                    clipOffset = (clipOffset + n) % clip.Length;
                }
                else Array.Clear(buffer, offset, n);
                written += n;
                if (written == phase.End * Format.AverageBytesPerSecond) phaseIndex++;
                offset += n;
                count -= n;
                total += n;
            }
            return total;
        }
    }
}
