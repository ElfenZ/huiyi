using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HuiYi;

public sealed partial class SessionStore
{
    public sealed record GlossaryHit(int Id, int Line, int Start, string Source, string Alias, string Target, double Time, string Context, int ContextOffset);
    public sealed record GlossaryCorrectionContext(GlossaryContext Scope, bool Enabled, string? TemplateRevision = null);

    public sealed class GlossaryCorrectionPreview
    {
        internal TranscriptPreview Transcript { get; }
        internal GlossaryCorrectionContext Context { get; }
        internal string Rules { get; }
        public IReadOnlyList<GlossaryHit> Hits { get; }
        public int Ambiguous { get; }
        public bool Enabled => Context.Enabled;
        internal GlossaryCorrectionPreview(TranscriptPreview transcript, GlossaryCorrectionContext context, string rules,
            List<GlossaryHit> hits, int ambiguous) => (Transcript, Context, Rules, Hits, Ambiguous) =
            (transcript, context, rules, hits.AsReadOnly(), ambiguous);
    }

    internal sealed record CorrectionLine(int Index, string Id, string Source, List<LineFix>? Fixes, bool? TranslationStale);
    internal sealed record CorrectionUndo(Guid Revision, string Applied, List<CorrectionLine> Lines,
        string? Notes, string? Cleaned, bool NotesStale, bool CleanedStale, Dictionary<int, string>? NotesNames, bool? NotesTextStale = null);

    public GlossaryCorrectionPreview? PreviewGlossaryCorrection(string id, Glossary glossary, Func<Session, GlossaryCorrectionContext> resolve)
    {
        TranscriptPreview? preview;
        GlossaryCorrectionContext context;
        lock (gate)
        {
            preview = PreviewTranscript(id);
            if (preview == null) return null;
            context = resolve(preview.Meeting);
        }
        return glossary.WithCorrectionTerms(context, terms => ScanGlossaryCorrection(preview, context, terms));
    }

    private static string RuleStamp(IEnumerable<GlossaryTerm> terms) => JsonSerializer.Serialize(terms, Json.Options);

    private static GlossaryCorrectionPreview ScanGlossaryCorrection(TranscriptPreview preview, GlossaryCorrectionContext context,
        List<GlossaryTerm> terms)
    {
        List<GlossaryHit> hits = [];
        var ambiguous = 0;
        ScanExplicitCorrections(preview.Meeting.Lines, terms, (lineIndex, start, alias, target) =>
        {
            var line = preview.Meeting.Lines[lineIndex];
            var end = start + alias.Length;
            var left = Math.Max(0, start - 38);
            var right = Math.Min(line.Src.Length, end + 38);
            if (left > 0 && char.IsLowSurrogate(line.Src[left])) left--;
            if (right < line.Src.Length && char.IsLowSurrogate(line.Src[right])) right++;
            var snippet = (left > 0 ? "…" : "") + line.Src[left..right] + (right < line.Src.Length ? "…" : "");
            hits.Add(new(hits.Count, lineIndex, start, line.Src[start..end], alias, target, line.T, snippet, start - left + (left > 0 ? 1 : 0)));
        }, (_, _, _, _) => ambiguous++);
        return new(preview, context, RuleStamp(terms), hits, ambiguous);
    }

    private static void ScanExplicitCorrections(IReadOnlyList<TranscriptLine> lines, IReadOnlyList<GlossaryTerm> terms,
        Action<int, int, string, string> found, Action<int, int, string, string[]> uncertain)
    {
        // Collect all claims before scanning: rule order cannot decide an ambiguous alias.
        var claims = terms.Where(t => t.Text.Length > 0).SelectMany(t => t.Misheard.Where(a => a.Length > 0)
            .Select(a => (Alias: a, Target: t.Text)))
            .GroupBy(x => x.Alias, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Alias: g.Key, Targets: g.Select(x => x.Target).Distinct(StringComparer.Ordinal).ToArray()))
            .OrderByDescending(x => x.Alias.Length).ToLookup(x => char.ToUpperInvariant(x.Alias[0]));
        var canonical = terms.Select(t => t.Text).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)
            .ToLookup(x => char.ToUpperInvariant(x[0]));
        if (claims.Count == 0) return;
        for (var n = 0; n < lines.Count; n++)
        {
            var line = lines[n];
            var text = line.Src;
            var fixedWords = (line.Fixes ?? []).Select(f => f.To).Where(x => x.Length > 0)
                .ToLookup(x => char.ToUpperInvariant(x[0]));
            var masks = new int[text.Length];
            for (var i = 0; i < text.Length; i++)
            {
                var first = char.ToUpperInvariant(text[i]);
                foreach (var word in canonical[first].Concat(fixedWords[first]))
                    if (Matches(text, i, word))
                        for (var k = i; k < i + word.Length; k++) masks[k] = Math.Max(masks[k], i + word.Length);
            }
            for (var i = 0; i < text.Length;)
            {
                if (masks[i] > i) { i = masks[i]; continue; }
                var best = claims[char.ToUpperInvariant(text[i])].FirstOrDefault(rule => Matches(text, i, rule.Alias));
                if (best.Alias == null) { i++; continue; }
                var end = i + best.Alias.Length;
                if (Enumerable.Range(i, best.Alias.Length).Any(k => masks[k] > k)) { i++; continue; }
                if (best.Targets.Length != 1 || !CleanupPrompt.SameNumbers(text, ReplaceSpan(text, i, best.Alias.Length, best.Targets[0])))
                    uncertain(n, i, text[i..end], best.Targets);
                else found(n, i, best.Alias, best.Targets[0]);
                i = end;
            }
        }
    }

    private static bool Matches(string text, int index, string word)
    {
        var end = index + word.Length;
        return end <= text.Length && text.AsSpan(index, word.Length).Equals(word, StringComparison.OrdinalIgnoreCase)
            && !(AsciiWord(word[0]) && index > 0 && AsciiWord(text[index - 1]))
            && !(AsciiWord(word[^1]) && end < text.Length && AsciiWord(text[end]));
    }

    private static bool AsciiWord(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';

    public TranscriptChange ApplyGlossaryCorrection(GlossaryCorrectionPreview preview, IReadOnlyCollection<int> selected,
        Glossary glossary, Func<Session, GlossaryCorrectionContext> resolve, Func<bool> busy)
    {
        var ids = selected.ToHashSet();
        if (ids.Count == 0) return TranscriptChange.Empty;
        if (!preview.Enabled || ids.Any(i => i < 0 || i >= preview.Hits.Count)) return TranscriptChange.Conflict;
        var result = glossary.WithCorrectionTerms(preview.Context, terms =>
        {
            lock (gate)
            {
                if (MatchTranscript(preview.Transcript) is not { } s || pendingTranscriptEndings.ContainsKey(s.Id) || busy()
                    || resolve(s) != preview.Context || s.TemplateId != preview.Transcript.Meeting.TemplateId || RuleStamp(terms) != preview.Rules)
                    return TranscriptChange.Conflict;
                var next = Snapshot(s.Id)!;
                var state = s.LocalTranscript;
                var revision = s.DraftReview == null ? Guid.NewGuid() : AdvanceDraftReview(next, s);
                List<CorrectionLine> original = [];
                foreach (var group in preview.Hits.Where(h => ids.Contains(h.Id)).GroupBy(h => h.Line))
                {
                    var line = next.Lines[group.Key];
                    original.Add(new(group.Key, line.Id, line.Src, line.Fixes, line.TranslationStale));
                    var edited = new StringBuilder();
                    var offset = 0;
                    List<LineFix> fixes = [];
                    foreach (var hit in group)
                    {
                        edited.Append(line.Src, offset, hit.Start - offset).Append(hit.Target);
                        offset = hit.Start + hit.Source.Length;
                        fixes.Add(new() { From = hit.Source, To = hit.Target });
                    }
                    edited.Append(line.Src, offset, line.Src.Length - offset);
                    line.Src = edited.ToString();
                    line.Fixes = LineFix.Merge(line.Fixes, fixes);
                    if (!string.IsNullOrWhiteSpace(line.Dst)) line.TranslationStale = true;
                }
                var undo = new CorrectionUndo(revision, Stamp(TranscriptOf(next))!, original, Stamp(s.Notes), Stamp(s.Cleaned),
                    state?.NotesStale == true, state?.CleanedStale == true, state?.NotesNames, s.NotesTextStale);
                next.NotesTextStale = null;
                next.LocalTranscript = new(revision, state?.Backup, s.Notes is { IsEmpty: false },
                    state?.NotesStale == true ? state.NotesNames : SpeakerLabels.Names(s),
                    state?.OriginalTranscriptHash ?? TranscriptHash(s), s.Cleaned is { Paragraphs.Count: > 0 }, undo,
                    GlossaryCorrectionDrafts: true);
                return WriteCorrection(s, next);
            }
        });
        PublishCorrection(result);
        return result;
    }

    public bool HasGlossaryCorrectionUndo(string id)
    {
        lock (gate) return Get(id)?.LocalTranscript is { Correction: { } undo } state && state.Revision == undo.Revision;
    }

    public TranscriptChange UndoGlossaryCorrection(string id, Func<bool> busy)
    {
        lock (gate)
        {
            if (Get(id) is not { EndedAt: not null, LocalTranscript: { Correction: { } undo } state } s)
                return TranscriptChange.NoBackup;
            if (LiveId == id || pendingTranscriptEndings.ContainsKey(id) || busy() || state.Revision != undo.Revision
                || Stamp(TranscriptOf(s)) != undo.Applied) return TranscriptChange.Conflict;
            var next = Snapshot(id)!;
            foreach (var saved in undo.Lines)
            {
                var line = next.Lines[saved.Index];
                line.Src = saved.Source;
                line.Fixes = saved.Fixes;
                line.TranslationStale = saved.TranslationStale;
            }
            var sameNotes = Stamp(s.Notes) == undo.Notes;
            if (sameNotes) next.NotesTextStale = undo.NotesTextStale;
            var notesMatch = !undo.NotesStale && (s.Notes?.InputLineStamps is { } stamps
                ? stamps.SequenceEqual(NotesInput.LineStamps(next.Lines, SpeakerLabels.Names(next)))
                : sameNotes);
            var historicalNotes = s.Notes is { IsEmpty: false } && !notesMatch && next.NotesTextStale != true;
            next.LocalTranscript = state with
            {
                Revision = s.DraftReview == null ? Guid.NewGuid() : AdvanceDraftReview(next, s), Correction = null, DraftUndo = null,
                // The correction may already be on the server. Keep its fingerprint separately
                // from the pre-correction or pre-retranscription draft until this undo is synced.
                UndoneGlossaryTranscriptHash = TranscriptHash(s),
                NotesStale = historicalNotes,
                NotesNames = !historicalNotes ? null : sameNotes ? undo.NotesNames : state.NotesNames ?? SpeakerLabels.Names(s),
                CleanedStale = s.Cleaned is { Paragraphs.Count: > 0 } && (undo.CleanedStale || Stamp(s.Cleaned) != undo.Cleaned),
                GlossaryCorrectionDrafts = true,
            };
            var result = WriteCorrection(s, next);
            if (result != TranscriptChange.Success) return result;
        }
        PublishCorrection(TranscriptChange.Success);
        return TranscriptChange.Success;
    }

    internal void AcknowledgeGlossaryUndo(string id, Guid revision)
    {
        lock (gate)
        {
            if (LiveId == id || Get(id) is not { EndedAt: not null, LocalTranscript: { UndoneGlossaryTranscriptHash: not null } state } current
                || state.Revision != revision) return;
            var next = current.ShallowCopy();
            next.LocalTranscript = state with { UndoneGlossaryTranscriptHash = null };
            try { WriteSessionLocked(id, next, durable: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                Log.Debug($"store: glossary undo sync acknowledgment save failed ({e.GetType().Name})");
                return;
            }
            current.LocalTranscript = next.LocalTranscript;
        }
    }

    private TranscriptChange WriteCorrection(Session owner, Session next)
    {
        try { WriteSessionLocked(owner.Id, next, durable: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.Debug($"store: glossary correction save failed ({e.GetType().Name})");
            return TranscriptChange.SaveFailed;
        }
        owner.Lines = next.Lines;
        owner.NotesTextStale = next.NotesTextStale;
        owner.LocalTranscript = next.LocalTranscript;
        owner.DraftReview = next.DraftReview;
        QueueGroupExport(owner, MeetingDraft.Transcript, next.GroupExportDestination);
        return TranscriptChange.Success;
    }

    private void PublishCorrection(TranscriptChange result)
    {
        if (result != TranscriptChange.Success) return;
        Changed?.Invoke();
        TodoCenterChanged?.Invoke();
    }

    private static string? Stamp<T>(T? value) => value == null ? null :
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, Json.Options)));
}

public sealed partial class Glossary
{
    internal T WithCorrectionTerms<T>(SessionStore.GlossaryCorrectionContext context, Func<List<GlossaryTerm>, T> use)
    {
        var project = ValidProject(context.Scope.Project);
        lock (gate) return use(context.Enabled ? Effective(context.Scope.Template, project) : []);
    }
}
