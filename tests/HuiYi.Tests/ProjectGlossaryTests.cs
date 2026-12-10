using HuiYi.Speech;

namespace HuiYi.Tests;

public sealed class ProjectGlossaryTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "huiyi-project-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root, true); }

    [Fact]
    public async Task ConcurrentScopesKeepLegacyTemplateGateAndOnlyGlobalEntriesReachExportAndSync()
    {
        var store = new SessionStore(Path.Combine(root, "sessions"));
        var a = store.CreateGroup("alpha");
        var b = store.CreateGroup("beta");
        var file = Path.Combine(root, "glossary.json");
        var glossary = new Glossary(file, store.HasGroup);
        glossary.Save(new() { Text = "Shared", Misheard = ["voice", "sharedAlias"], Translations = new() { ["ja"] = "共通" } });
        glossary.Save(new() { Text = "Legacy", Group = "legacy" });
        glossary.SetTemplates("legacy", ["weekly"]);
        Assert.Equal(GlossaryWriteResult.Saved, glossary.SaveIn(a.Id, new() { Text = "Alpha", Misheard = ["voice"], Translations = new() { ["ja"] = "甲" } }));
        Assert.Equal(GlossaryWriteResult.Saved, glossary.SaveIn(b.Id, new() { Text = "Beta", Misheard = ["voice"], Translations = new() { ["ja"] = "乙" } }));
        foreach (var project in new[] { a.Id, b.Id })
            Assert.Equal(GlossaryWriteResult.Saved, glossary.SaveIn(project, new() { Text = "Shared", Misheard = ["scopedAlias"] }));
        var live = store.Begin(a.Id);
        Assert.Equal(a.Id, store.GroupOf(live.Id));
        var cold = new Glossary(file, store.HasGroup);
        await Task.WhenAll(new[] { (a.Id, "Alpha", "甲"), (b.Id, "Beta", "乙") }.Select(project => Task.Run(() =>
        {
            var (id, expected, translation) = project;
            for (var i = 0; i < 10; i++)
            {
                Assert.Equal(expected + " Shared", cold.FixWithDetails("VOICE scopedAlias", "weekly", id).Text);
                Assert.Equal(translation, cold.Pretranslate(expected, "ja", new("weekly", id)));
                Assert.Contains(cold.ForNotes("voice", "weekly", id), term => term.StartsWith(expected));
                Assert.Equal([expected, "Shared", "Legacy"], SonioxContext.Build(cold.ActiveTerms("weekly", id), "ja")!.Terms);
            }
        })));
        Assert.Equal("Shared Shared", cold.FixWithDetails("voice sharedAlias", "weekly").Text);
        Assert.DoesNotContain(cold.ActiveTerms("other", a.Id), t => t.Text == "Legacy");
        Assert.DoesNotContain("Alpha", cold.Export());
        Assert.Equal("voice", Assert.Single(cold.ExportSnapshot().Terms.Where(t => t.Text == "Shared")).Misheard[0]);
        cold.ApplySynced(cold.Terms, cold.ExportSnapshot().Scopes);
        Assert.Equal("Alpha", cold.FixWithDetails("voice", "weekly", a.Id).Text);
        store.RenameGroup(a.Id, "new alpha");
        Assert.Equal("Alpha", cold.FixWithDetails("voice", "weekly", a.Id).Text);
        store.DeleteGroup(b.Id);
        Assert.Equal("Shared", cold.FixWithDetails("voice", "weekly", b.Id).Text);
        Assert.Empty(cold.TermsIn(b.Id));
        Assert.Equal(GlossaryWriteResult.InvalidProject, cold.SaveIn(b.Id, new() { Text = "Rejected" }));
        Assert.Null(store.GroupOf(store.Begin(b.Id).Id));
    }

    [Fact]
    public void CandidateIdentitySurvivesRenameAndColdReloadWithoutLinkingOtherProjects()
    {
        var glossaryPath = Path.Combine(root, "glossary.json");
        var reviewPath = Path.Combine(root, "review.json");
        var glossary = new Glossary(glossaryPath, _ => true);
        var review = new GlossaryReview(reviewPath);
        Session Meeting(string id) => new() { Id = id, Notes = new() { Terms = [new() { Name = "Original", Heard = ["remove me"] }] } };
        var sessions = new[] { Meeting("a"), Meeting("b"), Meeting("c") };
        GlossaryContext Context(Session s) => new("weekly", s.Id == "c" ? null : s.Id);
        var legacy = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Original" };
        var candidates = review.Collect(sessions, Context, glossary, legacy);
        Assert.Equal(2, candidates.Count);
        var a = candidates.Single(c => c.Project == "a");
        var edited = new GlossaryTerm { Text = "Edited", Misheard = [] };
        Assert.Equal(GlossaryWriteResult.Saved, glossary.SaveIn(null, edited));
        Assert.True(review.Record(a.Sources, new(null, edited.Id)));
        var cold = new GlossaryReview(reviewPath);
        glossary = new(glossaryPath, _ => true);
        var link = cold.Linked(Assert.Single(a.Sources), glossary)!.Value;
        Assert.Equal("Edited", link.Term.Text);
        Assert.Empty(link.Term.Misheard);
        Assert.Equal("Original", sessions[0].Notes!.Terms[0].Name);
        Assert.Equal("b", Assert.Single(cold.Collect(sessions, Context, glossary, legacy)).Project);
        Assert.True(cold.Dismiss([candidates.Single(c => c.Project == "b")]));
        Assert.Equal("a", Assert.Single(new GlossaryReview(reviewPath).Collect([Meeting("a2"), Meeting("b2")],
            s => new("weekly", s.Id[..1]), glossary, legacy)).Project);
    }

    [Fact]
    public void PromotionRequiresObservedConflictAndLeavesProjectIfGlobalWriteFails()
    {
        var file = Path.Combine(root, "glossary.json");
        var glossary = new Glossary(file, _ => true);
        var local = new GlossaryTerm { Text = "Term", Misheard = ["project alias"] };
        Assert.Equal(GlossaryWriteResult.Saved, glossary.SaveIn("p", local));
        var global = new GlossaryTerm { Text = "Term", Misheard = ["global alias"] };
        Assert.Equal(GlossaryWriteResult.Saved, glossary.SaveIn(null, global));
        Assert.Equal(GlossaryWriteResult.Conflict, glossary.Promote("p", local, null, confirmed: true).Global);
        var blocked = file + ".tmp";
        Directory.CreateDirectory(blocked);
        Assert.Equal(GlossaryWriteResult.Failed, glossary.Promote("p", local, global, confirmed: true).Global);
        Assert.Single(glossary.TermsIn("p"));
        Directory.Delete(blocked);
        Assert.Equal((GlossaryWriteResult.Saved, GlossaryWriteResult.Saved), glossary.Promote("p", local, global, confirmed: true));
        Assert.Empty(new Glossary(file, _ => true).TermsIn("p"));
        Assert.Equal(["global alias", "project alias"], Assert.Single(glossary.Terms).Misheard);
    }

    [Fact]
    public void PromotionRequiresConsentAndDoesNotReplaceRestrictedTerms()
    {
        var glossary = new Glossary(Path.Combine(root, "glossary.json"), _ => true);
        var source = new GlossaryTerm { Text = "Term", Misheard = ["local alias"] };
        Assert.Equal(GlossaryWriteResult.Saved, glossary.SaveIn("p", source));
        Assert.Equal(GlossaryWriteResult.ConfirmationRequired, glossary.Promote("p", source, null, confirmed: false).Global);
        Assert.Empty(glossary.Terms);
        var global = new GlossaryTerm { Text = source.Text, Group = "legacy", Enabled = false };
        Assert.Equal(GlossaryWriteResult.Saved, glossary.SaveIn(null, global));
        Assert.Equal(GlossaryWriteResult.GlobalDisabled, glossary.Promote("p", source, global, confirmed: true).Global);
        var enabled = global.Clone();
        enabled.Enabled = true;
        Assert.Equal(GlossaryWriteResult.Saved, glossary.SaveIn(null, enabled, global));
        glossary.SetTemplates("legacy", ["weekly"]);
        Assert.Equal(GlossaryWriteResult.GlobalTemplateLimited, glossary.Promote("p", source, enabled, confirmed: true).Global);
        Assert.Equal(source.Id, Assert.Single(glossary.TermsIn("p")).Id);
        Assert.Empty(Assert.Single(glossary.Terms).Misheard);
        Assert.Empty(glossary.ActiveTerms("other"));
        var disabledSource = new GlossaryTerm { Text = "Disabled", Enabled = false };
        Assert.Equal(GlossaryWriteResult.Saved, glossary.SaveIn("p", disabledSource));
        Assert.Equal(GlossaryWriteResult.ProjectDisabled, glossary.Promote("p", disabledSource, null, confirmed: true).Global);
    }

    [Theory]
    [InlineData(null, "a")]
    [InlineData("a", null)]
    [InlineData("a", "b")]
    public void MovePersistsTheSameTermInItsNewScope(string? from, string? to)
    {
        var file = Path.Combine(root, "glossary.json");
        var glossary = new Glossary(file, id => id is "a" or "b");
        var word = new GlossaryTerm { Text = "Original", Misheard = ["alias"] };
        Assert.Equal(GlossaryWriteResult.Saved, glossary.SaveIn(from, word));
        Assert.Equal(GlossaryWriteResult.InvalidProject, glossary.MoveTerm(word.Id, from, "removed"));
        Assert.Equal(word.Id, Assert.Single(glossary.TermsIn(from)).Id);
        var draft = word.Clone();
        draft.Text = "Edited";
        Assert.Equal(GlossaryWriteResult.Saved, glossary.MoveTerm(word.Id, from, to, word, draft));
        var reopened = new Glossary(file, id => id is "a" or "b");
        Assert.Empty(reopened.TermsIn(from));
        var saved = Assert.Single(reopened.TermsIn(to));
        Assert.Equal((word.Id, "Edited"), (saved.Id, saved.Text));
        Assert.Equal(new[] { "alias" }, saved.Misheard);
    }

    [Fact]
    public void MoveRespectsConfirmationAndCanRetrySourceRemovalWithoutDuplicatingTheMerge()
    {
        var file = Path.Combine(root, "glossary.json");
        var glossary = new Glossary(file, id => id == "a");
        var source = new GlossaryTerm { Text = "Term", Note = "source", Misheard = ["old alias"], Translations = new() { ["en"] = "source", ["ja"] = "追加" } };
        var target = new GlossaryTerm { Text = "term", Note = "target", Misheard = ["existing alias"], Translations = new() { ["en"] = "target" } };
        Assert.Equal(GlossaryWriteResult.Saved, glossary.SaveIn(null, source));
        Assert.Equal(GlossaryWriteResult.Saved, glossary.SaveIn("a", target));
        Assert.Equal(GlossaryWriteResult.ConfirmationRequired, glossary.MoveTerm(source.Id, null, "a"));
        Assert.Equal(new[] { "existing alias" }, Assert.Single(glossary.TermsIn("a")).Misheard);
        Directory.CreateDirectory(file + ".tmp");
        Assert.Equal(GlossaryWriteResult.SourceRemovalFailed, glossary.MoveTerm(source.Id, null, "a", confirmedTarget: target));
        var partial = new Glossary(file, id => id == "a");
        Assert.Equal(source.Id, Assert.Single(partial.Terms).Id);
        var merged = Assert.Single(partial.TermsIn("a"));
        Assert.Equal((target.Id, "target", "target", "追加"), (merged.Id, merged.Note, merged.Translations["en"], merged.Translations["ja"]));
        Assert.Equal(new[] { "existing alias", "old alias" }, merged.Misheard);
        Directory.Delete(file + ".tmp");
        Assert.Equal(GlossaryWriteResult.Saved, partial.MoveTerm(source.Id, null, "a", confirmedTarget: merged));
        var reopened = new Glossary(file, id => id == "a");
        Assert.Empty(reopened.Terms);
        Assert.Equal(merged.Misheard, Assert.Single(reopened.TermsIn("a")).Misheard);
    }

    [Fact]
    public void LiveMeetingGroupCannotChangeThroughMoveCreateSyncOrDelive()
    {
        var store = new SessionStore(Path.Combine(root, "sessions"));
        var a = store.CreateGroup("A");
        var b = store.CreateGroup("B");
        var session = store.Begin(a.Id);
        Assert.Equal(a.Id, store.GroupOf(session.Id));
        Assert.Throws<InvalidOperationException>(() => store.MoveToGroup(session.Id, b.Id));
        Assert.Throws<InvalidOperationException>(() => store.CreateGroup("new and move", session.Id));
        Assert.DoesNotContain(store.Groups, g => g.Name == "new and move");
        Assert.Equal("standalone", store.CreateGroup("standalone").Name);
        store.ApplyOrganizationSnapshot(store.Groups, new Dictionary<string, (string?, bool)> { [session.Id] = (b.Id, true) });
        Assert.Equal(a.Id, store.GroupOf(session.Id));
        Assert.False(store.IsArchived(session.Id));
        Assert.Throws<InvalidOperationException>(() => store.ApplyOrganizationSnapshot([b], new Dictionary<string, (string?, bool)>()));
        Assert.Equal(a.Id, new SessionStore(Path.Combine(root, "sessions")).ExportOrganizationSnapshot().Sessions[session.Id].GroupId);
        store.End();
        var ungrouped = store.Begin();
        store.ApplyDeliveOrganization([b], new Dictionary<string, string> { [ungrouped.Id] = b.Id });
        Assert.Null(store.GroupOf(ungrouped.Id));
    }

    [Fact]
    public void FailedWritesAndStaleEditsDoNotReplaceExistingTerms()
    {
        var file = Path.Combine(root, "glossary.json");
        var glossary = new Glossary(file, _ => true);
        var term = new GlossaryTerm { Text = "Term", Misheard = ["old"] };
        Assert.Equal(GlossaryWriteResult.Saved, glossary.SaveIn("p", term));
        Assert.Equal(GlossaryWriteResult.Conflict, glossary.SaveIn("p", new() { Text = "term" }));
        var stale = term.Clone();
        term.Note = "updated";
        Assert.Equal(GlossaryWriteResult.Saved, glossary.SaveIn("p", term, stale));
        Assert.Equal(GlossaryWriteResult.Conflict, glossary.SaveIn("p", stale, stale));
        Directory.CreateDirectory(Path.ChangeExtension(file, ".projects.json") + ".tmp");
        Assert.Equal(GlossaryWriteResult.Failed, glossary.DeleteIn("p", term));
        Assert.Equal(GlossaryWriteResult.Failed, glossary.SaveIn("p", new() { Text = "Unsaved" }));
        Assert.Equal("updated", Assert.Single(glossary.TermsIn("p")).Note);
        Assert.Equal("updated", Assert.Single(new Glossary(file, _ => true).TermsIn("p")).Note);
    }
}
