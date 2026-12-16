namespace EchoCompare;

internal sealed record Group(string Name, Line[] Kept, Line[] RemovedByTextFilter)
{
    public static Group Dual(string name, Line[] kept, Line[] micAlone)
    {
        // The same offline engine segments the isolated mic. The only difference when produced in
        // BothEnds is whether its final text passed ListenEngine's own echo check.
        var remaining = kept.Where(line => line.Source == "mic")
            .GroupBy(line => line).ToDictionary(lines => lines.Key, lines => lines.Count());
        var removed = new List<Line>();
        foreach (var line in micAlone)
        {
            if (remaining.TryGetValue(line, out var count) && count > 0) remaining[line] = count - 1;
            else removed.Add(line);
        }
        if (remaining.Values.Any(count => count != 0))
            throw new InvalidOperationException("双路和独立麦克风的识别分段不一致，无法计算文本过滤差异。");
        return new(name, kept, [.. removed]);
    }
}

internal static class Report
{
    public const string FailedScreeningKind = "failed-screening-diagnostic-not-acceptance";
    private const double NearSyncThrough = 1;
    private const double CandidateMaxDelta = 7;
    private const double CandidateMinSimilarity = 0.65;
    private const int CandidateMinChars = 4;
    private sealed record Duplicate(int LeftId, int RightId, string Kind, string Timing, double StartDeltaSeconds,
        double GapSeconds, int EditDistance, double Similarity);

    public static object Stats(int sampleCount, Group[] groups, int rawClamped, int? cleanClamped, string sampleKind,
        bool manifestVerified, string renderSha256, string micSha256, AecEvidence? aec) => new
    {
        schemaVersion = 2,
        sampleKind,
        manifestVerified,
        input = new { renderSha256, micSha256 },
        aec,
        doubleTalkRequiresManualReview = true,
        sampleRate = HuiYi.Speech.Recognizer.SampleRate,
        sampleCount,
        durationSeconds = sampleCount / (double)HuiYi.Speech.Recognizer.SampleRate,
        cleanMicIncluded = cleanClamped.HasValue,
        mixClampedSamples = new { raw = rawClamped, clean = cleanClamped },
        candidateRules = new
        {
            nearSyncThroughSeconds = NearSyncThrough, maxStartDeltaSeconds = CandidateMaxDelta,
            minSimilarity = CandidateMinSimilarity, minChars = CandidateMinChars,
        },
        groups = groups.Select(Summarize),
        comparisons = groups.SelectMany((left, i) => groups.Skip(i + 1).Select(right => Compare(left, right))),
    };

    public static object Diagnostic(FailedScreening failure, int sampleCount, Group[] groups, int rawClamped,
        int? cleanClamped, string renderSha256, string micSha256, AecEvidence? aec) => new
    {
        schemaVersion = 1,
        sampleKind = FailedScreeningKind,
        captureComplete = true,
        screeningPassed = false,
        acceptanceEligible = false,
        manifestVerified = true,
        screeningFailureReasons = failure.Reasons,
        sampleRate = HuiYi.Speech.Recognizer.SampleRate,
        sampleCount,
        input = new { renderSha256, micSha256 },
        aec,
        mixClampedSamples = new { raw = rawClamped, clean = cleanClamped },
        candidateRules = new
        {
            nearSyncThroughSeconds = NearSyncThrough, maxStartDeltaSeconds = CandidateMaxDelta,
            minSimilarity = CandidateMinSimilarity, minChars = CandidateMinChars,
        },
        groups = groups.Select(Summarize),
        windows = failure.Phases.Select(phase => new
        {
            phase.Id, phase.StartSeconds, phase.EndSeconds,
            groups = groups.Select(group => InWindow(group, phase)),
        }),
    };

    public static object Transcripts(Group[] groups, string sampleKind) => groups.Select(group => new
    {
        sampleKind,
        group.Name,
        kept = group.Kept.Select((line, id) => WithText(line, id + 1)),
        removedByTextFilter = group.RemovedByTextFilter.Select((line, id) => WithText(line, id + 1)),
    });

    private static object InWindow(Group group, CapturePhase phase)
    {
        // Reuse full-timeline recognition by overlap; no cuts or extra ASR at phase boundaries.
        bool Overlaps(Line line) => line.Start < phase.EndSeconds && line.End > phase.StartSeconds;
        var kept = group.Kept.Select((line, index) => (Line: line, Id: index + 1)).Where(x => Overlaps(x.Line)).ToArray();
        var removed = group.RemovedByTextFilter.Select((line, index) => (Line: line, Id: index + 1)).Where(x => Overlaps(x.Line)).ToArray();
        return new
        {
            group.Name,
            keptBySource = kept.GroupBy(x => x.Line.Source).ToDictionary(source => source.Key, source => source.Count()),
            keptIds = kept.Select(x => x.Id),
            removedByTextFilterCount = removed.Length,
            removedByTextFilterIds = removed.Select(x => x.Id),
        };
    }

    private static object Summarize(Group group)
    {
        var duplicates = Candidates(group.Kept);
        return new
        {
            group.Name,
            keptSegments = group.Kept.Length,
            keptBySource = group.Kept.GroupBy(line => line.Source).ToDictionary(lines => lines.Key, lines => lines.Count()),
            removedByTextFilterCount = group.RemovedByTextFilter.Length,
            segments = group.Kept.Select((line, id) => WithoutText(line, id + 1)),
            removedByTextFilter = group.RemovedByTextFilter.Select((line, id) => WithoutText(line, id + 1)),
            duplicateCounts = new
            {
                nearSync = CountBySource(duplicates.Where(pair => pair.Timing == "near-sync")),
                delayed = CountBySource(duplicates.Where(pair => pair.Timing == "delayed")),
            },
            duplicateCandidates = duplicates,
        };
    }

    private static object CountBySource(IEnumerable<Duplicate> pairs) => new
    {
        sameSource = pairs.Count(pair => pair.Kind == "same-source"),
        crossSource = pairs.Count(pair => pair.Kind == "cross-source"),
    };

    private static object WithoutText(Line line, int id) => new
    {
        id, line.Source, startSeconds = line.Start, endSeconds = line.End, line.Cut,
        normalizedChars = Normalize(line.Text).Length,
    };

    private static object WithText(Line line, int id) => new
    {
        id, line.Source, startSeconds = line.Start, endSeconds = line.End, line.Cut, line.Text,
    };

    private static List<Duplicate> Candidates(Line[] lines)
    {
        var normalized = lines.Select(line => Normalize(line.Text)).ToArray();
        var duplicates = new List<Duplicate>();
        for (var i = 0; i < lines.Length; i++)
        {
            if (normalized[i].Length < CandidateMinChars) continue;
            var first = lines[i];
            for (var j = i + 1; j < lines.Length; j++)
            {
                var second = lines[j];
                var delta = Math.Round(second.Start - first.Start, 7);
                if (delta > CandidateMaxDelta) break;
                if (normalized[j].Length < CandidateMinChars) continue;
                var maxChars = Math.Max(normalized[i].Length, normalized[j].Length);
                var edits = EditDistance(normalized[i], normalized[j]);
                var similarity = 1 - edits / (double)maxChars;
                if (similarity < CandidateMinSimilarity) continue;
                var gap = Math.Max(0, second.Start - first.End);
                duplicates.Add(new(i + 1, j + 1, first.Source == second.Source ? "same-source" : "cross-source",
                    delta <= NearSyncThrough ? "near-sync" : "delayed", delta, Math.Round(gap, 4), edits, Math.Round(similarity, 4)));
            }
        }
        return duplicates;
    }

    private static object Compare(Group left, Group right)
    {
        var a = Normalize(string.Concat(left.Kept.Select(line => line.Text)));
        var b = Normalize(string.Concat(right.Kept.Select(line => line.Text)));
        var maxChars = Math.Max(a.Length, b.Length);
        int? distance = maxChars == 0 ? null : EditDistance(a, b);
        return new
        {
            left = left.Name, right = right.Name, leftChars = a.Length, rightChars = b.Length,
            editDistance = distance, editFraction = distance is { } edits ? Math.Round(edits / (double)maxChars, 4) : (double?)null,
        };
    }

    private static string Normalize(string text) => new([.. text.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant)]);

    private static int EditDistance(ReadOnlySpan<char> left, ReadOnlySpan<char> right)
    {
        while (!left.IsEmpty && !right.IsEmpty && left[0] == right[0]) { left = left[1..]; right = right[1..]; }
        while (!left.IsEmpty && !right.IsEmpty && left[^1] == right[^1]) { left = left[..^1]; right = right[..^1]; }
        if (left.IsEmpty) return right.Length;
        if (right.IsEmpty) return left.Length;
        var row = new int[right.Length + 1];
        for (var j = 0; j < row.Length; j++) row[j] = j;
        for (var i = 0; i < left.Length; i++)
        {
            var diagonal = row[0];
            row[0] = i + 1;
            for (var j = 0; j < right.Length; j++)
            {
                var above = row[j + 1];
                row[j + 1] = left[i] == right[j] ? diagonal : 1 + Math.Min(diagonal, Math.Min(above, row[j]));
                diagonal = above;
            }
        }
        return row[^1];
    }
}
