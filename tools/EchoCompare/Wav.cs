using System.Runtime.InteropServices;
using HuiYi.Speech;

namespace EchoCompare;

internal static class Wav
{
    private const int Rate = Recognizer.SampleRate;
    public const int MaxDurationSeconds = 300;
    public const int MaxSamples = Rate * MaxDurationSeconds;
    private static readonly Guid Pcm = new("00000001-0000-0010-8000-00aa00389b71");

    public static short[] Read(Stream stream, int? expectedSamples)
    {
        if (stream.Length > MaxSamples * 2L + 1024 * 1024)
            throw new InvalidDataException($"WAV 超过 {MaxDurationSeconds} 秒 PCM 与 1 MiB 附属数据的文件上限。");
        using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        if (stream.Length < 12 || !reader.ReadBytes(4).AsSpan().SequenceEqual("RIFF"u8))
            throw new InvalidDataException("不是 RIFF WAV。");
        var end = 8L + reader.ReadUInt32();
        if (end != stream.Length || !reader.ReadBytes(4).AsSpan().SequenceEqual("WAVE"u8))
            throw new InvalidDataException("WAV 文件长度或标记错误。");

        var gotFormat = false;
        long dataAt = -1;
        uint dataBytes = 0;
        while (stream.Position < end)
        {
            if (end - stream.Position < 8) throw new InvalidDataException("WAV 块头不完整。");
            var id = reader.ReadBytes(4);
            var size = reader.ReadUInt32();
            var next = stream.Position + size + (size & 1);
            if (next > end) throw new InvalidDataException("WAV 块不完整。");
            if (id.AsSpan().SequenceEqual("fmt "u8))
            {
                if (gotFormat || size < 16) throw new InvalidDataException("WAV 格式块错误。");
                var format = reader.ReadUInt16();
                var channels = reader.ReadUInt16();
                var rate = reader.ReadUInt32();
                var byteRate = reader.ReadUInt32();
                var align = reader.ReadUInt16();
                var bits = reader.ReadUInt16();
                var pcm = format == 1;
                if (format == 0xfffe && size >= 40)
                {
                    var extraBytes = reader.ReadUInt16();
                    var validBits = reader.ReadUInt16();
                    reader.ReadUInt32(); // speaker mask; a mono file may leave it unspecified
                    pcm = extraBytes >= 22 && extraBytes + 18 <= size && validBits == 16
                        && new Guid(reader.ReadBytes(16)) == Pcm;
                }
                if (!pcm || channels != 1 || rate != Rate || byteRate != Rate * 2 || align != 2 || bits != 16)
                    throw new InvalidDataException("需要 16 kHz 单声道 PCM16 WAV。");
                gotFormat = true;
            }
            else if (id.AsSpan().SequenceEqual("data"u8))
            {
                if (dataAt >= 0 || size == 0 || (size & 1) != 0)
                    throw new InvalidDataException("WAV 音频数据块错误或为空。");
                if (size / 2 > MaxSamples)
                    throw new InvalidDataException($"WAV 最长支持 {MaxDurationSeconds} 秒。");
                if (expectedSamples is { } count && size / 2 != count)
                    throw new InvalidDataException($"需要 {count} 个样本，实际为 {size / 2}。");
                dataAt = stream.Position;
                dataBytes = size;
            }
            stream.Position = next;
        }
        if (!gotFormat || dataAt < 0) throw new InvalidDataException("WAV 缺少格式或音频数据块。");
        stream.Position = dataAt;
        var samples = new short[dataBytes / 2];
        stream.ReadExactly(MemoryMarshal.AsBytes(samples.AsSpan()));
        return samples;
    }

    public static (short[] Samples, int ClampedSamples) Mix(short[] render, short[] mic)
    {
        var samples = new short[render.Length];
        var clamped = 0;
        for (var i = 0; i < samples.Length; i++)
        {
            // Match AudioArchive's sample sum and Pcm16WavWriter's quantization.
            var sum = (render[i] + mic[i]) / 32768f;
            if (Math.Abs(sum) > 0.98f) clamped++;
            samples[i] = (short)(Math.Clamp(sum, -0.98f, 0.98f) * 32767f);
        }
        return (samples, clamped);
    }

    public static void Write(string path, short[] samples)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new BinaryWriter(stream);
        uint dataBytes = checked((uint)samples.Length * 2);
        writer.Write("RIFF"u8);
        writer.Write(checked(dataBytes + 36));
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((ushort)1);
        writer.Write((ushort)1);
        writer.Write(Rate);
        writer.Write(Rate * 2);
        writer.Write((ushort)2);
        writer.Write((ushort)16);
        writer.Write("data"u8);
        writer.Write(dataBytes);
        writer.Write(MemoryMarshal.AsBytes(samples.AsSpan()));
    }
}
