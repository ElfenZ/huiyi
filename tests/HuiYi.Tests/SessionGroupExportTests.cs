using System.Text.Json;

namespace HuiYi.Tests;

public sealed class SessionGroupExportTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("huiyi-draft-exports-");
    private static readonly DateTime Start = new(2026, 8, 1, 23, 58, 0, DateTimeKind.Local);
    private string StorePath => Path.Combine(root.FullName, "sessions");

    private (SessionStore Store, SessionGroup Group, GroupExportBinding Binding) Bind(MeetingDraft drafts)
    {
        var store = new SessionStore(StorePath);
        var group = store.CreateGroup("Project");
        var binding = new GroupExportBinding(root.CreateSubdirectory("project").FullName, drafts);
        store.SetGroupExportBinding(group.Id, binding);
        return (store, group, binding);
    }

    private static Session Begin(SessionStore store, SessionGroup group, string title = "Review")
    {
        var session = store.Begin(group.Id);
        store.Mutate(session.Id, s =>
        {
            s.StartedAt = Start.ToUniversalTime();
            s.Lines.Add(new() { Id = "original", T = 0, Src = "RAW-123", Dst = "TRANSLATION-123" });
        });
        store.Rename(session.Id, title);
        return session;
    }

    private static MeetingNotes Notes(string summary = "NOTES-123") => new() { Final = true, Covered = 1, Summary = summary };
    private static CleanTranscript Cleaned(string text = "CLEANED-123") => new()
    {
        Covered = 1, Paragraphs = [new() { Lines = ["original"], Text = text }],
    };
    private static IEnumerable<string> Exports(GroupExportBinding binding, MeetingDraft draft) =>
        Directory.GetFiles(Path.Combine(binding.Folder, binding.Subfolder(draft)), "*.md");

    [Fact]
    public void FilenameUsesLocalStartAcrossMidnightAndPreservesManualTitle()
    {
        var session = new Session { Title = Session.DefaultTitle(Start), StartedAt = Start.ToUniversalTime(), EndedAt = Start.AddMinutes(4).ToUniversalTime() };
        Assert.Equal("Untitled meeting", session.DisplayTitleFor("en"));
        session.Notes = new() { Title = "项目:甲/乙?" };
        Assert.Equal("项目:甲/乙?", session.DisplayTitleFor("zh-CN"));
        Assert.Equal("项目甲乙_2026-08-01.md", session.SuggestedFileName(".md"));
        session.Renamed = true;
        session.Title = "8月2日 会议复盘...";
        Assert.Equal("8月2日 会议复盘...", session.DisplayTitleFor("en"));
        Assert.Equal("8月2日 会议复盘_2026-08-01.md", session.SuggestedFileName(".md"));
    }

    [Fact]
    public async Task ThreeMarkdownDraftsKeepTheirOwnContentAndMixedNotesOrder()
    {
        var (store, group, binding) = Bind(SessionGroupExport.AllDrafts);
        var session = Begin(store, group);
        store.SetUserNotes(session.Id, "PRIVATE-SCRATCHPAD");
        store.End(Start.AddMinutes(4));
        var notes = Notes();
        notes.Topics = [new() { Title = "议题一", Points = ["FIRST-POINT"], Sections = [new() { Title = "原因", Items = [new() { Text = "FIRST-CAUSE" }] }] },
            new() { Title = "议题二", Start = 30, Sections = [new() { Title = "决策", Items = [new() { Text = "SECOND-DECISION" }] }] }];
        notes.Sections = [new() { Key = "todos", Title = "统一待办", Owner = true, Due = true,
            Items = [new() { Text = "END-TODO", Owner = "小周", Due = "8月5日", T = 31 }] }];
        notes.Terms = [new() { Name = "术语原名", Note = "术语校对说明", Heard = ["术语误听"] }];
        var expected = store.Snapshot(session.Id)!;
        await Task.WhenAll(Task.Run(() => Assert.True(store.TrySetGeneratedNotes(expected, notes))),
            Task.Run(() => Assert.True(store.TrySetGeneratedCleanup(expected, Cleaned()))));
        await store.WaitGroupExportsAsync();

        var noteFile = File.ReadAllText(Assert.Single(Exports(binding, MeetingDraft.Notes)));
        var cleanedFile = File.ReadAllText(Assert.Single(Exports(binding, MeetingDraft.Cleaned)));
        var rawFile = File.ReadAllText(Assert.Single(Exports(binding, MeetingDraft.Transcript)));
        Assert.Contains("NOTES-123", noteFile);
        Assert.Contains("CLEANED-123", cleanedFile);
        Assert.Contains("RAW-123", rawFile);
        Assert.Contains("TRANSLATION-123", rawFile);
        Assert.DoesNotContain("RAW-123", noteFile + cleanedFile);
        Assert.DoesNotContain("CLEANED-123", noteFile + rawFile);
        Assert.DoesNotContain("NOTES-123", cleanedFile + rawFile);
        Assert.DoesNotContain("PRIVATE-SCRATCHPAD", noteFile + cleanedFile + rawFile);
        Assert.Contains("##### 原因", noteFile);
        Assert.Contains("### 统一待办", noteFile);
        Assert.Contains("小周", noteFile);
        Assert.Contains("8月5日", noteFile);
        Assert.DoesNotContain("人名与术语", noteFile);
        Assert.DoesNotContain("术语原名", noteFile);
        Assert.DoesNotContain("术语校对说明", noteFile);
        Assert.DoesNotContain("术语误听", noteFile);
        var positions = new[] { "议题一", "FIRST-POINT", "FIRST-CAUSE", "议题二", "SECOND-DECISION", "END-TODO" }
            .Select(part => noteFile.IndexOf(part, StringComparison.Ordinal)).ToArray();
        Assert.Equal(positions.Order(), positions);
        Assert.All(positions, position => Assert.True(position >= 0));
        using var index = JsonDocument.Parse(File.ReadAllText(Path.Combine(store.SessionFolder(session.Id), SessionGroupExport.IndexName)));
        Assert.Equal(3, index.RootElement.EnumerateObject().Count());
        var reloaded = new SessionStore(StorePath).Get(session.Id)!;
        Assert.Equal("NOTES-123", reloaded.Notes!.Summary);
        var term = Assert.Single(reloaded.Notes.Terms);
        Assert.Equal("术语原名", term.Name);
        Assert.Equal("术语校对说明", term.Note);
        Assert.Equal("术语误听", Assert.Single(term.Heard));
        Assert.Equal("CLEANED-123", Assert.Single(reloaded.Cleaned!.Paragraphs).Text);
    }

    [Fact]
    public async Task ProofreadingOnlyNotesLeaveThePreviousManagedExportUntouched()
    {
        var (store, group, binding) = Bind(MeetingDraft.Notes);
        var session = Begin(store, group);
        store.End();
        MeetingNotes TermsOnly() => new() { Final = true, Covered = 1, Terms = [new() { Name = "校对词", Note = "仅供校对" }] };
        Assert.True(store.TrySetGeneratedNotes(store.Snapshot(session.Id)!, TermsOnly()));
        await store.WaitGroupExportsAsync();
        Assert.Empty(Exports(binding, MeetingDraft.Notes));

        Assert.True(store.TrySetGeneratedNotes(store.Snapshot(session.Id)!, Notes()));
        await store.WaitGroupExportsAsync();
        var path = Assert.Single(Exports(binding, MeetingDraft.Notes));
        var original = File.ReadAllText(path);
        var indexPath = Path.Combine(store.SessionFolder(session.Id), SessionGroupExport.IndexName);
        var index = File.ReadAllText(indexPath);
        Assert.True(store.TrySetGeneratedNotes(store.Snapshot(session.Id)!, TermsOnly()));
        await store.WaitGroupExportsAsync();
        Assert.Equal(path, Assert.Single(Exports(binding, MeetingDraft.Notes)));
        Assert.Equal(original, File.ReadAllText(path));
        Assert.Equal(index, File.ReadAllText(indexPath));
        Assert.Empty(store.FailedGroupExports(session.Id));
        Assert.Equal("校对词", Assert.Single(new SessionStore(StorePath).Get(session.Id)!.Notes!.Terms).Name);

        var custom = TermsOnly();
        custom.Sections = [new() { Title = "人名与术语", Items = [new() { Text = "CUSTOM-ONLY-BODY" }] }];
        Assert.True(store.TrySetGeneratedNotes(store.Snapshot(session.Id)!, custom));
        await store.WaitGroupExportsAsync();
        Assert.Equal(path, Assert.Single(Exports(binding, MeetingDraft.Notes)));
        Assert.Contains("CUSTOM-ONLY-BODY", File.ReadAllText(path));
        Assert.DoesNotContain("校对词", File.ReadAllText(path));
    }

    private static Session ImportedMedia() => new()
    {
        Id = "decoder-input", Title = "Imported media", Renamed = true,
        StartedAt = Start.ToUniversalTime(), EndedAt = Start.AddMinutes(2).ToUniversalTime(),
        Lines = [new() { Id = "imported-line", Src = "Saved media transcript" }],
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MediaImportExportsOnlyThePublishedTranscriptWhenSelected(bool exportTranscript)
    {
        var drafts = MeetingDraft.Notes | MeetingDraft.Cleaned;
        if (exportTranscript) drafts |= MeetingDraft.Transcript;
        var (store, group, binding) = Bind(drafts);
        var checkedSaved = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        store.GroupExportSpeakerDisplay = () =>
        {
            var reloaded = new SessionStore(StorePath);
            var saved = reloaded.All.Single();
            checkedSaved.TrySetResult(saved.Lines.Single().Src == "Saved media transcript" && reloaded.GroupOf(saved.Id) == group.Id);
            return SpeakerDisplayMode.Name;
        };
        var source = ImportedMedia();
        var (id, archived) = store.BeginMediaImport(group.Id).Save(source);
        Assert.False(archived);
        Assert.NotEqual(source.Id, id);
        source.Lines[0].Src = "Changed after import";
        await store.WaitGroupExportsAsync();
        if (!exportTranscript)
        {
            Assert.False(checkedSaved.Task.IsCompleted);
            Assert.Empty(Directory.GetFiles(binding.Folder, "*.md", SearchOption.AllDirectories));
            return;
        }
        Assert.True(checkedSaved.Task.IsCompletedSuccessfully);
        Assert.True(await checkedSaved.Task);
        var path = Assert.Single(Directory.GetFiles(binding.Folder, "*.md", SearchOption.AllDirectories));
        Assert.Equal(binding.Subfolder(MeetingDraft.Transcript), Path.GetFileName(Path.GetDirectoryName(path)));
        Assert.Contains("Saved media transcript", File.ReadAllText(path));
        Assert.DoesNotContain("Changed after import", File.ReadAllText(path));
        Assert.True(File.Exists(Path.Combine(store.SessionFolder(id), SessionGroupExport.IndexName)));
    }

    [Fact]
    public async Task MediaImportDoesNotExportBeforeCommitAndKeepsMeetingIfExportFails()
    {
        var (store, group, binding) = Bind(MeetingDraft.Transcript);
        // A canceled decoder never calls Save; choosing a group must not publish anything.
        var target = store.BeginMediaImport(group.Id);
        Assert.Empty(store.All);
        Assert.Empty(Exports(binding, MeetingDraft.Transcript));
        var blockedGroupSave = Directory.CreateDirectory(Path.Combine(StorePath, "organization.json.tmp"));
        Assert.Throws<UnauthorizedAccessException>(() => target.Save(ImportedMedia()));
        await store.WaitGroupExportsAsync();
        blockedGroupSave.Delete();
        Assert.Empty(store.All);
        Assert.Empty(Directory.GetDirectories(StorePath));
        Assert.Empty(Exports(binding, MeetingDraft.Transcript));

        Directory.Delete(binding.Folder);
        var (id, _) = store.BeginMediaImport(group.Id).Save(ImportedMedia());
        await store.WaitGroupExportsAsync();
        Assert.Equal(MeetingDraft.Transcript, Assert.Single(store.FailedGroupExports(id)));
        var saved = new SessionStore(StorePath);
        Assert.Equal(group.Id, saved.GroupOf(id));
        Assert.Equal("Saved media transcript", Assert.Single(saved.Get(id)!.Lines).Src);
        Directory.CreateDirectory(binding.Folder);
        store.RetryGroupExport(id, MeetingDraft.Transcript);
        await store.WaitGroupExportsAsync();
        Assert.Empty(store.FailedGroupExports(id));
        Assert.Contains("Saved media transcript", File.ReadAllText(Assert.Single(Exports(binding, MeetingDraft.Transcript))));
    }

    [Fact]
    public async Task OnlyDurableDraftsExportAndAnUnwritableSessionPreservesTheSavedVersion()
    {
        var (store, group, binding) = Bind(MeetingDraft.Notes | MeetingDraft.Cleaned);
        var session = Begin(store, group);
        store.End();
        var expected = store.Snapshot(session.Id)!;
        store.SetNotes(session.Id, new() { Summary = "Previously saved notes" });
        store.SaveNow(session.Id);
        Assert.Empty(Directory.GetFiles(binding.Folder, "*.md", SearchOption.AllDirectories));
        var blocker = Directory.CreateDirectory(Path.Combine(store.SessionFolder(session.Id), "session.json.tmp"));
        Assert.Equal("Previously saved notes", new SessionStore(StorePath).Get(session.Id)!.Notes!.Summary);
        Assert.ThrowsAny<Exception>(() => store.TrySetGeneratedNotes(expected, Notes()));
        Assert.ThrowsAny<Exception>(() => store.TrySetGeneratedCleanup(expected, Cleaned()));
        await store.WaitGroupExportsAsync();
        Assert.Empty(Directory.GetFiles(binding.Folder, "*.md", SearchOption.AllDirectories));
        Assert.Equal("Previously saved notes", store.Get(session.Id)!.Notes!.Summary);
        Assert.Null(store.Get(session.Id)!.Cleaned);
        blocker.Delete();

        var verifiedSaved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.GroupExportSpeakerDisplay = () =>
        {
            var saved = new SessionStore(StorePath).Get(session.Id)!;
            Assert.Equal("NOTES-123", saved.Notes!.Summary);
            verifiedSaved.TrySetResult();
            return SpeakerDisplayMode.Name;
        };
        Assert.True(store.TrySetGeneratedNotes(expected, Notes()));
        await store.WaitGroupExportsAsync();
        Assert.True(verifiedSaved.Task.IsCompletedSuccessfully);
        Assert.Single(Exports(binding, MeetingDraft.Notes));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnInFlightExportIsDiscardedAfterChangingFolderOrMeetingGroup(bool moveMeeting)
    {
        var (store, group, binding) = Bind(MeetingDraft.Notes);
        var session = Begin(store, group);
        store.End();
        var other = root.CreateSubdirectory("other").FullName;
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        store.GroupExportSpeakerDisplay = () =>
        {
            entered.Set();
            Assert.True(release.Wait(TimeSpan.FromSeconds(8)));
            return SpeakerDisplayMode.Name;
        };
        var expected = store.Snapshot(session.Id)!;
        Assert.True(store.TrySetGeneratedNotes(expected, Notes()));
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            if (moveMeeting)
            {
                var newGroup = store.CreateGroup("New group");
                store.SetGroupExportBinding(newGroup.Id, new(other, MeetingDraft.Notes));
                store.MoveToGroup(session.Id, newGroup.Id);
            }
            else store.SetGroupExportBinding(group.Id, new(other, MeetingDraft.Notes));
        }
        finally { release.Set(); }
        await store.WaitGroupExportsAsync();
        Assert.Empty(Directory.GetFiles(binding.Folder));
        Assert.Empty(Directory.GetFiles(other));
        Assert.True(store.TrySetGeneratedNotes(expected, Notes("Old binding input")));
        await store.WaitGroupExportsAsync();
        Assert.Empty(Directory.GetFiles(other));
        Assert.True(store.TrySetGeneratedNotes(store.Snapshot(session.Id)!, Notes("New binding input")));
        await store.WaitGroupExportsAsync();
        Assert.Contains("New binding input", File.ReadAllText(Assert.Single(Directory.GetFiles(other))));
    }

    [Fact]
    public async Task OneDraftFailureDoesNotBlockOtherDraftsAndRetryTouchesOnlyTheFailedKind()
    {
        var (store, group, binding) = Bind(SessionGroupExport.AllDrafts);
        var session = Begin(store, group);
        store.End();
        var blocker = Path.Combine(binding.Folder, binding.Subfolder(MeetingDraft.Cleaned));
        File.WriteAllText(blocker, "user file");
        var expected = store.Snapshot(session.Id)!;
        Assert.True(store.TrySetGeneratedNotes(expected, Notes()));
        Assert.True(store.TrySetGeneratedCleanup(expected, Cleaned()));
        await store.WaitGroupExportsAsync();
        Assert.Equal(MeetingDraft.Cleaned, Assert.Single(store.FailedGroupExports(session.Id)));
        Assert.Single(Exports(binding, MeetingDraft.Transcript));
        var notes = Assert.Single(Exports(binding, MeetingDraft.Notes));
        var before = File.GetLastWriteTimeUtc(notes);
        Assert.Equal("user file", File.ReadAllText(blocker));
        File.Delete(blocker);
        store.RetryGroupExport(session.Id, MeetingDraft.Cleaned);
        await store.WaitGroupExportsAsync();
        Assert.Empty(store.FailedGroupExports(session.Id));
        Assert.Contains("CLEANED-123", File.ReadAllText(Assert.Single(Exports(binding, MeetingDraft.Cleaned))));
        Assert.Equal(before, File.GetLastWriteTimeUtc(notes));
    }

    [Fact]
    public async Task FailedIndexCommitRecoversTheBodyWithoutDuplicatingIt()
    {
        var (store, group, binding) = Bind(MeetingDraft.Notes);
        var session = Begin(store, group);
        store.End();
        var index = Path.Combine(store.SessionFolder(session.Id), SessionGroupExport.IndexName);
        Directory.CreateDirectory(index);
        var expected = store.Snapshot(session.Id)!;
        Assert.True(store.TrySetGeneratedNotes(expected, Notes()));
        await store.WaitGroupExportsAsync();
        Assert.Equal(MeetingDraft.Notes, Assert.Single(store.FailedGroupExports(session.Id)));
        var path = Assert.Single(Exports(binding, MeetingDraft.Notes));
        Assert.Contains("NOTES-123", File.ReadAllText(path));
        Directory.Delete(index);
        store.RetryGroupExport(session.Id, MeetingDraft.Notes);
        await store.WaitGroupExportsAsync();
        Assert.Equal(path, Assert.Single(Exports(binding, MeetingDraft.Notes)));
        Assert.True(File.Exists(index));
        Assert.Empty(store.FailedGroupExports(session.Id));
    }

    [Fact]
    public async Task SameNameAndUserChangesAreNotOverwrittenAndOwnedPathCanRename()
    {
        var (store, group, binding) = Bind(MeetingDraft.Notes);
        var session = Begin(store, group);
        store.End();
        var other = Begin(store, group);
        store.End();
        var path = Path.Combine(binding.Folder, session.SuggestedFileName(".md"));
        File.WriteAllText(path, "unowned");
        Assert.True(store.TrySetGeneratedNotes(store.Snapshot(session.Id)!, Notes("First")));
        await store.WaitGroupExportsAsync();
        Assert.True(store.TrySetGeneratedNotes(store.Snapshot(other.Id)!, Notes("Other")));
        await store.WaitGroupExportsAsync();
        var owned = Path.Combine(binding.Folder, "Review_2026-08-01 (2).md");
        var userEdit = File.ReadAllText(owned) + "User edited this without removing the marker.";
        File.WriteAllText(owned, userEdit);
        Assert.True(store.TrySetGeneratedNotes(store.Snapshot(session.Id)!, Notes("Revised")));
        await store.WaitGroupExportsAsync();
        Assert.Equal("unowned", File.ReadAllText(path));
        Assert.Equal(userEdit, File.ReadAllText(owned));
        Assert.Contains("Other", File.ReadAllText(Path.Combine(binding.Folder, "Review_2026-08-01 (3).md")));
        var revised = Path.Combine(binding.Folder, "Review_2026-08-01 (4).md");
        Assert.Contains("Revised", File.ReadAllText(revised));
        store.Rename(session.Id, "A different title");
        Assert.True(store.TrySetGeneratedNotes(store.Snapshot(session.Id)!, Notes("New title")));
        await store.WaitGroupExportsAsync();
        Assert.False(File.Exists(revised));
        Assert.Contains("New title", File.ReadAllText(Path.Combine(binding.Folder, session.SuggestedFileName(".md"))));
        Assert.Equal(userEdit, File.ReadAllText(owned));
        store.Rename(session.Id, "a different title");
        Assert.True(store.TrySetGeneratedNotes(store.Snapshot(session.Id)!, Notes("Case only")));
        await store.WaitGroupExportsAsync();
        Assert.Contains("Case only", File.ReadAllText(Path.Combine(binding.Folder, session.SuggestedFileName(".md"))));
        Assert.Equal(4, Directory.GetFiles(binding.Folder, "*.md").Length);
    }

    [Fact]
    public async Task ANewAnonymousModeRebuildsAnAlreadyRenderedDraftBeforePublishing()
    {
        var (store, group, binding) = Bind(MeetingDraft.Transcript);
        var session = Begin(store, group);
        store.Mutate(session.Id, s =>
        {
            s.Lines[0].Voice = 1;
            s.VoiceNames = new() { ["1"] = "Sensitive Name" };
        });
        var modeReads = 0;
        store.GroupExportSpeakerDisplay = () => Interlocked.Increment(ref modeReads) == 1
            ? SpeakerDisplayMode.Name : SpeakerDisplayMode.NumberOnly;
        store.End();
        await store.WaitGroupExportsAsync();
        Assert.True(modeReads >= 3);
        var markdown = File.ReadAllText(Assert.Single(Exports(binding, MeetingDraft.Transcript)));
        Assert.Contains("RAW-123", markdown);
        Assert.DoesNotContain("Sensitive Name", markdown);
        Assert.Empty(store.FailedGroupExports(session.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedFinalTranscriptSaveCanRetryOnlyItsCurrentBinding(bool rebound)
    {
        var (store, group, binding) = Bind(MeetingDraft.Transcript);
        var session = Begin(store, group);
        var blocked = Directory.CreateDirectory(Path.Combine(store.SessionFolder(session.Id), "session.json.tmp"));
        store.End();
        Assert.Equal(MeetingDraft.Transcript, Assert.Single(store.FailedGroupExports(session.Id)));
        Assert.Empty(Exports(binding, MeetingDraft.Transcript));
        var newFolder = root.CreateSubdirectory("new-output").FullName;
        if (rebound) store.SetGroupExportBinding(group.Id, new(newFolder, MeetingDraft.Transcript));
        else blocked.Delete();
        store.RetryGroupExport(session.Id, MeetingDraft.Transcript);
        await store.WaitGroupExportsAsync();
        var saved = new SessionStore(StorePath).Get(session.Id);
        if (rebound)
        {
            Assert.Null(saved);
            Assert.Empty(Exports(binding, MeetingDraft.Transcript));
            Assert.Empty(Directory.GetFiles(newFolder));
        }
        else
        {
            Assert.Equal("RAW-123", Assert.Single(saved!.Lines).Src);
            Assert.Contains("RAW-123", File.ReadAllText(Assert.Single(Exports(binding, MeetingDraft.Transcript))));
        }
        Assert.Empty(store.FailedGroupExports(session.Id));
    }

    [Fact]
    public void LegacyCleanedDraftWithMissingLineReferencesIsUnavailableEvenIfCoverageMatches()
    {
        var oldFormat = new Session { Lines = [new() { Id = "replacement", Src = "new transcript" }], Cleaned = Cleaned() };
        var json = JsonSerializer.Serialize(oldFormat, Json.Options);
        var loaded = JsonSerializer.Deserialize<Session>(json, Json.Options)!;
        Assert.Equal(loaded.Lines.Count, loaded.Cleaned!.Covered);
        Assert.Null(TranscriptExport.Markdown(loaded, MeetingDraft.Cleaned));
        Assert.Contains("new transcript", TranscriptExport.Markdown(loaded, MeetingDraft.Transcript));
    }

    [Fact]
    public async Task AdoptingAndRestoringARecordingTranscriptOnlyReexportsTheEffectiveTranscript()
    {
        var (store, group, binding) = Bind(SessionGroupExport.AllDrafts);
        var session = Begin(store, group);
        store.End();
        var expected = store.Snapshot(session.Id)!;
        Assert.True(store.TrySetGeneratedNotes(expected, Notes()));
        Assert.True(store.TrySetGeneratedCleanup(expected, Cleaned()));
        await store.WaitGroupExportsAsync();
        var notes = Assert.Single(Exports(binding, MeetingDraft.Notes));
        var cleaned = Assert.Single(Exports(binding, MeetingDraft.Cleaned));
        var raw = Assert.Single(Exports(binding, MeetingDraft.Transcript));
        var notesBefore = File.ReadAllText(notes);
        var cleanedBefore = File.ReadAllText(cleaned);
        var meetingFolder = store.SessionFolder(session.Id);
        using (var wav = new Audio.Pcm16WavWriter(Path.Combine(meetingFolder, "audio.wav"))) wav.Write(new float[1600]);
        var preview = store.PreviewTranscript(session.Id)!;
        var replacement = new Session { Lines = [new() { Id = "replacement", Src = "ADOPTED-DRAFT" }] };
        Assert.Equal(SessionStore.TranscriptChange.Success,
            store.ChangeTranscript(preview, replacement, () => false, AudioArchive.Identify(meetingFolder)));
        await store.WaitGroupExportsAsync();
        Assert.Equal(raw, Assert.Single(Exports(binding, MeetingDraft.Transcript)));
        Assert.Contains("ADOPTED-DRAFT", File.ReadAllText(raw));
        Assert.DoesNotContain("RAW-123", File.ReadAllText(raw));
        var saved = new SessionStore(StorePath).Snapshot(session.Id)!;
        Assert.Null(TranscriptExport.Markdown(saved, MeetingDraft.Notes));
        Assert.Null(TranscriptExport.Markdown(saved, MeetingDraft.Cleaned));
        Assert.False(store.TrySetGeneratedCleanup(expected, Cleaned("STALE-RESULT")));
        Assert.Equal(SessionStore.TranscriptChange.Success, store.ChangeTranscript(store.PreviewTranscript(session.Id)!, null, () => false));
        await store.WaitGroupExportsAsync();
        Assert.Contains("RAW-123", File.ReadAllText(raw));
        Assert.DoesNotContain("ADOPTED-DRAFT", File.ReadAllText(raw));
        Assert.Equal(notesBefore, File.ReadAllText(notes));
        Assert.Equal(cleanedBefore, File.ReadAllText(cleaned));
    }

    [Fact]
    public async Task LegacyBindingIsNotesOnlyAndNeverReusesTheMixedFileOrItsIndex()
    {
        var store = new SessionStore(StorePath);
        var group = store.CreateGroup("Project");
        var folder = root.CreateSubdirectory("project").FullName;
        File.WriteAllText(Path.Combine(StorePath, "organization.json"), JsonSerializer.Serialize(new
        {
            groups = new[] { group }, sessions = new Dictionary<string, string>(), exportFolders = new Dictionary<string, string> { [group.Id] = folder },
        }, Json.Options));
        store = new SessionStore(StorePath);
        var (binding, legacy) = store.GetGroupExportBinding(group.Id);
        Assert.True(legacy);
        Assert.Equal(MeetingDraft.Notes, binding!.Drafts);
        var session = Begin(store, group);
        store.End();
        var name = session.SuggestedFileName(".md");
        var oldFile = Path.Combine(folder, name);
        var oldIndex = Path.Combine(store.SessionFolder(session.Id), "group-export-paths.json");
        const string oldMarkdown = "<!-- HuiYi meeting b2xk -->\nLegacy mixed contents";
        File.WriteAllText(oldFile, oldMarkdown);
        File.WriteAllText(oldIndex, JsonSerializer.Serialize(new Dictionary<string, string> { [folder] = name }));
        var oldIndexBefore = File.ReadAllText(oldIndex);
        Assert.True(store.TrySetGeneratedNotes(store.Snapshot(session.Id)!, Notes()));
        await store.WaitGroupExportsAsync();
        Assert.Equal(oldMarkdown, File.ReadAllText(oldFile));
        Assert.Equal(oldIndexBefore, File.ReadAllText(oldIndex));
        Assert.Contains("NOTES-123", File.ReadAllText(Path.Combine(folder, "Review_2026-08-01 (2).md")));
        Assert.Equal(2, Directory.GetFiles(folder).Length);

        store.SetGroupExportBinding(group.Id, new(folder, MeetingDraft.Transcript | MeetingDraft.Cleaned));
        var sync = store.ExportOrganizationSnapshot();
        store.ApplyOrganizationSnapshot(sync.Groups, sync.Sessions);
        Assert.Empty(Directory.GetDirectories(folder));
        var loaded = new SessionStore(StorePath);
        Assert.Equal(MeetingDraft.Transcript | MeetingDraft.Cleaned, loaded.GetGroupExportBinding(group.Id).Binding!.Drafts);
        Assert.False(loaded.GetGroupExportBinding(group.Id).Legacy);
        loaded.SetGroupExportBinding(group.Id, null);
        Assert.Null(new SessionStore(StorePath).GroupExportFolder(group.Id));
        Assert.Equal(oldMarkdown, File.ReadAllText(oldFile));
    }

    public void Dispose() => root.Delete(recursive: true);

    private static Session Meeting(string id, string title) => new()
    {
        Id = id, Title = title, StartedAt = new DateTime(2026, 8, 1, 12, 0, 0, DateTimeKind.Local),
        EndedAt = new DateTime(2026, 8, 1, 12, 15, 0, DateTimeKind.Local),
        Notes = new MeetingNotes { Final = true, Summary = "Initial notes" },
    };

    [Fact]
    public void FilenameUsesLocalDateAndSanitizedTitle()
    {
        var session = Meeting("a", "会议 8月1日 12:00");
        session.Notes!.Title = "项目:甲/乙?";
        Assert.Equal("项目甲乙_2026-08-01.md", SessionGroupExport.FileName(session));
        session.Renamed = true;
        session.Title = "用户标题...";
        Assert.Equal("用户标题_2026-08-01.md", SessionGroupExport.FileName(session));
    }

    [Fact]
    public void ReexportReplacesOwnedFileAndRenamesItWithoutTouchingOtherFiles()
    {
        var session = Meeting("a", "Plan");
        var other = Meeting("b", "Plan");
        var meeting = Directory.CreateDirectory(Path.Combine(root.FullName, session.Id)).FullName;
        var otherMeeting = Directory.CreateDirectory(Path.Combine(root.FullName, other.Id)).FullName;
        var folder = Directory.CreateDirectory(Path.Combine(root.FullName, "project")).FullName;
        var userFile = Path.Combine(folder, "Plan_2026-08-01.md");
        File.WriteAllText(userFile, "User file");

        Assert.True(SessionGroupExport.TryWrite(session, meeting, folder, SpeakerDisplayMode.Name));
        Assert.True(SessionGroupExport.TryWrite(other, otherMeeting, folder, SpeakerDisplayMode.Name));
        var ownedPath = Path.Combine(folder, "Plan_2026-08-01 (2).md");
        session.Notes!.Summary = "Revised notes";
        Assert.True(SessionGroupExport.TryWrite(session, meeting, folder, SpeakerDisplayMode.Name));
        Assert.Contains(TranscriptExport.Markdown(session), File.ReadAllText(ownedPath));
        Assert.Equal(3, Directory.GetFiles(folder).Length);

        session.Title = "New name";
        Assert.True(SessionGroupExport.TryWrite(session, meeting, folder, SpeakerDisplayMode.Name));
        Assert.False(File.Exists(ownedPath));
        Assert.Contains("Revised notes", File.ReadAllText(Path.Combine(folder, "New name_2026-08-01.md")));
        Assert.Equal("User file", File.ReadAllText(userFile));
        Assert.Contains("Initial notes", File.ReadAllText(Path.Combine(folder, "Plan_2026-08-01 (3).md")));
    }

    [Fact]
    public void TermsOnlyNotesDoNotCreateOrReplaceAnAutomaticExport()
    {
        var session = Meeting("a", "Plan");
        var meeting = Directory.CreateDirectory(Path.Combine(root.FullName, session.Id)).FullName;
        var folder = Directory.CreateDirectory(Path.Combine(root.FullName, "project")).FullName;
        var index = Path.Combine(meeting, "group-export-paths.json");
        var notes = session.Notes!;
        notes.Summary = "";
        notes.Terms.Add(new() { Name = "HuiYi", Note = "会议助手", Heard = ["会意"] });
        session.Lines.Add(new() { Src = "逐字稿正文" });

        Assert.True(SessionGroupExport.TryWrite(session, meeting, folder, SpeakerDisplayMode.Name));
        Assert.Empty(Directory.GetFiles(folder));
        Assert.False(File.Exists(index));

        notes.Summary = "Approved notes";
        Assert.True(SessionGroupExport.TryWrite(session, meeting, folder, SpeakerDisplayMode.Name));
        var path = Assert.Single(Directory.GetFiles(folder));
        var markdown = File.ReadAllText(path);
        var ownership = File.ReadAllText(index);
        Assert.Contains("Approved notes", markdown);
        Assert.DoesNotContain("人名与术语", markdown);
        Assert.DoesNotContain("会意", markdown);

        session.Title = "New name";
        notes.Summary = "";
        Assert.True(SessionGroupExport.TryWrite(session, meeting, folder, SpeakerDisplayMode.Name));
        Assert.Equal(path, Assert.Single(Directory.GetFiles(folder)));
        Assert.Equal(markdown, File.ReadAllText(path));
        Assert.Equal(ownership, File.ReadAllText(index));
    }

    [Fact]
    public void ReexportPreservesTheIndexedLegacyFileAndWritesTheNewName()
    {
        var meeting = Directory.CreateDirectory(Path.Combine(root.FullName, "a")).FullName;
        var folder = Directory.CreateDirectory(Path.Combine(root.FullName, "project")).FullName;
        var session = Meeting("a", "Plan");
        const string legacyName = "2026-08-01 Plan.md";
        const string legacyContent = "<!-- HuiYi meeting YQ== -->\n\nLegacy content";
        var legacy = Path.Combine(folder, legacyName);
        File.WriteAllText(legacy, legacyContent);
        var key = OperatingSystem.IsWindows() ? folder.ToUpperInvariant() : folder;
        File.WriteAllText(Path.Combine(meeting, "group-export-paths.json"),
            System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string> { [key] = legacyName }));

        Assert.True(SessionGroupExport.TryWrite(session, meeting, folder, SpeakerDisplayMode.Name));
        session.Notes!.Summary = "Latest notes";
        Assert.True(SessionGroupExport.TryWrite(session, meeting, folder, SpeakerDisplayMode.Name));
        Assert.Equal(legacyContent, File.ReadAllText(legacy));
        Assert.Contains("Latest notes", File.ReadAllText(Path.Combine(folder, "Plan_2026-08-01.md")));
        Assert.Equal(2, Directory.GetFiles(folder).Length);
    }

    [Fact]
    public void UserReplacementOfOwnedFileIsPreserved()
    {
        var meeting = Directory.CreateDirectory(Path.Combine(root.FullName, "a")).FullName;
        var folder = Directory.CreateDirectory(Path.Combine(root.FullName, "project")).FullName;
        var session = Meeting("a", "Plan");
        Assert.True(SessionGroupExport.TryWrite(session, meeting, folder, SpeakerDisplayMode.Name));
        var path = Path.Combine(folder, SessionGroupExport.FileName(session));
        File.WriteAllText(path, "User replacement");
        Assert.True(SessionGroupExport.TryWrite(session, meeting, folder, SpeakerDisplayMode.Name));
        Assert.Equal("User replacement", File.ReadAllText(path));
        Assert.Equal(2, Directory.GetFiles(folder).Length);
    }

    [Fact]
    public void MissingOrUnwritableFolderReturnsFailure()
    {
        var meeting = Directory.CreateDirectory(Path.Combine(root.FullName, "a")).FullName;
        var folder = Path.Combine(root.FullName, "project");
        var session = Meeting("a", "Plan");
        Assert.False(SessionGroupExport.TryWrite(session, meeting, folder, SpeakerDisplayMode.Name));
        Assert.False(Directory.Exists(folder));
        File.WriteAllText(folder, "Blocks creation of the export");
        Assert.False(SessionGroupExport.TryWrite(session, meeting, folder, SpeakerDisplayMode.Name));
        Assert.Equal("Blocks creation of the export", File.ReadAllText(folder));
    }

    [Fact]
    public void BindingStaysLocalAndSurvivesOrganizationSyncAndRestart()
    {
        var store = new SessionStore(root.FullName);
        var group = store.CreateGroup("Project");
        var folder = Path.Combine(root.FullName, "project");
        store.SetGroupExportFolder(group.Id, folder);
        var synced = store.ExportOrganizationSnapshot();
        store.ApplyOrganizationSnapshot(synced.Groups, synced.Sessions);
        var loaded = new SessionStore(root.FullName);
        Assert.Equal(folder, loaded.GroupExportFolder(group.Id));
        loaded.SetGroupExportFolder(group.Id, null);
        Assert.Null(new SessionStore(root.FullName).GroupExportFolder(group.Id));
    }
}
