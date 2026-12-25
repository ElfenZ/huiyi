using System.Net;
using System.Text;
using System.Text.Json;
using HuiYi.Sync;

namespace HuiYi.Tests;

public sealed class SyncEngineTests
{
    private sealed class InMemorySyncTransport : ISyncTransport
    {
        private readonly object gate = new();
        private readonly Dictionary<string, (byte[] Data, string ETag)> files = new(StringComparer.Ordinal);
        public int GetCount { get; private set; }
        public int PutCount { get; private set; }
        public int DeleteCount { get; private set; }
        public int InjectPreconditionFailuresOnManifestPut { get; set; }
        public Func<Task>? BeforeNextManifestPut { get; set; }
        public Func<Task>? BeforeNextSessionGet { get; set; }
        public Func<Task>? BeforeNextConditionalManifestGet { get; set; }
        public Func<string, string?> ReadManifestTag { get; set; } = tag => tag;
        public bool OmitManifestPutTag { get; set; }
        public bool LoseNextManifestPutResponse { get; set; }

        public SyncManifest ReadManifest() =>
            JsonSerializer.Deserialize<SyncManifest>(SyncCodec.Decode(RawFile("manifest.dat")!, null), Json.Options)!;

        public Session ReadMeeting(string id)
        {
            var entry = ReadManifest().Sessions[id];
            var body = SyncCodec.Decode(RawFile(entry.Path)!, null);
            Assert.Equal(entry.Sha256, SyncCodec.Sha256Hex(body));
            return JsonSerializer.Deserialize<Session>(body, Json.Options)!;
        }
        public Func<Task>? BeforeNextGlossaryGet { get; set; }
        public Func<Task>? BeforeNextOrganizationGet { get; set; }

        public byte[]? RawFile(string path)
        {
            lock (gate) return files.TryGetValue(path, out var v) ? v.Data.ToArray() : null;
        }

        public IReadOnlyCollection<string> Paths
        {
            get { lock (gate) return files.Keys.ToList(); }
        }

        public Task<SyncTestResult> TestConnectionAsync(CancellationToken ct = default) =>
            Task.FromResult(new SyncTestResult(true));

        public Task EnsureDirectoryAsync(string relativeDir, CancellationToken ct = default) =>
            Task.CompletedTask;

        public async Task<SyncBlobResult> GetAsync(string relativePath, string? ifNoneMatch = null, CancellationToken ct = default)
        {
            if (relativePath.StartsWith("sessions/", StringComparison.Ordinal) && BeforeNextSessionGet is { } hook)
            {
                BeforeNextSessionGet = null;
                await hook().WaitAsync(ct);
            }
            if (relativePath == "manifest.dat" && ifNoneMatch != null && BeforeNextConditionalManifestGet is { } conditionalHook)
            {
                BeforeNextConditionalManifestGet = null;
                await conditionalHook().WaitAsync(ct);
            }
            if (relativePath == "meta/glossary.dat" && BeforeNextGlossaryGet is { } glossaryHook)
            {
                BeforeNextGlossaryGet = null;
                await glossaryHook().WaitAsync(ct);
            }
            if (relativePath == "meta/organization.dat" && BeforeNextOrganizationGet is { } organizationHook)
            {
                BeforeNextOrganizationGet = null;
                await organizationHook().WaitAsync(ct);
            }
            lock (gate)
            {
                GetCount++;
                if (!files.TryGetValue(relativePath, out var entry))
                    return new(SyncBlobStatus.NotFound);
                if (!string.IsNullOrEmpty(ifNoneMatch) && string.Equals(ifNoneMatch, entry.ETag, StringComparison.Ordinal))
                    return new(SyncBlobStatus.NotModified, ETag: entry.ETag);
                return new(SyncBlobStatus.Ok, entry.Data.ToArray(), relativePath == "manifest.dat" ? ReadManifestTag(entry.ETag) : entry.ETag);
            }
        }

        public async Task<SyncPutResult> PutAsync(string relativePath, byte[] data, string contentType = "application/octet-stream", string? ifMatch = null, CancellationToken ct = default, string? ifNoneMatch = null)
        {
            if (relativePath == "manifest.dat" && BeforeNextManifestPut is { } hook)
            {
                BeforeNextManifestPut = null;
                await hook().WaitAsync(ct);
            }

            lock (gate)
            {
                PutCount++;
                if (relativePath == "manifest.dat" && InjectPreconditionFailuresOnManifestPut > 0)
                {
                    InjectPreconditionFailuresOnManifestPut--;
                    return new(SyncPutStatus.PreconditionFailed);
                }
                var exists = files.TryGetValue(relativePath, out var existing);
                if (ifNoneMatch == "*" && exists || ifMatch != null && (!exists || ifMatch != existing.ETag))
                {
                    return new(SyncPutStatus.PreconditionFailed);
                }
                // Simulate Nutstore's unquoted ETag format.
                var etag = Guid.NewGuid().ToString("N")[..22];
                files[relativePath] = (data.ToArray(), etag);
                if (relativePath == "manifest.dat" && LoseNextManifestPutResponse)
                {
                    LoseNextManifestPutResponse = false;
                    throw new SyncTransportException(SyncFailure.NetworkError, "Simulated loss of the PUT response");
                }
                return new(SyncPutStatus.Ok, relativePath == "manifest.dat" && OmitManifestPutTag ? null : etag);
            }
        }

        public Task DeleteAsync(string relativePath, CancellationToken ct = default)
        {
            lock (gate)
            {
                DeleteCount++;
                files.Remove(relativePath);
                return Task.CompletedTask;
            }
        }

        public void Dispose() { }
    }

    private sealed class DeviceFixture : IDisposable
    {
        public string Root { get; }
        public SessionStore Store { get; }
        public Glossary Glossary { get; }
        public List<NoteTemplate> Templates { get; set; } = [];
        public SyncSettings Settings { get; }
        public string? Password { get; set; } = "app-pass-123";
        public string? Passphrase { get; set; }
        public SyncEngine Engine { get; }

        public DeviceFixture(InMemorySyncTransport sharedRemote, bool encrypt = false, string? passphrase = null)
        {
            Root = Path.Combine(Path.GetTempPath(), "huiyi-sync-test-" + Guid.NewGuid().ToString("N")[..10]);
            Directory.CreateDirectory(Root);
            Store = new SessionStore(Path.Combine(Root, "Sessions"));
            Glossary = new Glossary(Path.Combine(Root, "glossary.json"), Store.HasGroup);
            Passphrase = passphrase;
            Settings = new SyncSettings
            {
                Enabled = true,
                ServerUrl = "https://dav.jianguoyun.com/dav/",
                RemoteFolder = "HuiYiSync",
                Username = "user@example.com",
                EncryptEnabled = encrypt,
            };
            Engine = new SyncEngine(
                () => Settings,
                Store,
                Glossary,
                () => Templates,
                next => Templates = next.ToList(),
                _ => sharedRemote,
                () => Password,
                () => Passphrase,
                Path.Combine(Root, "sync-state.json"));
        }

        public Session AddCompletedMeeting(string title, string lineText, string? translated = null)
        {
            var s = Store.Begin();
            Store.Mutate(s.Id, x =>
            {
                x.Lines.Add(new TranscriptLine { Id = "l1", T = 1.5, Speaker = "them", Src = lineText, Dst = translated, Voice = 1 });
                x.Title = title;
                x.Renamed = true;
            });
            Store.End(s.StartedAt.AddMinutes(5));
            return Store.Snapshot(s.Id)!;
        }

        public void Dispose()
        {
            Engine.Dispose();
            try { Directory.Delete(Root, true); } catch { }
        }
    }

    [Fact]
    public void SyncSettings_Validate_EnforcesRequiredFields()
    {
        var cfg = new SyncSettings { ServerUrl = "not-a-url", Username = "a@b.com" };
        Assert.Equal(SyncValidationError.InvalidServerUrl, cfg.Validate("pwd", null).Error);

        cfg.ServerUrl = "https://dav.jianguoyun.com/dav/";
        cfg.Username = "";
        Assert.Equal(SyncValidationError.MissingUsername, cfg.Validate("pwd", null).Error);

        cfg.Username = "a@b.com";
        Assert.Equal(SyncValidationError.MissingPassword, cfg.Validate("", null).Error);

        cfg.EncryptEnabled = true;
        Assert.Equal(SyncValidationError.MissingPassphrase, cfg.Validate("pwd", "").Error);

        Assert.True(cfg.Validate("pwd", "my-secret").Ok);
    }

    [Fact]
    public async Task GlossaryCorrectionHoldsOnlyItsOutdatedMeetingAndNeverReplacesCloudNotesWithNull()
    {
        using var remote = new InMemorySyncTransport();
        using var first = new DeviceFixture(remote);
        using var peer = new DeviceFixture(remote);
        var corrected = first.AddCompletedMeeting("Correction fixture", "pinelane finished.");
        first.Store.SetNotes(corrected.Id, new() { Summary = "Cloud notes remain valid", Final = true });
        Assert.True((await first.Engine.SyncNowAsync()).Ok);
        Assert.True((await peer.Engine.SyncNowAsync()).Ok);
        first.Settings.Enabled = false;
        first.Glossary.Save(new() { Text = "Pine Lane", Misheard = ["pinelane"] });
        static SessionStore.GlossaryCorrectionContext Scope(Session _) => new(new("general", null), true);
        var preview = first.Store.PreviewGlossaryCorrection(corrected.Id, first.Glossary, Scope)!;
        Assert.Equal(SessionStore.TranscriptChange.Success, first.Engine.ChangeLocalGlossaryCorrection(
            () => first.Store.ApplyGlossaryCorrection(preview, [0], first.Glossary, Scope, () => false)));
        Assert.True(first.Store.HasGlossaryCorrectionUndo(corrected.Id));
        var independent = first.AddCompletedMeeting("Other meeting", "Independent transcript");
        var withoutDrafts = first.AddCompletedMeeting("No draft fixture", "pinelane replied.");
        var withoutDraftsPreview = first.Store.PreviewGlossaryCorrection(withoutDrafts.Id, first.Glossary, Scope)!;
        Assert.Equal(SessionStore.TranscriptChange.Success, first.Engine.ChangeLocalGlossaryCorrection(
            () => first.Store.ApplyGlossaryCorrection(withoutDraftsPreview, [0], first.Glossary, Scope, () => false)));
        first.Settings.Enabled = true;
        Assert.True(first.Engine.BlocksGlossaryCorrection);
        Assert.Equal(SessionStore.TranscriptChange.SyncEnabled, first.Engine.ChangeLocalGlossaryCorrection(
            () => throw new InvalidOperationException("Sync must stop the mutation before invoking it.")));
        var held = await first.Engine.SyncNowAsync();
        Assert.True(held.Ok);
        Assert.Equal(1, held.Summary!.HeldGlossaryCorrections);
        Assert.True((await peer.Engine.SyncNowAsync()).Ok);
        Assert.Equal("pinelane finished.", peer.Store.Get(corrected.Id)!.Lines[0].Src);
        Assert.Equal("Cloud notes remain valid", peer.Store.Get(corrected.Id)!.Notes!.Summary);
        Assert.Equal("Independent transcript", peer.Store.Get(independent.Id)!.Lines[0].Src);
        Assert.Equal("Pine Lane replied.", peer.Store.Get(withoutDrafts.Id)!.Lines[0].Src);
        Assert.Null(peer.Store.Get(withoutDrafts.Id)!.Notes);
        Assert.Equal("Pine Lane finished.", first.Store.Get(corrected.Id)!.Lines[0].Src);
        Assert.True(first.Store.HasGlossaryCorrectionUndo(corrected.Id));
        Assert.True(first.Store.NotesUseOldTranscript(corrected.Id));
        Assert.True(first.Store.TrySetGeneratedNotes(first.Store.Snapshot(corrected.Id)!, new() { Summary = "Refreshed notes", Final = true }));
        var released = await first.Engine.SyncNowAsync();
        Assert.True(released.Ok);
        Assert.Equal(0, released.Summary!.HeldGlossaryCorrections);
        Assert.True((await peer.Engine.SyncNowAsync()).Ok);
        Assert.Equal("Pine Lane finished.", peer.Store.Get(corrected.Id)!.Lines[0].Src);
        Assert.Equal("Refreshed notes", peer.Store.Get(corrected.Id)!.Notes!.Summary);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public async Task GlossaryUndoMergesPeerTitleButKeepsGenuineRemoteTranscriptEdits(
        bool uploadedCorrection, bool peerEditsTranscript, bool peerRenamedBeforeUndo)
    {
        using var remote = new InMemorySyncTransport();
        using var a = new DeviceFixture(remote);
        using var b = new DeviceFixture(remote);
        const string original = "pinelane finished.";
        const string corrected = "Pine Lane finished.";
        const string translation = "Original translation";
        var id = a.AddCompletedMeeting("Before correction", original, translation).Id;
        Assert.True((await a.Engine.SyncNowAsync()).Ok);
        Assert.True((await b.Engine.SyncNowAsync()).Ok);

        a.Settings.Enabled = false;
        a.Glossary.Save(new() { Text = "Pine Lane", Misheard = ["pinelane"] });
        static SessionStore.GlossaryCorrectionContext Scope(Session _) => new(new("general", null), true);
        var preview = a.Store.PreviewGlossaryCorrection(id, a.Glossary, Scope)!;
        Assert.Equal(SessionStore.TranscriptChange.Success, a.Engine.ChangeLocalGlossaryCorrection(
            () => a.Store.ApplyGlossaryCorrection(preview, [0], a.Glossary, Scope, () => false)));
        if (uploadedCorrection)
        {
            a.Settings.Enabled = true;
            Assert.True((await a.Engine.SyncNowAsync()).Ok);
            Assert.True((await b.Engine.SyncNowAsync()).Ok);
            Assert.True(b.Store.Get(id)!.Lines[0].TranslationStale);
            if (peerRenamedBeforeUndo)
            {
                b.Store.Rename(id, "Earlier title from peer");
                Assert.True((await b.Engine.SyncNowAsync()).Ok);
                Assert.True((await a.Engine.SyncNowAsync()).Ok);
                Assert.Null(a.Store.Snapshot(id)!.LocalTranscript!.OriginalTranscriptHash);
            }
            a.Settings.Enabled = false;
        }
        Assert.Equal(uploadedCorrection ? corrected : original, remote.ReadMeeting(id).Lines[0].Src);
        Assert.Equal(SessionStore.TranscriptChange.Success, a.Engine.ChangeLocalGlossaryCorrection(
            () => a.Store.UndoGlossaryCorrection(id, () => false)));
        var reloaded = new SessionStore(Path.Combine(a.Root, "Sessions"));
        Assert.NotNull(reloaded.Get(id)!.LocalTranscript!.UndoneGlossaryTranscriptHash);
        b.Store.Rename(id, "New title from peer");
        const string peerEdit = "A new transcript from the peer";
        if (peerEditsTranscript) Assert.True(b.Store.UpdateLineText(id, "l1", peerEdit));
        Assert.True((await b.Engine.SyncNowAsync()).Ok);

        a.Settings.Enabled = true;
        if (peerRenamedBeforeUndo)
        {
            remote.LoseNextManifestPutResponse = true;
            Assert.False((await a.Engine.SyncNowAsync()).Ok);
            Assert.NotNull(a.Store.Snapshot(id)!.LocalTranscript!.UndoneGlossaryTranscriptHash);
        }
        Assert.True((await a.Engine.SyncNowAsync()).Ok);
        Assert.True((await b.Engine.SyncNowAsync()).Ok);
        foreach (var meeting in new[] { a.Store.Get(id)!, b.Store.Get(id)!, remote.ReadMeeting(id) })
        {
            Assert.Equal("New title from peer", meeting.Title);
            var line = Assert.Single(meeting.Lines);
            Assert.Equal(peerEditsTranscript ? peerEdit : original, line.Src);
            Assert.Equal(translation, line.Dst);
            if (!peerEditsTranscript)
            {
                Assert.Null(line.Fixes);
                Assert.Null(line.TranslationStale);
            }
        }
        Assert.Null(new SessionStore(Path.Combine(a.Root, "Sessions")).Get(id)!.LocalTranscript!.UndoneGlossaryTranscriptHash);
        var puts = remote.PutCount;
        Assert.True((await a.Engine.SyncNowAsync()).Ok);
        Assert.True((await b.Engine.SyncNowAsync()).Ok);
        Assert.Equal(puts, remote.PutCount);

        if (!uploadedCorrection || peerEditsTranscript) return;
        // A later deliberate edit back to the same words is no longer an old revision.
        Assert.True(b.Store.UpdateLineText(id, "l1", corrected));
        Assert.True((await b.Engine.SyncNowAsync()).Ok);
        Assert.True((await a.Engine.SyncNowAsync()).Ok);
        Assert.Equal(corrected, a.Store.Get(id)!.Lines[0].Src);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task GlossaryUndoPreservesBothDevicesStarsAndNewerDraftsWithoutMakingOldTextCurrent(
        bool uploadedCorrection, bool peerNotesAreNewer)
    {
        using var remote = new InMemorySyncTransport();
        using var a = new DeviceFixture(remote);
        using var b = new DeviceFixture(remote);
        const string original = "pinelane finished.";
        const string corrected = "Pine Lane finished.";
        var id = a.AddCompletedMeeting("Draft sync fixture", original).Id;
        a.Store.Mutate(id, s => s.Lines.Add(new() { Id = "l2", T = 20, Src = "Next item" }));
        a.Store.Flush();
        Assert.True((await a.Engine.SyncNowAsync()).Ok);
        Assert.True((await b.Engine.SyncNowAsync()).Ok);

        a.Settings.Enabled = false;
        a.Glossary.Save(new() { Text = "Pine Lane", Misheard = ["pinelane"] });
        static SessionStore.GlossaryCorrectionContext Scope(Session _) => new(new("general", null), true);
        var preview = a.Store.PreviewGlossaryCorrection(id, a.Glossary, Scope)!;
        Assert.Equal(SessionStore.TranscriptChange.Success, a.Engine.ChangeLocalGlossaryCorrection(
            () => a.Store.ApplyGlossaryCorrection(preview, [0], a.Glossary, Scope, () => false)));
        if (uploadedCorrection)
        {
            a.Settings.Enabled = true;
            Assert.True((await a.Engine.SyncNowAsync()).Ok);
            Assert.True((await b.Engine.SyncNowAsync()).Ok);
            Assert.Equal(corrected, b.Store.Get(id)!.Lines[0].Src);
            if (!peerNotesAreNewer)
            {
                b.Store.Rename(id, "Peer title before undo");
                Assert.True((await b.Engine.SyncNowAsync()).Ok);
                Assert.True((await a.Engine.SyncNowAsync()).Ok);
                Assert.Null(a.Store.Snapshot(id)!.LocalTranscript!.OriginalTranscriptHash);
            }
            a.Settings.Enabled = false;
        }
        Assert.Equal(SessionStore.TranscriptChange.Success, a.Engine.ChangeLocalGlossaryCorrection(
            () => a.Store.UndoGlossaryCorrection(id, () => false)));
        Assert.True(a.Store.ToggleLineStar(id, "l2"));
        Assert.True(b.Store.ToggleLineStar(id, "l1"));
        b.Store.SetUserNotes(id, "Peer scratchpad stays with the meeting");

        var when = new DateTime(2026, 12, 23, 3, 0, 0, DateTimeKind.Utc);
        var onA = a.Store.Snapshot(id)!;
        var onB = b.Store.Snapshot(id)!;
        Assert.True(a.Store.TrySetGeneratedNotes(onA, new() { Summary = "A notes", Final = true, Covered = 2,
            UpdatedAt = peerNotesAreNewer ? when : when.AddMinutes(1) }));
        Assert.True(b.Store.TrySetGeneratedNotes(onB, new() { Summary = "B notes", Final = true, Covered = 2,
            UpdatedAt = peerNotesAreNewer ? when.AddMinutes(1) : when }));
        Assert.True(a.Store.TrySetGeneratedCleanup(onA, Cleaned("A clean copy", when)));
        Assert.True(b.Store.TrySetGeneratedCleanup(onB, Cleaned("B clean copy", when.AddMinutes(1))));
        onA = a.Store.Snapshot(id)!;
        onB = b.Store.Snapshot(id)!;
        var beforeA = JsonSerializer.Serialize(onA, Json.Options);
        var beforeB = JsonSerializer.Serialize(onB, Json.Options);
        _ = SyncEngine.MergeSessions(onA, onB, preferLocal: false);
        Assert.Equal(beforeA, JsonSerializer.Serialize(onA, Json.Options));
        Assert.Equal(beforeB, JsonSerializer.Serialize(onB, Json.Options));
        Assert.True((await b.Engine.SyncNowAsync()).Ok);
        a.Settings.Enabled = true;
        Assert.True((await a.Engine.SyncNowAsync()).Ok);
        Assert.True((await b.Engine.SyncNowAsync()).Ok);

        foreach (var device in new[] { a, b })
        {
            var saved = new SessionStore(Path.Combine(device.Root, "Sessions")).Get(id)!;
            Assert.Equal(original, saved.Lines[0].Src);
            Assert.All(saved.Lines, line => Assert.True(line.Starred));
            Assert.Equal("Peer scratchpad stays with the meeting", saved.UserNotes);
            Assert.Equal(peerNotesAreNewer ? "B notes" : "A notes", saved.Notes!.Summary);
            Assert.Equal("B clean copy", Assert.Single(saved.Cleaned!.Paragraphs).Text);
            Assert.Equal(!uploadedCorrection || !peerNotesAreNewer, TranscriptExport.IsAvailable(saved, MeetingDraft.Notes));
            Assert.Equal(!uploadedCorrection, TranscriptExport.IsAvailable(saved, MeetingDraft.Cleaned));
        }
        Assert.Null(a.Store.Snapshot(id)!.LocalTranscript!.UndoneGlossaryTranscriptHash);
        if (uploadedCorrection && peerNotesAreNewer)
        {
            // A device without either local history still reads the draft provenance on first pull.
            using var newDevice = new DeviceFixture(remote);
            Assert.True((await newDevice.Engine.SyncNowAsync()).Ok);
            var received = newDevice.Store.Snapshot(id)!;
            Assert.Equal("B notes", received.Notes!.Summary);
            Assert.Equal("B clean copy", Assert.Single(received.Cleaned!.Paragraphs).Text);
            Assert.False(TranscriptExport.IsAvailable(received, MeetingDraft.Notes));
            Assert.False(TranscriptExport.IsAvailable(received, MeetingDraft.Cleaned));
        }
        var puts = remote.PutCount;
        var previousPath = remote.ReadManifest().Sessions[id].Path;
        foreach (var device in new[] { a, b, a })
        {
            var idle = await device.Engine.SyncNowAsync();
            Assert.True(idle.Ok);
            Assert.False(idle.Summary!.AnyChanges);
            Assert.Equal(0, idle.Summary.HeldGlossaryCorrections);
        }
        Assert.Equal(puts, remote.PutCount);
        Assert.Equal(previousPath, remote.ReadManifest().Sessions[id].Path);

        var restored = b.Store.Snapshot(id)!;
        Assert.True(b.Store.TrySetGeneratedNotes(restored, new() { Summary = "B regenerated notes", Final = true, Covered = 2,
            UpdatedAt = when.AddMinutes(2) }));
        Assert.True(b.Store.TrySetGeneratedCleanup(restored, Cleaned("B regenerated clean copy", when.AddMinutes(2))));
        Assert.True((await b.Engine.SyncNowAsync()).Ok);
        Assert.True((await a.Engine.SyncNowAsync()).Ok);
        var regenerated = a.Store.Snapshot(id)!;
        Assert.True(TranscriptExport.IsAvailable(regenerated, MeetingDraft.Notes));
        Assert.True(TranscriptExport.IsAvailable(regenerated, MeetingDraft.Cleaned));
        Assert.Equal("B regenerated notes", regenerated.Notes!.Summary);
        Assert.Equal("B regenerated clean copy", Assert.Single(regenerated.Cleaned!.Paragraphs).Text);

        static CleanTranscript Cleaned(string text, DateTime updatedAt) => new()
        {
            Covered = 2, UpdatedAt = updatedAt, Paragraphs = [new() { Lines = ["l1", "l2"], Text = text }],
        };
    }

    [Fact]
    public async Task DeletingTheLastLineDoesNotCloudDeleteTheMeeting()
    {
        var remote = new InMemorySyncTransport();
        using var editor = new DeviceFixture(remote);
        using var peer = new DeviceFixture(remote);
        var meeting = editor.AddCompletedMeeting("Keep meeting", "Only one line");
        editor.Store.SetNotes(meeting.Id, new() { Summary = "Reviewable notes" });
        Assert.True((await editor.Engine.SyncNowAsync()).Ok);
        Assert.True((await peer.Engine.SyncNowAsync()).Ok);

        Assert.True(editor.Store.DeleteLine(meeting.Id, "l1"));
        Assert.True((await editor.Engine.SyncNowAsync()).Ok);
        Assert.False(remote.ReadManifest().Sessions[meeting.Id].Deleted);
        Assert.True((await peer.Engine.SyncNowAsync()).Ok);
        var saved = peer.Store.Snapshot(meeting.Id)!;
        Assert.Empty(saved.Lines);
        Assert.Equal("Reviewable notes", saved.Notes!.Summary);
        Assert.True(peer.Store.NotesUseOldTranscript(meeting.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReviewedDraftsTravelTogetherAcrossAnOrdinaryPullOrConcurrentMerge(bool peerRegenerated)
    {
        var remote = new InMemorySyncTransport();
        using var editor = new DeviceFixture(remote);
        using var peer = new DeviceFixture(remote);
        const string raw = "林层将交付。";
        var meeting = editor.AddCompletedMeeting("Draft revision fixture", raw, "translation");
        CleanTranscript Clean(string text, DateTime updated) => new()
        {
            Covered = 1, UpdatedAt = updated,
            Paragraphs = [new() { Lines = ["l1"], Text = text, SourceLines = [new("l1", raw, raw, null)] }],
        };
        Assert.True(editor.Store.TrySetGeneratedCleanup(meeting, Clean(raw, DateTime.UtcNow)));
        Assert.True((await editor.Engine.SyncNowAsync()).Ok);
        Assert.True((await peer.Engine.SyncNowAsync()).Ok);

        var preview = editor.Store.PreviewDraftCorrection(meeting.Id, new(MeetingDraft.Cleaned, raw, 0, 2, ParagraphIndex: 0))!;
        Assert.NotNull(preview.DefaultCandidate);
        Assert.Equal(SessionStore.TranscriptChange.Success, editor.Store.ApplyDraftCorrection(preview, "林岑", preview.DefaultCandidate!.Id));
        if (peerRegenerated)
        {
            var oldSource = peer.Store.Snapshot(meeting.Id)!;
            Assert.True(peer.Store.TrySetGeneratedCleanup(oldSource, Clean("林层，稍后交付。", DateTime.UtcNow.AddDays(3))));
            Assert.True((await peer.Engine.SyncNowAsync()).Ok);
        }
        Assert.True((await editor.Engine.SyncNowAsync()).Ok);
        var pull = await peer.Engine.SyncNowAsync();
        Assert.True(pull.Ok);
        Assert.Equal(1, pull.Summary!.DownloadedSessions);

        var saved = new SessionStore(Path.Combine(peer.Root, "Sessions")).Snapshot(meeting.Id)!;
        Assert.Equal("林岑将交付。", saved.Lines[0].Src);
        Assert.Equal("林岑将交付。", Assert.Single(saved.Cleaned!.Paragraphs).Text);
        Assert.Equal(editor.Store.Get(meeting.Id)!.DraftReview!.Revision, saved.DraftReview!.Revision);
        if (peerRegenerated)
            Assert.Equal("林层，稍后交付。", Assert.Single(saved.DraftConflicts!).Cleaned!.Paragraphs[0].Text);
        else
            Assert.Null(saved.DraftConflicts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WholeMeetingAndPositionalCorrectionsBothSurviveMergeAndDirectPull(bool wholeMeetingUploadsFirst)
    {
        var remote = new InMemorySyncTransport();
        using var wholeMeeting = new DeviceFixture(remote);
        using var positional = new DeviceFixture(remote);
        const string original = "许原负责，错词交付，错词确认；钱旧复核。";
        var meeting = wholeMeeting.AddCompletedMeeting("Parallel corrections", original, "existing translation");
        var id = meeting.Id;
        Assert.True(wholeMeeting.Store.TrySetGeneratedCleanup(meeting, new()
        {
            Covered = 1, UpdatedAt = DateTime.UtcNow,
            Paragraphs = [new() { Lines = ["l1"], Text = original, SourceLines = [new("l1", original, original, null)] }],
        }));
        CorrectAt(wholeMeeting.Store, "许原", "许正");
        Assert.True((await wholeMeeting.Engine.SyncNowAsync()).Ok);
        Assert.True((await positional.Engine.SyncNowAsync()).Ok);
        var common = wholeMeeting.Store.Snapshot(id)!.DraftReview!.Revision;
        Assert.Equal(common, positional.Store.Snapshot(id)!.DraftReview!.Revision);

        Assert.Equal(2, wholeMeeting.Store.CorrectMeeting(id, "错词", "正词"));
        CorrectAt(positional.Store, "钱旧", "钱新");
        var wholeRevision = wholeMeeting.Store.Snapshot(id)!.DraftReview!;
        var positionalRevision = positional.Store.Snapshot(id)!.DraftReview!;
        Assert.NotEqual(wholeRevision.Revision, positionalRevision.Revision);
        Assert.Equal(common, wholeRevision.Ancestors.Last());
        Assert.Equal(common, positionalRevision.Ancestors.Last());

        var first = wholeMeetingUploadsFirst ? wholeMeeting : positional;
        var second = wholeMeetingUploadsFirst ? positional : wholeMeeting;
        Assert.True((await first.Engine.SyncNowAsync()).Ok);
        var merged = await second.Engine.SyncNowAsync();
        Assert.True(merged.Ok);
        Assert.Equal(0, merged.Summary!.DownloadedSessions);
        CheckBothBranches(second);
        var pulled = await first.Engine.SyncNowAsync();
        Assert.True(pulled.Ok);
        Assert.Equal(1, pulled.Summary!.DownloadedSessions);
        CheckBothBranches(first);

        void CorrectAt(SessionStore store, string from, string to)
        {
            var paragraph = store.Snapshot(id)!.Cleaned!.Paragraphs[0];
            var preview = store.PreviewDraftCorrection(id, new(MeetingDraft.Cleaned, paragraph.Text,
                paragraph.Text.IndexOf(from, StringComparison.Ordinal), from.Length, ParagraphIndex: 0))!;
            Assert.NotNull(preview.DefaultCandidate);
            Assert.Equal(SessionStore.TranscriptChange.Success, store.ApplyDraftCorrection(preview, to, preview.DefaultCandidate!.Id));
        }

        void CheckBothBranches(DeviceFixture device)
        {
            var saved = new SessionStore(Path.Combine(device.Root, "Sessions")).Snapshot(id)!;
            var conflict = Assert.Single(saved.DraftConflicts!);
            var byRevision = new Dictionary<Guid, (TranscriptLine Line, CleanTranscript Cleaned)>
            {
                [saved.DraftReview!.Revision] = (Assert.Single(saved.Lines), saved.Cleaned!),
                [conflict.Revision!.Value] = (Assert.Single(conflict.Lines), conflict.Cleaned!),
            };
            var whole = byRevision[wholeRevision.Revision];
            Assert.Equal("许正负责，正词交付，正词确认；钱旧复核。", whole.Line.Src);
            Assert.Equal("许正负责，错词交付，错词确认；钱旧复核。", Assert.Single(whole.Cleaned.Paragraphs).Text);
            Assert.Equal(original, whole.Line.OriginalSource);
            Assert.Equal("existing translation", whole.Line.Dst);
            Assert.True(whole.Line.TranslationStale);
            var position = byRevision[positionalRevision.Revision];
            Assert.Equal("许正负责，错词交付，错词确认；钱新复核。", position.Line.Src);
            Assert.Equal(position.Line.Src, Assert.Single(position.Cleaned.Paragraphs).Text);
        }
    }

    [Fact]
    public async Task MovingBackToGlobalSurvivesTheOriginalIdsDeletionAcrossSyncs()
    {
        var remote = new InMemorySyncTransport();
        using var first = new DeviceFixture(remote);
        using var second = new DeviceFixture(remote);
        var project = first.Store.CreateGroup("Synthetic round trip");
        var original = new GlossaryTerm { Text = "Round trip", Misheard = ["roundtrip"], Note = "Original note" };
        Assert.Equal(GlossaryWriteResult.Saved, first.Glossary.SaveIn(null, original));
        Assert.True((await first.Engine.SyncNowAsync()).Ok);
        Assert.True((await second.Engine.SyncNowAsync()).Ok);
        Assert.Equal(original.Id, Assert.Single(second.Glossary.Terms).Id);

        Assert.Equal((GlossaryWriteResult.Saved, original.Id), first.Glossary.MoveTerm(original.Id, null, project.Id));
        Assert.True((await first.Engine.SyncNowAsync()).Ok);
        Assert.True((await second.Engine.SyncNowAsync()).Ok);
        Assert.Empty(first.Glossary.Terms);
        Assert.Empty(second.Glossary.Terms);
        var projectTerm = Assert.Single(first.Glossary.TermsIn(project.Id));
        Assert.Equal(original.Id, projectTerm.Id);

        var (result, targetId) = first.Glossary.MoveTerm(projectTerm.Id, project.Id, null);
        Assert.Equal(GlossaryWriteResult.Saved, result);
        for (var i = 0; i < 2; i++)
        {
            Assert.True((await first.Engine.SyncNowAsync()).Ok);
            Assert.True((await second.Engine.SyncNowAsync()).Ok);
        }
        var restored = Assert.Single(first.Glossary.Terms);
        Assert.NotEqual(original.Id, restored.Id);
        Assert.Equal(targetId, restored.Id);
        Assert.Equal((restored.Id, original.Text, original.Note),
            Assert.Single(second.Glossary.Terms.Select(t => (t.Id, t.Text, t.Note))));
        Assert.Equal(original.Misheard, Assert.Single(second.Glossary.Terms).Misheard);
        Assert.Empty(first.Glossary.TermsIn(project.Id));
        var payload = System.Text.Json.JsonSerializer.Deserialize<SyncGlossaryPayload>(
            SyncCodec.Decode(remote.RawFile("meta/glossary.dat")!, null), Json.Options)!;
        Assert.Contains(original.Id, payload.DeletedIds.Keys);
        Assert.Equal(restored.Id, Assert.Single(payload.Terms).Id);
    }

    [Fact]
    public async Task MoveToProjectDuringRemoteReadDoesNotRestoreOrUploadProjectTerms()
    {
        var remote = new InMemorySyncTransport();
        using var first = new DeviceFixture(remote);
        using var second = new DeviceFixture(remote);
        var project = first.Store.CreateGroup("Synthetic project");
        var term = new GlossaryTerm { Text = "Moving term" };
        var projectTerm = new GlossaryTerm { Text = term.Text, Note = "Project-only note" };
        Assert.Equal(GlossaryWriteResult.Saved, first.Glossary.SaveIn(null, term));
        Assert.Equal(GlossaryWriteResult.Saved, first.Glossary.SaveIn(project.Id, projectTerm));
        Assert.True((await first.Engine.SyncNowAsync()).Ok);
        Assert.True((await second.Engine.SyncNowAsync()).Ok);
        Assert.Equal(term.Id, Assert.Single(second.Glossary.Terms).Id);
        second.Glossary.Save(new() { Text = "Remote addition" });
        Assert.True((await second.Engine.SyncNowAsync()).Ok);

        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        remote.BeforeNextGlossaryGet = () => { waiting.SetResult(); return resume.Task; };
        var syncing = first.Engine.SyncNowAsync();
        try
        {
            await waiting.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal((GlossaryWriteResult.Saved, projectTerm.Id), first.Glossary.MoveTerm(term.Id, null, project.Id, confirmedTarget: projectTerm));
        }
        finally { resume.TrySetResult(); }
        Assert.True((await syncing).Ok);
        Assert.True((await second.Engine.SyncNowAsync()).Ok);
        Assert.True((await first.Engine.SyncNowAsync()).Ok);
        Assert.All(new[] { first, second }, device => Assert.Equal("Remote addition", Assert.Single(device.Glossary.Terms).Text));
        Assert.Equal(projectTerm.Id, Assert.Single(first.Glossary.TermsIn(project.Id)).Id);
        Assert.Empty(second.Glossary.TermsIn(project.Id));
        var payload = System.Text.Json.JsonSerializer.Deserialize<SyncGlossaryPayload>(
            SyncCodec.Decode(remote.RawFile("meta/glossary.dat")!, null), Json.Options)!;
        Assert.Contains(term.Id, payload.DeletedIds.Keys);
        Assert.Equal("Remote addition", Assert.Single(payload.Terms).Text);
    }

    [Fact]
    public async Task LegacyRenameDoesNotRestoreAnArchivedGroupButExplicitFalseDoes()
    {
        using var remote = new InMemorySyncTransport();
        using var first = new DeviceFixture(remote);
        using var second = new DeviceFixture(remote);
        var group = first.Store.CreateGroup("Original");
        first.Store.SetGroupArchived(group.Id, true);
        Assert.True((await first.Engine.SyncNowAsync()).Ok);

        var manifest = remote.ReadManifest();
        var legacyBytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            groups = new[] { new { id = group.Id, name = "Legacy rename" } },
            sessions = new Dictionary<string, SyncOrganizationEntry>(),
            deletedGroupIds = new Dictionary<string, DateTime>(),
        });
        var organization = manifest.Organization!;
        organization.Sha256 = SyncCodec.Sha256Hex(legacyBytes);
        await remote.PutAsync(organization.Path, SyncCodec.Encode(legacyBytes, null));
        await remote.PutAsync("manifest.dat", SyncCodec.Encode(JsonSerializer.SerializeToUtf8Bytes(manifest, Json.Options), null));

        Assert.True((await first.Engine.SyncNowAsync()).Ok);
        Assert.Equal("Legacy rename", Assert.Single(first.Store.Groups).Name);
        Assert.True(Assert.Single(first.Store.Groups).Archived);
        Assert.True((await second.Engine.SyncNowAsync()).Ok);
        Assert.True(Assert.Single(second.Store.Groups).Archived);
        second.Store.SetGroupArchived(group.Id, false);
        Assert.True((await second.Engine.SyncNowAsync()).Ok);
        using var restored = JsonDocument.Parse(SyncCodec.Decode(remote.RawFile(remote.ReadManifest().Organization!.Path)!, null));
        Assert.False(restored.RootElement.GetProperty("groups")[0].GetProperty("archived").GetBoolean());
        Assert.True((await first.Engine.SyncNowAsync()).Ok);
        Assert.True(first.Store.HasActiveGroup(group.Id));
    }

    [Fact]
    public async Task LocalGroupArchiveDuringOrganizationReadSurvivesStaleSyncSnapshot()
    {
        using var remote = new InMemorySyncTransport();
        using var first = new DeviceFixture(remote);
        using var second = new DeviceFixture(remote);
        var meeting = first.AddCompletedMeeting("Grouped meeting", "sample transcript");
        var group = first.Store.CreateGroup("Original", meeting.Id);
        Assert.True((await first.Engine.SyncNowAsync()).Ok);
        Assert.True((await second.Engine.SyncNowAsync()).Ok);
        second.Store.RenameGroup(group.Id, "Peer rename");
        Assert.True((await second.Engine.SyncNowAsync()).Ok);

        var readEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        remote.BeforeNextOrganizationGet = () => { readEntered.SetResult(); return release.Task; };
        var syncing = first.Engine.SyncNowAsync();
        try
        {
            await readEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            first.Store.SetGroupArchived(group.Id, true);
        }
        finally { release.TrySetResult(); }
        Assert.True((await syncing).Ok);
        Assert.Equal("Peer rename", Assert.Single(first.Store.Groups).Name);
        Assert.True(first.Store.IsArchived(meeting.Id));
        Assert.True(first.Store.IsMeetingGroupArchived(meeting.Id));
        Assert.True((await second.Engine.SyncNowAsync()).Ok);
        Assert.True(second.Store.IsArchived(meeting.Id));
        Assert.True(second.Store.IsMeetingGroupArchived(meeting.Id));
    }

    [Fact]
    public async Task GroupArchiveSyncIncludesEmptyGroupsAndWaitsForTheLocalLiveMeeting()
    {
        using var remote = new InMemorySyncTransport();
        using var first = new DeviceFixture(remote);
        using var second = new DeviceFixture(remote);
        var record = first.AddCompletedMeeting("Group fixture", "synthetic transcript");
        var group = first.Store.CreateGroup("Shared group", record.Id);
        var empty = first.Store.CreateGroup("Empty group");
        Assert.True((await first.Engine.SyncNowAsync()).Ok);
        Assert.True((await second.Engine.SyncNowAsync()).Ok);

        first.Store.SetGroupArchived(group.Id, true);
        first.Store.SetGroupArchived(empty.Id, true);
        second.Store.RenameGroup(group.Id, "Renamed remotely");
        Assert.True((await second.Engine.SyncNowAsync()).Ok);
        second.Store.Resume(record.Id);
        Assert.True((await first.Engine.SyncNowAsync()).Ok);
        Assert.True(first.Store.IsMeetingGroupArchived(record.Id));
        Assert.Equal("Renamed remotely", first.Store.Groups.Single(g => g.Id == group.Id).Name);
        Assert.False((await second.Engine.SyncNowAsync()).Ok);
        Assert.Equal(record.Id, second.Store.LiveId);
        Assert.True(second.Store.HasActiveGroup(group.Id));
        Assert.False(second.Store.IsArchived(record.Id));

        second.Store.End(record.EndedAt);
        Assert.True((await second.Engine.SyncNowAsync()).Ok);
        Assert.True(second.Store.IsMeetingGroupArchived(record.Id));
        Assert.True(second.Store.IsArchived(record.Id));
        Assert.True(second.Store.Groups.Single(g => g.Id == empty.Id).Archived);

        second.Store.SetGroupArchived(group.Id, false);
        var unrelated = first.Store.CreateGroup("Unrelated group");
        Assert.True((await first.Engine.SyncNowAsync()).Ok);
        Assert.True((await second.Engine.SyncNowAsync()).Ok);
        Assert.True(second.Store.HasGroup(unrelated.Id));
        Assert.True((await first.Engine.SyncNowAsync()).Ok);
        Assert.True(first.Store.HasActiveGroup(group.Id));
        Assert.True(first.Store.IsArchived(record.Id));
        Assert.False(first.Store.HasActiveGroup(empty.Id));
    }

    [Fact]
    public async Task TwoDevices_SyncMeetingsDeletionMetadataAndSkipLiveSession()
    {
        var remote = new InMemorySyncTransport();
        using var win = new DeviceFixture(remote);
        using var android = new DeviceFixture(remote);

        // Windows creates 2 completed meetings + 1 live meeting (must NOT sync while live).
        var m1 = win.AddCompletedMeeting("项目周会", "今天讨论同步方案", "Discussing sync design today");
        var m2 = win.AddCompletedMeeting("临时沟通", "确认发布时间");
        var live = win.Store.Begin();
        win.Store.Mutate(live.Id, s => s.Lines.Add(new TranscriptLine { Id = "live1", T = 1, Src = "正在录音中" }));

        win.Glossary.Save(new GlossaryTerm { Id = "t-win", Text = "会译", Misheard = ["会议"], Translations = new() { ["en"] = "HuiYi" } });
        win.Templates.Add(new NoteTemplate { Id = "tpl-win", Name = "研发评审", Focus = "关注风险" });
        var grpWin = win.Store.CreateGroup("核心项目", m1.Id);

        var r1 = await win.Engine.SyncNowAsync();
        Assert.True(r1.Ok);
        Assert.Equal(2, r1.Summary!.UploadedSessions);

        // Android syncs -> receives the 2 completed meetings (not live), glossary, template, and group.
        var r2 = await android.Engine.SyncNowAsync();
        Assert.True(r2.Ok);
        Assert.Equal(2, r2.Summary!.DownloadedSessions);
        Assert.NotNull(android.Store.Get(m1.Id));
        Assert.NotNull(android.Store.Get(m2.Id));
        Assert.Null(android.Store.Get(live.Id));
        Assert.Equal(grpWin.Id, android.Store.GroupOf(m1.Id));
        Assert.Contains(android.Glossary.Terms, t => t.Id == "t-win" && t.Text == "会译");
        Assert.Contains(android.Templates, t => t.Id == "tpl-win");

        // Second sync with no changes hits 304 fast path (0 PUTs).
        var putsBefore = remote.PutCount;
        var rIdle = await android.Engine.SyncNowAsync();
        Assert.True(rIdle.Ok);
        Assert.True(rIdle.Summary!.SkippedNotModified);
        Assert.Equal(putsBefore, remote.PutCount);

        // Android edits m1, deletes m2, adds its own glossary term & template; Windows also adds its own term.
        android.Store.SetVoiceName(m1.Id, 1, "陈毫");
        android.Store.Delete(m2.Id);
        android.Glossary.Save(new GlossaryTerm { Id = "t-and", Text = "坚果云", Misheard = ["建国云"] });
        android.Templates.Add(new NoteTemplate { Id = "tpl-and", Name = "手机速记", Focus = "精简要点" });
        win.Glossary.Save(new GlossaryTerm { Id = "t-win2", Text = "Whisper", Misheard = ["维斯帕"] });

        var r3 = await android.Engine.SyncNowAsync();
        Assert.True(r3.Ok);
        Assert.Equal(1, r3.Summary!.UploadedSessions);
        Assert.Equal(1, r3.Summary!.DeletedSessions);

        // Windows syncs -> m1 gets voice name, m2 is deleted, and BOTH devices' glossary terms & templates survive!
        var r4 = await win.Engine.SyncNowAsync();
        Assert.True(r4.Ok);
        Assert.Null(win.Store.Get(m2.Id));
        Assert.Equal("陈毫", win.Store.Get(m1.Id)!.VoiceNames!["1"]);
        Assert.Contains(win.Glossary.Terms, t => t.Text == "会译");
        Assert.Contains(win.Glossary.Terms, t => t.Text == "坚果云");
        Assert.Contains(win.Glossary.Terms, t => t.Text == "Whisper");
        Assert.Contains(win.Templates, t => t.Id == "tpl-win");
        Assert.Contains(win.Templates, t => t.Id == "tpl-and");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DownloadKeepsEditsCommittedWhileTheRemoteSessionIsInFlight(bool renameDuringPull)
    {
        var transport = new InMemorySyncTransport();
        using var local = new DeviceFixture(transport);
        using var remote = new DeviceFixture(transport);
        var id = local.AddCompletedMeeting("Before download", "Synthetic transcript").Id;
        local.Store.SetNotes(id, new() { Todos = [new() { Text = "Local" }, new() { Text = "Remote" }, new() { Text = "Removed" }] });
        Assert.True(local.Store.TrySetTodoCenterInclusion(id, true));
        Assert.True((await local.Engine.SyncNowAsync()).Ok);
        Assert.True((await remote.Engine.SyncNowAsync()).Ok);

        remote.Store.Rename(id, "Remote title");
        remote.Store.SetNotes(id, new() { Summary = "Remote summary", Todos = [new() { Text = "Local" }, new() { Text = "Remote", Done = true }] });
        Assert.True((await remote.Engine.SyncNowAsync()).Ok);
        var downloading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        transport.BeforeNextSessionGet = () => { downloading.SetResult(); return release.Task; };
        var pull = local.Engine.SyncNowAsync();
        try
        {
            await downloading.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, local.Store.UpdateIncludedTodos([
                new(id, TodoCenter.ItemKey("Local", null, null)), new(id, TodoCenter.ItemKey("Removed", null, null))], done: true).Updated);
            Assert.True(local.Store.TrySetTodoCenterInclusion(id, false));
            if (renameDuringPull) local.Store.Rename(id, "Local title during download");
        }
        finally { release.SetResult(); }
        Assert.True((await pull).Ok);

        var saved = new SessionStore(Path.Combine(local.Root, "Sessions")).Get(id)!;
        Assert.False(saved.IncludeInTodoCenter);
        Assert.Equal(renameDuringPull ? "Local title during download" : "Remote title", saved.Title);
        Assert.Equal("Remote summary", saved.Notes!.Summary);
        Assert.Equal(new[] { "Local", "Remote" }, saved.Notes.Todos.Select(item => item.Text));
        Assert.All(saved.Notes.Todos, todo => Assert.True(todo.Done));
        var published = transport.ReadMeeting(id);
        Assert.False(published.IncludeInTodoCenter);
        Assert.Equal(saved.Title, published.Title);
        Assert.True((await remote.Engine.SyncNowAsync()).Ok);
        Assert.False(remote.Store.Get(id)!.IncludeInTodoCenter);
        Assert.All(remote.Store.Get(id)!.Notes!.Todos, todo => Assert.True(todo.Done));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RenameAndReopenSurviveConcurrentSyncInBothOrders(bool renameFirst)
    {
        var transport = new InMemorySyncTransport();
        using var rename = new DeviceFixture(transport);
        using var reopen = new DeviceFixture(transport);
        var id = rename.AddCompletedMeeting("Already named", "Synthetic transcript").Id;
        rename.Store.SetNotes(id, new() { Summary = "Synthetic notes", Todos = [new() { Text = "Send notes", Done = true }] });
        Assert.True((await rename.Engine.SyncNowAsync()).Ok);
        Assert.True((await reopen.Engine.SyncNowAsync()).Ok);
        rename.Store.Rename(id, "Revised meeting name");
        Assert.True(reopen.Store.SetTodoDone(id, "Send notes", null, null, false));
        var first = renameFirst ? rename : reopen;
        var second = renameFirst ? reopen : rename;
        Assert.True((await first.Engine.SyncNowAsync()).Ok);
        Assert.True((await second.Engine.SyncNowAsync()).Ok);
        Assert.True((await first.Engine.SyncNowAsync()).Ok);
        foreach (var device in new[] { rename, reopen })
        {
            var meeting = device.Store.Get(id)!;
            Assert.Equal("Revised meeting name", meeting.Title);
            Assert.NotEqual(true, meeting.Notes!.Todos.Single().Done);
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task UndoAfterRegeneratingLegacyNotesSurvivesRenameInBothSyncOrders(bool renameFirst, bool fromCenter)
    {
        var transport = new InMemorySyncTransport();
        using var rename = new DeviceFixture(transport);
        using var reopen = new DeviceFixture(transport);
        var id = rename.AddCompletedMeeting("Original title", "Synthetic transcript").Id;
        const string text = "Send notes";
        rename.Store.SetNotes(id, new() { Todos = [new() { Text = text, Done = true }] });
        Assert.True(rename.Store.TrySetTodoCenterInclusion(id, true));
        Assert.True((await rename.Engine.SyncNowAsync()).Ok);
        Assert.True((await reopen.Engine.SyncNowAsync()).Ok);
        var before = reopen.Store.Snapshot(id)!;
        Assert.Null(before.TodoCompletionEdits);
        Assert.True(before.Notes!.Todos.Single().Done);

        Assert.True(reopen.Store.TrySetGeneratedNotes(before,
            new() { Summary = "Regenerated", UpdatedAt = DateTime.UtcNow, Todos = [new() { Text = text }] }));
        Assert.Null(reopen.Store.Get(id)!.Notes!.Todos.Single().Done);
        var key = TodoCenter.ItemKey(text, null, null);
        void Undo()
        {
            if (fromCenter) Assert.Empty(reopen.Store.UpdateIncludedTodos([new(id, key)], done: false).Failed);
            else Assert.True(reopen.Store.SetTodoDone(id, text, null, null, done: false));
        }
        Undo();
        var version = reopen.Store.MeetingEditVersion;
        Undo();
        Assert.Equal(version, reopen.Store.MeetingEditVersion);
        rename.Store.Rename(id, "Revised title");

        var first = renameFirst ? rename : reopen;
        var second = renameFirst ? reopen : rename;
        Assert.True((await first.Engine.SyncNowAsync()).Ok);
        Assert.True((await second.Engine.SyncNowAsync()).Ok);
        Assert.True((await first.Engine.SyncNowAsync()).Ok);
        foreach (var meeting in new[] { rename.Store.Get(id)!, reopen.Store.Get(id)!, transport.ReadMeeting(id) })
        {
            Assert.Equal("Revised title", meeting.Title);
            Assert.Equal("Regenerated", meeting.Notes!.Summary);
            Assert.Null(meeting.Notes.Todos.Single().Done);
            Assert.False(meeting.TodoCompletionEdits![key].Done);
        }
    }

    [Fact]
    public async Task ConcurrentSessionEdits_MergeFieldsWithoutLosingNotesOrVoiceNames()
    {
        var remote = new InMemorySyncTransport();
        using var a = new DeviceFixture(remote);
        using var b = new DeviceFixture(remote);

        var m = a.AddCompletedMeeting("会议 12月1日 09:00", "大家好，我是张三");
        Assert.True((await a.Engine.SyncNowAsync()).Ok);
        Assert.True((await b.Engine.SyncNowAsync()).Ok);

        // Device A writes AI notes; Device B renames meeting and labels speaker 1.
        a.Store.SetNotes(m.Id, new MeetingNotes { Title = "同步设计", Summary = "确定采用 WebDAV" });
        b.Store.Rename(m.Id, "最终架构评审");
        b.Store.SetVoiceName(m.Id, 1, "张三");

        Assert.True((await a.Engine.SyncNowAsync()).Ok);
        Assert.True((await b.Engine.SyncNowAsync()).Ok);
        Assert.True((await a.Engine.SyncNowAsync()).Ok);

        var finalA = a.Store.Get(m.Id)!;
        var finalB = b.Store.Get(m.Id)!;
        Assert.Equal("最终架构评审", finalA.Title);
        Assert.Equal("张三", finalA.VoiceNames!["1"]);
        Assert.Equal("确定采用 WebDAV", finalA.Notes!.Summary);
        Assert.Equal(finalA.Notes.Summary, finalB.Notes!.Summary);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RegeneratedNotesWinOverUntimedLegacyNotesInBothSyncOrders(bool regenerateFirst)
    {
        var transport = new InMemorySyncTransport();
        using var reopen = new DeviceFixture(transport);
        using var regenerate = new DeviceFixture(transport);
        var id = reopen.AddCompletedMeeting("Meeting", "Synthetic transcript").Id;
        reopen.Store.SetNotes(id, new() { Summary = "Legacy notes", Todos = [new() { Text = "Keep", Done = true }, new() { Text = "Remove" }] });
        Assert.True((await reopen.Engine.SyncNowAsync()).Ok);
        Assert.True((await regenerate.Engine.SyncNowAsync()).Ok);
        Assert.True(reopen.Store.SetTodoDone(id, "Keep", null, null, false));
        regenerate.Store.SetNotes(id, new() { Summary = "Regenerated", UpdatedAt = DateTime.UtcNow, Todos = [new() { Text = "Keep", Done = true }] });
        var first = regenerateFirst ? regenerate : reopen;
        var second = regenerateFirst ? reopen : regenerate;
        Assert.True((await first.Engine.SyncNowAsync()).Ok);
        Assert.True((await second.Engine.SyncNowAsync()).Ok);
        Assert.True((await first.Engine.SyncNowAsync()).Ok);
        foreach (var notes in new[] { reopen.Store.Get(id)!.Notes!, regenerate.Store.Get(id)!.Notes!, transport.ReadMeeting(id).Notes! })
        {
            Assert.Equal("Regenerated", notes.Summary);
            Assert.Null(Assert.Single(notes.Todos).Done);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("W/\"weak\"")]
    [InlineData("*")]
    [InlineData("bad tag")]
    public async Task ExistingManifestWithoutStrongTagDoesNotPermitPublicationOrCleanup(string? tag)
    {
        var transport = new InMemorySyncTransport();
        using var a = new DeviceFixture(transport);
        using var b = new DeviceFixture(transport);
        a.AddCompletedMeeting("Remote meeting", "Synthetic transcript");
        Assert.True((await a.Engine.SyncNowAsync()).Ok);
        b.AddCompletedMeeting("Local meeting", "Synthetic transcript");
        transport.ReadManifestTag = _ => tag;
        var puts = transport.PutCount;
        var deletes = transport.DeleteCount;
        var result = await b.Engine.SyncNowAsync();
        Assert.False(result.Ok);
        Assert.Contains("ETag", result.Detail);
        Assert.Equal(puts, transport.PutCount);
        Assert.Equal(deletes, transport.DeleteCount);
    }

    [Fact]
    public async Task ManifestPutWithoutTagCanUseStrongTagFromMatchingGet()
    {
        var transport = new InMemorySyncTransport { OmitManifestPutTag = true };
        using var device = new DeviceFixture(transport);
        device.AddCompletedMeeting("Meeting", "Synthetic transcript");
        Assert.True((await device.Engine.SyncNowAsync()).Ok);
        Assert.True((await device.Engine.SyncNowAsync()).Summary!.SkippedNotModified);
    }

    [Fact]
    public async Task StableSessionHashMismatchDoesNotBlockOtherMeetingsAndRecoversWithoutManifestChange()
    {
        var transport = new InMemorySyncTransport();
        using var a = new DeviceFixture(transport);
        using var b = new DeviceFixture(transport);
        var bad = a.AddCompletedMeeting("Mismatched meeting", "Synthetic transcript");
        var good = a.AddCompletedMeeting("Other meeting", "Synthetic transcript");
        Assert.True((await a.Engine.SyncNowAsync()).Ok);
        var reference = transport.ReadManifest().Sessions[bad.Id];
        var original = transport.RawFile(reference.Path)!;
        bad.Title = "Legacy writer never updated the manifest";
        var mismatched = SyncCodec.Encode(JsonSerializer.SerializeToUtf8Bytes(bad, Json.Options), null);
        await transport.PutAsync(reference.Path, mismatched);
        var local = b.AddCompletedMeeting("Local meeting", "Synthetic transcript");

        var partial = await b.Engine.SyncNowAsync();
        Assert.False(partial.Ok);
        Assert.Equal(1, partial.Summary?.DownloadedSessions);
        Assert.Contains(bad.Id, partial.Detail);
        Assert.Null(b.Store.Get(bad.Id));
        Assert.NotNull(b.Store.Get(good.Id));
        Assert.Equal(local.Title, transport.ReadMeeting(local.Id).Title);
        Assert.Equal(mismatched, transport.RawFile(reference.Path));
        Assert.Equal(reference.Sha256, transport.ReadManifest().Sessions[bad.Id].Sha256);

        var puts = transport.PutCount;
        Assert.False((await b.Engine.SyncNowAsync()).Ok);
        Assert.Equal(puts, transport.PutCount);
        await transport.PutAsync(reference.Path, original);
        var restored = await b.Engine.SyncNowAsync();
        Assert.True(restored.Ok);
        Assert.NotNull(b.Store.Get(bad.Id));
        Assert.Equal(1, restored.Summary?.DownloadedSessions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UncommittedBodiesAreCleanedOnlyBeforeKnownManifestOutcome(bool unknownManifestPut)
    {
        var transport = new InMemorySyncTransport();
        using var a = new DeviceFixture(transport);
        using var b = new DeviceFixture(transport);
        var remote = a.AddCompletedMeeting("Remote meeting", "Synthetic transcript");
        Assert.True((await a.Engine.SyncNowAsync()).Ok);
        var local = b.AddCompletedMeeting("Local meeting", "Synthetic transcript");
        var before = transport.Paths.Where(p => p.StartsWith("sessions/")).ToArray();
        if (unknownManifestPut)
            transport.LoseNextManifestPutResponse = true;
        else
            Directory.CreateDirectory(Path.Combine(b.Store.Folder(remote.Id), "session.json.tmp"));

        Assert.False((await b.Engine.SyncNowAsync()).Ok);
        var after = transport.Paths.Where(p => p.StartsWith("sessions/")).ToArray();
        if (unknownManifestPut)
        {
            Assert.Equal(before.Length + 1, after.Length);
            Assert.Equal(local.Title, transport.ReadMeeting(local.Id).Title);
            Assert.True((await b.Engine.SyncNowAsync()).Ok);
        }
        else
        {
            Assert.False(transport.ReadManifest().Sessions.ContainsKey(local.Id));
            Assert.Equal(before, after);
        }
    }

    [Fact]
    public async Task CompetingFirstManifestCreatesDoNotLoseEitherMeeting()
    {
        var transport = new InMemorySyncTransport();
        using var a = new DeviceFixture(transport);
        using var b = new DeviceFixture(transport);
        var first = a.AddCompletedMeeting("One", "Synthetic transcript");
        var second = b.AddCompletedMeeting("Two", "Synthetic transcript");
        transport.BeforeNextManifestPut = async () => Assert.True((await b.Engine.SyncNowAsync()).Ok);
        Assert.True((await a.Engine.SyncNowAsync()).Ok);
        Assert.Equal(first.Title, transport.ReadMeeting(first.Id).Title);
        Assert.Equal(second.Title, transport.ReadMeeting(second.Id).Title);
        Assert.Equal(2, transport.Paths.Count(p => p.StartsWith("sessions/")));
    }

    [Fact]
    public async Task RetiredMeetingBodyRetriesWhenTheManifestActuallyChanged()
    {
        var transport = new InMemorySyncTransport();
        using var a = new DeviceFixture(transport);
        using var b = new DeviceFixture(transport);
        var id = a.AddCompletedMeeting("Original", "Synthetic transcript").Id;
        Assert.True((await a.Engine.SyncNowAsync()).Ok);
        transport.BeforeNextSessionGet = async () =>
        {
            a.Store.Rename(id, "New generation");
            Assert.True((await a.Engine.SyncNowAsync()).Ok);
        };
        Assert.True((await b.Engine.SyncNowAsync()).Ok);
        Assert.Equal("New generation", b.Store.Get(id)!.Title);
    }

    [Fact]
    public async Task ManifestConflict412_AutomaticallyRetriesAndSucceeds()
    {
        var remote = new InMemorySyncTransport { InjectPreconditionFailuresOnManifestPut = 1 };
        using var dev = new DeviceFixture(remote);
        dev.AddCompletedMeeting("冲突重试测试", "测试 412 重试");

        var res = await dev.Engine.SyncNowAsync();
        Assert.True(res.Ok);
        Assert.Equal(0, remote.InjectPreconditionFailuresOnManifestPut);
        Assert.Single(remote.Paths.Where(p => p.StartsWith("sessions/")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TodoUncheckAndTitleRename_PreservedInBothSyncOrders(bool uncheckSyncsFirst)
    {
        var remote = new InMemorySyncTransport();
        using var a = new DeviceFixture(remote);
        using var b = new DeviceFixture(remote);

        var m = a.AddCompletedMeeting("初始标题", "请发言人1周五前提交方案");
        a.Store.SetNotes(m.Id, new MeetingNotes
        {
            Summary = "初始纪要",
            UpdatedAt = DateTime.UtcNow.AddMinutes(-10),
            Todos = [new NoteItem { Text = "提交方案", Owner = "发言人1", Due = "周五" }],
        });
        a.Store.SetTodoDone(m.Id, "提交方案", "发言人1", "周五", true);
        Assert.True((await a.Engine.SyncNowAsync()).Ok);
        Assert.True((await b.Engine.SyncNowAsync()).Ok);

        // Device A unchecks the todo; Device B renames the meeting without touching the todo.
        Assert.True(a.Store.SetTodoDone(m.Id, "提交方案", "发言人1", "周五", false));
        b.Store.Rename(m.Id, "更新后的正式标题");
        b.Store.SaveNow(m.Id);

        if (uncheckSyncsFirst)
        {
            Assert.True((await a.Engine.SyncNowAsync()).Ok);
            Assert.True((await b.Engine.SyncNowAsync()).Ok);
            Assert.True((await a.Engine.SyncNowAsync()).Ok);
        }
        else
        {
            Assert.True((await b.Engine.SyncNowAsync()).Ok);
            Assert.True((await a.Engine.SyncNowAsync()).Ok);
            Assert.True((await b.Engine.SyncNowAsync()).Ok);
        }

        foreach (var store in new[] { a.Store, b.Store })
        {
            var final = store.Get(m.Id)!;
            Assert.Equal("更新后的正式标题", final.Title);
            Assert.False(final.Notes!.Todos[0].Done == true);
        }
    }

    [Fact]
    public async Task TodoUncheck_SurvivesSpeakerMergeOnOtherDevice()
    {
        var remote = new InMemorySyncTransport();
        using var a = new DeviceFixture(remote);
        using var b = new DeviceFixture(remote);

        var m = a.AddCompletedMeeting("合并发言人测试", "这是发言人一的第一句完整发言内容");
        a.Store.Mutate(m.Id, s =>
        {
            s.Lines[0].Voice = 1;
            s.Lines.Add(new TranscriptLine { Id = "l1b", Speaker = "them", Voice = 1, Src = "这是发言人一的第二句完整发言内容", T = 2 });
            s.Lines.Add(new TranscriptLine { Id = "l2a", Speaker = "them", Voice = 2, Src = "这是发言人二的第一句完整发言内容", T = 3 });
            s.Lines.Add(new TranscriptLine { Id = "l2b", Speaker = "them", Voice = 2, Src = "这是发言人二的第二句完整发言内容", T = 4 });
            s.Lines.Add(new TranscriptLine { Id = "l3a", Speaker = "them", Voice = 3, Src = "这是发言人三的第一句完整发言内容", T = 5 });
            s.Lines.Add(new TranscriptLine { Id = "l3b", Speaker = "them", Voice = 3, Src = "这是发言人三的第二句完整发言内容", T = 6 });
        });
        a.Store.SetNotes(m.Id, new MeetingNotes
        {
            Summary = "纪要",
            UpdatedAt = DateTime.UtcNow.AddMinutes(-10),
            Todos = [new NoteItem { Text = "发言人3跟进合同", Owner = "发言人3" }],
        });
        a.Store.SetTodoDone(m.Id, "发言人3跟进合同", "发言人3", null, true);
        Assert.True((await a.Engine.SyncNowAsync()).Ok);
        Assert.True((await b.Engine.SyncNowAsync()).Ok);

        // Device A unchecks the todo; Device B merges voice 2 into voice 1 (renumbering 发言人3 -> 发言人2 in notes).
        Assert.True(a.Store.SetTodoDone(m.Id, "发言人3跟进合同", "发言人3", null, false));
        b.Store.Mutate(m.Id, s => SpeakerLabels.MergeVoice(s, from: 2, into: 1));
        b.Store.SaveNow(m.Id);
        Assert.Equal("发言人2", b.Store.Get(m.Id)!.Notes!.Todos[0].Owner);

        Assert.True((await b.Engine.SyncNowAsync()).Ok);
        Assert.True((await a.Engine.SyncNowAsync()).Ok);
        Assert.True((await b.Engine.SyncNowAsync()).Ok);

        Assert.False(a.Store.Get(m.Id)!.Notes!.Todos[0].Done == true);
        Assert.False(b.Store.Get(m.Id)!.Notes!.Todos[0].Done == true);
    }

    [Fact]
    public async Task RegeneratedNotes_DoNotInheritStaleTodoCheckmarks()
    {
        var remote = new InMemorySyncTransport();
        using var a = new DeviceFixture(remote);
        using var b = new DeviceFixture(remote);

        var m = a.AddCompletedMeeting("重生成纪要测试", "原句");
        a.Store.SetNotes(m.Id, new MeetingNotes
        {
            Summary = "旧纪要",
            UpdatedAt = DateTime.UtcNow.AddMinutes(-20),
            Todos = [new NoteItem { Text = "发送会议纪要", Owner = "张三" }],
        });
        a.Store.SetTodoDone(m.Id, "发送会议纪要", "张三", null, true);
        Assert.True((await a.Engine.SyncNowAsync()).Ok);
        Assert.True((await b.Engine.SyncNowAsync()).Ok);

        // Device A regenerates notes (newer UpdatedAt, fresh todo IDs, unchecked); Device B renames title.
        a.Store.SetNotes(m.Id, new MeetingNotes
        {
            Summary = "全新纪要",
            UpdatedAt = DateTime.UtcNow.AddSeconds(5),
            Todos = [new NoteItem { Text = "发送会议纪要", Owner = "张三" }],
        });
        a.Store.SaveNow(m.Id);
        b.Store.Rename(m.Id, "新标题");
        b.Store.SaveNow(m.Id);

        Assert.True((await b.Engine.SyncNowAsync()).Ok);
        Assert.True((await a.Engine.SyncNowAsync()).Ok);
        Assert.True((await b.Engine.SyncNowAsync()).Ok);

        var final = a.Store.Get(m.Id)!;
        Assert.Equal("新标题", final.Title);
        Assert.Equal("全新纪要", final.Notes!.Summary);
        Assert.False(final.Notes.Todos[0].Done == true);
    }

    [Fact]
    public async Task Manifest412DoesNotChangeCommittedBodyAndReconcilesPeerRename()
    {
        var transport = new InMemorySyncTransport();
        using var a = new DeviceFixture(transport);
        using var b = new DeviceFixture(transport);
        var id = a.AddCompletedMeeting("Original", "Synthetic transcript").Id;
        a.Store.SetNotes(id, new() { Todos = [new() { Text = "Follow up", Done = true }] });
        Assert.True((await a.Engine.SyncNowAsync()).Ok);
        Assert.True((await b.Engine.SyncNowAsync()).Ok);
        Assert.True(a.Store.SetTodoDone(id, "Follow up", null, null, false));
        b.Store.Rename(id, "Peer title");
        var peerCommitted = false;
        transport.BeforeNextManifestPut = async () =>
        {
            Assert.True(transport.ReadMeeting(id).Notes!.Todos.Single().Done);
            peerCommitted = (await b.Engine.SyncNowAsync()).Ok;
        };
        Assert.True((await a.Engine.SyncNowAsync()).Ok);
        Assert.True(peerCommitted);
        var saved = transport.ReadMeeting(id);
        Assert.Equal("Peer title", saved.Title);
        Assert.Null(saved.Notes!.Todos.Single().Done);
        Assert.Single(transport.Paths.Where(p => p.StartsWith("sessions/")));
        var puts = transport.PutCount;
        Assert.True((await a.Engine.SyncNowAsync()).Summary!.SkippedNotModified);
        Assert.True((await b.Engine.SyncNowAsync()).Ok);
        Assert.Equal(puts, transport.PutCount);
    }

    [Fact]
    public async Task TodoEditAfterSnapshotAutomaticallyUploadsEvenWhenManifestReturns304()
    {
        var transport = new InMemorySyncTransport();
        using var device = new DeviceFixture(transport);
        var id = device.AddCompletedMeeting("Original", "Synthetic transcript").Id;
        device.Store.SetNotes(id, new() { Todos = [new() { Text = "Follow up" }] });
        Assert.True((await device.Engine.SyncNowAsync()).Ok);
        device.Settings.AutoSync = true;
        var uploaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        device.Engine.Changed += () =>
        {
            if (device.Engine.Status.LastSummary?.UploadedSessions == 1 && device.Engine.Status.State == SyncState.Succeeded)
                uploaded.TrySetResult();
        };
        transport.BeforeNextConditionalManifestGet = () =>
        {
            Assert.True(device.Store.SetTodoDone(id, "Follow up", null, null, true));
            return Task.CompletedTask;
        };
        Assert.True((await device.Engine.SyncNowAsync()).Summary!.SkippedNotModified);
        await uploaded.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(transport.ReadMeeting(id).Notes!.Todos.Single().Done);
        var puts = transport.PutCount;
        Assert.True((await device.Engine.SyncNowAsync()).Summary!.SkippedNotModified);
        Assert.Equal(puts, transport.PutCount);
    }

    [Fact]
    public async Task EndToEndEncryption_HidesPlaintextAndRejectsMissingOrWrongPassphrase()
    {
        var remote = new InMemorySyncTransport();
        using var devA = new DeviceFixture(remote, encrypt: true, passphrase: "strong-passphrase-2026");
        var secretPhrase = "机密商业谈判内容XYZ987";
        var m = devA.AddCompletedMeeting("保密会议", secretPhrase);

        var push = await devA.Engine.SyncNowAsync();
        Assert.True(push.Ok);

        // Verify remote payload is encrypted (starts with HYE1 and contains no plaintext).
        var sessionPath = remote.Paths.Single(p => p.StartsWith("sessions/"));
        var rawBytes = remote.RawFile(sessionPath)!;
        Assert.True(SyncCodec.IsEncrypted(rawBytes));
        Assert.DoesNotContain(secretPhrase, Encoding.UTF8.GetString(rawBytes));

        // Device B without encryption enabled -> blocked with PassphraseRequired, remote intact.
        using var devNoPass = new DeviceFixture(remote, encrypt: false, passphrase: null);
        var failNoPass = await devNoPass.Engine.SyncNowAsync();
        Assert.False(failNoPass.Ok);
        Assert.Equal(SyncFailure.PassphraseRequired, failNoPass.Failure);

        // Device B with wrong passphrase -> blocked with WrongPassphrase.
        using var devWrong = new DeviceFixture(remote, encrypt: true, passphrase: "wrong-password");
        var failWrong = await devWrong.Engine.SyncNowAsync();
        Assert.False(failWrong.Ok);
        Assert.Equal(SyncFailure.WrongPassphrase, failWrong.Failure);

        // Device B with right passphrase -> decrypts cleanly.
        using var devOk = new DeviceFixture(remote, encrypt: true, passphrase: "strong-passphrase-2026");
        var pull = await devOk.Engine.SyncNowAsync();
        Assert.True(pull.Ok);
        var restored = devOk.Store.Get(m.Id);
        Assert.NotNull(restored);
        Assert.Equal(secretPhrase, restored!.Lines[0].Src);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(responder(request));
        }
    }

    [Fact]
    public async Task WebDavTransport_HandlesUnquotedNutstoreETagAnd304And412()
    {
        const string rawEtag = "_XGxTLkM6tfDYAVAUez-IQ";
        var handler = new StubHttpHandler(req =>
        {
            if (req.Method.Method == "MKCOL")
                return new HttpResponseMessage(HttpStatusCode.Created);

            if (req.Method == HttpMethod.Get)
            {
                if (req.Headers.TryGetValues("If-None-Match", out var inm) && inm.FirstOrDefault() == rawEtag)
                    return new HttpResponseMessage(HttpStatusCode.NotModified);

                var ok = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent("hello"u8.ToArray()),
                };
                ok.Headers.TryAddWithoutValidation("ETag", rawEtag);
                return ok;
            }

            if (req.Method == HttpMethod.Put)
            {
                if (req.Headers.TryGetValues("If-Match", out var im) && im.FirstOrDefault() != rawEtag
                    || req.Headers.IfNoneMatch.Any(tag => tag.Tag == "*"))
                    return new HttpResponseMessage(HttpStatusCode.PreconditionFailed);
                return new HttpResponseMessage(HttpStatusCode.Created);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var dav = new WebDavTransport("https://dav.jianguoyun.com/dav/", "HuiYiSync", "u@test.com", "pw", handler);
        var first = await dav.GetAsync("manifest.dat");
        Assert.Equal(SyncBlobStatus.Ok, first.Status);
        Assert.Equal(rawEtag, first.ETag);

        var second = await dav.GetAsync("manifest.dat", first.ETag);
        Assert.Equal(SyncBlobStatus.NotModified, second.Status);

        var conflict = await dav.PutAsync("manifest.dat", "x"u8.ToArray(), "application/octet-stream", "wrong-etag");
        Assert.Equal(SyncPutStatus.PreconditionFailed, conflict.Status);

        var goodPut = await dav.PutAsync("manifest.dat", "x"u8.ToArray(), "application/octet-stream", rawEtag);
        Assert.Equal(SyncPutStatus.Ok, goodPut.Status);
        Assert.Equal(SyncPutStatus.PreconditionFailed, (await dav.PutAsync("manifest.dat", "x"u8.ToArray(), ifNoneMatch: "*")).Status);
    }

    [Fact]
    public void SyncPresets_InfersRegionForAliyunTencentR2AndAws()
    {
        Assert.Equal("cn-hangzhou", SyncPresets.InferRegion(SyncPresets.AliyunOssId, "https://oss-cn-hangzhou.aliyuncs.com"));
        Assert.Equal("ap-shanghai", SyncPresets.InferRegion(SyncPresets.TencentCosId, "https://cos.ap-shanghai.myqcloud.com"));
        Assert.Equal("auto", SyncPresets.InferRegion(SyncPresets.CloudflareR2Id, "https://abc123.r2.cloudflarestorage.com"));
        Assert.Equal("ap-northeast-1", SyncPresets.InferRegion(SyncPresets.GenericS3Id, "https://s3.ap-northeast-1.amazonaws.com"));

        var s3Cfg = new SyncSettings
        {
            Preset = SyncPresets.AliyunOssId,
            ServerUrl = "https://oss-cn-shanghai.aliyuncs.com",
            Username = "LTAI5tTest",
            Bucket = "",
        };
        Assert.Equal(SyncValidationError.MissingBucket, s3Cfg.Validate("secret", null).Error);
        s3Cfg.Bucket = "my-huiyi-bucket";
        Assert.True(s3Cfg.Validate("secret", null).Ok);
        Assert.Equal("cn-shanghai", s3Cfg.EffectiveRegion());
    }

    [Fact]
    public async Task S3Transport_VirtualHostedForAliyunAndTencent_AndPathStyleForR2AndMinio()
    {
        // 1. Aliyun OSS: virtual-hosted-style + SigV4 Authorization header
        var ossHandler = new StubHttpHandler(req =>
        {
            Assert.Equal("my-bucket.oss-cn-hangzhou.aliyuncs.com", req.RequestUri!.Host);
            Assert.True(req.Headers.TryGetValues("Authorization", out var auth));
            var authVal = auth.Single();
            Assert.StartsWith("AWS4-HMAC-SHA256 Credential=AK_OSS/20261201/cn-hangzhou/s3/aws4_request, SignedHeaders=host;x-amz-content-sha256;x-amz-date, Signature=", authVal);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var oss = new S3Transport("https://oss-cn-hangzhou.aliyuncs.com", "my-bucket", "cn-hangzhou", "HuiYiSync", "AK_OSS", "SK_OSS", pathStyle: false, handler: ossHandler);
        var fixedNow = new DateTime(2026, 12, 1, 7, 30, 0, DateTimeKind.Utc);
        using var signedReq = oss.CreateSignedRequest(HttpMethod.Get, "HuiYiSync/manifest.dat", null, null, null, fixedNow);
        Assert.Equal("https://my-bucket.oss-cn-hangzhou.aliyuncs.com/HuiYiSync/manifest.dat", signedReq.RequestUri!.ToString());
        Assert.Contains("Credential=AK_OSS/20261201/cn-hangzhou/s3/aws4_request", signedReq.Headers.GetValues("Authorization").Single());

        // Avoid double bucket prefix if user pasted bucket-prefixed endpoint
        using var ossPre = new S3Transport("https://my-bucket.oss-cn-hangzhou.aliyuncs.com", "my-bucket", "cn-hangzhou", "HuiYiSync", "AK_OSS", "SK_OSS", pathStyle: false);
        Assert.Equal("https://my-bucket.oss-cn-hangzhou.aliyuncs.com/HuiYiSync/manifest.dat", ossPre.BuildTarget("HuiYiSync/manifest.dat").RequestUri.ToString());

        // 2. Tencent COS: virtual-hosted-style with Bucket-APPID
        using var cos = new S3Transport("https://cos.ap-shanghai.myqcloud.com", "huiyi-1250000000", "ap-shanghai", "HuiYiSync", "AKID_COS", "SK_COS", pathStyle: false);
        Assert.Equal("https://huiyi-1250000000.cos.ap-shanghai.myqcloud.com/HuiYiSync/manifest.dat", cos.BuildTarget("HuiYiSync/manifest.dat").RequestUri.ToString());

        // 3. Cloudflare R2 & local MinIO IP: path-style + 304 / 412 / 404 handling
        const string s3Etag = "\"etag-r2-001\"";
        var r2Handler = new StubHttpHandler(req =>
        {
            if (req.Method == HttpMethod.Head)
            {
                Assert.Equal("/my-r2-bucket", req.RequestUri!.AbsolutePath);
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
            if (req.Method == HttpMethod.Get)
            {
                Assert.Equal("/my-r2-bucket/HuiYiSync/manifest.dat", req.RequestUri!.AbsolutePath);
                if (req.Headers.TryGetValues("If-None-Match", out var inm) && inm.FirstOrDefault() == s3Etag)
                    return new HttpResponseMessage(HttpStatusCode.NotModified);
                var ok = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("ok"u8.ToArray()) };
                ok.Headers.TryAddWithoutValidation("ETag", s3Etag);
                return ok;
            }
            if (req.Method == HttpMethod.Put)
            {
                if (req.Headers.TryGetValues("If-Match", out var im) && im.FirstOrDefault() != s3Etag
                    || req.Headers.IfNoneMatch.Any(tag => tag.Tag == "*"))
                    return new HttpResponseMessage(HttpStatusCode.PreconditionFailed);
                var created = new HttpResponseMessage(HttpStatusCode.OK);
                created.Headers.TryAddWithoutValidation("ETag", s3Etag);
                return created;
            }
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        using var r2 = new S3Transport("https://acc123.r2.cloudflarestorage.com", "my-r2-bucket", "auto", "HuiYiSync", "AK_R2", "SK_R2", pathStyle: true, handler: r2Handler);
        Assert.True((await r2.TestConnectionAsync()).Ok);
        var g1 = await r2.GetAsync("manifest.dat");
        Assert.Equal(SyncBlobStatus.Ok, g1.Status);
        Assert.Equal(s3Etag, g1.ETag);
        Assert.Equal(SyncBlobStatus.NotModified, (await r2.GetAsync("manifest.dat", s3Etag)).Status);
        Assert.Equal(SyncPutStatus.PreconditionFailed, (await r2.PutAsync("manifest.dat", "x"u8.ToArray(), "application/octet-stream", "\"wrong\"")).Status);
        Assert.Equal(SyncPutStatus.Ok, (await r2.PutAsync("manifest.dat", "x"u8.ToArray(), "application/octet-stream", s3Etag)).Status);
        Assert.Equal(SyncPutStatus.PreconditionFailed, (await r2.PutAsync("manifest.dat", "x"u8.ToArray(), ifNoneMatch: "*")).Status);
    }
}
