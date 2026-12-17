using Xunit;

namespace HuiYi.Tests;

public sealed class GeneratedRecordingTitleTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("huiyi-recording-title-");
    private static readonly DateTime Start = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Local);
    private static readonly byte[] Recording = Enumerable.Range(0, 100).Select(n => (byte)n).ToArray();
    private string Data => Path.Combine(root.FullName, "data");

    private (SessionStore Store, Session Meeting, string Folder) Meeting(bool live = false)
    {
        var store = new SessionStore(Path.Combine(Data, "Sessions"));
        var meeting = store.Begin();
        store.Mutate(meeting.Id, s =>
        {
            s.StartedAt = Start.ToUniversalTime();
            s.Title = Session.DefaultTitle(s.StartedAt);
            s.Lines.Add(new() { Id = "old", Src = "original draft" });
        });
        if (!live) store.End(Start.ToUniversalTime().AddMinutes(1));
        return (store, meeting, store.SessionFolder(meeting.Id));
    }

    private static void Generate(SessionStore store, Session meeting, string? title) =>
        Assert.True(store.TrySetGeneratedNotes(store.Snapshot(meeting.Id)!, new() { Title = title, Summary = "Notes" }));

    private static string WriteAudio(string folder, string name)
    {
        var path = Path.Combine(folder, name);
        File.WriteAllBytes(path, Recording);
        return path;
    }

    [Theory]
    [InlineData("audio.m4a")]
    [InlineData("audio.opus")]
    [InlineData("audio.wav")]
    public void FirstTitleNamesTheRecordingAndLaterTitlesLeaveItAlone(string fixedName)
    {
        var (store, meeting, folder) = Meeting();
        var source = WriteAudio(folder, fixedName);
        var target = Path.Combine(folder, "2026-12-07 Weekly review" + Path.GetExtension(fixedName));
        var defaultTitle = meeting.Title;
        Generate(store, meeting, "Weekly review");
        Assert.EndsWith(" Weekly review", meeting.DisplayTitle);
        Assert.Equal(defaultTitle, meeting.Title);
        Assert.Null(meeting.Renamed);
        Assert.False(File.Exists(source));
        Assert.Equal(target, AudioArchive.FindAudioFile(folder));
        Assert.Equal(Recording, File.ReadAllBytes(target));

        Generate(store, meeting, "New notes title");
        Assert.EndsWith(" New notes title", meeting.DisplayTitle);
        store.Rename(meeting.Id, "Manual title");
        Assert.Equal("Manual title", meeting.DisplayTitle);
        Assert.Equal(target, AudioArchive.FindAudioFile(folder));
    }

    [Fact]
    public void AManualTitlePreventsTheFirstGeneratedTitleFromNamingAudio()
    {
        var (store, meeting, folder) = Meeting();
        var source = WriteAudio(folder, "audio.m4a");
        store.Rename(meeting.Id, "My title");
        Generate(store, meeting, "Generated title");
        Assert.Equal("My title", meeting.DisplayTitle);
        Assert.Equal(source, Assert.Single(AudioArchive.FindAudioFiles(folder)));
    }

    [Theory]
    [InlineData(null, "Existing.wav", null)]
    [InlineData("audio.m4a", "audio.wav", null)]
    [InlineData("audio.m4a", "Existing.wav", null)]
    [InlineData("audio.m4a", "Existing.wav", "Other.opus")]
    public void SkipsTitledOrMultipleArchives(string? first, string second, string? third)
    {
        var (store, meeting, folder) = Meeting();
        var paths = new[] { first, second, third }.OfType<string>().Select(name => WriteAudio(folder, name)).Order().ToArray();
        Generate(store, meeting, "Generated title");
        Assert.Equal(paths, Directory.GetFiles(folder).Where(path => AudioArchive.IsArchiveName(path)).Order());
    }

    [Fact]
    public void NoTitleDoesNotMoveAudioAndFirstUsableNameUsesSharedSanitizingAndCollisionRules()
    {
        var (store, meeting, folder) = Meeting();
        var source = WriteAudio(folder, "audio.wav");
        Generate(store, meeting, null);
        Generate(store, meeting, "   ");
        Assert.Equal(source, AudioArchive.FindAudioFile(folder));
        var safe = new string('A', 80);
        Directory.CreateDirectory(Path.Combine(folder, $"2026-12-07 {safe}.wav"));
        Generate(store, meeting, "<>:\"/\\|?*" + safe + "truncated");
        Assert.Equal(Path.Combine(folder, $"2026-12-07 {safe} (2).wav"), AudioArchive.FindAudioFile(folder));
    }

    [Fact]
    public void ATitleThatSanitizesToEmptyUsesTheAudioFallback()
    {
        var (store, meeting, folder) = Meeting();
        WriteAudio(folder, "audio.wav");
        Generate(store, meeting, "<>?");
        Assert.Equal(Path.Combine(folder, "2026-12-07 audio.wav"), AudioArchive.FindAudioFile(folder));
    }

    [Fact]
    public void AnArchivePublishedAfterLiveNotesUsesTheFirstTitleOnly()
    {
        var (store, meeting, folder) = Meeting(live: true);
        Generate(store, meeting, "First");
        Generate(store, meeting, "Second");
        store.End();
        WriteAudio(folder, "audio.wav");
        store.SetHasAudio(meeting.Id, true);
        Assert.Equal(Path.Combine(folder, "2026-12-07 First.wav"), AudioArchive.FindAudioFile(folder));
    }

    [Fact]
    public void AManualTitleCancelsAnAutomaticTitleWaitingForTheArchive()
    {
        var (store, meeting, folder) = Meeting(live: true);
        Generate(store, meeting, "Live notes title");
        Assert.NotNull(meeting.PendingRecordingTitle);
        store.Rename(meeting.Id, "Manual title");
        Assert.Null(meeting.PendingRecordingTitle);
        store.End();
        var source = WriteAudio(folder, "audio.m4a");
        store.SetHasAudio(meeting.Id, true);
        Assert.Equal("Manual title", meeting.DisplayTitle);
        Assert.Equal(source, Assert.Single(AudioArchive.FindAudioFiles(folder)));
    }

    [Fact]
    public void ArchiveNotificationWhileMoveIsQueuedIsNotLost()
    {
        var (store, meeting, folder) = Meeting();
        var queued = new Queue<Action>();
        store.WithRecordingReleased = (_, move) => queued.Enqueue(move);
        Generate(store, meeting, "First title");
        Assert.Equal(SessionStore.RecordingTitleStage.Running, meeting.PendingRecordingTitle?.Stage);
        store.SetHasAudio(meeting.Id, true);
        Assert.Single(queued);
        queued.Dequeue()(); // The first check did not see the WAV yet.
        Assert.Single(queued); // It requeued because SetHasAudio already arrived.
        WriteAudio(folder, "audio.wav");
        queued.Dequeue()();
        Assert.Empty(queued);
        Assert.Null(meeting.PendingRecordingTitle);
        Assert.Equal(Path.Combine(folder, "2026-12-07 First title.wav"), AudioArchive.FindAudioFile(folder));
    }

    [Fact]
    public void AThrowingRenameCoordinatorDoesNotLoseGeneratedNotes()
    {
        var (store, meeting, folder) = Meeting();
        var source = WriteAudio(folder, "audio.m4a");
        store.WithRecordingReleased = (_, _) => throw new InvalidOperationException("test failure");
        Generate(store, meeting, "Saved notes title");
        Assert.EndsWith(" Saved notes title", meeting.DisplayTitle);
        store.Flush();
        Assert.Equal("Saved notes title", new SessionStore(Path.Combine(Data, "Sessions")).Get(meeting.Id)!.Notes!.Title);
        Assert.Equal(source, Assert.Single(AudioArchive.FindAudioFiles(folder)));
    }

#if WINDOWS
    [Fact]
    public void ABusyArchiveGetsOneRetryOnLeavingTheDetailAndNotOnRegeneration()
    {
        var (store, meeting, folder) = Meeting();
        var source = WriteAudio(folder, "audio.m4a");
        using (File.Open(source, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Generate(store, meeting, "While playing");
            Assert.EndsWith(" While playing", meeting.DisplayTitle);
            Assert.Equal(source, Assert.Single(AudioArchive.FindAudioFiles(folder)));
        }
        Generate(store, meeting, "After playback");
        Assert.Equal(source, Assert.Single(AudioArchive.FindAudioFiles(folder)));
        store.RetryRecordingTitle(meeting.Id);
        var titled = Path.Combine(folder, "2026-12-07 While playing.m4a");
        Assert.Equal(titled, Assert.Single(AudioArchive.FindAudioFiles(folder)));
        Assert.Equal(Recording, File.ReadAllBytes(titled));
    }

    [Fact]
    public void ADeferredRetryThatIsStillBusyIsNotRequeued()
    {
        var (store, meeting, folder) = Meeting();
        var source = WriteAudio(folder, "audio.m4a");
        var queued = new Queue<Action>();
        store.WithRecordingReleased = (_, move) => queued.Enqueue(move);
        using (File.Open(source, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Generate(store, meeting, "First title");
            queued.Dequeue()();
            Assert.Equal(SessionStore.RecordingTitleStage.Retry, meeting.PendingRecordingTitle?.Stage);
            store.RetryRecordingTitle(meeting.Id);
            queued.Dequeue()();
            Assert.Null(meeting.PendingRecordingTitle);
        }
        store.RetryRecordingTitle(meeting.Id);
        Assert.Empty(queued);
        Assert.Equal(source, Assert.Single(AudioArchive.FindAudioFiles(folder)));
    }

    [Fact]
    public void PlaybackCoordinatorReleasesTheHandleAndReopensTheTitledArchive()
    {
        var (store, meeting, folder) = Meeting();
        var source = WriteAudio(folder, "audio.m4a");
        using var playback = File.Open(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        var target = Path.Combine(folder, "2026-12-07 Weekly review.m4a");
        string? reopened = null;
        store.WithRecordingReleased = (id, move) =>
        {
            if (id != meeting.Id) return;
            playback.Dispose();
            move();
            reopened = AudioArchive.FindAudioFile(folder);
        };
        Generate(store, meeting, "Weekly review");
        Assert.Equal(target, reopened);
        Assert.Equal(Recording, File.ReadAllBytes(target));
    }
#endif

    [Fact]
    public void APreviewCreatedBeforeRenameCanBeAdoptedAndTheOldDraftRestored()
    {
        var (store, meeting, folder) = Meeting();
        var source = WriteAudio(folder, "audio.wav");
        var identity = AudioArchive.Identify(folder)!;
        var preview = store.PreviewTranscript(meeting.Id)!;
        var replacement = new Session { Lines = [new() { Id = "new", Src = "replacement draft" }] };

        Generate(store, meeting, "Weekly review");
        var renamed = Path.Combine(folder, "2026-12-07 Weekly review.wav");
        Assert.False(File.Exists(source));
        using (var lease = AudioArchive.OpenMatching(folder, identity))
        {
            Assert.NotNull(lease);
            Assert.Equal(renamed, lease.Name);
            var exported = Path.Combine(root.FullName, "Exported.wav");
            RecordingBackup.SaveOpenCopy(folder, lease, exported);
            Assert.Equal(Recording, File.ReadAllBytes(exported));
            Assert.Equal(identity.Written, File.GetLastWriteTimeUtc(exported));
        }
        Assert.Equal(SessionStore.TranscriptChange.Success, store.ChangeTranscript(preview, replacement, () => false, identity));
        Assert.Equal("replacement draft", Assert.Single(meeting.Lines).Src);
        Assert.Equal(SessionStore.TranscriptChange.Success, store.ChangeTranscript(store.PreviewTranscript(meeting.Id)!, null, () => false));
        Assert.Equal("original draft", Assert.Single(meeting.Lines).Src);
        Assert.Equal(Recording, File.ReadAllBytes(renamed));

        File.SetLastWriteTimeUtc(renamed, identity.Written.AddSeconds(10));
        Assert.Equal(SessionStore.TranscriptChange.NoRecording,
            store.ChangeTranscript(store.PreviewTranscript(meeting.Id)!, replacement, () => false, identity));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ResumingWithTitledAudioPublishesWavWithoutOverwritingEitherArchive(bool android)
    {
        var (store, meeting, folder) = Meeting();
        WriteAudio(folder, android ? "audio.wav" : "audio.m4a");
        Generate(store, meeting, "Weekly review");
        var original = Assert.Single(AudioArchive.FindAudioFiles(folder));
        store.Resume(meeting.Id);
        store.End();
        var track = Path.Combine(root.FullName, "captured.wav");
        using (var writer = new HuiYi.Audio.Pcm16WavWriter(track)) writer.Write(new float[160]);
        string? SaveWav() => android ? store.WriteAndroidWavArchive(meeting.Id, [track])
            : store.KeepFallbackRecording(meeting.Id, [track]);
        if (!android) Assert.Null(store.WriteRecordingArchive(meeting.Id, [track], (stage, _) => WriteAudio(stage, "audio.m4a")));
        var firstWav = Path.Combine(folder, "audio.wav");
        var third = Path.Combine(folder, "audio (2).wav");
        Assert.Equal(firstWav, SaveWav());
        var firstWavBytes = File.ReadAllBytes(firstWav);
        using (var writer = new HuiYi.Audio.Pcm16WavWriter(track)) writer.Write(new float[320]);
        Assert.Equal(third, SaveWav());
        Assert.Equal(new[] { firstWav, original, third }, AudioArchive.FindAudioFiles(folder));
        Assert.Equal(Recording, File.ReadAllBytes(original));
        Assert.Equal(firstWavBytes, File.ReadAllBytes(firstWav));
        Assert.Equal(File.ReadAllBytes(track), File.ReadAllBytes(third));
    }

    [Fact]
    public void ExistingRollbackCanUndoAnAutomaticRenameWithARecoveryMap()
    {
        var (store, meeting, folder) = Meeting();
        var source = WriteAudio(folder, "audio.m4a");
        var original = AudioArchive.Identify(folder)!;
        Generate(store, meeting, "Weekly review");
        store.Flush();
        var renamed = AudioArchive.FindAudioFile(folder)!;
        var plan = new AudioRename.Plan(Data,
            [new(meeting.Id, Path.GetFileName(source), Path.GetFileName(renamed), original.Length, original.Written.Ticks)]);
        var map = AudioRename.WritePlan(plan);
        var sessionJson = File.ReadAllBytes(Path.Combine(folder, "session.json"));
        Assert.Equal(1, AudioRename.Move(AudioRename.ReadPlan(map), Data, rollback: true));
        Assert.Equal(source, AudioArchive.FindAudioFile(folder));
        Assert.Equal(Recording, File.ReadAllBytes(source));
        Assert.Equal(sessionJson, File.ReadAllBytes(Path.Combine(folder, "session.json")));
    }

    public void Dispose() => root.Delete(recursive: true);
}
