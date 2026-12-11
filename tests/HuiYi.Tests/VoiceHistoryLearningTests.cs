using HuiYi.Audio;
using Xunit;

namespace HuiYi.Tests;

public sealed class VoiceHistoryLearningTests
{
    [Fact]
    public async Task HistoryUsesNamedVectorsOnlyAndResumesWithoutDoubleCounting()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var store = new SessionStore(root.CreateSubdirectory("Sessions").FullName);
            AddMeeting(store, "Alex", true);
            AddMeeting(store, "alex", true);
            AddMeeting(store, "Speaker 3", true);
            AddMeeting(store, null, true);
            var path = Path.Combine(root.FullName, "voice-library.json");
            var library = new VoiceLibrary(path);
            var learner = new VoiceHistoryLearning(store, library);
            var plan = learner.Scan();
            Assert.Equal(2, plan.Meetings);
            Assert.Equal(2, plan.SkippedMeetings);
            Assert.Equal(2, Assert.Single(plan.People).Meetings);
            using var cancel = new CancellationTokenSource();
            var progress = new InlineProgress(p => { if (p.Done == 1) cancel.Cancel(); });
            static VoiceHistoryLearning.IAudio NeverOpen(string _) => throw new InvalidOperationException();
            static float[]? NeverEmbed(float[] _) => throw new InvalidOperationException();
            Assert.False(plan.NeedsAudio(["Alex"]));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => learner.Run(plan, ["Alex"], NeverOpen, NeverEmbed, progress, cancel.Token));
            Assert.Equal(1, Assert.Single(library.Profiles).Samples);

            library = new VoiceLibrary(path);
            learner = new VoiceHistoryLearning(store, library);
            Assert.Equal(1, learner.Scan().Meetings);
            Assert.Equal(1, (await learner.Run(plan, ["Alex"], NeverOpen, NeverEmbed)).Enrolled);
            Assert.Equal(0, (await learner.Run(plan, ["Alex"], NeverOpen, NeverEmbed)).Enrolled);
            Assert.Empty(learner.Scan().People);
            Assert.Equal(2, Assert.Single(new VoiceLibrary(path).Profiles).Samples);
        }
        finally { root.Delete(recursive: true); }
    }

#if WINDOWS
    [Fact]
    public async Task ExtractsSelectedShortAudioRangesAndPersistsCentroid()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var sessions = root.CreateSubdirectory("Sessions").FullName;
            var store = new SessionStore(sessions);
            var id = AddMeeting(store, "Kim", false);
            var path = Path.Combine(store.SessionFolder(id), "2026-12-07 Sample.wav");
            using (var writer = new Pcm16WavWriter(path))
            {
                writer.Write(Enumerable.Repeat(0.3f, 3 * 16000).ToArray());
                writer.Write(new float[16000]);
                writer.Write(Enumerable.Repeat(0.2f, 3 * 16000).ToArray());
            }
            var lib = new VoiceLibrary(Path.Combine(root.FullName, "voices.json"));
            var learner = new VoiceHistoryLearning(store, lib);
            var plan = learner.Scan();
            Assert.True(plan.NeedsAudio(["Kim"]));
            Assert.Equal(6, Assert.Single(plan.People).Seconds);
            var clipAmplitudes = new List<float>();
            var result = await learner.Run(plan, ["Kim"], p => new WindowsAudioArchive.VoiceClipReader(p), clip =>
            {
                Assert.Equal(48000, clip.Length);
                clipAmplitudes.Add(clip[1000]);
                return [1, 0];
            });
            Assert.Equal(1, result.Enrolled);
            Assert.InRange(clipAmplitudes[0], .28f, .32f);
            Assert.InRange(clipAmplitudes[1], .18f, .22f);
            Assert.Equal(new float[] { 1, 0 }, new SessionStore(sessions).Snapshot(id)!.VoiceVectors!["0"]);
            Assert.Empty(learner.Scan().People);
        }
        finally { root.Delete(recursive: true); }
    }

#endif

    [Fact]
    public void CentroidRejectsOutliersAndRequiresConsistentSpeech()
    {
        Assert.Equal(new float[] { 1, 0 }, VoiceHistoryLearning.Centroid([([0, 1], 10), ([1, 0], 3), ([1, 0], 3)]));
        Assert.Null(VoiceHistoryLearning.Centroid([([0, 1], 5), ([1, 0], 5)]));
        Assert.Null(VoiceHistoryLearning.Centroid([([1, 0], 2), ([1, 0], 2)]));
    }

    private static string AddMeeting(SessionStore store, string? name, bool vector)
    {
        var s = store.Begin();
        store.Mutate(s.Id, x =>
        {
            x.Lines.Add(new() { Id = "1", T = 0, End = 3, Src = "test", Voice = 0 });
            x.Lines.Add(new() { Id = "2", T = 4, End = 7, Src = "test", Voice = 0 });
            x.VoiceGuesses = new() { ["0"] = new("Guess", "test") };
            if (name != null) x.VoiceNames = new() { ["0"] = name };
            if (vector) x.VoiceVectors = new() { ["0"] = [1, 0] };
        });
        store.End();
        return s.Id;
    }

    private sealed class InlineProgress(Action<VoiceHistoryProgress> report) : IProgress<VoiceHistoryProgress>
    {
        public void Report(VoiceHistoryProgress value) => report(value);
    }
}
