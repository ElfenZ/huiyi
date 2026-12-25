using HuiYi.Speech;

namespace EchoPressure;

/// Deterministic 16 kHz mono material: slices of a locally synthesized Mandarin clip on a fixed grid,
/// the microphone carrying the same slices as a room's echo plus its own near-side speech in the
/// gaps, and two calibration tones written at identical sample positions on both channels.
/// Nothing is recorded, played, downloaded or generated here.
internal static class Tracks
{
    public const int Rate = Recognizer.SampleRate;

    /// What the PC plays: where the slice starts, where in the material it begins, how long it is.
    /// Each far-side slice is followed by its echo and then real silence, so the microphone's own
    /// speech can become a line of its own instead of merging into the echo before it.
    public static readonly (double At, double From, double Length)[] Far =
    [
        (1.5, 0.5, 2.5),
        (6.1, 3.5, 2.5),
        (10.7, 6.5, 2.5),
        (15.3, 9.5, 2.5),
        (19.9, 12.5, 2.5),
        (24.5, 15.5, 2.5),
        (29.1, 18.5, 2.5),
        (33.7, 21.5, 2.5),
    ];

    /// What only the microphone hears: me in the room, in the silence between a far-side slice's echo
    /// and the next slice. It uses a second, different Mandarin clip, so a near-side line can never
    /// pass for an echo of what the PC played — the product's own echo check depends on that.
    public static readonly (double At, double From, double Length)[] Near =
    [
        (4.75, 0.2, 0.7),
        (9.35, 1.2, 0.7),
        (13.95, 2.2, 0.7),
        (18.55, 3.2, 0.7),
        (23.15, 4.2, 0.7),
        (27.75, 0.8, 0.7),
        (32.35, 3.6, 0.7),
    ];

    /// Two tones at different frequencies, on the same sample of both channels: each measures where
    /// the pipeline's own clock had got to by then. A sits before the loss, B after it.
    public static readonly Marker[] Markers =
    [
        new("A", 0.6, 6000),
        new("B", 40.0, 7500),
    ];

    public const double MarkerSeconds = 0.14;
    public const double MarkerAmplitude = 0.06;
    private const double MarkerGapSeconds = 0.22;
    /// A tone of this size in a 140 ms window; speech at these frequencies stays well below it.
    public const double MinMarkerPeak = 20.0;

    public readonly record struct Marker(string Name, double At, double Hz);

    public readonly record struct Built(float[] Pc, float[] Mic, double EchoDelay, double EchoGain);

    public static float[] ReadWav(string path, int expectedRate = Rate)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var reader = new BinaryReader(stream);
        if (stream.Length < 44 || !reader.ReadBytes(4).AsSpan().SequenceEqual("RIFF"u8))
            throw new InvalidDataException("不是 RIFF WAV。");
        reader.ReadUInt32();
        if (!reader.ReadBytes(4).AsSpan().SequenceEqual("WAVE"u8)) throw new InvalidDataException("不是 WAVE 文件。");
        var formatOk = false;
        var dataAt = -1L;
        var dataBytes = 0;
        while (stream.Position + 8 <= stream.Length)
        {
            var id = reader.ReadBytes(4);
            var size = reader.ReadUInt32();
            var next = stream.Position + size + (size & 1);
            if (next > stream.Length) throw new InvalidDataException("WAV 块不完整。");
            if (id.AsSpan().SequenceEqual("fmt "u8))
            {
                var format = reader.ReadUInt16();
                var channels = reader.ReadUInt16();
                var rate = reader.ReadUInt32();
                reader.ReadUInt32();
                reader.ReadUInt16();
                var bits = reader.ReadUInt16();
                if (format != 1 || channels != 1 || rate != expectedRate || bits != 16)
                    throw new InvalidDataException($"需要 {expectedRate} Hz 单声道 PCM16 WAV。");
                formatOk = true;
            }
            else if (id.AsSpan().SequenceEqual("data"u8))
            {
                dataAt = stream.Position;
                dataBytes = (int)size;
            }
            stream.Position = next;
        }
        if (!formatOk || dataAt < 0) throw new InvalidDataException("WAV 缺少格式或音频数据块。");
        stream.Position = dataAt;
        var pcm = new short[dataBytes / 2];
        stream.ReadExactly(System.Runtime.InteropServices.MemoryMarshal.AsBytes(pcm.AsSpan()));
        var samples = new float[pcm.Length];
        for (var i = 0; i < pcm.Length; i++) samples[i] = pcm[i] / 32768f;
        return samples;
    }

    /// Lays both channels out on the same grid: the PC plays each far-side slice; the microphone hears
    /// it `echoDelay` later at `echoGain` (the near-synchronous duplicate the product's text echo check
    /// normally removes) and carries the near-side slices of its own, from a different clip. Both clips
    /// are read as a loop, so the track length does not depend on the material's.
    public static Built Build(float[] far, float[] near, double totalSeconds, double echoDelay, double echoGain)
    {
        var total = (int)Math.Round(totalSeconds * Rate);
        var pc = new float[total];
        var mic = new float[total];
        void Place(float[] material, float[] destination, double at, double from, double length, double gain)
        {
            if (material.Length < Rate / 2) throw new InvalidDataException("合成素材太短，至少需要 0.5 s。");
            var count = (int)Math.Round(length * Rate);
            var start = (int)Math.Round(at * Rate);
            // Ends faded, so a loop seam or a clip boundary is never a click the detector could see.
            var fade = Math.Min(count / 2, (int)(0.01 * Rate));
            for (var i = 0; i < count; i++)
            {
                if (start + i < 0 || start + i >= destination.Length) continue;
                var edge = Math.Min(1.0, Math.Min(i, count - 1 - i) / (double)Math.Max(1, fade));
                var source = (int)((Math.Round(from * Rate) + i) % material.Length);
                destination[start + i] += material[source] * (float)(gain * edge);
            }
        }
        foreach (var (at, from, length) in Far)
        {
            Place(far, pc, at, from, length, 0.9);
            Place(far, mic, at + echoDelay, from, length, 0.9 * echoGain);
        }
        foreach (var (at, from, length) in Near) Place(near, mic, at, from, length, 0.85);
        foreach (var marker in Markers)
        {
            Tone(pc, marker);
            Tone(mic, marker);
        }
        Clamp(pc);
        Clamp(mic);
        return new(pc, mic, echoDelay, echoGain);
    }

    private static void Tone(float[] track, Marker marker)
    {
        // Its own short gap, so only the tone is in the measured window; 220 ms is under Silero's
        // 0.4 s end-of-line silence, so the gap cannot cut a sentence in two.
        var gap = (int)Math.Round(MarkerGapSeconds * Rate);
        var start = (int)Math.Round(marker.At * Rate);
        for (var i = 0; i < gap && start + i < track.Length; i++) track[start + i] = 0;
        var count = (int)Math.Round(MarkerSeconds * Rate);
        var step = 2 * Math.PI * marker.Hz / Rate;
        for (var i = 0; i < count && start + i < track.Length; i++)
        {
            // Raised-cosine ends: no click, so the detector sees the tone and nothing else.
            var edge = Math.Min(1.0, Math.Min(i, count - 1 - i) / (0.02 * Rate));
            track[start + i] += (float)(MarkerAmplitude * edge * Math.Sin(step * i));
        }
    }

    private static void Clamp(float[] track)
    {
        for (var i = 0; i < track.Length; i++) track[i] = Math.Clamp(track[i], -1f, 1f);
    }

    /// Where a calibration tone sits in a consumed stream, in samples: the centroid of the strongest
    /// 140 ms window's plateau, searched within `searchSeconds` of where the tone was laid down.
    /// Null when nothing that loud sits there.
    public static int? FindMarker(float[] samples, Marker marker, double searchSeconds, out double peak)
    {
        peak = 0;
        var window = (int)Math.Round(MarkerSeconds * Rate);
        var from = Math.Max(0, (int)Math.Round((marker.At - searchSeconds) * Rate));
        var to = Math.Min(samples.Length, (int)Math.Round((marker.At + searchSeconds) * Rate));
        if (to - from <= window) return null;
        var length = to - from;
        // Demodulate at the tone's frequency, then box-filter with prefix sums: O(n).
        var re = new double[length + 1];
        var im = new double[length + 1];
        var step = 2 * Math.PI * marker.Hz / Rate;
        for (var i = 0; i < length; i++)
        {
            var v = samples[from + i];
            re[i + 1] = re[i] + v * Math.Cos(step * (from + i));
            im[i + 1] = im[i] + v * Math.Sin(step * (from + i));
        }
        var count = length - window + 1;
        var magnitudes = new double[count];
        var best = 0.0;
        for (var s = 0; s < count; s++)
        {
            var r = re[s + window] - re[s];
            var m = im[s + window] - im[s];
            var value = Math.Sqrt(r * r + m * m);
            magnitudes[s] = value;
            if (value > best) best = value;
        }
        if (best <= 0) return null;
        peak = best;
        if (best < MinMarkerPeak) return null;
        // A rectangular envelope's box filter peaks over a plateau; its centroid is the tone's middle.
        var threshold = best * 0.8;
        double sum = 0, weight = 0;
        for (var s = 0; s < count; s++)
            if (magnitudes[s] >= threshold) { sum += (double)s * magnitudes[s]; weight += magnitudes[s]; }
        return weight > 0 ? from + (int)Math.Round(sum / weight) + window / 2 : null;
    }

    public static void WriteWav(string path, float[] samples)
    {
        var data = samples.Length * 2;
        using var writer = new BinaryWriter(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None));
        writer.Write("RIFF"u8);
        writer.Write((uint)(36 + data));
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((ushort)1);
        writer.Write((ushort)1);
        writer.Write(Rate);
        writer.Write(Rate * 2);
        writer.Write((ushort)2);
        writer.Write((ushort)16);
        writer.Write("data"u8);
        writer.Write((uint)data);
        foreach (var sample in samples)
            writer.Write((short)Math.Clamp(sample * 32767f, short.MinValue, short.MaxValue));
    }

    public static string Sha256(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream)).ToLowerInvariant();
    }

    /// Where a consumed stream stopped matching its source, and how much is missing. The product hands
    /// on the very arrays it received, so a live run matches its source bit for bit except at a gap:
    /// a residual mismatch means something other than the loss altered the audio.
    public static (long At, long Missing, long Mismatches) Diff(float[] consumed, float[] source)
    {
        var missing = (long)source.Length - consumed.Length;
        if (missing == 0)
        {
            long mismatched = 0;
            for (var i = 0; i < source.Length; i++)
                if (!consumed[i].Equals(source[i])) mismatched++;
            return (-1, 0, mismatched);
        }
        if (missing < 0) return (-1, missing, -1);
        var at = 0L;
        var limit = Math.Min(consumed.Length, source.Length);
        while (at < limit && consumed[at].Equals(source[at])) at++;
        long bad = 0;
        for (var i = at; i < consumed.Length; i++)
            if (!consumed[i].Equals(source[i + missing])) bad++;
        return (at, missing, bad);
    }
}
