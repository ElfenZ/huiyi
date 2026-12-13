using System.Buffers.Binary;

namespace HuiYi.Speech;

internal static class CloudSpeechAudio
{
    /// Wraps the clip in a PCM WAV container.
    public static byte[] Wave(float[] samples)
    {
        const int header = 44;
        const int rate = Recognizer.SampleRate;
        var dataLength = checked(samples.Length * 2);
        var wav = new byte[checked(header + dataLength)];
        "RIFF"u8.CopyTo(wav);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4), wav.Length - 8);
        "WAVEfmt "u8.CopyTo(wav.AsSpan(8));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(20), 1); // PCM.
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(22), 1); // Mono.
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24), rate);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28), rate * 2);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(32), 2);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(34), 16);
        "data"u8.CopyTo(wav.AsSpan(36));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(40), dataLength);
        WritePcm16(samples, wav.AsSpan(header));
        return wav;
    }

    /// Quantizes samples into little-endian signed PCM.
    public static void WritePcm16(ReadOnlySpan<float> samples, Span<byte> buffer)
    {
        for (var i = 0; i < samples.Length; i++)
        {
            var pcm = (short)Math.Clamp(samples[i] * 32767f, short.MinValue, short.MaxValue);
            BinaryPrimitives.WriteInt16LittleEndian(buffer.Slice(i * 2, 2), pcm);
        }
    }
}
