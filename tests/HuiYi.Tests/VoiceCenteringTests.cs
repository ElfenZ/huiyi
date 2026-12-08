using System.Text.Json;
using HuiYi.Sync;
using Xunit;

namespace HuiYi.Tests;

public sealed class VoiceCenteringTests : IDisposable
{
    private readonly string dir = Directory.CreateTempSubdirectory("huiyi-centered-test-").FullName;
    private string Library => Path.Combine(dir, "voice-library.json");

    private static Dictionary<string, float[]> Meeting(float x, float y) => new()
    {
        ["0"] = VoiceLibrary.Normalize([1, 0, 0, x, y])!,
        ["1"] = VoiceLibrary.Normalize([0, 1, 0, x, y])!,
        ["2"] = VoiceLibrary.Normalize([0, 0, 1, x, y])!,
    };

    [Fact]
    public void MeetingOffsetBlocksLegacyButCenteredSeparatesPeople()
    {
        var lib = new VoiceLibrary(Library);
        var train = Meeting(4, 0);
        var centered = VoiceCentering.Center(train);
        foreach (var (voice, raw) in train) lib.Enroll(voice, raw, centered[voice]);
        var test = Meeting(0, 4);
        var testCentered = VoiceCentering.Center(test);
        foreach (var (voice, raw) in test)
        {
            var decision = VoiceLibrary.Compare(lib.Profiles, raw, testCentered[voice]);
            Assert.Null(lib.Match(raw));
            Assert.Null(decision.LegacyName);
            Assert.Equal(voice, decision.Name);
            Assert.True(decision.Automatic);
        }
        var sameChannel = Meeting(4, 0);
        var stranger = VoiceLibrary.Compare([lib.Profiles.Single(p => p.Name == "0")], sameChannel["1"], VoiceCentering.Center(sameChannel)["1"]);
        Assert.False(stranger.Automatic);
        Assert.Null(stranger.Name);
        Assert.Equal("0", stranger.LegacyName);
    }

    [Fact]
    public void SmallMeetingAndCloseRunnerUpOnlySuggest()
    {
        var lib = new VoiceLibrary(Library);
        lib.Enroll("Alice", [1, 0, 0], [1, 0, 0]);
        var small = new Dictionary<string, float[]> { ["0"] = [.8f, .6f, 0], ["1"] = [0, 0, 1] };
        Assert.Empty(VoiceCentering.Center(small));
        var decision = VoiceLibrary.Compare(lib.Profiles, small["0"], null);
        Assert.Equal(lib.Match(small["0"])?.Name, decision.LegacyName);
        Assert.Equal("Alice", decision.Name);
        Assert.False(decision.Automatic);
        lib.Enroll("Bob", [.95f, .31f, 0], [.95f, .31f, 0]);
        Assert.False(VoiceLibrary.Compare(lib.Profiles, [1, 0, 0], null).Automatic);
        decision = VoiceLibrary.Compare(lib.Profiles, [1, 0, 0], [1, 0, 0]);
        Assert.Equal("Alice", decision.Name);
        Assert.False(decision.Automatic);
        Assert.Null(decision.LegacyName);
    }

    [Fact]
    public void CenteredFieldsRoundTripAndSurviveLegacySyncWinner()
    {
        var lib = new VoiceLibrary(Library);
        lib.Enroll("Alice", [1, 0, 0], [0, 1, 0]);
        var profile = lib.Enroll("Alice", [1, 0, 0], [0, 0, 1])!;
        Assert.Equal(2, profile.CenteredSamples);
        Assert.Equal(profile.Centered, Assert.Single(new VoiceLibrary(Library).Profiles).Centered);
        var local = new SyncVoicesPayload { Profiles = lib.ExportSnapshot() };
        var roundTrip = JsonSerializer.Deserialize<SyncVoicesPayload>(JsonSerializer.Serialize(local, Json.Options), Json.Options)!;
        Assert.Equal(profile.Centered, Assert.Single(roundTrip.Profiles).Centered);
        var legacy = JsonSerializer.Deserialize<SyncVoicesPayload>($$"""{"profiles":[{"id":"{{profile.Id}}","name":"Alice","embedding":[0,1,0],"updatedAt":"2099-01-01T00:00:00Z"}]}""", Json.Options)!;
        Assert.Null(Assert.Single(legacy.Profiles).Centered);
        lib.ApplySynced(SyncEngine.MergeVoices(local, legacy, true, true).Profiles);
        var saved = Assert.Single(new VoiceLibrary(Library).Profiles);
        Assert.Equal(new float[] { 0, 1, 0 }, saved.Embedding);
        Assert.Equal(profile.Centered, saved.Centered);
        Assert.Equal(2, saved.CenteredSamples);
    }

    [Fact]
    public void MigrationBacksUpAndRetriesOnSaveFailureWithoutChangingRaw()
    {
        var lib = new VoiceLibrary(Library);
        var original = lib.Enroll("Alice", [0, 0, 0, 1, 0])!;
        lib.Enroll("NoHistory", [1, 0, 0, 0, 0]);
        var before = File.ReadAllText(Library);
        Assert.DoesNotContain("centered", before);
        var sessions = Path.Combine(dir, "Sessions");
        for (var i = 0; i < 2; i++)
        {
            var folder = Directory.CreateDirectory(Path.Combine(sessions, i.ToString())).FullName;
            File.WriteAllText(Path.Combine(folder, "session.json"), JsonSerializer.Serialize(new
            {
                lines = new { ignored = true }, notes = "not loaded",
                voiceNames = new Dictionary<string, string> { ["0"] = "ALICE" }, voiceVectors = Meeting(i * 4, (1 - i) * 4),
            }, Json.Options));
        }
        Directory.CreateDirectory(Library + ".tmp");
        Assert.False(lib.MigrateCentered(sessions));
        Assert.Equal(before, File.ReadAllText(Library));
        Assert.Null(lib.Profiles.First().Centered);
        Directory.Delete(Library + ".tmp");
        Assert.True(lib.MigrateCentered(sessions));
        var backups = Directory.GetFiles(dir, "voice-library.json.bak-*");
        Assert.NotEmpty(backups);
        Assert.All(backups, backup => Assert.Equal(before, File.ReadAllText(backup)));
        lib = new VoiceLibrary(Library);
        var updated = lib.Profiles.Single(p => p.Name == "Alice");
        Assert.Equal(original.Embedding, updated.Embedding);
        Assert.Equal(original.Samples, updated.Samples);
        Assert.Equal(2, updated.CenteredSamples);
        var expected = VoiceCentering.Center(Meeting(4, 0))["0"];
        Assert.Equal(VoiceLibrary.Normalize(expected.Select(x => 2 * x).ToArray()), updated.Centered);
        Assert.Null(lib.Profiles.Single(p => p.Name == "NoHistory").Centered);
        Assert.False(lib.MigrateCentered(sessions));
        Assert.Equal(backups.Length, Directory.GetFiles(dir, "voice-library.json.bak-*").Length);
    }

    [Fact]
    public void UnconfirmedVoiceCandidateDoesNotReplaceTranscriptSpeakerName()
    {
        var session = new Session
        {
            Lines = [new() { Voice = 0, Src = "Three sentence words" }, new() { Voice = 0, Src = "Three more words" }],
            VoiceGuesses = new() { ["0"] = new("Alice", VoiceLibrary.GuessEvidence) },
        };
        Assert.Empty(SpeakerLabels.Names(session));
        session.VoiceGuesses["0"] = new("Alice", VoiceLibrary.LegacyEvidence);
        Assert.Equal("Alice", Assert.Single(SpeakerLabels.Names(session)).Value);
    }

    public void Dispose() => Directory.Delete(dir, recursive: true);
}
