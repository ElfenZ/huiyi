using HuiYi.Audio;
using Xunit;

namespace HuiYi.Tests;

public sealed class MeetingVoiceLearningTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory();
    public void Dispose() => root.Delete(recursive: true);

    [Fact]
    public async Task SingleMeetingLearnsOnceAndSuggestsOnlyAboveExistingThreshold()
    {
        var store = new SessionStore(root.CreateSubdirectory("Sessions").FullName);
        var id = AddMeeting(store, 4);
        var other = AddMeeting(store, 1);
        store.SetVoiceName(other, 0, "Other meeting");
        store.SetVoiceName(id, 0, "Learn me");
        store.SetVoiceVector(id, 0, [0, 0, 1]);
        store.SetVoiceVector(id, 1, [1, 0, 0]);
        store.SetVoiceGuess(id, 1, new("Wrong AI guess", "test"));
        store.SetVoiceVector(id, 2, [0.7f, 0.7f, 0]);
        var lib = new VoiceLibrary(Path.Combine(root.FullName, "voices.json"));
        lib.Enroll("Alex", [1, 0, 0]);
        var learning = new VoiceHistoryLearning(store, lib);
        var plan = learning.ScanMeeting(id);
        Assert.Equal((1, 2, 1, 0, 0), (plan.Learn, plan.Recognize, plan.NoRecording, plan.ShortSpeech, plan.NeedsAudio));
        Assert.False(lib.HasName("Learn me"));
        var result = await learning.RunMeeting(plan, false, NeverOpen, NeverEmbed);
        // With three stable centroids, the existing matcher may use raw-only library profiles.
        var suggestion = Assert.Single(result.Suggestions);
        Assert.Equal((1, "Alex"), (suggestion.Voice, suggestion.Name));
        Assert.Equal(1, result.Learned);
        Assert.Equal(1, result.Skipped);
        Assert.False(lib.HasName("Other meeting"));
        Assert.False(store.Get(id)!.VoiceNames!.ContainsKey("1"));
        Assert.Equal(0, (await learning.RunMeeting(plan, false, NeverOpen, NeverEmbed)).Learned);
        Assert.Equal(1, lib.Profiles.Single(p => p.Name == "Learn me").Samples);
        Assert.Equal(0, learning.Scan().People.Count(p => p.Name == "Learn me"));
        Assert.Equal(1, learning.ApplySuggestions(plan, [suggestion]));
        store.Flush();
        Assert.Equal("Alex", new SessionStore(Path.Combine(root.FullName, "Sessions")).Get(id)!.VoiceNames!["1"]);
        Assert.Equal(0, learning.ApplySuggestions(plan, [suggestion]));
    }

    [Fact]
    public async Task UnnamedAudioIsExtractedOnlyAfterConfirmationAndCancellationWritesNothing()
    {
        var store = new SessionStore(root.CreateSubdirectory("Sessions").FullName);
        var id = AddMeeting(store, 1);
        var audio = Path.Combine(store.SessionFolder(id), "audio.wav");
        using (var wav = new Pcm16WavWriter(audio)) wav.Write(Enumerable.Repeat(.2f, 7 * 16000).ToArray());
        var lib = new VoiceLibrary(Path.Combine(root.FullName, "voices.json"));
        lib.Enroll("Alex", [1, 0]);
        var learning = new VoiceHistoryLearning(store, lib);
        var plan = learning.ScanMeeting(id);
        Assert.Equal(1, plan.Recognize);
        Assert.Equal(1, plan.NeedsAudio);
        var withoutModel = await learning.RunMeeting(plan, false, NeverOpen, NeverEmbed);
        Assert.Equal(1, withoutModel.Skipped);
        Assert.Empty(withoutModel.Suggestions);
        Assert.Null(store.Get(id)!.VoiceVectors);
        using var cancel = new CancellationTokenSource();
        float[] EmbedAndCancel(float[] _) { cancel.Cancel(); return [1, 0]; }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => learning.RunMeeting(plan, true, Open, EmbedAndCancel, token: cancel.Token));
        Assert.Null(store.Get(id)!.VoiceVectors);
        Assert.Null(store.Get(id)!.VoiceNames);
        Assert.Equal(1, Assert.Single(lib.Profiles).Samples);
        var result = await learning.RunMeeting(plan, true, Open, _ => [1, 0]);
        Assert.Equal("Alex", Assert.Single(result.Suggestions).Name);
        Assert.Equal(new float[] { 1, 0 }, store.Get(id)!.VoiceVectors!["0"]);
        Assert.Null(store.Get(id)!.VoiceNames);
    }

    private static string AddMeeting(SessionStore store, int voices)
    {
        var session = store.Begin();
        store.Mutate(session.Id, s =>
        {
            for (int i = 0; i < voices; i++)
            {
                s.Lines.Add(new() { Id = $"{i}-a", Voice = i, T = 0, End = 3, Src = "This is a substantive synthetic sentence." });
                s.Lines.Add(new() { Id = $"{i}-b", Voice = i, T = 4, End = 7, Src = "This is another substantive synthetic sentence." });
            }
        });
        store.End();
        return session.Id;
    }

    private static VoiceHistoryLearning.IAudio Open(string path) => new WindowsAudioArchive.VoiceClipReader(path);
    private static VoiceHistoryLearning.IAudio NeverOpen(string _) => throw new InvalidOperationException();
    private static float[]? NeverEmbed(float[] _) => throw new InvalidOperationException();
}
