using HuiYi.Audio;
using Xunit;

namespace HuiYi.Tests;

public sealed class GlossaryCorrectionTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "huiyi-glossary-correction-" + Guid.NewGuid().ToString("N"));
    private SessionStore store = null!;
    private Glossary glossary = null!;

    private (string Id, SessionStore.GlossaryCorrectionPreview Preview) Make(string source)
    {
        Directory.CreateDirectory(root);
        store = new SessionStore(Path.Combine(root, "sessions"));
        var session = store.Begin();
        session.Lines = [new() { Id = "line-a", T = 12, Src = source, Dst = "existing translation" },
            new() { Id = "line-b", T = 23, Src = "keep this line" }];
        store.End();
        glossary = new Glossary(Path.Combine(root, "glossary.json"), store.HasGroup);
        glossary.Save(new GlossaryTerm { Text = "林岑", Misheard = ["林层"], Group = "" });
        return (session.Id, store.PreviewGlossaryCorrection(session.Id, glossary,
            _ => new(new GlossaryContext("default", null), true))!);
    }

    [Fact]
    public void PreviewUsesOnlyExplicitAliasesProtectsCorrectTermsAndAppliesSelectedOccurrences()
    {
        var (id, preview) = Make("林层 said 林层; 林岑 confirmed the API.");
        Assert.Equal(2, preview.Hits.Count);
        Assert.All(preview.Hits, hit => Assert.Equal("林岑", hit.Target));
        Assert.Equal(12, preview.Hits[0].Time);
        Assert.Contains("林层", preview.Hits[0].Context);

        var result = store.ApplyGlossaryCorrection(preview, [preview.Hits[0].Id], glossary,
            _ => new(new GlossaryContext("default", null), true), () => false);
        Assert.Equal(SessionStore.TranscriptChange.Success, result);
        var saved = store.Get(id)!;
        Assert.Equal("林岑 said 林层; 林岑 confirmed the API.", saved.Lines[0].Src);
        Assert.Equal("existing translation", saved.Lines[0].Dst);
        Assert.True(saved.Lines[0].TranslationStale);
        Assert.Equal("line-a", saved.Lines[0].Id);
        Assert.Equal(12, saved.Lines[0].T);
        var fix = Assert.Single(saved.Lines[0].Fixes!);
        Assert.Equal(("林层", "林岑"), (fix.From, fix.To));
        Assert.True(store.HasGlossaryCorrectionUndo(id));
        Assert.Equal("林岑 said 林层; 林岑 confirmed the API.", new SessionStore(Path.Combine(root, "sessions")).Get(id)!.Lines[0].Src);
    }

    [Fact]
    public void ApplyRejectsChangedTranscriptRuleScopeAndBusyState()
    {
        var (id, preview) = Make("林层 will send it.");
        Assert.Equal(SessionStore.TranscriptChange.Conflict, store.ApplyGlossaryCorrection(preview, [0], glossary,
            _ => new(new GlossaryContext("default", null), true), () => true));
        Assert.True(store.UpdateLineText(id, "line-b", "changed"));
        Assert.Equal(SessionStore.TranscriptChange.Conflict, store.ApplyGlossaryCorrection(preview, [0], glossary,
            _ => new(new GlossaryContext("default", null), true), () => false));
        Assert.Equal("林层 will send it.", store.Get(id)!.Lines[0].Src);
    }

    [Fact]
    public void UndoRestoresOnlyMatchingLinesAndBlocksAfterLaterTranscriptEdit()
    {
        var (id, preview) = Make("林层 will send it.");
        Assert.Equal(SessionStore.TranscriptChange.Success, store.ApplyGlossaryCorrection(preview, [0], glossary,
            _ => new(new GlossaryContext("default", null), true), () => false));
        Assert.Equal(SessionStore.TranscriptChange.Success, store.UndoGlossaryCorrection(id, () => false));
        Assert.Equal("林层 will send it.", store.Get(id)!.Lines[0].Src);
        Assert.Null(store.Get(id)!.Lines[0].TranslationStale);
        Assert.False(store.HasGlossaryCorrectionUndo(id));

        preview = store.PreviewGlossaryCorrection(id, glossary, _ => new(new GlossaryContext("default", null), true))!;
        Assert.Equal(SessionStore.TranscriptChange.Success, store.ApplyGlossaryCorrection(preview, [0], glossary,
            _ => new(new GlossaryContext("default", null), true), () => false));
        Assert.True(store.UpdateLineText(id, "line-b", "edited elsewhere"));
        Assert.Equal(SessionStore.TranscriptChange.Conflict, store.UndoGlossaryCorrection(id, () => false));
    }

    [Fact]
    public void AmbiguousAliasesAreReportedAndNotApplied()
    {
        var (id, preview) = Make("林层 confirmed.");
        glossary.Save(new GlossaryTerm { Text = "林澄", Misheard = ["林层"] });
        var refresh = store.PreviewGlossaryCorrection(id, glossary, _ => new(new GlossaryContext("default", null), true))!;
        Assert.Empty(refresh.Hits);
        Assert.Equal(1, refresh.Ambiguous);
    }

    private static SessionStore.GlossaryCorrectionContext Scope(Session _) => new(new GlossaryContext("default", null), true);

    [Fact]
    public void FourHitsCanBeCancelledThenAppliedAsOneBatchWithoutCascading()
    {
        var (id, preview) = Make("林层，林层，林层，林层；另有 名字近似。");
        var path = Path.Combine(store.SessionFolder(id), "session.json");
        var before = File.ReadAllBytes(path);
        Assert.Equal(4, preview.Hits.Count);
        Assert.All(preview.Hits, h => Assert.Equal(h.Source, h.Context.Substring(h.ContextOffset, h.Source.Length)));
        Assert.Equal(SessionStore.TranscriptChange.Empty, store.ApplyGlossaryCorrection(preview, [], glossary, Scope, () => false));
        Assert.Equal(before, File.ReadAllBytes(path));
        var ids = preview.Hits.Select(h => h.Id).Append(preview.Hits[0].Id).ToArray();
        Assert.Equal(SessionStore.TranscriptChange.Success, store.ApplyGlossaryCorrection(preview, ids, glossary, Scope, () => false));
        Assert.Equal(SessionStore.TranscriptChange.Conflict, store.ApplyGlossaryCorrection(preview, ids, glossary, Scope, () => false));
        Assert.Equal("林岑，林岑，林岑，林岑；另有 名字近似。", store.Get(id)!.Lines[0].Src);
        Assert.Empty(store.PreviewGlossaryCorrection(id, glossary, Scope)!.Hits);
        Assert.Null(AudioArchive.Identify(store.SessionFolder(id)));
    }

    [Fact]
    public void ScopePrecedenceBoundariesLongestAliasAndCanonicalWordsAreProtected()
    {
        var (id, _) = Make("regular xregular regularize REGULAR; 网管服务，网管，网管通道；无关错词、停用错词、模板错词。林层也参加了。");
        var project = store.CreateGroup("Synthetic project", id);
        var other = store.CreateGroup("Other project");
        Assert.Equal(GlossaryWriteResult.Saved, glossary.SaveIn(null, new() { Text = "Global relay", Misheard = ["regular"] }));
        Assert.Equal(GlossaryWriteResult.Saved, glossary.SaveIn(project.Id, new() { Text = "Project relay", Misheard = ["regular"] }));
        Assert.Equal(GlossaryWriteResult.Saved, glossary.SaveIn(project.Id, new() { Text = "网关服务", Misheard = ["网管服务"] }));
        Assert.Equal(GlossaryWriteResult.Saved, glossary.SaveIn(null, new() { Text = "网关", Misheard = ["网管"] }));
        Assert.Equal(GlossaryWriteResult.Saved, glossary.SaveIn(null, new() { Text = "网管通道" }));
        Assert.Equal(GlossaryWriteResult.Saved, glossary.SaveIn(other.Id, new() { Text = "无关词", Misheard = ["无关错词"] }));
        Assert.Equal(GlossaryWriteResult.Saved, glossary.SaveIn(null, new() { Text = "停用词", Misheard = ["停用错词"], Enabled = false }));
        glossary.Save(new() { Group = "template fixture", Text = "模板词", Misheard = ["模板错词"] });
        glossary.SetTemplates("template fixture", ["other-template"]);
        SessionStore.GlossaryCorrectionContext Resolve(Session s) => new(new("default", store.GroupOf(s.Id)), true);
        var preview = store.PreviewGlossaryCorrection(id, glossary, Resolve)!;
        Assert.Equal(new[] { "Project relay", "Project relay", "网关服务", "网关", "林岑" }, preview.Hits.Select(h => h.Target));
        Assert.Empty(store.PreviewGlossaryCorrection(id, glossary, s => Resolve(s) with { Enabled = false })!.Hits);
        Assert.Equal(SessionStore.TranscriptChange.Conflict, store.ApplyGlossaryCorrection(preview, [0], glossary,
            s => Resolve(s) with { TemplateRevision = "changed template" }, () => false));
        store.CreateGroup("Moved project", id);
        Assert.Equal(SessionStore.TranscriptChange.Conflict, store.ApplyGlossaryCorrection(preview, [0], glossary, Resolve, () => false));
    }

    [Fact]
    public void RuleChangesAndDiskFailuresLeaveBytesAndDraftsUnchanged()
    {
        var (id, preview) = Make("林层 will send it.");
        glossary.Save(new() { Text = "Separate fixture", Misheard = ["separate typo"] });
        Assert.Equal(SessionStore.TranscriptChange.Conflict, store.ApplyGlossaryCorrection(preview, [0], glossary, Scope, () => false));
        preview = store.PreviewGlossaryCorrection(id, glossary, Scope)!;
        var folder = store.SessionFolder(id);
        var blocked = Path.Combine(folder, "session.json.tmp");
        var prior = File.ReadAllBytes(Path.Combine(folder, "session.json"));
        Directory.CreateDirectory(blocked);
        try
        {
            Assert.Equal(SessionStore.TranscriptChange.SaveFailed, store.ApplyGlossaryCorrection(preview, [0], glossary, Scope, () => false));
            Assert.Equal("林层 will send it.", store.Get(id)!.Lines[0].Src);
            Assert.False(store.HasGlossaryCorrectionUndo(id));
            Assert.Equal(prior, File.ReadAllBytes(Path.Combine(folder, "session.json")));
        }
        finally { Directory.Delete(blocked); }
        Assert.Equal(SessionStore.TranscriptChange.Success, store.ApplyGlossaryCorrection(preview, [0], glossary, Scope, () => false));
        Directory.CreateDirectory(blocked);
        Assert.Equal(SessionStore.TranscriptChange.SaveFailed, store.UndoGlossaryCorrection(id, () => false));
        Assert.True(store.HasGlossaryCorrectionUndo(id));
        Assert.Equal("林岑 will send it.", store.Get(id)!.Lines[0].Src);
    }

    [Fact]
    public void UndoSurvivesRestartAndDoesNotUseOrOverwriteTheRetranscriptionBackup()
    {
        var (id, _) = Make("Original recording transcript");
        var beforeRetranscription = store.Snapshot(id)!;
        var folder = store.SessionFolder(id);
        var wave = Path.Combine(folder, "audio.wav");
        using (var writer = new HuiYi.Audio.Pcm16WavWriter(wave)) writer.Write(new float[1600]);
        var next = new Session { Lines = [new() { Id = "r1", Src = "林层 will send it.", Dst = "translation", T = 3, Voice = 1,
            Fixes = [new() { From = "unrelated", To = "send" }] }] };
        Assert.Equal(SessionStore.TranscriptChange.Success, store.ChangeTranscript(store.PreviewTranscript(id)!, next, () => false, AudioArchive.Identify(folder)));
        var backup = Assert.Single(Directory.GetFiles(folder, "transcript-backup-*.json"));
        var backupBytes = File.ReadAllBytes(backup);
        var audioBytes = File.ReadAllBytes(wave);
        store.SetNotes(id, new() { Summary = "Previous notes", UpdatedAt = DateTime.UtcNow });
        store.SetCleaned(id, new() { Covered = 1, Paragraphs = [new() { Lines = ["r1"], Text = "Previous cleaned text" }] });
        var preview = store.PreviewGlossaryCorrection(id, glossary, Scope)!;
        Assert.Equal(SessionStore.TranscriptChange.Success, store.ApplyGlossaryCorrection(preview, [0], glossary, Scope, () => false));
        var reloaded = new SessionStore(Path.Combine(root, "sessions"));
        var current = reloaded.Get(id)!;
        Assert.True(reloaded.NotesUseOldTranscript(id));
        Assert.False(TranscriptExport.IsAvailable(current, MeetingDraft.Notes));
        Assert.False(TranscriptExport.IsAvailable(current, MeetingDraft.Cleaned));
        Assert.DoesNotContain("translation", TranscriptExport.Srt(current, TranscriptExport.SubtitleTrack.Bilingual, false));
        var html = System.Text.Encoding.UTF8.GetString(HtmlExport.Create(reloaded.Snapshot(id)!));
        Assert.Contains("aria-controls=panel-lines checked", html);
        Assert.DoesNotContain("<label for=notes>", html);
        Assert.DoesNotContain("<label for=clean>", html);
        Assert.Contains("林岑 will send it.", html);
        Assert.Contains($"<p class=\"translation\">{System.Net.WebUtility.HtmlEncode(Localization.L.T("译文未同步"))}</p>", html);
        Assert.DoesNotContain(">translation<", html);
        Assert.Equal("Previous notes", current.Notes!.Summary);
        Assert.Equal("Previous cleaned text", current.Cleaned!.Paragraphs[0].Text);
        Assert.Equal(2, current.Lines[0].Fixes!.Count);
        Assert.True(reloaded.HasGlossaryCorrectionUndo(id));
        Assert.True(reloaded.CanRestoreTranscript(id));
        var beforeUndo = reloaded.Snapshot(id)!;
        Assert.DoesNotContain("undoneGlossaryTranscriptHash", File.ReadAllText(Path.Combine(folder, "session.json")));
        Assert.Equal(SessionStore.TranscriptChange.Success, reloaded.UndoGlossaryCorrection(id, () => false));
        current = reloaded.Get(id)!;
        Assert.Equal(next.Lines[0].Src, current.Lines[0].Src);
        Assert.Single(current.Lines[0].Fixes!);
        Assert.Equal(1, current.Lines[0].Voice);
        Assert.Null(current.Lines[0].TranslationStale);
        Assert.Equal(backupBytes, File.ReadAllBytes(backup));
        Assert.Equal(audioBytes, File.ReadAllBytes(wave));
        foreach (var peer in new[] { beforeRetranscription, beforeUndo })
        {
            peer.Title = "Peer retitled";
            peer.Renamed = true;
            var merged = Sync.SyncEngine.MergeSessions(reloaded.Snapshot(id)!, peer, preferLocal: false);
            Assert.Equal(next.Lines[0].Src, Assert.Single(merged.Lines).Src);
            Assert.Equal("Peer retitled", merged.Title);
            Assert.True(reloaded.UpsertSynced(merged));
            Assert.True(reloaded.CanRestoreTranscript(id));
        }
        Assert.Equal(SessionStore.TranscriptChange.Success, reloaded.ChangeTranscript(reloaded.PreviewTranscript(id)!, null, () => false));
        Assert.Equal("Original recording transcript", reloaded.Get(id)!.Lines[0].Src);
        Assert.Null(reloaded.Get(id)!.LocalTranscript!.UndoneGlossaryTranscriptHash);
    }

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }
}
