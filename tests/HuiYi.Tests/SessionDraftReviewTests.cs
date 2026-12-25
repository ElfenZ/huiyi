using System.Text.Json;
using HuiYi.Sync;

namespace HuiYi.Tests;

public sealed class SessionDraftReviewTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "huiyi-draft-review-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task SearchReturnsEveryMatchingDraftAndRespectsScopeArchiveAndCancellation()
    {
        var store = new SessionStore(root);
        var first = Meeting(store, "source words", "only in the cleaned draft");
        var second = Meeting(store, "other words", "other cleaned draft");
        store.Rename(second, "project title");
        store.SetNotes(second, new MeetingNotes { Summary = "Project notes" });
        store.Mutate(second, s => s.Lines[0].Dst = "project translated");
        store.SetArchived(second, true);

        var only = Assert.Single(await store.SearchLibraryAsync(" CLEANED ", SessionSearchScope.Cleaned, false));
        Assert.Equal(new SessionSearchHit(first, SessionSearchScope.Cleaned), only);
        Assert.Empty(await store.SearchLibraryAsync("cleaned", SessionSearchScope.Transcript, null));
        var all = Assert.Single(await store.SearchLibraryAsync("project", SessionSearchScope.All, null));
        Assert.Equal(new SessionSearchHit(second, SessionSearchScope.Title | SessionSearchScope.Notes | SessionSearchScope.Transcript), all);
        Assert.Empty(await store.SearchLibraryAsync("project", SessionSearchScope.All, false));
        Assert.Single(await store.SearchLibraryAsync("project", SessionSearchScope.Transcript, true));

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            store.SearchLibraryAsync("project", SessionSearchScope.All, null, cancellation.Token));
    }

    [Theory]
    [InlineData(MeetingDraft.Transcript)]
    [InlineData(MeetingDraft.Cleaned)]
    public void UniqueVerifiedCorrectionUpdatesBothDraftsAndUndoSurvivesReopen(MeetingDraft draft)
    {
        var store = new SessionStore(root);
        var id = Meeting(store, "林层说今天交付", "林层说今天交付。", flagged: true);
        var saved = store.Snapshot(id)!;
        var preview = store.PreviewDraftCorrection(id, Select(saved, draft, "林层"))!;
        var candidate = Assert.Single(preview.Candidates);
        Assert.Equal(candidate, preview.DefaultCandidate);
        Assert.Contains("林层", preview.OriginalText);
        Assert.Equal(SessionStore.TranscriptChange.Success, store.ApplyDraftCorrection(preview, "林岑", candidate.Id));
        Assert.Equal(SessionStore.TranscriptChange.Conflict, store.ApplyDraftCorrection(preview, "林岑", candidate.Id));

        var reopened = new SessionStore(root);
        var edited = reopened.Snapshot(id)!;
        Assert.Equal("林岑说今天交付", edited.Lines[0].Src);
        Assert.Equal("林层说今天交付", edited.Lines[0].OriginalSource);
        Assert.True(edited.Lines[0].TranslationStale);
        Assert.Equal("林岑说今天交付。", edited.Cleaned!.Paragraphs[0].Text);
        Assert.Null(edited.Cleaned.Paragraphs[0].Flags);
        Assert.NotNull(edited.DraftReview);
        Assert.True(reopened.HasDraftCorrectionUndo(id));
        Assert.Equal(SessionStore.TranscriptChange.Success, reopened.UndoDraftCorrection(id));
        var undone = reopened.Snapshot(id)!;
        Assert.Equal(saved.Lines[0].Src, undone.Lines[0].Src);
        Assert.Null(undone.Lines[0].TranslationStale);
        Assert.Equal(saved.Cleaned!.Paragraphs[0].Text, undone.Cleaned!.Paragraphs[0].Text);
        Assert.Equal("林层", Assert.Single(undone.Cleaned.Paragraphs[0].Flags!).Text);
        Assert.Contains(edited.DraftReview!.Revision, undone.DraftReview!.Ancestors);
    }

    [Fact]
    public void AFailedDurableWriteDoesNotPublishEitherDraftOrResolveItsFlag()
    {
        var store = new SessionStore(root);
        var id = Meeting(store, "林层说今天交付", "林层说今天交付。", flagged: true);
        var before = store.Snapshot(id)!;
        var preview = store.PreviewDraftCorrection(id, Select(before, MeetingDraft.Cleaned, "林层"))!;
        var path = Path.Combine(store.SessionFolder(id), "session.json");
        var original = File.ReadAllText(path);
        Directory.CreateDirectory(path + ".tmp");

        Assert.Equal(SessionStore.TranscriptChange.SaveFailed, store.ApplyDraftCorrection(preview, "林岑", preview.DefaultCandidate!.Id));
        var visible = store.Snapshot(id)!;
        Assert.Equal(before.Lines[0].Src, visible.Lines[0].Src);
        Assert.Equal(before.Cleaned!.Paragraphs[0].Text, visible.Cleaned!.Paragraphs[0].Text);
        Assert.Single(visible.Cleaned.Paragraphs[0].Flags!);
        Assert.Null(visible.DraftReview);
        Assert.Equal(original, File.ReadAllText(path));
    }

    [Fact]
    public void RepeatedWordRequiresAChoiceAndKeepingTheWordOnlyClearsItsFlag()
    {
        var store = new SessionStore(root);
        var id = Meeting(store, "林层说林层到了", "林层说林层到了。", flagged: true);
        var meeting = store.Snapshot(id)!;
        var selection = Select(meeting, MeetingDraft.Cleaned, "林层") with { Start = 3, FlagIndex = 1 };
        var preview = store.PreviewDraftCorrection(id, selection)!;
        Assert.Null(preview.DefaultCandidate);
        Assert.Equal([0, 3], preview.Candidates.Select(candidate => candidate.Start));
        Assert.All(preview.Candidates, candidate => Assert.Equal(meeting.Lines[0].Src, candidate.Context));
        Assert.Equal(SessionStore.TranscriptChange.Success, store.ApplyDraftCorrection(preview, "林层", null));
        var reviewed = store.Snapshot(id)!;
        Assert.Equal(meeting.Lines[0].Src, reviewed.Lines[0].Src);
        Assert.Equal(meeting.Cleaned!.Paragraphs[0].Text, reviewed.Cleaned!.Paragraphs[0].Text);
        Assert.Equal(0, Assert.Single(reviewed.Cleaned.Paragraphs[0].Flags!).Start);
    }

    [Fact]
    public void LegacyOrStaleSourceNeverEnablesDefaultSync()
    {
        var store = new SessionStore(root);
        var id = Meeting(store, "林层说今天交付", "林层说今天交付。", mapped: false);
        var meeting = store.Snapshot(id)!;
        var legacy = store.PreviewDraftCorrection(id, Select(meeting, MeetingDraft.Cleaned, "林层"))!;
        Assert.Single(legacy.Candidates);
        Assert.Null(legacy.DefaultCandidate);
        Assert.True(store.UpdateLineText(id, "line", "林层说明天交付"));
        Assert.Same(meeting.Notes, store.Get(id)!.Notes);
        Assert.True(store.NotesNeedRefresh(id));
        Assert.False(store.NotesUseOldTranscript(id));
        Assert.False(TranscriptExport.IsAvailable(store.Snapshot(id)!, MeetingDraft.Notes));
        Assert.False(TranscriptExport.IsAvailable(store.Snapshot(id)!, MeetingDraft.Cleaned));
        Assert.Equal(SessionStore.TranscriptChange.Conflict, store.ApplyDraftCorrection(legacy, "林岑", null));
        var stale = store.Snapshot(id)!;
        var rechecked = store.PreviewDraftCorrection(id, Select(stale, MeetingDraft.Cleaned, "林层"))!;
        Assert.Single(rechecked.Candidates);
        Assert.Null(rechecked.DefaultCandidate);
    }

    [Fact]
    public void SentenceEditStaysPendingAcrossSyncWithoutFreezingSpeakerNamesUntilNotesAreRegenerated()
    {
        var store = new SessionStore(root);
        var id = Meeting(store, "原有内容", "原有内容。");
        Assert.True(store.UpdateLineText(id, "line", "已经修改的内容"));
        var reopened = new SessionStore(root);
        var peer = new SessionStore(Path.Combine(root, "peer"));
        Assert.True(peer.UpsertSynced(WireCopy(reopened.Snapshot(id)!)));
        Assert.True(peer.NotesNeedRefresh(id));
        Assert.False(peer.NotesUseOldTranscript(id));
        Assert.False(TranscriptExport.IsAvailable(peer.Snapshot(id)!, MeetingDraft.Notes));

        Assert.True(peer.TrySetGeneratedNotes(peer.Snapshot(id)!, new()
        {
            Summary = "新纪要", UpdatedAt = DateTime.UtcNow.AddMinutes(1), Covered = 1, Final = true,
        }));
        Assert.True(reopened.UpsertSynced(WireCopy(peer.Snapshot(id)!)));
        Assert.False(reopened.NotesNeedRefresh(id));
        Assert.False(reopened.NotesUseOldTranscript(id));
        Assert.True(TranscriptExport.IsAvailable(reopened.Snapshot(id)!, MeetingDraft.Notes));
    }

    [Fact]
    public void GenerationRejectsAnInFlightEditAndPreservesAlreadyReviewedParagraphs()
    {
        var store = new SessionStore(root);
        var id = Meeting(store, "林层说今天交付", "林层说今天交付。", flagged: true);
        var inFlight = store.Snapshot(id)!;
        var preview = store.PreviewDraftCorrection(id, Select(inFlight, MeetingDraft.Cleaned, "林层"))!;
        Assert.Equal(SessionStore.TranscriptChange.Success, store.ApplyDraftCorrection(preview, "林岑", null));
        Assert.False(store.TrySetGeneratedCleanup(inFlight, Draft("林层说今天交付", "旧结果")));

        var edited = store.Snapshot(id)!;
        Assert.True(store.TrySetGeneratedCleanup(edited, Draft("林层说今天交付", "新模型结果")));
        Assert.Equal("林岑说今天交付。", store.Get(id)!.Cleaned!.Paragraphs[0].Text);
        Assert.True(store.UpdateLineText(id, "line", "林层说明天交付"));
        Assert.False(store.TrySetGeneratedCleanup(store.Snapshot(id)!, Draft("林层说明天交付", "改写的来源")));
        Assert.Equal("林岑说今天交付。", store.Get(id)!.Cleaned!.Paragraphs[0].Text);
    }

    [Fact]
    public void SharedGlossaryCopyRejectsAmbiguityAndNumbersAndRatifiesFallbackAgainstOriginal()
    {
        const string source = "林层看网管，计划5台，已确认秦初。";
        var lines = new List<TranscriptLine> { new() { Id = "line", Src = source, Fixes = [new() { From = "秦楚", To = "秦初" }] } };
        var input = SessionStore.PrepareDraftGlossary(lines,
        [
            new() { Text = "林岑", Misheard = ["林层"] },
            new() { Text = "网络馆", Misheard = ["网管"] }, new() { Text = "网关", Misheard = ["网管"] },
            new() { Text = "6台", Misheard = ["5台"] }, new() { Text = "秦楚", Misheard = ["秦初"] },
        ]);
        Assert.Equal(source, lines[0].Src);
        Assert.Equal("林岑看网管，计划5台，已确认秦初。", input.Lines[0].Src);
        Assert.Equal("林岑", Assert.Single(input.Entries[0].Source.Replacements!).To);
        Assert.Equal(["网管", "5台"], input.Entries[0].Pending.Select(flag => flag.Text));
        Assert.DoesNotContain(input.Hints, hint => hint.Contains("6台") || hint.Contains("网关"));
        Assert.False(input.NotesPreserveReviewedTerms(new() { Summary = "林层看网管。" }, null));
        Assert.False(input.NotesPreserveReviewedTerms(new() { Summary = "计划6台。" }, null));
        Assert.True(input.NotesPreserveReviewedTerms(new() { Summary = "林岑看网管，计划5台。" }, null));
        Assert.False(CleanupPrompt.SameNumbers("星期三需要五台", "星期四需要六台"));
        var original = Assert.Single(CleanupPrompt.Paragraphs(lines));
        foreach (var unfaithful in new[] { "林岑看网管，计划6台，已确认秦初。", "林层看网管，计划5台，已确认秦初。", "林岑看网管，计划5台，已确认秦楚。" })
        {
            var paragraph = CleanupPrompt.Paragraph(original, (unfaithful, []), input.Entries, null);
            Assert.True(paragraph.Kept);
            Assert.Equal(input.Lines[0].Src, paragraph.Text);
            Assert.Equal(["网管", "5台"], paragraph.Flags!.Select(flag => flag.Text));
            Assert.Equal(source, Assert.Single(paragraph.SourceLines!).OriginalText);
        }
    }

    [Fact]
    public void CleanedOnlyRenamesDoNotProveThatAReusedNameIsTheSameOccurrence()
    {
        var store = new SessionStore(root);
        const string original = "张三负责，李四复核";
        var id = Meeting(store, original, original);
        foreach (var (from, to) in new[] { ("李四", "王五"), ("张三", "李四") })
        {
            var preview = store.PreviewDraftCorrection(id, Select(store.Snapshot(id)!, MeetingDraft.Cleaned, from))!;
            Assert.Equal(SessionStore.TranscriptChange.Success, store.ApplyDraftCorrection(preview, to, null));
        }
        store = new SessionStore(root);
        foreach (var draft in new[] { MeetingDraft.Cleaned, MeetingDraft.Transcript })
        {
            var preview = store.PreviewDraftCorrection(id, Select(store.Snapshot(id)!, draft, "李四"))!;
            Assert.Single(preview.Candidates);
            Assert.Null(preview.DefaultCandidate);
        }
    }

    [Fact]
    public void UndoAfterReopenDoesNotCreditNotesGeneratedForCorrectedSourceInTheSameSecond()
    {
        var store = new SessionStore(root);
        var id = Meeting(store, "林层说今天交付", "林层说今天交付。", flagged: true);
        var second = new DateTime(2026, 12, 24, 4, 0, 0, DateTimeKind.Utc);
        store.SetNotes(id, new() { Summary = "原文纪要", UpdatedAt = second.AddMilliseconds(1) });
        var preview = store.PreviewDraftCorrection(id, Select(store.Snapshot(id)!, MeetingDraft.Cleaned, "林层"))!;
        Assert.Equal(SessionStore.TranscriptChange.Success, store.ApplyDraftCorrection(preview, "林岑", preview.DefaultCandidate!.Id));
        var rebuilt = new MeetingNotes { Summary = "林岑的纪要", UpdatedAt = second.AddMilliseconds(900), Final = true };
        Assert.True(store.TrySetGeneratedNotes(store.Snapshot(id)!, rebuilt));
        store = new SessionStore(root);
        Assert.Equal(SessionStore.TranscriptChange.Success, store.UndoDraftCorrection(id));
        Assert.Equal("林岑的纪要", store.Get(id)!.Notes!.Summary);
        Assert.True(store.NotesUseOldTranscript(id));
        Assert.False(TranscriptExport.IsAvailable(store.Snapshot(id)!, MeetingDraft.Notes));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("请联系网管；网管中心负责。")]
    public void PendingGlossaryOccurrenceDoesNotSpreadToACanonicalCompound(string? rewritten)
    {
        const string original = "网管中心负责，联系网管";
        var lines = new List<TranscriptLine> { new() { Id = "line", Src = original } };
        var input = SessionStore.PrepareDraftGlossary(lines,
        [new() { Text = "网管中心" }, new() { Text = "网关", Misheard = ["网管"] }, new() { Text = "网络馆", Misheard = ["网管"] }]);
        Assert.Equal(original.LastIndexOf("网管", StringComparison.Ordinal), Assert.Single(input.Entries[0].Pending).Start);
        var draft = CleanupPrompt.Paragraph(Assert.Single(CleanupPrompt.Paragraphs(lines)),
            rewritten == null ? null : (rewritten, [new() { Text = "网管", Note = "模型猜测" }]), input.Entries, null);
        var flag = Assert.Single(draft.Flags!);
        Assert.Equal((rewritten ?? original).IndexOf("联系网管", StringComparison.Ordinal) + 2, flag.Start);
        Assert.Equal(new[] { "网关", "网络馆" }, flag.Suggestions);
    }

    [Fact]
    public void ChineseDecimalChangeRemainsPending()
    {
        const string original = "数量三点五";
        var lines = new List<TranscriptLine> { new() { Id = "line", Src = original } };
        var input = SessionStore.PrepareDraftGlossary(lines, [new() { Text = "三点六", Misheard = ["三点五"] }]);
        Assert.Equal(original, input.Lines[0].Src);
        Assert.Equal("三点五", Assert.Single(input.Entries[0].Pending).Text);
        Assert.False(CleanupPrompt.Faithful(original, "数量三点六"));
    }

    [Fact]
    public void DirectDownloadAndMergeKeepTheReviewedPairRatherThanTheNewerOldDraft()
    {
        var store = new SessionStore(root);
        var id = Meeting(store, "林层说今天交付", "林层说今天交付。", flagged: true);
        var oldRemote = WireCopy(store.Snapshot(id)!);
        oldRemote.Cleaned!.UpdatedAt = DateTime.UtcNow.AddDays(7);
        oldRemote.Cleaned.Paragraphs[0].Text = "另一端重新生成的林层";
        var local = store.Snapshot(id)!;
        var preview = store.PreviewDraftCorrection(id, Select(local, MeetingDraft.Cleaned, "林层"))!;
        Assert.Equal(SessionStore.TranscriptChange.Success, store.ApplyDraftCorrection(preview, "林岑", preview.DefaultCandidate!.Id));
        local = store.Snapshot(id)!;

        Check(SyncEngine.MergeSessions(local, oldRemote, preferLocal: false));
        Assert.True(store.UpsertSynced(oldRemote));
        Check(new SessionStore(root).Snapshot(id)!);
        Assert.True(store.HasDraftCorrectionUndo(id));

        void Check(Session result)
        {
            Assert.Equal(local.DraftReview!.Revision, result.DraftReview!.Revision);
            Assert.Equal("林岑说今天交付", result.Lines[0].Src);
            Assert.Equal("林岑说今天交付。", result.Cleaned!.Paragraphs[0].Text);
            var conflict = Assert.Single(result.DraftConflicts!);
            Assert.Equal("另一端重新生成的林层", conflict.Cleaned!.Paragraphs[0].Text);
            Assert.Equal("林层说今天交付", conflict.Lines[0].Src);
        }
    }

    [Theory]
    [InlineData("manually translated")]
    [InlineData("")]
    public void TranslationOnlyEditSurvivesSameReviewRevisionDuringMergeAndDirectDownload(string translation)
    {
        var store = new SessionStore(root);
        var id = Meeting(store, "林层说今天交付", "林层说今天交付。");
        var preview = store.PreviewDraftCorrection(id, Select(store.Snapshot(id)!, MeetingDraft.Cleaned, "林层"))!;
        Assert.Equal(SessionStore.TranscriptChange.Success, store.ApplyDraftCorrection(preview, "林岑", preview.DefaultCandidate!.Id));
        var corrected = store.Snapshot(id)!;
        Assert.True(store.TrySetGeneratedNotes(corrected, new() { Summary = "林岑的纪要", Final = true }));
        var peer = new SessionStore(Path.Combine(root, "peer"));
        Assert.True(peer.UpsertSynced(WireCopy(store.Snapshot(id)!)));
        peer.Rename(id, "Peer title");
        Assert.True(store.UpdateLineText(id, "line", corrected.Lines[0].Src, translation));
        var local = store.Snapshot(id)!;
        var remote = WireCopy(peer.Snapshot(id)!);
        Assert.Equal(local.DraftReview!.Revision, remote.DraftReview!.Revision);

        Check(SyncEngine.MergeSessions(local, remote, preferLocal: false));
        Check(SyncEngine.MergeSessions(remote, local, preferLocal: true));
        Assert.True(store.UpsertSynced(remote));
        Check(new SessionStore(root).Snapshot(id)!);
        Assert.True(peer.UpsertSynced(WireCopy(local)));
        Check(peer.Snapshot(id)!);

        void Check(Session saved)
        {
            Assert.Equal(translation.Length == 0 ? null : translation, saved.Lines[0].Dst);
            Assert.Null(saved.Lines[0].TranslationStale);
            Assert.Equal("Peer title", saved.Title);
            Assert.Equal("林岑说今天交付。", saved.Cleaned!.Paragraphs[0].Text);
            Assert.True(TranscriptExport.IsAvailable(saved, MeetingDraft.Cleaned));
            Assert.True(TranscriptExport.IsAvailable(saved, MeetingDraft.Notes));
            Assert.Null(saved.DraftConflicts);
        }
    }

    [Fact]
    public void CorrectMeetingCountsExactNonOverlappingMatchesAndOnlyPublishesADurableEdit()
    {
        var store = new SessionStore(root);
        var id = Meeting(store, "aaa Aa", "aaa Aa");
        store.Mutate(id, s =>
        {
            s.Lines.AddRange([
                new() { Id = "second", Src = "aa and aa", OriginalSource = "earlier spelling" },
                new() { Id = "unaffected", Src = "AA", Dst = "unchanged translation" },
            ]);
            s.Cleaned!.Covered = s.Lines.Count;
        });
        var original = store.Snapshot(id)!;
        Assert.Null(original.DraftReview);
        Assert.True(TranscriptExport.IsAvailable(original, MeetingDraft.Cleaned));
        var path = Path.Combine(store.SessionFolder(id), "session.json");
        store.SaveNow(id);
        var before = File.ReadAllText(path);
        var changes = 0;
        store.Changed += () => changes++;
        Directory.CreateDirectory(path + ".tmp");
        Assert.Equal(0, store.CorrectMeeting(id, "aa", "字"));
        Assert.Equal(0, changes);
        Assert.Null(store.Snapshot(id)!.DraftReview);
        Assert.Equal(before, File.ReadAllText(path));
        Assert.Equal("aaa Aa", store.Snapshot(id)!.Lines[0].Src);
        Directory.Delete(path + ".tmp");

        Assert.Equal(3, store.CorrectMeeting(id, "aa", "字"));
        Assert.Equal(1, changes);
        var reopened = new SessionStore(root);
        var saved = reopened.Snapshot(id)!;
        Assert.NotNull(saved.DraftReview);
        Assert.Equal(["字a Aa", "字 and 字", "AA"], saved.Lines.Select(line => line.Src));
        Assert.Equal(["aaa Aa", "earlier spelling", null], saved.Lines.Select(line => line.OriginalSource));
        Assert.Equal("translation", saved.Lines[0].Dst);
        Assert.True(saved.Lines[0].TranslationStale);
        Assert.Null(saved.Lines[1].TranslationStale);
        Assert.Null(saved.Lines[2].TranslationStale);
        Assert.All(saved.Lines.Take(2), line =>
        {
            var fix = Assert.Single(line.Fixes!);
            Assert.Equal(("aa", "字"), (fix.From, fix.To));
        });
        Assert.True(reopened.NotesUseOldTranscript(id));
        Assert.True(saved.LocalTranscript!.CleanedStale);
        Assert.Equal("aaa Aa", Assert.Single(saved.Cleaned!.Paragraphs).Text);

        Assert.Equal(0, reopened.CorrectMeeting(id, "missing", "replacement"));
        Assert.Equal(0, reopened.CorrectMeeting(id, "", "replacement"));
        Assert.Equal(0, reopened.CorrectMeeting(id, "字", "字"));
        Assert.Equal(saved.DraftReview!.Revision, reopened.Snapshot(id)!.DraftReview!.Revision);
    }

    private static Session WireCopy(Session source) => JsonSerializer.Deserialize<Session>(JsonSerializer.Serialize(source, Json.Options), Json.Options)!;

    private static string Meeting(SessionStore store, string source, string cleaned, bool flagged = false, bool mapped = true)
    {
        var session = store.Begin();
        session.Lines = [new() { Id = "line", T = 12, Src = source, Dst = "translation" }];
        session.Notes = new() { Summary = "Initial notes", UpdatedAt = DateTime.UtcNow };
        session.Cleaned = Draft(source, cleaned, flagged, mapped);
        store.End();
        return session.Id;
    }

    private static CleanTranscript Draft(string source, string text, bool flagged = false, bool mapped = true) => new()
    {
        Covered = 1, UpdatedAt = DateTime.UtcNow,
        Paragraphs = [new()
        {
            Lines = ["line"], Text = text, T = 12,
            SourceLines = mapped ? [new("line", source, source, null)] : null,
            Flags = flagged ? SessionStore.DraftOccurrences(text, "林层").Select(start => new CleanFlag { Text = "林层", Start = start }).ToList() : null,
        }],
    };

    private static DraftSelection Select(Session session, MeetingDraft draft, string word)
    {
        var text = draft == MeetingDraft.Transcript ? session.Lines[0].Src : session.Cleaned!.Paragraphs[0].Text;
        return new(draft, text, text.IndexOf(word, StringComparison.Ordinal), word.Length,
            LineId: draft == MeetingDraft.Transcript ? "line" : null,
            ParagraphIndex: draft == MeetingDraft.Cleaned ? 0 : null);
    }

    public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
}
