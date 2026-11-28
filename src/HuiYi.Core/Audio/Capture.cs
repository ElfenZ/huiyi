using System.Buffers.Binary;
using System.Diagnostics;

namespace HuiYi.Audio;

/// Turns whatever WASAPI hands us (usually 48 kHz float stereo) into 16 kHz mono float, the
/// recognizer's format: downmix, then a box-filtered linear resample (good enough for speech).
public sealed class Resampler(int inputRate, int outputRate = 16000)
{
    private readonly double step = (double)inputRate / outputRate;
    private double pos;
    private float last;

    public float[] Process(float[] mono)
    {
        if (inputRate == outputRate) return mono;
        // Low-pass a little before dropping samples: average over the step.
        var width = Math.Max(1, (int)Math.Round(step));
        var smooth = new float[mono.Length];
        float acc = 0;
        for (var i = 0; i < mono.Length; i++)
        {
            acc += mono[i];
            if (i >= width) acc -= mono[i - width];
            smooth[i] = acc / Math.Min(i + 1, width);
        }
        var output = new List<float>((int)(mono.Length / step) + 2);
        while (pos < mono.Length)
        {
            var i = (int)pos;
            var frac = (float)(pos - i);
            var a = smooth[i];
            var b = i + 1 < smooth.Length ? smooth[i + 1] : smooth[^1];
            output.Add(a + (b - a) * frac);
            pos += step;
        }
        pos -= mono.Length;
        if (smooth.Length > 0) last = smooth[^1];
        return output.ToArray();
    }

    /// Converts interleaved little-endian 16/32-bit PCM or 32-bit IEEE float audio bytes to mono float samples.
    public static float[] ToMonoFloat(ReadOnlySpan<byte> buffer, int channels, int bitsPerSample, bool isFloat)
    {
        if (channels <= 0) throw new ArgumentOutOfRangeException(nameof(channels));
        if (isFloat && bitsPerSample == 32)
        {
            var frames = buffer.Length / 4 / channels;
            var mono = new float[frames];
            for (var f = 0; f < frames; f++)
            {
                float sum = 0;
                for (var c = 0; c < channels; c++)
                    sum += BinaryPrimitives.ReadSingleLittleEndian(buffer[((f * channels + c) * 4)..]);
                mono[f] = sum / channels;
            }
            return mono;
        }
        if (!isFloat && bitsPerSample == 16)
        {
            var frames = buffer.Length / 2 / channels;
            var mono = new float[frames];
            for (var f = 0; f < frames; f++)
            {
                float sum = 0;
                for (var c = 0; c < channels; c++)
                    sum += BinaryPrimitives.ReadInt16LittleEndian(buffer[((f * channels + c) * 2)..]) / 32768f;
                mono[f] = sum / channels;
            }
            return mono;
        }
        if (!isFloat && bitsPerSample == 32)
        {
            var frames = buffer.Length / 4 / channels;
            var mono = new float[frames];
            for (var f = 0; f < frames; f++)
            {
                float sum = 0;
                for (var c = 0; c < channels; c++)
                    sum += BinaryPrimitives.ReadInt32LittleEndian(buffer[((f * channels + c) * 4)..]) / 2147483648f;
                mono[f] = sum / channels;
            }
            return mono;
        }
        throw new NotSupportedException($"audio format {channels} ch {bitsPerSample}-bit {(isFloat ? "float" : "pcm")}");
    }
}

/// An audio source that delivers 16 kHz mono float chunks on its own thread.
public interface IAudioSource : IDisposable
{
    event Action<float[]>? Samples;
    event Action<string>? Failed;
    void Start();
    void Stop();
    /// A file read faster than real time may wait for the decoder; live audio never can.
    bool CanWait => false;
}

/// A finite audio source (such as a media file) that signals when decoding reaches the end.
public interface IFiniteAudioSource : IAudioSource
{
    event Action? Finished;
}

/// Both ends of a meeting: what the PC plays (the far side) and the microphone (me, or a room
/// round one mic). ListenEngine hears them as two channels, each recognized on its own, so two
/// people talking at once both land in the transcript. `MuteMic`: the microphone is silenced while
/// it returns true (my words while I hold the interpreting key become a 我 line of their own).
/// Not a source to read samples from: Start/Stop only pass through.
public sealed class BothEnds(IAudioSource pc, IAudioSource? mic, Func<bool>? muteMic = null) : IAudioSource
{
    public IAudioSource Pc { get; } = pc;
    public IAudioSource? Mic { get; } = mic;
    public Func<bool>? MuteMic { get; } = muteMic;
#pragma warning disable CS0067 // the channels raise their own
    public event Action<float[]>? Samples;
    public event Action<string>? Failed;
#pragma warning restore CS0067
    public void Start() { Pc.Start(); Mic?.Start(); }
    public void Stop() { Pc.Stop(); Mic?.Stop(); }
    public void Dispose() { Pc.Dispose(); Mic?.Dispose(); }
}

/// A source that can be closed and opened again mid-meeting (the microphone button on the panel and
/// the subtitles). Closed, the device itself is let go, so Windows shows no microphone in use; put it
/// under a `SteadySource` and the gap is heard as silence, keeping the channel on the wall clock.
public sealed class SwitchableSource(Func<IAudioSource> open, bool on) : IAudioSource
{
    public event Action<float[]>? Samples;
    public event Action<string>? Failed;
    private readonly object gate = new();
    private IAudioSource? inner;
    private bool started;

    public bool On
    {
        get { lock (gate) return on; }
        set
        {
            lock (gate)
            {
                if (on == value) return;
                on = value;
                if (started) { if (on) Open(); else Close(); }
            }
        }
    }

    public void Start()
    {
        lock (gate)
        {
            started = true;
            if (on) Open();
        }
    }

    public void Stop()
    {
        lock (gate)
        {
            started = false;
            Close();
        }
    }

    public void Dispose() => Stop();

    private void Open()
    {
        if (inner != null) return;
        inner = open();
        inner.Samples += Forward;
        inner.Failed += Fail;
        inner.Start();
    }

    private void Close()
    {
        if (inner is not { } i) return;
        inner = null;
        i.Samples -= Forward;
        i.Failed -= Fail;
        try { i.Stop(); } catch { }
        try { i.Dispose(); } catch { }
    }

    private void Forward(float[] chunk) => Samples?.Invoke(chunk);
    private void Fail(string message) => Failed?.Invoke(message);
}

/// Keeps a source on the wall clock: WASAPI loopback sends nothing while nothing plays, so its
/// sample count would fall behind the microphone's (and a sentence cut off by a pause would never
/// see the quiet that ends it). Silence fills any gap longer than `Slack`, on arrival and from a
/// timer, so sample n is always about n / 16000 s after Start.
public sealed class SteadySource(IAudioSource inner, Func<double>? clock = null) : IAudioSource
{
    public event Action<float[]>? Samples;
    public event Action<string>? Failed;
    private const int Rate = 16000;
    /// How far behind the clock the source may run before silence is put in (0.25 s).
    public const int Slack = Rate / 4;
    private readonly object gate = new();
    private readonly Stopwatch watch = new();
    private Timer? timer;
    private long sent;

    private double Now => clock?.Invoke() ?? watch.Elapsed.TotalSeconds;

    public void Start()
    {
        watch.Restart();
        sent = 0;
        inner.Samples += OnSamples;
        inner.Failed += OnFailed;
        inner.Start();
        if (clock == null) timer = new Timer(_ => Tick(), null, 100, 100);
    }

    private void OnFailed(string m) => Failed?.Invoke(m);

    private void OnSamples(float[] chunk)
    {
        lock (gate)
        {
            // The gap before this chunk arrived: the chunk itself ends now.
            Fill((long)(Now * Rate) - chunk.Length);
            sent += chunk.Length;
            Samples?.Invoke(chunk);
        }
    }

    /// Called from the timer (or a test): silence up to the clock when nothing came in.
    public void Tick()
    {
        lock (gate) Fill((long)(Now * Rate) - Slack / 2);
    }

    private void Fill(long upTo)
    {
        var gap = upTo - sent;
        if (gap <= Slack) return;
        var quiet = new float[gap];
        sent += gap;
        Samples?.Invoke(quiet);
    }

    public void Stop()
    {
        timer?.Dispose();
        timer = null;
        inner.Stop();
    }

    public void Dispose()
    {
        Stop();
        inner.Samples -= OnSamples;
        inner.Dispose();
    }
}

/// Tells the microphone hearing the speakers from someone speaking in the room, by what was said:
/// the PC's audio over the same moment is recognized too, and an echo says the same words (a
/// room's reverb and a dull speaker blur the loudness curve, but not the words). Measured on
/// simulated rooms: loudness matching could not tell a reverberant echo from a voice in the room.
public static class EchoCheck
{
    /// Seconds the speakers' sound may take to reach the microphone (output latency plus the room).
    public const double MaxLag = 0.4;
    /// Share of the microphone's words found, in order, in what the PC played, above which it is an echo.
    public const double Threshold = 0.6;

    /// How much of `heard` (the microphone's line) appears, in order, in `played` (the PC's words
    /// over the same moment): longest common subsequence over letters and digits, 0–1.
    public static double Overlap(string heard, string played)
    {
        var a = Letters(heard);
        var b = Letters(played);
        if (a.Length == 0 || b.Length == 0) return 0;
        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        for (var i = 1; i <= a.Length; i++)
        {
            for (var j = 1; j <= b.Length; j++)
                cur[j] = a[i - 1] == b[j - 1] ? prev[j - 1] + 1 : Math.Max(prev[j], cur[j - 1]);
            (prev, cur) = (cur, prev);
        }
        return prev[b.Length] / (double)a.Length;
    }

    /// A short line (under 8 letters) has few words to match, and an echo of it is often misheard:
    /// it needs less. Measured: my own short lines over a video matched at most 33 %.
    public const double ShortThreshold = 0.4;

    public static bool IsEcho(string heard, string played) =>
        Overlap(heard, played) >= (Letters(heard).Length < 8 ? ShortThreshold : Threshold);

    /// Whether anything was playing at all (peak 20 ms loudness).
    public static bool Playing(float[] played)
    {
        const int frame = 320;
        for (var i = 0; i + frame <= played.Length; i += frame)
        {
            double sum = 0;
            for (var j = 0; j < frame; j++) { var v = played[i + j]; sum += v * v; }
            if (Math.Sqrt(sum / frame) >= 0.01) return true;
        }
        return false;
    }

    private static string Letters(string s) =>
        new([.. s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant)]);
}
