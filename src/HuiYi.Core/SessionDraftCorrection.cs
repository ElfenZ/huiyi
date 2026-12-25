using System.Text.Json;

namespace HuiYi;

/// A UTF-16 span in one displayed source line or cleaned paragraph, tied to exactly the text shown.
public sealed record DraftSelection(MeetingDraft Draft, string ContainerText, int Start, int Length,
    string? LineId = null, int? ParagraphIndex = null, int? FlagIndex = null);

public sealed record DraftCorrectionCandidate(int Id, MeetingDraft Draft, string? LineId, int? ParagraphIndex,
    int Start, string Text, string Context, double Time);

/// Identifies revisions of the two drafts that must travel together. Older meetings omit this field.
public sealed record DraftReview(Guid Revision, IReadOnlyList<Guid> Ancestors,
    string? BaseTranscriptSource = null, string? BaseCleanedVersion = null);

/// An alternative pair preserved when another device has independently changed either draft.
public sealed record DraftConflict(Guid? Revision, List<TranscriptLine> Lines, CleanTranscript? Cleaned);

public sealed partial class SessionStore
{
    public sealed class DraftCorrectionPreview
    {
        internal TranscriptPreview Transcript { get; }
        public DraftSelection Selection { get; }
        public IReadOnlyList<DraftCorrectionCandidate> Candidates { get; }
        public DraftCorrectionCandidate? DefaultCandidate { get; }
        public string OriginalText { get; }

        internal DraftCorrectionPreview(TranscriptPreview transcript, DraftSelection selection,
            List<DraftCorrectionCandidate> candidates, bool verified, string originalText)
        {
            Transcript = transcript;
            Selection = selection;
            Candidates = candidates.AsReadOnly();
            DefaultCandidate = verified && candidates.Count == 1 ? candidates[0] : null;
            OriginalText = originalText;
        }
    }

    internal sealed record DraftLineUndo(string Id, string Source, string AppliedSource, List<LineFix>? Fixes,
        string? Translation, bool? TranslationStale, string? OriginalSource);
    internal sealed record DraftCorrectionUndo(Guid Revision, DraftLineUndo? Line, int? ParagraphIndex,
        CleanParagraph? Paragraph, CleanParagraph? AppliedParagraph, bool NotesStale, string? NotesVersion,
        bool CleanedStale, string? CleanedSource, string? NotesSource, Dictionary<int, string>? NotesNames, bool? NotesTextStale = null);

    public DraftCorrectionPreview? PreviewDraftCorrection(string id, DraftSelection selection)
    {
        var preview = PreviewTranscript(id);
        if (preview == null || selection.Start < 0 || selection.Length <= 0
            || selection.Start > selection.ContainerText.Length - selection.Length) return null;
        var meeting = preview.Meeting;
        var selected = selection.ContainerText.Substring(selection.Start, selection.Length);
        var paragraphs = meeting.Cleaned?.Paragraphs;
        var currentLines = meeting.Lines.ToLookup(line => line.Id, StringComparer.Ordinal);
        var candidates = new List<DraftCorrectionCandidate>();
        var verified = false;
        string original;

        if (selection.Draft == MeetingDraft.Cleaned)
        {
            if (selection.ParagraphIndex is not { } index || paragraphs == null || index < 0 || index >= paragraphs.Count)
                return null;
            var paragraph = paragraphs[index];
            if (paragraph.Text != selection.ContainerText || !MatchesSelectedFlag(paragraph, selection)) return null;
            var sources = paragraph.Lines.SelectMany(lineId => currentLines[lineId]).ToArray();
            original = CleanupPrompt.Join(paragraph.SourceLines?.Select(x => x.OriginalText)
                ?? sources.Select(line => line.OriginalSource ?? line.Src));
            if (original.Length == 0) original = paragraph.OriginalText ?? paragraph.Text;
            foreach (var line in sources)
            {
                if (currentLines[line.Id].Count() != 1) continue;
                var spellings = paragraph.SourceLines?.FirstOrDefault(source => source.Id == line.Id)?.Replacements?
                    .Where(change => change.To == selected).Select(change => change.From) ?? [];
                foreach (var word in spellings.Prepend(selected).Distinct(StringComparer.Ordinal))
                    foreach (var start in DraftOccurrences(line.Src, word))
                        candidates.Add(new(candidates.Count, MeetingDraft.Transcript, line.Id, null, start, word, line.Src, line.T));
            }
            verified = IsVerifiedParagraph(meeting, paragraph, currentLines) && !DraftOccurrences(paragraph.Text, selected).Skip(1).Any();
        }
        else if (selection.Draft == MeetingDraft.Transcript)
        {
            var lines = currentLines[selection.LineId ?? ""].ToArray();
            if (lines.Length != 1 || lines[0].Src != selection.ContainerText || selection.FlagIndex != null) return null;
            original = lines[0].OriginalSource ?? lines[0].Src;
            if (paragraphs != null)
                for (var i = 0; i < paragraphs.Count; i++)
                {
                    var paragraph = paragraphs[i];
                    if (!paragraph.Lines.Contains(lines[0].Id)) continue;
                    var spellings = paragraph.SourceLines?.FirstOrDefault(source => source.Id == lines[0].Id)?.Replacements?
                        .Where(change => change.From == selected && change.Start == selection.Start).Select(change => change.To) ?? [];
                    foreach (var word in spellings.Prepend(selected).Distinct(StringComparer.Ordinal))
                        foreach (var start in DraftOccurrences(paragraph.Text, word))
                            candidates.Add(new(candidates.Count, MeetingDraft.Cleaned, null, i, start, word, paragraph.Text, paragraph.T));
                }
            // Another source line in the same paragraph can contain the same phrase. A single
            // cleaned hit alone is then not evidence that it came from the selected raw line.
            if (candidates.Count == 1 && candidates[0].ParagraphIndex is { } index)
            {
                var paragraph = paragraphs![index];
                var cleanedWord = candidates[0].Text;
                verified = IsVerifiedParagraph(meeting, paragraph, currentLines)
                    && paragraph.Lines.SelectMany(lineId => currentLines[lineId])
                        .Sum(line => DraftOccurrences(line.Src, selected).Count()) == 1
                    && paragraph.SourceLines!.Sum(source => DraftOccurrences(source.CurrentText, cleanedWord).Count()
                        + (source.Replacements?.Count(change => change.To == cleanedWord) ?? 0)) == 1;
            }
        }
        else return null;

        return new(preview, selection, candidates, verified, original);
    }

    private static bool IsVerifiedParagraph(Session session, CleanParagraph paragraph, ILookup<string, TranscriptLine> byId) =>
        session.LocalTranscript?.CleanedStale != true && HasVerifiedPositions(paragraph) && HasMatchingParagraphSource(paragraph, byId);

    private static bool HasMatchingParagraphSource(CleanParagraph paragraph, ILookup<string, TranscriptLine> byId) =>
        paragraph.SourceLines is { Count: > 0 } sources && sources.Select(source => source.Id).SequenceEqual(paragraph.Lines, StringComparer.Ordinal)
        && sources.All(source => byId[source.Id].Count() == 1 && byId[source.Id].First().Src == source.CurrentText);

    private static bool HasVerifiedPositions(CleanParagraph paragraph) => paragraph.SourceUnverified != true
        // Older edited drafts did not record whether a changed occurrence was checked against both sides.
        && (paragraph.SourceUnverified == false || paragraph.OriginalText == null || paragraph.OriginalText == paragraph.Text);

    internal static IEnumerable<int> DraftOccurrences(string text, string word, StringComparison comparison = StringComparison.Ordinal)
    {
        if (word.Length == 0) yield break;
        for (var start = 0; start <= text.Length - word.Length;)
        {
            var at = text.IndexOf(word, start, comparison);
            if (at < 0) yield break;
            if (Matches(text, at, word)) yield return at;
            start = at + 1;
        }
    }

    private static bool MatchesSelectedFlag(CleanParagraph paragraph, DraftSelection selection)
    {
        if (selection.FlagIndex is not { } index) return true;
        if (paragraph.Flags is not { } flags || index < 0 || index >= flags.Count) return false;
        var flag = flags[index];
        return selection.Length == flag.Text.Length
            && paragraph.Text.AsSpan(selection.Start, selection.Length).SequenceEqual(flag.Text)
            && (flag.Start == null || flag.Start == selection.Start);
    }

    /// Passing null is the user's explicit choice to change only the selected draft. Cancel by not applying.
    /// An unchanged replacement confirms the selected wording and can resolve its pending flag.
    public TranscriptChange ApplyDraftCorrection(DraftCorrectionPreview preview, string replacement, int? candidateId)
    {
        if (string.IsNullOrWhiteSpace(replacement)) return TranscriptChange.Empty;
        var candidate = candidateId is { } id ? preview.Candidates.FirstOrDefault(item => item.Id == id) : null;
        if (candidateId != null && candidate == null) return TranscriptChange.Conflict;
        TranscriptChange result;
        lock (gate)
        {
            if (MatchTranscript(preview.Transcript) is not { } current || pendingTranscriptEndings.ContainsKey(current.Id)
                || !ReferenceEquals(current.Cleaned, preview.Transcript.Meeting.Cleaned)
                || current.DraftReview?.Revision != preview.Transcript.Meeting.DraftReview?.Revision) return TranscriptChange.Conflict;
            var next = Snapshot(current.Id)!;
            var selection = preview.Selection;
            var paragraphIndex = selection.Draft == MeetingDraft.Cleaned ? selection.ParagraphIndex : candidate?.ParagraphIndex;
            var lineId = selection.Draft == MeetingDraft.Transcript ? selection.LineId : candidate?.LineId;
            var prior = current.LocalTranscript;
            DraftLineUndo? lineUndo = null;
            CleanReplacement? sourceEdit = null;
            var sourceChanged = false;
            if (lineId != null)
            {
                var line = next.Lines.Single(item => item.Id == lineId);
                var start = selection.Draft == MeetingDraft.Transcript ? selection.Start : candidate!.Start;
                var length = selection.Draft == MeetingDraft.Transcript ? selection.Length : candidate!.Text.Length;
                var selected = line.Src.Substring(start, length);
                if (selected != replacement)
                {
                    var edited = ReplaceSpan(line.Src, start, length, replacement);
                    lineUndo = new(line.Id, line.Src, edited, line.Fixes, line.Dst, line.TranslationStale, line.OriginalSource);
                    sourceEdit = new(start, selected, replacement);
                    line.OriginalSource ??= line.Src;
                    line.Src = edited;
                    line.Fixes = LineFix.Merge(line.Fixes, [new() { From = selected, To = replacement }]);
                    if (!string.IsNullOrWhiteSpace(line.Dst)) line.TranslationStale = true;
                    sourceChanged = true;
                }
            }
            CleanParagraph? beforeParagraph = null;
            CleanParagraph? appliedParagraph = null;
            if (paragraphIndex is { } index)
            {
                beforeParagraph = next.Cleaned!.Paragraphs[index];
                var start = selection.Draft == MeetingDraft.Cleaned ? selection.Start : candidate!.Start;
                var length = selection.Draft == MeetingDraft.Cleaned ? selection.Length : candidate!.Text.Length;
                appliedParagraph = CorrectParagraph(beforeParagraph, start, length, replacement, selection.FlagIndex,
                    sourceChanged && prior?.CleanedStale != true ? next.Lines.Single(item => item.Id == lineId) : null,
                    lineUndo, sourceEdit, next.Lines, candidate != null && preview.DefaultCandidate?.Id == candidate.Id);
                next.Cleaned = ReplaceParagraph(next.Cleaned, index, appliedParagraph);
            }
            if (!sourceChanged && appliedParagraph == null) return TranscriptChange.Empty;

            var revision = AdvanceDraftReview(next, current);
            var originalHash = sourceChanged || current.Cleaned?.SyncTranscriptSource != null ? TranscriptHash(current) : null;
            var wasCleanedStale = prior?.CleanedStale == true || current.Cleaned?.SyncTranscriptSource is { } oldSource && oldSource != originalHash;
            var nextCleanedStale = wasCleanedStale || sourceChanged && next.Cleaned != null && paragraphIndex == null;
            if (sourceChanged)
            {
                next.NotesTextStale = null;
                BindOldDrafts(next, originalHash!);
                if (next.Cleaned != null && !nextCleanedStale)
                    next.Cleaned.SyncTranscriptSource = TranscriptHash(next);
            }
            var undo = new DraftCorrectionUndo(revision, lineUndo, paragraphIndex, beforeParagraph, appliedParagraph,
                prior?.NotesStale == true, Stamp(next.Notes), wasCleanedStale, current.Cleaned?.SyncTranscriptSource,
                current.Notes?.SyncTranscriptSource, prior?.NotesNames, current.NotesTextStale);
            next.LocalTranscript = (prior ?? new(Guid.Empty, null, false)) with
            {
                Revision = revision, Correction = null, DraftUndo = undo,
                NotesStale = prior?.NotesStale == true || sourceChanged && current.Notes is { IsEmpty: false },
                NotesNames = prior?.NotesStale == true ? prior.NotesNames : sourceChanged ? SpeakerLabels.Names(current) : null,
                CleanedStale = nextCleanedStale,
            };
            result = SaveDraftCorrection(current, next, sourceChanged, appliedParagraph != null);
        }
        PublishCorrection(result);
        return result;
    }

    private static CleanParagraph CorrectParagraph(CleanParagraph before, int start, int length, string replacement,
        int? selectedFlag, TranscriptLine? line, DraftLineUndo? lineUndo, CleanReplacement? edit,
        IReadOnlyList<TranscriptLine> currentLines, bool counterpartVerified)
    {
        var edited = ReplaceSpan(before.Text, start, length, replacement);
        var flags = new List<CleanFlag>();
        if (before.Flags is { } originalFlags)
            for (var i = 0; i < originalFlags.Count; i++)
            {
                var flag = originalFlags[i];
                var at = flag.Start ?? UniqueDraftOccurrence(before.Text, flag.Text);
                if (selectedFlag != null ? i == selectedFlag : at == start && flag.Text.Length == length) continue;
                int? shifted = at >= start + length ? at + replacement.Length - length : at;
                if (shifted is { } found && (found > edited.Length - flag.Text.Length
                    || !edited.AsSpan(found, flag.Text.Length).SequenceEqual(flag.Text))) shifted = null;
                flags.Add(new() { Text = flag.Text, Note = flag.Note, Start = shifted, Suggestions = flag.Suggestions });
            }
        var byId = currentLines.ToLookup(item => item.Id, StringComparer.Ordinal);
        var sources = before.SourceLines?.Select(source => line != null && lineUndo != null && edit != null
            && source.Id == line.Id && source.CurrentText == lineUndo.Source
                ? UpdateReviewedSource(source, line.Src, edit) : source).ToList()
            ?? before.Lines.SelectMany(id => byId[id]).Select(raw => new CleanSourceLine(raw.Id, raw.OriginalSource ?? raw.Src, raw.Src, null)).ToList();
        // An unchanged spelling can now refer to a different occurrence elsewhere in the draft.
        // Only a verified bilateral edit leaves the paragraph eligible for automatic matching.
        var textChanged = edited != before.Text;
        var unverified = before.SourceLines == null || !HasVerifiedPositions(before) || textChanged && !counterpartVerified;
        return new()
        {
            Lines = before.Lines, T = before.T, Text = edited, Kept = before.Kept, Flags = flags.Count == 0 ? null : flags,
            OriginalText = before.OriginalText ?? before.Text, Reviewed = true,
            SourceLines = sources, SourceUnverified = unverified ? true : textChanged ? false : before.SourceUnverified,
        };
    }

    private static CleanSourceLine UpdateReviewedSource(CleanSourceLine source, string current, CleanReplacement edit)
    {
        var end = edit.Start + edit.From.Length;
        var delta = edit.To.Length - edit.From.Length;
        var remaining = source.Replacements?.Where(change => change.Start + change.From.Length <= edit.Start || change.Start >= end)
            .Select(change => change.Start >= end ? change with { Start = change.Start + delta } : change).ToList();
        return source with { CurrentText = current, Replacements = remaining is { Count: > 0 } ? remaining : null };
    }

    internal static int? UniqueDraftOccurrence(string text, string word)
    {
        var matches = DraftOccurrences(text, word).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private static string ReplaceSpan(string text, int start, int length, string replacement) =>
        string.Concat(text.AsSpan(0, start), replacement, text.AsSpan(start + length));

    private static CleanTranscript ReplaceParagraph(CleanTranscript cleaned, int index, CleanParagraph paragraph)
    {
        var paragraphs = cleaned.Paragraphs.ToList();
        paragraphs[index] = paragraph;
        return new() { Paragraphs = paragraphs, Covered = cleaned.Covered, UpdatedAt = DateTime.UtcNow, SyncTranscriptSource = cleaned.SyncTranscriptSource };
    }

    private static Guid AdvanceDraftReview(Session next, Session source)
    {
        var before = source.DraftReview;
        var revision = Guid.NewGuid();
        next.DraftReview = before == null
            ? new(revision, [], TranscriptHash(source), Stamp(source.Cleaned))
            : before with { Revision = revision, Ancestors = [..before.Ancestors, before.Revision] };
        return revision;
    }

    internal static bool IsReviewBase(Session candidate, DraftReview review) => candidate.DraftReview == null
        && review.BaseTranscriptSource == TranscriptHash(candidate) && review.BaseCleanedVersion == Stamp(candidate.Cleaned);

    private static void BindOldDrafts(Session target, string transcriptHash, bool bindNotes = true)
    {
        if (bindNotes && target.Notes is { IsEmpty: false, SyncTranscriptSource: null } notes)
        {
            target.Notes = notes.ShallowCopy();
            target.Notes.SyncTranscriptSource = transcriptHash;
        }
        if (target.Cleaned is { Paragraphs.Count: > 0 } cleaned)
        {
            target.Cleaned = cleaned.ShallowCopy();
            target.Cleaned.SyncTranscriptSource ??= transcriptHash;
        }
    }

    // Called before independent sentence edits so stale draft provenance survives cloud sync.
    private static void InvalidateDraftsAfterLineEdit(Session session, bool sourceTextOnly = false)
    {
        var prior = session.LocalTranscript;
        var revision = AdvanceDraftReview(session, session);
        var hasNotes = session.Notes is { IsEmpty: false };
        var hasCleaned = session.Cleaned is { Paragraphs.Count: > 0 };
        var historicalNotes = prior?.NotesStale == true || !sourceTextOnly && hasNotes;
        // A sentence edit invalidates the notes' text, not its speaker mapping or object identity.
        if (sourceTextOnly && hasNotes && !historicalNotes) session.NotesTextStale = true;
        else if (!sourceTextOnly) session.NotesTextStale = null;
        if (hasCleaned || !sourceTextOnly && hasNotes)
            BindOldDrafts(session, TranscriptHash(session), bindNotes: !sourceTextOnly);
        session.LocalTranscript = (prior ?? new(Guid.Empty, null, false)) with
        {
            Revision = revision,
            NotesStale = historicalNotes,
            NotesNames = prior?.NotesStale == true ? prior.NotesNames : historicalNotes ? SpeakerLabels.Names(session) : null,
            CleanedStale = hasCleaned,
        };
    }

    /// Replaces every exact, non-overlapping occurrence in the raw transcript as one durable edit.
    /// Returns zero when nothing was changed or the edit could not be saved.
    public int CorrectMeeting(string sessionId, string heard, string right)
    {
        if (heard.Length == 0 || heard == right) return 0;
        var count = 0;
        TranscriptChange result;
        lock (gate)
        {
            if (Get(sessionId) is not { } current) return 0;
            Session? next = null;
            for (var i = 0; i < current.Lines.Count; i++)
            {
                var occurrences = Glossary.CountOf(current.Lines[i].Src, heard);
                if (occurrences == 0) continue;
                if (next == null)
                {
                    next = Snapshot(sessionId)!;
                    InvalidateDraftsAfterLineEdit(next);
                }
                var line = next.Lines[i];
                line.OriginalSource ??= line.Src;
                line.Src = line.Src.Replace(heard, right, StringComparison.Ordinal);
                line.Fixes = LineFix.Merge(line.Fixes, [new() { From = heard, To = right }]);
                if (!string.IsNullOrWhiteSpace(line.Dst)) line.TranslationStale = true;
                count += occurrences;
            }
            if (next == null) return 0;
            result = SaveDraftCorrection(current, next, transcriptChanged: true, cleanedChanged: false);
        }
        PublishCorrection(result);
        return result == TranscriptChange.Success ? count : 0;
    }

    public bool HasDraftCorrectionUndo(string id)
    {
        lock (gate) return Get(id) is { DraftReview: { } review, LocalTranscript.DraftUndo: { } undo }
            && review.Revision == undo.Revision;
    }

    public TranscriptChange UndoDraftCorrection(string id)
    {
        TranscriptChange result;
        lock (gate)
        {
            if (Get(id) is not { EndedAt: not null, LocalTranscript: { DraftUndo: { } undo } state } current)
                return TranscriptChange.NoBackup;
            if (current.DraftReview?.Revision != undo.Revision || LiveId == id || pendingTranscriptEndings.ContainsKey(id))
                return TranscriptChange.Conflict;
            var next = Snapshot(id)!;
            if (undo.Line is { } original)
            {
                if (next.Lines.SingleOrDefault(line => line.Id == original.Id) is not { } line
                    || line.Src != original.AppliedSource) return TranscriptChange.Conflict;
                (line.Src, line.Fixes, line.OriginalSource) = (original.Source, original.Fixes, original.OriginalSource);
                line.TranslationStale = line.Dst == original.Translation ? original.TranslationStale
                    : !string.IsNullOrWhiteSpace(line.Dst) ? true : null;
            }
            var notesAreOriginal = undo.NotesVersion != null && undo.NotesVersion == Stamp(current.Notes);
            var notesStale = undo.Line == null ? state.NotesStale
                : notesAreOriginal ? undo.NotesStale
                : current.Notes is { IsEmpty: false } notes
                    && (notes.SyncTranscriptSource != TranscriptHash(next) || undo.NotesVersion == null && undo.NotesStale);
            if (notesAreOriginal && next.Notes != null && undo.Line != null)
            {
                next.NotesTextStale = undo.NotesTextStale;
                next.Notes = next.Notes.ShallowCopy();
                next.Notes.SyncTranscriptSource = undo.NotesSource;
            }
            if (undo.ParagraphIndex is { } index)
            {
                if (next.Cleaned == null || index >= next.Cleaned.Paragraphs.Count
                    || JsonSerializer.Serialize(next.Cleaned.Paragraphs[index], Json.Options) != JsonSerializer.Serialize(undo.AppliedParagraph, Json.Options))
                    return TranscriptChange.Conflict;
                next.Cleaned = ReplaceParagraph(next.Cleaned, index, undo.Paragraph!);
                next.Cleaned.SyncTranscriptSource = undo.CleanedSource;
            }
            else if (undo.Line != null && next.Cleaned?.SyncTranscriptSource == TranscriptHash(next) && next.Cleaned != null)
            {
                next.Cleaned = next.Cleaned.ShallowCopy();
                next.Cleaned.SyncTranscriptSource = undo.CleanedSource;
            }
            var revision = AdvanceDraftReview(next, current);
            next.LocalTranscript = state with
            {
                Revision = revision, DraftUndo = null,
                NotesStale = notesStale,
                CleanedStale = undo.CleanedStale || undo.ParagraphIndex == null && undo.Line != null
                    && next.Cleaned?.SyncTranscriptSource != undo.CleanedSource,
                NotesNames = !notesStale ? null : notesAreOriginal ? undo.NotesNames : state.NotesNames ?? SpeakerLabels.Names(current),
            };
            result = SaveDraftCorrection(current, next, undo.Line != null, undo.ParagraphIndex != null);
        }
        PublishCorrection(result);
        return result;
    }

    private TranscriptChange SaveDraftCorrection(Session current, Session next, bool transcriptChanged, bool cleanedChanged)
    {
        try { WriteSessionLocked(current.Id, next, durable: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.Debug($"store: draft correction save failed ({e.GetType().Name})");
            return TranscriptChange.SaveFailed;
        }
        current.Lines = next.Lines;
        current.Cleaned = next.Cleaned;
        current.Notes = next.Notes;
        current.NotesTextStale = next.NotesTextStale;
        current.LocalTranscript = next.LocalTranscript;
        current.DraftReview = next.DraftReview;
        if (transcriptChanged) QueueGroupExport(current, MeetingDraft.Transcript, next.GroupExportDestination);
        if (cleanedChanged) QueueGroupExport(current, MeetingDraft.Cleaned, next.GroupExportDestination);
        return TranscriptChange.Success;
    }
}
