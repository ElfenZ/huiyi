using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

internal sealed record CompareOptions(string Input, double From, double To, string? Reference, string Output,
    bool Confirm, bool BaselineOnly)
{
    public const string Usage = "soniox-rt-compare <audio> --from <s> --to <s> --ref <markdown> --out <new-dir> [--confirm-upload]\n"
        + "Use --baseline-only for A + Async without a reference transcript.";

    public static CompareOptions? Parse(string[] args)
    {
        static bool Value(string s) => !string.IsNullOrWhiteSpace(s) && !s.StartsWith("--", StringComparison.Ordinal);
        static double Time(string? s) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var n)
            ? n : double.NaN;
        if (args.Length == 0 || !Value(args[0])) return null;
        var values = new Dictionary<string, string?>();
        for (var i = 1; i < args.Length; i++)
        {
            var flag = args[i];
            if (values.ContainsKey(flag)) return null;
            if (flag is "--confirm-upload" or "--baseline-only") values.Add(flag, null);
            else if (flag is "--from" or "--to" or "--ref" or "--out" && i + 1 < args.Length && Value(args[i + 1]))
                values.Add(flag, args[++i]);
            else return null;
        }
        var from = Time(values.GetValueOrDefault("--from"));
        var to = Time(values.GetValueOrDefault("--to"));
        if (!double.IsFinite(from) || !double.IsFinite(to) || from < 0 || to <= from || to - from > 18000
            || values.GetValueOrDefault("--out") is not { } output) return null;
        var baselineOnly = values.ContainsKey("--baseline-only");
        var reference = values.GetValueOrDefault("--ref");
        return reference == null && !baselineOnly ? null : new(args[0], from, to, reference, output,
            values.ContainsKey("--confirm-upload"), baselineOnly);
    }
}

internal readonly record struct CompareSpan(double StartMs, double EndMs);
internal readonly record struct CompareLine(double StartMs, string Text);
internal sealed record CompareCer(int Edits, int ReferenceChars)
{
    public double? Rate => ReferenceChars == 0 ? null : Edits / (double)ReferenceChars;
}

internal static class SonioxCompareMetrics
{
    internal const int GapMs = 300;
    private static readonly Regex Heading = new(@"^###\s+[^·]+·\s*\d+\s*·\s*(\d+):([0-5]\d)\s*$");
    private static readonly Regex English = new(@"[A-Za-z]+(?:[-'][A-Za-z]+)*");
    private static readonly Regex Han = new(@"[\u3400-\u9fff]+");
    // A transparent heuristic, not NER: keep repeated 2–5 Han-character spans that occur
    // in at least two different left and right contexts, then remove equally frequent subspans.
    private static readonly HashSet<string> Common = new(StringComparer.Ordinal)
    {
        "我们", "你们", "他们", "这个", "那个", "就是", "然后", "觉得", "因为", "所以", "现在", "已经", "没有",
        "不是", "还是", "的话", "什么", "怎么", "这样", "一个", "一下", "一点", "一些", "今天", "可能", "应该",
        "知道", "可以", "这边", "那边", "这块", "那块", "这次", "那个", "已经", "然后", "看看", "过来", "一起",
        "需要", "事情", "时候", "他们的", "这两个", "对对对", "等一下", "一样", "一下子", "这样子", "是不是",
    };
    internal static readonly string[] Focus = ["Felix", "Teresa", "韵达", "浩文", "南网", "华润"];

    public static int Owner(IReadOnlyList<CompareSpan> segments, double? startMs, int gapMs = GapMs)
    {
        if (startMs is not double time || !double.IsFinite(time)) return -1;
        var lo = 0;
        var hi = segments.Count;
        while (lo < hi)
        {
            var mid = lo + (hi - lo) / 2;
            if (segments[mid].StartMs <= time) lo = mid + 1; else hi = mid;
        }
        var i = lo - 1;
        return i >= 0 && time <= segments[i].EndMs + gapMs ? i : -1;
    }

    public static CompareLine[] ReadReference(IEnumerable<string> lines, double fromMs, double toMs)
    {
        List<CompareLine> result = [];
        var text = new StringBuilder();
        double? time = null;
        void Finish()
        {
            if (time is double t && t >= fromMs && t < toMs && text.Length != 0)
                result.Add(new(t - fromMs, text.ToString()));
            time = null;
            text.Clear();
        }
        foreach (var line in lines)
        {
            if (line.StartsWith("### ", StringComparison.Ordinal) || line == "---")
            {
                Finish();
                var match = Heading.Match(line);
                if (match.Success) time = (60d * int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)
                    + int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture)) * 1000;
            }
            else if (time != null && !string.IsNullOrWhiteSpace(line))
            {
                if (text.Length > 0) text.Append(' ');
                text.Append(line.Trim());
            }
        }
        Finish();
        return result.OrderBy(l => l.StartMs).ToArray();
    }

    private static int[] Normalize(string text) => text.EnumerateRunes()
        .Where(r => Rune.IsLetterOrDigit(r) || Rune.GetUnicodeCategory(r) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark)
        .Select(r => Rune.ToLowerInvariant(r).Value).ToArray();

    public static CompareCer Cer(string reference, string hypothesis)
    {
        var a = Normalize(reference);
        var b = Normalize(hypothesis);
        var referenceLength = a.Length;
        if (a.Length < b.Length) (a, b) = (b, a);
        var row = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var diagonal = row[0];
            row[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var above = row[j];
                row[j] = Math.Min(Math.Min(above + 1, row[j - 1] + 1), diagonal + (a[i - 1] == b[j - 1] ? 0 : 1));
                diagonal = above;
            }
        }
        return new(row[^1], referenceLength);
    }

    public static string Join(IEnumerable<CompareLine> transcript) => string.Join(' ', transcript.Select(l => l.Text));

    public static string[] Terms(IReadOnlyList<CompareLine> reference)
    {
        var text = Join(reference);
        var english = English.Matches(text).Select(m => m.Value).Distinct(StringComparer.OrdinalIgnoreCase);
        var candidates = new Dictionary<string, (int Count, HashSet<char> Left, HashSet<char> Right)>(StringComparer.Ordinal);
        foreach (Match match in Han.Matches(text))
        {
            var run = match.Value;
            for (var start = 0; start < run.Length; start++)
            for (var size = 2; size <= 5 && start + size <= run.Length; size++)
            {
                var word = run.Substring(start, size);
                if (Common.Contains(word)) continue;
                if (!candidates.TryGetValue(word, out var stats)) stats = (0, [], []);
                stats.Left.Add(start == 0 ? '\0' : run[start - 1]);
                stats.Right.Add(start + size == run.Length ? '\0' : run[start + size]);
                candidates[word] = (stats.Count + 1, stats.Left, stats.Right);
            }
        }
        var repeated = candidates.Where(x => x.Value.Count >= 2 && x.Value.Left.Count >= 2 && x.Value.Right.Count >= 2)
            .OrderByDescending(x => x.Value.Count).ThenByDescending(x => x.Key.Length).ThenBy(x => x.Key, StringComparer.Ordinal)
            .Take(30).Select(x => x.Key);
        return Focus.Concat(english).Concat(repeated).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static int TermCount(string text, string term) => Regex.Matches(text, term.All(c => c <= 127)
        ? $"(?<![A-Za-z0-9]){Regex.Escape(term)}(?![A-Za-z0-9])" : Regex.Escape(term),
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant).Count;

    public static double? Percentile(IEnumerable<double> values, double fraction)
    {
        var ordered = values.Order().ToArray();
        return ordered.Length == 0 ? null : ordered[(int)Math.Ceiling(ordered.Length * fraction) - 1];
    }
}
