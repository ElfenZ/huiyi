using System.Buffers.Binary;
using System.Text;
using HuiYi.Audio;
using HuiYi.Speech;

namespace HuiYi.Tests;

public sealed class Pcm16WavTests : IDisposable
{
    private readonly List<string> tempFiles = [];

    private string NewTempWav()
    {
        var path = Path.Combine(Path.GetTempPath(), $"huiyi-wav-{Guid.NewGuid():N}.wav");
        tempFiles.Add(path);
        return path;
    }

    public void Dispose()
    {
        foreach (var path in tempFiles)
        {
            try { File.Delete(path); } catch { }
        }
    }

    [Fact]
    public void WriterAndReaderRoundTripSamples()
    {
        var path = NewTempWav();
        var seg1 = Enumerable.Repeat(0.1f, Recognizer.SampleRate).ToArray();
        var seg2 = Enumerable.Repeat(-0.5f, Recognizer.SampleRate).ToArray();
        var seg3 = Enumerable.Repeat(0.9f, Recognizer.SampleRate).ToArray();

        using (var writer = new Pcm16WavWriter(path))
        {
            writer.Write(seg1);
            writer.Write(seg2);
            writer.Write(seg3);
            Assert.Equal(Recognizer.SampleRate * 3L * 2L, writer.DataBytes);
        }

        using var reader = new RecordingReader(path);
        Assert.Equal(3.0, reader.Seconds, 3);

        var r1 = reader.Slice(0.0, 1.0);
        var r2 = reader.Slice(1.0, 2.0);
        var r3 = reader.Slice(2.0, 3.0);

        Assert.Equal(Recognizer.SampleRate, r1.Length);
        Assert.Equal(Recognizer.SampleRate, r2.Length);
        Assert.Equal(Recognizer.SampleRate, r3.Length);

        Assert.InRange(Math.Abs(r1[0] - 0.1f), 0f, 1e-3f);
        Assert.InRange(Math.Abs(r1[^1] - 0.1f), 0f, 1e-3f);
        Assert.InRange(Math.Abs(r2[0] - (-0.5f)), 0f, 1e-3f);
        Assert.InRange(Math.Abs(r2[^1] - (-0.5f)), 0f, 1e-3f);
        Assert.InRange(Math.Abs(r3[0] - 0.9f), 0f, 1e-3f);
        Assert.InRange(Math.Abs(r3[^1] - 0.9f), 0f, 1e-3f);
    }

    [Fact]
    public void ReaderParsesWavWithExtraJunkChunkBeforeData()
    {
        var path = NewTempWav();
        const int sampleCount = 1600;
        var dataBytes = new byte[sampleCount * 2];
        for (var i = 0; i < sampleCount; i++)
        {
            short pcm = i < sampleCount / 2 ? (short)16384 : (short)-16384;
            BinaryPrimitives.WriteInt16LittleEndian(dataBytes.AsSpan(i * 2, 2), pcm);
        }

        byte[] junkPayload = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11]; // 11 bytes + 1 RIFF pad byte
        var wav = BuildWav(
            audioFormat: 1,
            channels: 1,
            sampleRate: Recognizer.SampleRate,
            bitsPerSample: 16,
            extraChunks: [("JUNK", junkPayload)],
            dataChunk: dataBytes);
        File.WriteAllBytes(path, wav);

        using var reader = new RecordingReader(path);
        Assert.Equal(sampleCount / (double)Recognizer.SampleRate, reader.Seconds, 5);

        var all = reader.Slice(0, 1);
        Assert.Equal(sampleCount, all.Length);
        Assert.Equal(16384 / 32768f, all[0], 5);
        Assert.Equal(16384 / 32768f, all[sampleCount / 2 - 1], 5);
        Assert.Equal(-16384 / 32768f, all[sampleCount / 2], 5);
        Assert.Equal(-16384 / 32768f, all[^1], 5);
    }

    [Theory]
    [InlineData("wrong-sample-rate")]
    [InlineData("stereo")]
    [InlineData("non-pcm")]
    [InlineData("wrong-bits")]
    [InlineData("truncated-header")]
    [InlineData("truncated-chunk")]
    [InlineData("missing-data")]
    [InlineData("not-riff")]
    public void InvalidOrTruncatedWavThrowsAndClosesFileHandle(string kind)
    {
        var path = NewTempWav();
        byte[] payload = kind switch
        {
            "wrong-sample-rate" => BuildWav(1, 1, 44100, 16, [], new byte[32]),
            "stereo" => BuildWav(1, 2, 16000, 16, [], new byte[32]),
            "non-pcm" => BuildWav(3, 1, 16000, 16, [], new byte[32]),
            "wrong-bits" => BuildWav(1, 1, 16000, 24, [], new byte[48]),
            "truncated-header" => Encoding.ASCII.GetBytes("RIFF\x24\0\0\0WAVE"),
            "truncated-chunk" => BuildWav(1, 1, 16000, 16, [], new byte[32])[..30],
            "missing-data" => BuildWav(1, 1, 16000, 16, [("JUNK", [1, 2, 3, 4])], null),
            "not-riff" => Encoding.ASCII.GetBytes("NOT_A_RIFF_FILE_AT_ALL_1234567890"),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        File.WriteAllBytes(path, payload);

        Assert.Throws<InvalidDataException>(() => new RecordingReader(path));

        // Handle must be disposed on failure so the file can be deleted immediately.
        File.Delete(path);
        Assert.False(File.Exists(path));
    }

    private static byte[] BuildWav(
        ushort audioFormat,
        ushort channels,
        int sampleRate,
        ushort bitsPerSample,
        (string Id, byte[] Payload)[] extraChunks,
        byte[]? dataChunk)
    {
        using var body = new MemoryStream();
        using (var bw = new BinaryWriter(body, Encoding.ASCII, leaveOpen: true))
        {
            bw.Write(Encoding.ASCII.GetBytes("WAVE"));

            // fmt chunk
            bw.Write(Encoding.ASCII.GetBytes("fmt "));
            bw.Write(16);
            bw.Write(audioFormat);
            bw.Write(channels);
            bw.Write(sampleRate);
            var blockAlign = (ushort)(channels * (bitsPerSample / 8));
            var byteRate = sampleRate * blockAlign;
            bw.Write(byteRate);
            bw.Write(blockAlign);
            bw.Write(bitsPerSample);

            foreach (var (id, chunkData) in extraChunks)
            {
                bw.Write(Encoding.ASCII.GetBytes(id));
                bw.Write(chunkData.Length);
                bw.Write(chunkData);
                if ((chunkData.Length & 1) != 0) bw.Write((byte)0);
            }

            if (dataChunk != null)
            {
                bw.Write(Encoding.ASCII.GetBytes("data"));
                bw.Write(dataChunk.Length);
                bw.Write(dataChunk);
            }
        }

        var bodyBytes = body.ToArray();
        using var riff = new MemoryStream();
        using (var rw = new BinaryWriter(riff, Encoding.ASCII, leaveOpen: true))
        {
            rw.Write(Encoding.ASCII.GetBytes("RIFF"));
            rw.Write(bodyBytes.Length);
            rw.Write(bodyBytes);
        }
        return riff.ToArray();
    }
}
