using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

internal static class SonioxCompareReport
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, IncludeFields = true };

    public static void SaveArm(string output, CompareOptions options, CompareArm result)
    {
        File.WriteAllText(Path.Combine(output, result.Name + ".json"), JsonSerializer.Serialize(new
        {
            SourceFromSeconds = options.From,
            RequestedToSeconds = options.To,
            TimeOrigin = "Milliseconds relative to the start of the exported slice.",
            Result = result,
        }, Json));
        File.WriteAllLines(Path.Combine(output, result.Name + ".txt"), result.Rows.Select(row =>
            $"[{Time(row.StartMs, options)}–{Time(row.EndMs, options)}] {row.Text}" +
            (row.Status == "ok" ? "" : $" [{row.Status}]")), Encoding.UTF8);
    }

    public static void Write(string output, CompareOptions options, double seconds, int terms, CompareLine[] reference,
        CompareArm[] arms, CompareBudget budget)
    {
        var order = new[] { "A", "A-prime", "Async", "B", "C" };
        arms = arms.OrderBy(a => Array.IndexOf(order, a.Name)).ToArray();
        var data = arms.ToDictionary(a => a.Name, a => a.Rows.Select(r => new CompareLine(r.StartMs, r.Text)).ToArray());
        var transcripts = data.ToDictionary(x => x.Key, x => SonioxCompareMetrics.Join(x.Value));
        var referenceText = SonioxCompareMetrics.Join(reference);
        var ceiling = transcripts["Async"];
        var names = arms.Select(a => a.Name == "A-prime" ? "A′" : a.Name).ToArray();
        var b = new StringBuilder("# 阶段 D · Soniox 识别对照\n\n");
        b.AppendLine(F($"切片：{options.From:F3}–{options.From + seconds:F3} 秒；同一组本地 VAD 段：{arms[0].Rows.Length}；实时词库提示：{terms} 条。"));
        if (reference.Length > 0)
            b.AppendLine($"参考为 Delive 整段识别后经 AI 纠错的 {reference.Length} 行，CER 衡量与参考或 Async 的文本距离，不是音频真值。参考行按起点截取，跨时间边界的行不拆。");
        else b.AppendLine("这份录音没有独立参考稿，仅报告与同轮 Async 的文本距离。");
        b.AppendLine("主分数逐段拼接完整归属的最终文字。B/C 的交付快照 CER 另列，体现 8 秒等候与收尾后才到达的 token；归属失败的 token 不进入分数。词库仅用于提示，未事后替换文本。\n");
        b.AppendLine("| 臂 | 参考 CER | 快照参考 CER | 相对 Async CER | 延迟 p50 / p95 / 最大 (ms) | 超时 / 失败段 | 未归属 token | 请求失败 | 发送秒数 / 连接秒数 | 估算 USD |");
        b.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
        foreach (var a in arms)
        {
            var latency = a.Rows.Where(r => r.Status == "ok" && r.LatencyMs.HasValue).Select(r => r.LatencyMs!.Value).ToArray();
            var timeout = a.Rows.Count(r => r.Status == "timeout");
            var failed = a.Rows.Count(r => r.Status is not ("ok" or "empty" or "timeout"));
            var delivered = SonioxCompareMetrics.Join(a.Rows.Select(r => new CompareLine(r.StartMs, r.TextAtRelease ?? "")));
            var full = transcripts[a.Name];
            var available = a.Rows.Any(r => r.Status is "ok" or "empty" or "timeout") && full.Length > 0;
            var snapshot = a.Name is "B" or "C" && available ? Rate(referenceText, delivered) : "—";
            b.AppendLine($"| {(a.Name == "A-prime" ? "A′" : a.Name)} | {(available ? Rate(referenceText, full) : "—")} | {snapshot} | {(available ? Rate(ceiling, full) : "—")} | {Ms(latency, .5)} / {Ms(latency, .95)} / {Ms(latency, 1)} | {timeout} / {failed} | {a.UnassignedTokens?.ToString() ?? "不适用"} | {a.FailedRequests} | {F($"{a.SentSeconds:F3}")} / {(a.ConnectionSeconds is double c ? F($"{c:F3}") : "不适用")} | {F($"{a.EstimatedUsd:F5}")} |");
        }
        b.AppendLine($"\n音频时长估算合计 **${F($"{budget.Total:F5}")}**。采用 RT $0.12/小时、Async $0.10/小时，不含逐请求文本 token 的偏差，不能充当硬上限。`uploads.tsv` 记录每次尝试前累计估值；`--usage` 可核对逐请求账单并生成 `usage.json`。");
        b.AppendLine("延迟只统计成功且有字的段。A/A′ 从请求开始到 `finished`，Async 记录整份取得逐字稿的时长，B/C 从 VAD 段尾到水位或 C 的 `<fin>` 放行。分位采用最近秩。\n");
        b.AppendLine("## 分钟 CER\n");
        b.AppendLine("参考按 Delive 行起点分桶，各臂按 VAD 段起点分桶。跨分钟段不拆，分钟成绩对边界偏差更敏感。\n");
        Header(b, "分钟（原音频）", ["参考字数", .. names]);
        var buckets = (int)Math.Ceiling(seconds / 60);
        for (var m = 0; m < buckets && reference.Length > 0; m++)
        {
            var start = m * 60000;
            var t = SonioxCompareMetrics.Join(reference.Where(r => r.StartMs >= start && r.StartMs < start + 60000));
            var n = SonioxCompareMetrics.Cer(t, "").ReferenceChars;
            b.AppendLine($"| {Time(start, options)} | {n} | " + string.Join(" | ", arms.Select(a =>
                transcripts[a.Name].Length == 0 ? "—" : Rate(t, SonioxCompareMetrics.Join(data[a.Name].Where(r => r.StartMs >= start && r.StartMs < start + 60000))))) + " |");
        }
        b.AppendLine("\n## 术语出现次数\n");
        b.AppendLine("英文按整词、不区分大小写；中文按字串计数。除指定的六项，表中还列出参考的英文词和跨不同前后文反复出现的 2–5 字词串。中文候选可能含普通词，未把它们当作人工审定的专名。\n");
        Header(b, "术语", ["参考", .. names]);
        foreach (var term in SonioxCompareMetrics.Terms(reference))
            b.AppendLine($"| {term} | {(reference.Length == 0 ? "—" : SonioxCompareMetrics.TermCount(referenceText, term).ToString())} | " + string.Join(" | ", arms.Select(a =>
                transcripts[a.Name].Length == 0 ? "—" : SonioxCompareMetrics.TermCount(transcripts[a.Name], term).ToString())) + " |");
        b.AppendLine("\n## 差异最大的片段\n");
        b.AppendLine("分别按标准化编辑距离排序。空白和标点变化不计；同距时按起始时间排列。\n");
        Diff("A-prime");
        Diff("Async");
        File.WriteAllText(Path.Combine(output, "summary.md"), b.ToString(), Encoding.UTF8);
        return;

        void Diff(string other)
        {
            if (!data.ContainsKey(other) || transcripts[other].Length == 0 || transcripts["A"].Length == 0) return;
            var texts = arms.ToDictionary(a => a.Name, a => a.Rows);
            var differences = texts["A"].Zip(texts[other])
                .Select(p => (Row: p.First, Edits: SonioxCompareMetrics.Cer(p.First.Text, p.Second.Text).Edits))
                .Where(x => x.Edits != 0).OrderByDescending(x => x.Edits).ThenBy(x => x.Row.StartMs).Take(10);
            b.AppendLine($"### A 与 {(other == "A-prime" ? "A′" : other)}\n");
            Header(b, "片段 / 编辑数", ["A", "A′", "Async"]);
            foreach (var (row, edits) in differences)
                b.AppendLine($"| {Time(row.StartMs, options)}–{Time(row.EndMs, options)} / {edits} | {Escape(row.Text)} | {Escape(texts.GetValueOrDefault("A-prime")?[row.Index].Text)} | {Escape(texts["Async"][row.Index].Text)} |");
            b.AppendLine();
        }
    }

    private static string Escape(string? value) => string.IsNullOrWhiteSpace(value) ? "—" : value.Replace("|", "\\|").ReplaceLineEndings(" ");
    private static string Rate(string reference, string text) => SonioxCompareMetrics.Cer(reference, text).Rate is double n ? F($"{n:P2}") : "—";
    private static string Ms(double[] points, double q) => SonioxCompareMetrics.Percentile(points, q) is double n ? F($"{n:F0}") : "—";
    private static string F(FormattableString value) => value.ToString(CultureInfo.InvariantCulture);
    private static string Time(double milliseconds, CompareOptions options)
    {
        var time = TimeSpan.FromMilliseconds(milliseconds + options.From * 1000);
        return F($"{(int)time.TotalMinutes:00}:{time.Seconds:00}.{time.Milliseconds:000}");
    }
    private static void Header(StringBuilder b, string label, string[] names)
    {
        b.AppendLine($"| {label} | {string.Join(" | ", names)} |");
        b.AppendLine("|---|" + string.Concat(names.Select(_ => "---|")));
    }
}
