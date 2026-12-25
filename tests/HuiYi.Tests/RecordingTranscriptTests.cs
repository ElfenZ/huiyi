using HuiYi.Audio;
using HuiYi.Sync;
using Xunit;

namespace HuiYi.Tests;

public sealed class RecordingTranscriptTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("huiyi-transcript-").FullName;
    private readonly SessionStore store;
    private readonly Session original;
    private readonly string audio;
    private readonly Session replacement = new() { Lines = [new() { Id = "new", Src = "new transcript", T = 0.45 }] };

    public RecordingTranscriptTests()
    {
        store = new(root);
        original = store.Begin();
        store.Mutate(original.Id, s =>
        {
            s.Lines.Add(new() { Id = "old", Src = "original transcript", Dst = "old translation", Voice = 2, Starred = true, T = 14.75 });
            s.VoiceNames = new() { ["2"] = "Test speaker" };
            s.VoiceGuesses = new() { ["2"] = new("Guessed speaker", "fixture") };
            s.VoiceVectors = new() { ["2"] = [0.1f, 0.2f] };
            s.Notes = new() { Title = "Fixture", Summary = "Notes from the old transcript" };
            s.UserNotes = "Personal notes";
        });
        store.End();
        audio = Path.Combine(store.SessionFolder(original.Id), "audio.wav");
        using var wav = new Pcm16WavWriter(audio);
        wav.Write(new float[1600]);
    }

    [Fact]
    public void AdoptionAndRestartRestorePreserveMeetingButNotOldSpeakerDataOnNewDraft()
    {
        var group = store.CreateGroup("Fixture project", original.Id);
        Assert.True(store.TrySetTodoCenterInclusion(original.Id, true));
        var before = new SessionStore(root).Snapshot(original.Id)!;
        var notesInput = store.Snapshot(original.Id)!;
        var preview = store.PreviewTranscript(original.Id)!;
        var identity = AudioArchive.Identify(store.SessionFolder(original.Id));
        var audioBytes = File.ReadAllBytes(audio);
        Assert.Equal("original transcript", store.Get(original.Id)!.Lines[0].Src);
        Assert.Equal(SessionStore.TranscriptChange.Success, store.ChangeTranscript(preview, replacement, () => false, identity));
        store.Flush();
        Assert.False(store.TrySetGeneratedNotes(notesInput, new() { Summary = "Outdated in-flight result" }));
        Assert.False(store.IsCurrentNotesInput(notesInput));
        var restarted = new SessionStore(root);
        var current = Assert.Single(restarted.All);
        Assert.Equal(before.Id, current.Id);
        Assert.Equal(before.StartedAt, current.StartedAt);
        Assert.Equal(before.DisplayTitle, current.DisplayTitle);
        Assert.Equal(before.UserNotes, current.UserNotes);
        Assert.True(current.IncludeInTodoCenter);
        Assert.Equal(group.Id, restarted.GroupOf(current.Id));
        Assert.Equal(audioBytes, File.ReadAllBytes(audio));
        Assert.Null(current.VoiceNames);
        Assert.Null(current.VoiceVectors);
        Assert.Null(current.Lines[0].Dst);
        Assert.Null(current.Lines[0].Starred);
        Assert.DoesNotContain("original transcript", TranscriptExport.Markdown(current));
        Assert.True(restarted.NotesUseOldTranscript(current.Id));
        Assert.Equal(SessionStore.TranscriptChange.SyncEnabled, restarted.ChangeTranscript(restarted.PreviewTranscript(current.Id)!, null, () => true));
        Assert.True(restarted.TrySetGeneratedNotes(restarted.Snapshot(current.Id)!, new() { Summary = "Fresh notes" }));
        restarted.Flush();
        Assert.False(new SessionStore(root).NotesUseOldTranscript(current.Id));
        Assert.Equal(SessionStore.TranscriptChange.Success, restarted.ChangeTranscript(restarted.PreviewTranscript(current.Id)!, null, () => false));
        var restoredStore = new SessionStore(root);
        var restored = Assert.Single(restoredStore.All);
        Assert.Equal("Test speaker", restored.VoiceNames!["2"]);
        Assert.Equal("Guessed speaker", restored.VoiceGuesses!["2"].Name);
        Assert.Equal(new[] { 0.1f, 0.2f }, restored.VoiceVectors!["2"]);
        Assert.True(restored.Lines[0].Starred);
        Assert.Equal("old translation", restored.Lines[0].Dst);
        Assert.Equal(14.75, restored.Lines[0].T);
        Assert.True(restoredStore.NotesUseOldTranscript(restored.Id));
        Assert.True(restored.IncludeInTodoCenter);
        Assert.False(restoredStore.CanRestoreTranscript(restored.Id));
    }

    [Fact]
    public void EmptySyncAudioReplacementAndStalePreviewNeverChangeCurrentTranscript()
    {
        var preview = store.PreviewTranscript(original.Id)!;
        var folder = store.SessionFolder(original.Id);
        var identity = AudioArchive.Identify(folder);
        Assert.Equal(SessionStore.TranscriptChange.Empty, store.ChangeTranscript(preview, new(), () => false, identity));
        Assert.Equal(SessionStore.TranscriptChange.SyncEnabled, store.ChangeTranscript(preview, replacement, () => true, identity));
        File.Delete(audio);
        Assert.Null(AudioArchive.Identify(folder));
        File.WriteAllBytes(audio, new byte[100]);
        Assert.Equal(SessionStore.TranscriptChange.NoRecording, store.ChangeTranscript(preview, replacement, () => false, identity));
        store.UpdateLineText(original.Id, "old", "corrected while preview was open");
        Assert.Equal("original transcript", preview.Meeting.Lines[0].Src);
        Assert.Equal(SessionStore.TranscriptChange.Conflict, store.ChangeTranscript(preview, replacement, () => false, AudioArchive.Identify(folder)));
        store.Delete(original.Id);
        Assert.Equal(SessionStore.TranscriptChange.Conflict, store.ChangeTranscript(preview, replacement, () => false, identity));
        Assert.Empty(store.All);
    }

    [Fact]
    public void CurrentFileWriteFailureDoesNotPublishOrDiscardBackup()
    {
        var folder = store.SessionFolder(original.Id);
        var identity = AudioArchive.Identify(folder);
        var blocked = Path.Combine(folder, "session.json.tmp");
        Directory.CreateDirectory(blocked);
        var preview = store.PreviewTranscript(original.Id)!;
        Assert.Equal(SessionStore.TranscriptChange.SaveFailed, store.ChangeTranscript(preview, replacement, () => false, identity));
        Assert.Equal("original transcript", Assert.Single(store.Get(original.Id)!.Lines).Src);
        Assert.False(store.CanRestoreTranscript(original.Id));
        Directory.Delete(blocked);
        Assert.Equal(SessionStore.TranscriptChange.Success, store.ChangeTranscript(preview, replacement, () => false, identity));
        Directory.CreateDirectory(blocked);
        Assert.Equal(SessionStore.TranscriptChange.SaveFailed, store.ChangeTranscript(store.PreviewTranscript(original.Id)!, null, () => false));
        Assert.Equal("new transcript", Assert.Single(new SessionStore(root).Get(original.Id)!.Lines).Src);
        Assert.True(store.CanRestoreTranscript(original.Id));
    }

#if WINDOWS
    [Fact]
    public async Task WindowsFileSourceDecodesTheExistingM4aArchiveWhileProtected()
    {
        var folder = store.SessionFolder(original.Id);
        var m4a = Path.Combine(folder, "audio.m4a");
        using (var writer = new Pcm16WavWriter(audio))
            writer.Write(Enumerable.Range(0, 8000).Select(i => (float)(0.25 * Math.Sin(i * 0.17))).ToArray());
        WindowsAudioArchive.ImportToM4a(audio, m4a, CancellationToken.None);
        var identity = AudioArchive.Identify(folder)!;
        Assert.Equal(m4a, identity.Path);
        using var lease = AudioArchive.OpenMatching(folder, identity);
        Assert.NotNull(lease);
        using var source = new FileSource(identity.Path, realTime: false);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hasSignal = false;
        source.Samples += samples => hasSignal |= samples.Any(s => Math.Abs(s) > 0.03f);
        source.Failed += error => completed.TrySetException(new IOException(error));
        source.Finished += () => completed.TrySetResult();
        source.Start();
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(hasSignal);
        Assert.Equal(identity, AudioArchive.Identify(folder));
    }

#endif

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DeletingWhileAudioIsInUseNeverLeavesHalfOfAMeeting(bool synced)
    {
        var folder = store.SessionFolder(original.Id);
        var sessionFile = Path.Combine(folder, "session.json");
        var before = File.ReadAllBytes(sessionFile);
        var identity = AudioArchive.Identify(folder)!;
        var removed = false;
        using (var held = AudioArchive.OpenMatching(folder, identity))
        {
            Assert.NotNull(held);
            if (synced) removed = store.DeleteSynced(original.Id);
            else
            {
                try { store.Delete(original.Id); removed = true; }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            if (!removed)
            {
                Assert.Equal(before, File.ReadAllBytes(sessionFile));
                Assert.Equal(identity, AudioArchive.Identify(folder));
                Assert.Single(store.All);
            }
            else Assert.False(Directory.Exists(folder));
        }
        if (!removed) Assert.True(store.DeleteSynced(original.Id));
        Assert.Empty(new SessionStore(root).All);
    }

    [Fact]
    public async Task SyncAndLocalAdoptionShareOneGateAndQueuedSyncRechecksEnabled()
    {
        var cfg = new SyncSettings { Enabled = true };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var unblock = new ManualResetEventSlim();
        var reads = 0;
        using var sync = new SyncEngine(() => cfg, store, new Glossary(Path.Combine(root, "glossary.json")), () => [], _ => { },
            _ => throw new Exception("No external transport may be opened"), readPassword: () =>
            {
                Interlocked.Increment(ref reads);
                entered.TrySetResult();
                if (!unblock.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
                return null;
            }, readPassphrase: () => null, stateFilePath: Path.Combine(root, "state.json"));
        var first = Task.Run(() => sync.SyncNowAsync());
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var queued = sync.SyncNowAsync();
            cfg.Enabled = false;
            var preview = store.PreviewTranscript(original.Id)!;
            var identity = AudioArchive.Identify(store.SessionFolder(original.Id));
            Assert.Equal(SessionStore.TranscriptChange.SyncEnabled, sync.ChangeLocalTranscript(preview, replacement, identity));
            unblock.Set();
            Assert.False((await first).Ok);
            Assert.Equal(SyncFailure.NotConfigured, (await queued).Failure);
            Assert.Equal(1, reads);
            Assert.Equal(SessionStore.TranscriptChange.Success, sync.ChangeLocalTranscript(preview, replacement, identity));
        }
        finally { unblock.Set(); await first; }
    }

    [Fact]
    public void ReopenedSyncKeepsLocalTranscriptBundleAndBackupAcrossMetadataPull()
    {
        var id = original.Id;
        var old = store.Snapshot(id)!;
        Assert.Equal(SessionStore.TranscriptChange.Success, store.ChangeTranscript(store.PreviewTranscript(id)!, replacement, () => false,
            AudioArchive.Identify(store.SessionFolder(id))));
        var local = store.Snapshot(id)!;
        var remote = old;
        remote.UserNotes = "metadata from another device";
        remote.Notes = new() { Summary = "different generation notes" };
        var merged = SyncEngine.MergeSessions(local, remote, preferLocal: false);
        Assert.Equal("new", Assert.Single(merged.Lines).Id);
        Assert.Null(merged.VoiceNames);
        Assert.Equal(local.Notes!.Summary, merged.Notes!.Summary);
        Assert.True(store.UpsertSynced(merged));
        var sameDraft = store.Snapshot(id)!;
        sameDraft.UserNotes = "remote metadata on the same draft";
        Assert.True(store.UpsertSynced(sameDraft));
        var reloaded = new SessionStore(root);
        Assert.Equal(sameDraft.UserNotes, reloaded.Get(id)!.UserNotes);
        Assert.True(reloaded.CanRestoreTranscript(id));
        Assert.True(reloaded.NotesUseOldTranscript(id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RemoteEditsSupersedeAdoptionAndClearProtectionWithoutLosingBackup(bool speakerOnly)
    {
        var id = original.Id;
        Assert.Equal(SessionStore.TranscriptChange.Success, store.ChangeTranscript(store.PreviewTranscript(id)!, replacement,
            () => false, AudioArchive.Identify(store.SessionFolder(id))));
        var restarted = new SessionStore(root);
        var local = restarted.Snapshot(id)!;
        Assert.NotNull(local.LocalTranscript!.OriginalTranscriptHash);
        var remote = System.Text.Json.JsonSerializer.Deserialize<Session>(
            System.Text.Json.JsonSerializer.Serialize(local, Json.Options), Json.Options)!;
        if (speakerOnly) remote.Lines[0].Voice = 5;
        else remote.Lines[0].Src = "corrected on another device";
        remote.Notes = new() { Summary = "Remote notes" };

        var merged = SyncEngine.MergeSessions(local, remote, preferLocal: true);
        Assert.True(restarted.UpsertSynced(merged));
        var reloaded = new SessionStore(root);
        var saved = reloaded.Snapshot(id)!;
        Assert.Equal(remote.Lines[0].Src, saved.Lines[0].Src);
        Assert.Equal(remote.Lines[0].Voice, saved.Lines[0].Voice);
        Assert.Equal("Remote notes", saved.Notes!.Summary);
        Assert.Null(saved.LocalTranscript!.OriginalTranscriptHash);
        Assert.True(reloaded.CanRestoreTranscript(id));
    }

    [Fact]
    public void GenerationGuardsNamesAndNotesWhileLateDecorationsDoNotRejectCurrentNotes()
    {
        var id = original.Id;
        store.Mutate(id, s => s.Notes!.Summary = "发言人1确认了事项");
        var old = store.Snapshot(id)!;
        replacement.Lines[0].Voice = 2;
        Assert.Equal(SessionStore.TranscriptChange.Success, store.ChangeTranscript(store.PreviewTranscript(id)!, replacement, () => false,
            AudioArchive.Identify(store.SessionFolder(id))));
        Assert.False(store.TrySetSpeakerGuesses(old, new() { [2] = new("Old AI result", "fixture") }, new()));
        Assert.False(store.TrySetGeneratedNotes(old, new() { Summary = "Old result" }));
        store.SetVoiceName(id, 2, "New speaker");
        store.Mutate(id, s => SpeakerLabels.MergeVoice(s, 2, 5));
        var current = store.Snapshot(id)!;
        var markdown = TranscriptExport.Markdown(current);
        Assert.Contains("Test speaker", markdown);
        Assert.Contains(HuiYi.Localization.L.T("这份纪要基于旧逐字稿。可使用当前逐字稿重新整理。"), markdown);
        Assert.Equal("发言人1确认了事项", current.Notes!.Summary);
        using (var package = new System.IO.Compression.ZipArchive(new MemoryStream(WordExport.Create(current))))
        using (var content = new StreamReader(package.GetEntry("word/document.xml")!.Open()))
        {
            var document = content.ReadToEnd();
            Assert.Contains("Test speaker", document);
            Assert.Contains(HuiYi.Localization.L.T("这份纪要基于旧逐字稿。可使用当前逐字稿重新整理。"), document);
        }
        store.ToggleLineStar(id, "new");
        store.UpdateLineText(id, "new", "new transcript", "late translation");
        store.SetVoiceGuess(id, 5, new("late guess", "fixture"));
        Assert.True(store.TrySetGeneratedNotes(current, new() { Summary = "Current result" }));
        Assert.True(store.IsCurrentNotesInput(current));
        Assert.False(store.NotesUseOldTranscript(id));
    }

    public void Dispose() { store.Flush(); Directory.Delete(root, recursive: true); }
}
