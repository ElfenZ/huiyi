using HuiYi.Localization;
using HuiYi.Speech;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace HuiYi.Audio;

/// NAudio <see cref="WaveFormat"/> conversion helpers for Windows capture and decoding.
public static class WaveFormatExtensions
{
    public static float[] ToMonoFloat(this WaveFormat format, byte[] buffer, int bytes) =>
        Resampler.ToMonoFloat(buffer.AsSpan(0, bytes), format.Channels, format.BitsPerSample, IsFloat(format));

    public static bool IsFloat(WaveFormat format) =>
        format.Encoding == WaveFormatEncoding.IeeeFloat
        || (format is WaveFormatExtensible { SubFormat: var sf } && sf == NAudio.MediaFoundation.AudioSubtypes.MFAudioFormat_Float);
}

/// What the PC plays: WASAPI loopback on the default output device. Follows the default device
/// when it changes (headphones plugged in) by restarting.
public sealed class LoopbackSource : IPreparableAudioSource
{
    public event Action<float[]>? Samples;
    public event Action<string>? Failed;
    private WasapiLoopbackCapture? capture;
    private Resampler? resampler;
    private volatile bool running;
    private TaskCompletionSource? ready;

    public Task PrepareAsync()
    {
        ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Start();
        return ready.Task;
    }

    public void Start()
    {
        if (running) return; // Keep the prepared capture when the meeting attaches.
        running = true;
        Open();
    }

    private void Open()
    {
        try
        {
            capture = new WasapiLoopbackCapture();
            var format = capture.WaveFormat;
            resampler = new Resampler(format.SampleRate);
            Log.Debug($"loopback: {format.SampleRate} Hz {format.Channels} ch {format.Encoding} on {new MMDeviceEnumerator().GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia).FriendlyName}");
            capture.DataAvailable += (_, e) =>
            {
                // The first NAudio worker poll occurs only after AudioClient.Start, even when
                // the endpoint is quiet and reports no bytes.
                ready?.TrySetResult();
                if (e.BytesRecorded == 0) return;
                var mono = format.ToMonoFloat(e.Buffer, e.BytesRecorded);
                Samples?.Invoke(resampler.Process(mono));
            };
            capture.RecordingStopped += (_, e) =>
            {
                if (e.Exception != null) Log.Debug($"loopback: stopped {e.Exception.Message}");
                if (ready is { Task.IsCompleted: false } startup)
                {
                    if (e.Exception is { } error) startup.TrySetException(error);
                    else startup.TrySetCanceled();
                    return;
                }
                if (running)
                {
                    // Device change or an error: reopen on the (new) default device.
                    Task.Delay(500).ContinueWith(_ => { if (running) Reopen(); });
                }
            };
            capture.StartRecording();
        }
        catch (Exception e)
        {
            Log.Debug($"loopback: start failed {e.Message}");
            ready?.TrySetException(e);
            Failed?.Invoke(L.T("无法采集系统声音：") + e.Message);
        }
    }

    private void Reopen()
    {
        try { capture?.Dispose(); } catch { }
        Open();
    }

    public void Stop()
    {
        running = false;
        ready?.TrySetCanceled();
        try { capture?.StopRecording(); } catch { }
    }

    public void Dispose()
    {
        Stop();
        capture?.Dispose();
    }
}

/// The microphone (default capture device, or one chosen by endpoint id). The device is picked
/// again whenever capture drops (a USB conference mic unplugged and back), like LoopbackSource.
public sealed class MicSource : IPreparableAudioSource
{
    public event Action<float[]>? Samples;
    public event Action<string>? Failed;
    private readonly Func<string?> pick;
    private WasapiCapture? capture;
    private volatile bool running;
    private TaskCompletionSource? ready;

    public MicSource(string? deviceId = null) : this(() => deviceId) { }
    public MicSource(Func<string?> pick) => this.pick = pick;

    public Task PrepareAsync()
    {
        ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Start();
        return ready.Task;
    }

    public void Start()
    {
        if (running) return;
        running = true;
        Open();
    }

    private void Open()
    {
        try
        {
            var en = new MMDeviceEnumerator();
            var id = pick();
            var device = (id == null ? null
                : en.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active).FirstOrDefault(d => d.ID == id))
                ?? en.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
            capture = new WasapiCapture(device, true, 20);
            var format = capture.WaveFormat;
            var resampler = new Resampler(format.SampleRate);
            Log.Debug($"mic: {format.SampleRate} Hz {format.Channels} ch on {device.FriendlyName}");
            capture.DataAvailable += (_, e) =>
            {
                ready?.TrySetResult();
                if (e.BytesRecorded == 0) return;
                Samples?.Invoke(resampler.Process(format.ToMonoFloat(e.Buffer, e.BytesRecorded)));
            };
            capture.RecordingStopped += (_, e) =>
            {
                if (e.Exception != null) Log.Debug($"mic: stopped {e.Exception.Message}");
                if (ready is { Task.IsCompleted: false } startup)
                {
                    if (e.Exception is { } error) startup.TrySetException(error);
                    else startup.TrySetCanceled();
                    return;
                }
                if (running) Task.Delay(1000).ContinueWith(_ => { if (running) Reopen(); });
            };
            capture.StartRecording();
        }
        catch (Exception e)
        {
            Log.Debug($"mic: start failed {e.Message}");
            ready?.TrySetException(e);
            Failed?.Invoke(L.T("无法打开麦克风：") + e.Message);
        }
    }

    private void Reopen()
    {
        try { capture?.Dispose(); } catch { }
        Open();
    }

    public void Stop()
    {
        running = false;
        ready?.TrySetCanceled();
        try { capture?.StopRecording(); } catch { }
    }

    public void Dispose()
    {
        Stop();
        capture?.Dispose();
    }
}

/// An audio file played through the pipeline at real speed (tests and the self-check), or as fast
/// as possible.
public sealed class FileSource(string path, bool realTime = true) : IFiniteAudioSource
{
    public bool CanWait => !realTime;
    public event Action<float[]>? Samples;
    public event Action<string>? Failed;
    public event Action? Finished;
    private CancellationTokenSource? cts;
    internal Func<WaveStream>? OpenReader { get; init; }
    internal bool DetectDecoderFailure { get; init; }
    internal bool DecoderFailed { get; private set; }
    internal bool AudioSubmitted { get; private set; }
    internal Task Completion { get; private set; } = Task.CompletedTask;
    internal bool PadForVad { get; init; } = true;
    internal TemporaryImportWave? TemporaryWave { get; init; }
    internal Func<CancellationToken, Task<TemporaryImportWave>>? RecoverDecoder { get; init; }
    private TaskCompletionSource? ready;
    private TaskCompletionSource? play;

    public Task PrepareAsync()
    {
        ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        play = new(TaskCreationOptions.RunContinuationsAsynchronously);
        StartDecoder();
        return ready.Task;
    }

    public void Start()
    {
        if (play != null) play.TrySetResult();
        else StartDecoder();
    }

    private void StartDecoder()
    {
        cts = new CancellationTokenSource();
        var token = cts.Token;
        Completion = Task.Run(async () =>
        {
            long fedSamples = 0;
            double fedSeconds = 0;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                async Task Decode(string input, bool wav, double startSeconds)
                {
                    WaveStream Open() => input == path && startSeconds == 0 && OpenReader != null ? OpenReader()
                        : wav ? new WaveFileReader(input) : new MediaFoundationReader(input);
                    using var reader = ReadDecoder(Open);
                    if (startSeconds > 0) reader.CurrentTime = TimeSpan.FromSeconds(Math.Min(startSeconds, reader.TotalTime.TotalSeconds));
                    var format = reader.WaveFormat;
                    var resampler = new Resampler(format.SampleRate);
                    var chunk = new byte[format.AverageBytesPerSecond / 10 / format.BlockAlign * format.BlockAlign];
                    while (!token.IsCancellationRequested)
                    {
                        var n = ReadDecoder(() => reader.Read(chunk, 0, chunk.Length));
                        if (n == 0) break;
                        var mono = ReadDecoder(() => format.ToMonoFloat(chunk, n));
                        var output = resampler.Process(mono);
                        if (ready != null && fedSamples == 0 && output.Length > 0)
                        {
                            ready.TrySetResult();
                            // Keep the first decoded data until the meeting attaches.
                            await play!.Task.WaitAsync(token);
                            clock.Restart();
                        }
                        if (output.Length > 0 && Samples is { } submit)
                        {
                            AudioSubmitted = true;
                            submit(output);
                        }
                        fedSamples += output.Length;
                        fedSeconds += (double)mono.Length / format.SampleRate;
                        if (realTime)
                        {
                            var ahead = fedSeconds - clock.Elapsed.TotalSeconds;
                            if (ahead > 0) await Task.Delay(TimeSpan.FromSeconds(ahead), token);
                        }
                    }
                }

                try
                {
                    await Decode(path, TemporaryWave != null, 0);
                    if (fedSamples == 0 && RecoverDecoder != null && !token.IsCancellationRequested)
                        throw new DecoderFailure(new InvalidDataException(L.T("文件没有可识别的音轨")));
                }
                catch (DecoderFailure) when (RecoverDecoder != null && File.Exists(path))
                {
                    token.ThrowIfCancellationRequested();
                    using var recovered = await RecoverDecoder(token);
                    // Continue at the first sample not sent to recognition; don't submit earlier clips twice.
                    await Decode(recovered.Path, wav: true, fedSamples / 16_000.0);
                }
                if (!AudioSubmitted && DetectDecoderFailure && !token.IsCancellationRequested)
                    throw new DecoderFailure(new InvalidDataException(L.T("文件没有可识别的音轨")));
                if (ready is { Task.IsCompleted: false } pending)
                    pending.TrySetException(new InvalidDataException(L.T("文件没有可识别的音轨")));
                // A little silence so the last sentence ends.
                for (var i = 0; PadForVad && i < 20 && !token.IsCancellationRequested; i++)
                {
                    Samples?.Invoke(new float[1600]);
                    if (realTime) await Task.Delay(100, token);
                }
                if (!token.IsCancellationRequested) Finished?.Invoke();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { ready?.TrySetCanceled(token); }
            catch (Exception e)
            {
                if (DetectDecoderFailure && e is DecoderFailure) DecoderFailed = true;
                ready?.TrySetException(e);
                Failed?.Invoke(e.Message);
            }
            finally { TemporaryWave?.Dispose(); }
        });
    }

    private static T ReadDecoder<T>(Func<T> read)
    {
        try { return read(); }
        catch (Exception e) when (WindowsMediaAudioExtractor.IsDecoderError(e)) { throw new DecoderFailure(e); }
    }

    private sealed class DecoderFailure(Exception inner) : IOException(inner.Message, inner);

    public void Stop() => cts?.Cancel();
    public void Dispose()
    {
        Stop();
        if (cts == null) TemporaryWave?.Dispose();
    }
}
