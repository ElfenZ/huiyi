using HuiYi.Speech;

namespace EchoPressure;

/// A live-shaped audio source: 10 ms chunks pushed on a pacing thread, with no way to wait — so
/// `ListenEngine` takes its live path (`CanWait == false`), where a full queue drops the chunk
/// instead of holding the producer. A file source waits for the decoder and can never reproduce
/// the incident: it has backpressure where the live path has none.
internal sealed class LiveChunkSource : HuiYi.Audio.IAudioSource
{
    public const int ChunkSamples = 160; // 10 ms at 16 kHz, the chunk size in the incident

    public event Action<float[]>? Samples;
#pragma warning disable CS0067 // the product subscribes; this synthetic device never fails
    public event Action<string>? Failed;
#pragma warning restore CS0067

    public bool CanWait => false;
    public void Start() { }
    public void Stop() { }
    public void Dispose() { }
    public long PushedSamples { get; private set; }

    public void Push(float[] chunk)
    {
        if (chunk.Length != ChunkSamples) throw new ArgumentException("只推送 10 ms 块。", nameof(chunk));
        PushedSamples += chunk.Length;
        Samples?.Invoke(chunk);
    }
}

/// The virtual device clock: how much audio the device has handed over. `SteadySource` fills silence
/// when a live source falls behind this clock, so keeping it exactly at the pushed count means the
/// run has no injected silence and stays reproducible sample for sample.
internal sealed class DeviceClock
{
    private double now;
    public double Now => Volatile.Read(ref now);
    public void MovedTo(double seconds) => Volatile.Write(ref now, seconds);
}

/// The hazard under test: the microphone channel's recognition consumer stops for a while (a long
/// native decode, a GC pause, a stalled disk). Only that one worker — the product names it
/// "listen-1" — is held; the device keeps delivering, so the backlog, the overflow and the drops are
/// the product's own, not a simulation of them.
internal sealed class StallGate : IDisposable
{
    private readonly ManualResetEventSlim open = new(true);
    private readonly object gate = new();
    private readonly Func<double> clock;
    private readonly double stallAt;
    private double blockedAt = -1;
    private double releasedAt = -1;
    private int held;

    public StallGate(bool enabled, double stallAt, Func<double> clock)
    {
        Enabled = enabled;
        this.stallAt = stallAt;
        this.clock = clock;
    }

    public bool Enabled { get; }
    public bool Released => open.IsSet;
    /// Device clock when the worker was first held, in seconds; -1 when it never was.
    public double BlockedAt { get { lock (gate) return blockedAt; } }
    public double ReleasedAt { get { lock (gate) return releasedAt; } }
    public int Held => Volatile.Read(ref held);

    /// Called on the microphone worker thread right before it decodes.
    public void Enter()
    {
        if (!Enabled || open.IsSet) return;
        if (clock() < stallAt) return;
        lock (gate)
        {
            if (blockedAt < 0) blockedAt = clock();
        }
        Interlocked.Increment(ref held);
        if (!open.Wait(TimeSpan.FromSeconds(150))) throw new TimeoutException("麦克风识别消费暂停 150 秒仍未释放。");
    }

    public void Release()
    {
        lock (gate)
        {
            if (open.IsSet) return;
            releasedAt = clock();
            open.Set();
        }
    }

    public void Dispose() => open.Dispose();
}

/// Passes everything through, only observes, and holds the microphone channel's decodes while the
/// gate is closed. Capabilities stay the inner decoder's, so the live draft path runs as in the app:
/// hiding them in a wrapper would change how the engine drives its queue.
internal sealed class GatedRecognizer(ISpeechRecognizer inner, StallGate stall) : ISpeechRecognizer
{
    private long micMs, pcMs;

    public SpeechCapabilities Capabilities => inner.Capabilities;
    public int MicDecodes;
    public int PcDecodes;
    public long MicBusyMs => Interlocked.Read(ref micMs);
    public long PcBusyMs => Interlocked.Read(ref pcMs);

    public Recognized Recognize(float[] samples) => Recognize(samples, CancellationToken.None, null);

    public Recognized Recognize(float[] samples, CancellationToken token) => Recognize(samples, token, null);

    public Recognized Recognize(float[] samples, CancellationToken token, SpeechVocabulary? vocabulary)
    {
        var mic = Thread.CurrentThread.Name == "listen-1";
        if (mic)
        {
            Interlocked.Increment(ref MicDecodes);
            stall.Enter();
        }
        else if (Thread.CurrentThread.Name == "listen-0") Interlocked.Increment(ref PcDecodes);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            return inner.Recognize(samples, token, vocabulary);
        }
        finally
        {
            if (mic) Interlocked.Add(ref micMs, watch.ElapsedMilliseconds);
            else Interlocked.Add(ref pcMs, watch.ElapsedMilliseconds);
        }
    }

    public void Dispose() { }
}
