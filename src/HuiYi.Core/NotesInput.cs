using System.Security.Cryptography;
using System.Text.Json;

namespace HuiYi;

internal static class NotesInput
{
    internal static List<string> LineStamps(IReadOnlyList<TranscriptLine> lines, IReadOnlyDictionary<int, string> names)
    {
        var numbers = SpeakerLabels.Numbers(lines);
        return lines.Select(line =>
        {
            var number = numbers.GetValueOrDefault(line.Id);
            return Convert.ToBase64String(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
            {
                line.Id, line.T, line.Src, line.Speaker, line.Voice, number,
                name = number != 0 ? names.GetValueOrDefault(number) : null,
            }, Json.Options)));
        }).ToList();
    }

    internal static MeetingNotes VerifiedDiscussion(MeetingNotes saved, IReadOnlyList<string> current,
        IReadOnlyList<TranscriptLine> lines, bool final)
    {
        var result = new MeetingNotes { Covered = saved.Covered };
        if (saved.InputLineStamps is not { } expected) return result;
        // A final rewrite sees the whole meeting. A later line can correct even a verbatim
        // earlier statement, so none of the saved points are required after an append.
        if (final && current.Count > expected.Count) return result;
        bool Matches(int id) => id > 0 && id <= expected.Count && id <= current.Count && expected[id - 1] == current[id - 1];
        var sameContext = expected.Count <= current.Count && expected.SequenceEqual(current.Take(expected.Count));
        foreach (var topic in saved.Topics)
        {
            if (topic.FirstLine is not { } first || !Matches(first) || topic.EvidenceLines is not { Count: > 0 } ids
                || !ids.All(Matches) || topic.Points.Count > 0 && topic.PointEvidenceLines?.Count != topic.Points.Count
                || topic.PointEvidenceLines?.Any(point => point.Count == 0 || !point.All(Matches)) == true) continue;
            // An unchanged citation alone does not protect a name inferred from a different line.
            // If the wider context changed, share only verbatim points from unchanged lines; let
            // the model re-extract the title, overview and all inferred points from current input.
            var kept = Enumerable.Range(0, topic.Points.Count).Where(i => sameContext
                || topic.PointEvidenceLines![i].Any(id => SameUtterance(topic.Points[i], lines[id - 1].Src))).ToList();
            if (!sameContext && kept.Count == 0) continue;
            result.Topics.Add(new NoteTopic
            {
                Title = sameContext ? topic.Title : "", Summary = sameContext ? topic.Summary : "",
                Start = topic.Start, FirstLine = first, EvidenceLines = ids,
                Points = kept.Select(i => topic.Points[i]).ToList(),
                PointEvidenceLines = kept.Select(i => topic.PointEvidenceLines![i]).ToList(),
                PointTimes = kept.Select(topic.PointTime).ToList(),
            });
        }
        return result;
    }

    private static bool SameUtterance(string point, string line) => string.Equals(
        NotesPrompt.FactText(point.TrimEnd('.', '。')), NotesPrompt.FactText(line.TrimEnd('.', '。')), StringComparison.Ordinal);

    internal static bool ContainsLiteral(string line, string fact)
    {
        if (fact.Length == 0) return false;
        static bool Word(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';
        for (var from = 0; from < line.Length;)
        {
            var at = line.IndexOf(fact, from, StringComparison.Ordinal);
            if (at < 0) break;
            var end = at + fact.Length;
            if (!(at > 0 && Word(fact[0]) && Word(line[at - 1]))
                && !(end < line.Length && Word(fact[^1]) && Word(line[end]))) return true;
            from = at + 1;
        }
        return false;
    }
}
