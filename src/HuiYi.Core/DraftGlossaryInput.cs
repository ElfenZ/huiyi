using System.Text;
using System.Text.Json;

namespace HuiYi;

public sealed partial class SessionStore
{
    internal sealed record PreparedDraftLine(TranscriptLine Original, TranscriptLine ForPrompt, CleanSourceLine Source,
        string[] Confirmed, List<CleanFlag> Pending, string[] CanonicalTerms);

    internal sealed record DraftGlossaryInput(IReadOnlyList<PreparedDraftLine> Entries, List<string> Hints)
    {
        public IReadOnlyList<TranscriptLine> Lines => Entries.Select(entry => entry.ForPrompt).ToArray();
        public string Stamp => JsonSerializer.Serialize(new
        {
            Hints,
            Changes = Entries.Select((entry, index) => (entry, index))
                .Where(x => x.entry.Source.Replacements != null || x.entry.Pending.Count > 0)
                .Select(x => new { x.index, x.entry.Source.Replacements, x.entry.Pending }),
        }, Json.Options);

        public bool NotesPreserveReviewedTerms(MeetingNotes notes, string? userContext)
        {
            var unsafeWords = Entries.SelectMany(entry => (entry.Source.Replacements ?? []).Select(change => change.From)
                .Concat((entry.Original.Fixes ?? []).Where(fix => entry.Confirmed.Contains(fix.To)).Select(fix => fix.From))
                .Concat(entry.Pending.SelectMany(flag => flag.Suggestions ?? [])))
                .Where(word => word.Length > 0).Distinct(StringComparer.Ordinal).ToList();
            bool Unsupported(string word) => !Entries.Any(entry => DraftOccurrences(entry.ForPrompt.Src, word).Any())
                && !DraftOccurrences(userContext ?? "", word).Any();
            var words = unsafeWords.Where(Unsupported).ToArray();
            if (words.Length == 0) return true;

            var text = new[] { notes.Title, notes.Summary }.Concat(notes.Topics.SelectMany(topic =>
                new[] { topic.Title, topic.Summary, topic.Fishbone?.Question }.Concat(topic.Points)
                    .Concat(topic.Fishbone?.Branches.SelectMany(branch => new[] { branch.Label, branch.Detail }) ?? [])))
                .Concat(notes.AllParts().SelectMany(part => part.Items.SelectMany(item => new[] { item.Text, item.Owner, item.Due })))
                .Concat(notes.Terms.Select(term => term.Name));
            // A note may omit a term. It may not write back a corrected spelling or silently
            // choose a blocked alternative, unless that wording has independent input evidence.
            return !text.OfType<string>().Any(value => words.Any(word => DraftOccurrences(value, word).Any()));
        }
    }

    /// Both AI writers get the same copy, independent of the source and of phonetic inference.
    internal static DraftGlossaryInput PrepareDraftGlossary(IReadOnlyList<TranscriptLine> lines, IReadOnlyList<GlossaryTerm> terms)
    {
        var replacements = new List<CleanReplacement>?[lines.Count];
        var uncertain = new List<CleanFlag>?[lines.Count];
        ScanExplicitCorrections(lines, terms, (index, start, alias, target) =>
            (replacements[index] ??= []).Add(new(start, lines[index].Src.Substring(start, alias.Length), target)),
            (index, start, heard, targets) => (uncertain[index] ??= []).Add(new()
            {
                Start = start, Text = heard, Note = string.Join(" / ", targets), Suggestions = targets.ToList(),
            }));
        var canonicalTerms = terms.Select(term => term.Text).Where(text => text.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var entries = new List<PreparedDraftLine>(lines.Count);
        var heardByTerm = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var (line, index) in lines.Select((line, index) => (line, index)))
        {
            var edits = replacements[index];
            var pending = uncertain[index] ?? [];
            var text = line.Src;
            if (edits is { Count: > 0 })
            {
                var builder = new StringBuilder();
                var offset = 0;
                foreach (var change in edits)
                {
                    builder.Append(text, offset, change.Start - offset).Append(change.To);
                    offset = change.Start + change.From.Length;
                }
                builder.Append(text, offset, text.Length - offset);
                var normalized = builder.ToString();
                // Multiple individually safe edits can still change a number at their boundaries.
                if (!CleanupPrompt.SameNumbers(text, normalized))
                {
                    pending.AddRange(edits.Select(change => new CleanFlag
                    {
                        Start = change.Start, Text = change.From, Note = change.To, Suggestions = [change.To],
                    }));
                    edits = null;
                }
                else
                {
                    foreach (var change in edits)
                    {
                        if (!heardByTerm.TryGetValue(change.To, out var heard)) heardByTerm.Add(change.To, heard = []);
                        heard.Add(change.From);
                    }
                    text = normalized;
                }
            }
            var prompt = line.ShallowCopy();
            prompt.Src = text;
            var confirmed = (line.Fixes ?? []).Select(fix => fix.To).Concat(edits?.Select(change => change.To) ?? [])
                .Where(word => word.Length > 0 && DraftOccurrences(text, word).Any()).Distinct(StringComparer.Ordinal).ToArray();
            entries.Add(new(line, prompt, new(line.Id, line.OriginalSource ?? line.Src, line.Src, edits), confirmed, pending, canonicalTerms));
        }
        var spoken = string.Join('\n', entries.Select(entry => entry.ForPrompt.Src));
        var hints = terms.Where(term => term.Text.Length > 0 && (heardByTerm.ContainsKey(term.Text)
                || spoken.Contains(term.Text, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(term => heardByTerm.ContainsKey(term.Text)).ThenByDescending(term => term.Text.Length).Take(40)
            .Select(term =>
            {
                var details = new List<string>();
                if (term.Note.Length > 0) details.Add(term.Note);
                if (heardByTerm.TryGetValue(term.Text, out var heard)) details.Add("the transcript writes it " + string.Join(" / ", heard));
                return details.Count == 0 ? term.Text : $"{term.Text} ({string.Join("; ", details)})";
            }).ToList();
        return new(entries, hints);
    }
}