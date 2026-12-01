using HuiYi.Audio;
using Xunit;

namespace HuiYi.Tests;

public sealed class AudioArchiveTests
{
    [Fact]
    public void MixWavsToMonoPcm16_CombinesTwoChannels_AndPruneExpiredDeletesOldAudio()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"huiyi-audio-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(dir);
            var wavA = Path.Combine(dir, "a.wav");
            var wavB = Path.Combine(dir, "b.wav");
            var mixed = Path.Combine(dir, "mixed.wav");

            using (var w0 = new Pcm16WavWriter(wavA, 16000)) w0.Write(Enumerable.Repeat(0.4f, 1600).ToArray());
            using (var w1 = new Pcm16WavWriter(wavB, 16000)) w1.Write(Enumerable.Repeat(0.4f, 1600).ToArray());

            Assert.True(AudioArchive.MixWavsToMonoPcm16([wavA, wavB], mixed));
            Assert.True(File.Exists(mixed));
            Assert.Equal(44 + 1600 * 2, new FileInfo(mixed).Length);

            // Verify PruneExpired removes aged audio files and resets HasAudio.
            var store = new SessionStore(Path.Combine(dir, "store"));
            var s = store.Begin();
            store.Mutate(s.Id, x => x.Lines.Add(new TranscriptLine { Id = "l1", T = 1, Speaker = "them", Src = "测试回听" }));
            store.End();

            var sessionAudio = Path.Combine(store.SessionFolder(s.Id), "audio.wav");
            File.Copy(mixed, sessionAudio, overwrite: true);
            store.SetHasAudio(s.Id, true);
            Assert.Equal(sessionAudio, AudioArchive.FindAudioFile(store.SessionFolder(s.Id)));

            File.SetLastWriteTimeUtc(sessionAudio, DateTime.UtcNow.AddDays(-40));
            var pruned = AudioArchive.PruneExpired(store, retentionDays: 30);
            Assert.Equal(1, pruned);
            Assert.Null(AudioArchive.FindAudioFile(store.SessionFolder(s.Id)));
            Assert.False(store.Snapshot(s.Id)!.HasAudio);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
