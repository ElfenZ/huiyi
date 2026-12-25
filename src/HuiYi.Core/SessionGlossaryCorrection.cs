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
        string? Notes, string? Cleaned, bool NotesStale, bool CleanedStale, Dictionary<int, string>? NotesNames);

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
        // Ordinal matching only; a rule's targets are collected before scanning so iteration order never decides an ambiguous alias.
        var claims = terms.Where(t => t.Text.Length > 0).SelectMany(t => t.Misheard.Where(a => a.Length > 0)
            .Select(a => (Alias: a, Target: t.Text)))
            .GroupBy(x => x.Alias, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Alias: g.Key, Targets: g.Select(x => x.Target).Distinct(StringComparer.Ordinal).ToArray()))
            .OrderByDescending(x => x.Alias.Length).ToLookup(x => char.ToUpperInvariant(x.Alias[0]));
        var canonical = terms.Select(t => t.Text).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)
            .ToLookup(x => char.ToUpperInvariant(x[0]));
        List<GlossaryHit> hits = [];
        var ambiguous = 0;
        for (var n = 0; n < preview.Meeting.Lines.Count; n++)
        {
            var line = preview.Meeting.Lines[n];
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
                if (best.Targets.Length != 1) ambiguous++;
                else
                {
                    var left = Math.Max(0, i - 38);
                    var right = Math.Min(text.Length, end + 38);
                    if (left > 0 && char.IsLowSurrogate(text[left])) left--;
                    if (right < text.Length && char.IsLowSurrogate(text[right])) right++;
                    var snippet = (left > 0 ? "…" : "") + text[left..right] + (right < text.Length ? "…" : "");
                    hits.Add(new(hits.Count, n, i, text[i..end], best.Alias, best.Targets[0], line.T, snippet, i - left + (left > 0 ? 1 : 0)));
                }
                i = end;
            }
        }
        return new(preview, context, RuleStamp(terms), hits, ambiguous);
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
                var revision = Guid.NewGuid();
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
                    state?.NotesStale == true, state?.CleanedStale == true, state?.NotesNames);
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
            var notesMatch = !undo.NotesStale && (s.Notes?.InputLineStamps is { } stamps
                ? stamps.SequenceEqual(NotesInput.LineStamps(next.Lines, SpeakerLabels.Names(next)))
                : Stamp(s.Notes) == undo.Notes);
            next.LocalTranscript = state with
            {
                Revision = Guid.NewGuid(), Correction = null,
                // The correction may already be on the server. Keep its fingerprint separately
                // from the pre-correction or pre-retranscription draft until this undo is synced.
                UndoneGlossaryTranscriptHash = TranscriptHash(s),
                NotesStale = s.Notes is { IsEmpty: false } && !notesMatch,
                NotesNames = notesMatch ? null : Stamp(s.Notes) == undo.Notes ? undo.NotesNames : state.NotesNames ?? SpeakerLabels.Names(s),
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
        owner.LocalTranscript = next.LocalTranscript;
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
