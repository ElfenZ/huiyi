using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using HuiYi.Speech;

internal static class SonioxCompareBilling
{
    private sealed record Attempt(string Arm, string Kind, int? Segment, int Number, double AudioMs,
        DateTimeOffset Began, DateTimeOffset Ended, string Outcome);
    private sealed record Receipt(string Kind, DateTimeOffset Start, DateTimeOffset End, int AudioMs, decimal Cost,
        int InputTextTokens, int OutputTextTokens);

    public static async Task<int> Run(string directory, Func<string> key, CancellationToken token)
    {
        if (!File.Exists(Path.Combine(directory, "summary.md")))
            throw new CompareSetupException("Complete the experiment before checking its usage.");
        var attempts = ReadAttempts(Path.Combine(directory, "uploads.tsv"));
        var first = attempts.Min(a => a.Began).AddSeconds(-2);
        var last = attempts.Max(a => a.Ended).AddSeconds(30);
        using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(15) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key());
        static string Utc(DateTimeOffset value) => value.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
        var route = $"{SonioxAsyncClient.Destination}/usage-logs?start_time={Uri.EscapeDataString(Utc(first))}"
            + $"&end_time={Uri.EscapeDataString(Utc(last))}&limit=1000";
        var receipts = new List<Receipt>();
        string? cursor = null;
        do
        {
            using var response = await http.GetAsync(cursor == null ? route : route + "&cursor=" + Uri.EscapeDataString(cursor), token);
            if (!response.IsSuccessStatusCode)
            {
                Console.Error.WriteLine($"Soniox usage lookup failed (HTTP {(int)response.StatusCode}); no audio was sent.");
                return 1;
            }
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(token));
            foreach (var row in doc.RootElement.GetProperty("usage_logs").EnumerateArray())
            {
                var kind = row.GetProperty("model").GetString() switch
                {
                    SonioxRecognizer.DefaultModel => "rt",
                    SonioxAsyncClient.Model => "async",
                    _ => null,
                };
                if (kind == null || row.GetProperty("request_scope").GetString() != "api" ||
                    !decimal.TryParse(row.GetProperty("cost_usd").GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var cost))
                    continue;
                receipts.Add(new(kind, row.GetProperty("start_time").GetDateTimeOffset(), row.GetProperty("end_time").GetDateTimeOffset(),
                    row.GetProperty("input_audio_duration_ms").GetInt32(), cost,
                    row.GetProperty("input_text_tokens").GetInt32(), row.GetProperty("output_text_tokens").GetInt32()));
            }
            cursor = doc.RootElement.TryGetProperty("next_page_cursor", out var next) ? next.GetString() : null;
        } while (!string.IsNullOrEmpty(cursor));

        var expected = attempts.Where(a => a.Kind == "rt" ? a.Outcome == "ok" : a.Outcome is "200" or "201").ToArray();
        // The initial prototype doesn't add a tracking tag to the product start frame. Check
        // duration and overlap with local request times; don't guess a per-arm cost when ambiguous.
        var candidates = expected.Select(a => receipts.Select((r, i) => (r, i)).Where(p =>
            p.r.Kind == a.Kind && Math.Abs(p.r.AudioMs - a.AudioMs) <= (a.Kind == "rt" && a.Segment == null ? 250 : 20) &&
            p.r.Start >= a.Began.AddSeconds(-1) &&
            p.r.End <= (a.Kind == "async" || a.Segment == null ? last : a.Ended.AddSeconds(1))).Select(p => p.i).ToHashSet()).ToArray();
        // Every A request uses the same configuration and prompt. A′ may add, but never remove,
        // text. Use prompt token counts only when every independent A receipt confirms the count.
        var aPromptCounts = expected.Select((a, i) => (a, i)).Where(p => p.a.Arm == "A" && candidates[p.i].Count == 1)
            .Select(p => receipts[candidates[p.i].Single()].InputTextTokens).Where(n => n > 0).ToArray();
        if (aPromptCounts.Length >= 2 && aPromptCounts.All(n => n == aPromptCounts[0]))
            foreach (var (a, i) in expected.Select((a, i) => (a, i)))
                if (a.Arm is "A" or "B" or "C") candidates[i].RemoveWhere(n => receipts[n].InputTextTokens > aPromptCounts[0]);
        // A request with one possible receipt forces that receipt in every valid pairing.
        // Propagate only across components with a complete pairing, never through missing logs.
        var complete = Enumerable.Range(0, expected.Length).Where(i => candidates[i].Count > 0).ToList();
        if (HasPerfectMatch(complete, candidates))
        {
            var fixedReceipts = new HashSet<int>();
            while (complete.FirstOrDefault(i => candidates[i].Count == 1 && !fixedReceipts.Contains(candidates[i].Single()), -1) is var i && i >= 0)
            {
                var receipt = candidates[i].Single();
                fixedReceipts.Add(receipt);
                foreach (var other in complete.Where(j => j != i)) candidates[other].Remove(receipt);
            }
        }
        var unvisited = Enumerable.Range(0, expected.Length).ToHashSet();
        var resolved = new List<object>();
        var groups = new List<object>();
        var armCosts = expected.Select(a => a.Arm).Distinct().ToDictionary(arm => arm, _ => 0m);
        var uncertainArms = new HashSet<string>();
        var matchedIds = new HashSet<int>();
        var total = 0m;
        while (unvisited.Count > 0)
        {
            var connected = new List<int> { unvisited.First() };
            unvisited.Remove(connected[0]);
            var ids = new HashSet<int>();
            for (var k = 0; k < connected.Count; k++)
            {
                ids.UnionWith(candidates[connected[k]]);
                foreach (var next in unvisited.Where(n => candidates[n].Overlaps(ids)).ToArray())
                {
                    connected.Add(next);
                    unvisited.Remove(next);
                }
            }
            var byArm = connected.Select(n => expected[n]).GroupBy(a => a.Arm).ToArray();
            if (ids.Count != connected.Count || !HasPerfectMatch(connected, candidates))
            {
                foreach (var arm in byArm) uncertainArms.Add(arm.Key);
                groups.Add(new { Attempts = connected.Select(n => expected[n]), CandidateCount = ids.Count,
                    Reason = "not uniquely settled; missing logs or extra overlapping requests" });
                continue;
            }
            matchedIds.UnionWith(ids);
            var cost = ids.Sum(n => receipts[n].Cost);
            total += cost;
            var sameCost = ids.Select(n => receipts[n].Cost).Distinct().Count() == 1;
            if (byArm.Length == 1 || sameCost)
                foreach (var arm in byArm) armCosts[arm.Key] += byArm.Length == 1 ? cost : arm.Count() * receipts[ids.First()].Cost;
            else foreach (var arm in byArm) uncertainArms.Add(arm.Key);
            if (connected.Count == 1 || sameCost)
            {
                foreach (var n in connected)
                    resolved.Add(new { Request = expected[n], CostUsd = receipts[ids.First()].Cost,
                        InputTextTokens = ids.Count == 1 ? (int?)receipts[ids.First()].InputTextTokens : null });
            }
            else groups.Add(new { Attempts = connected.Select(n => expected[n]), CandidateCount = ids.Count,
                CostUsd = cost, Receipts = ids.Select(n => receipts[n]) });
        }

        // Reconciliation can be rerun as Soniox settles closed streams; the audio outputs are untouched.
        using var dest = new FileStream(Path.Combine(directory, "usage.json"), FileMode.Create, FileAccess.Write);
        await JsonSerializer.SerializeAsync(dest, new
        {
            StartUtc = first,
            EndUtc = last,
            ExpectedSuccessfulRequests = expected.Length,
            MatchedRequests = matchedIds.Count,
            UnmatchedInRange = receipts.Count - matchedIds.Count,
            UnmatchedReceipts = receipts.Where((_, i) => !matchedIds.Contains(i)),
            MatchedTotalUsd = total,
            Arms = armCosts.ToDictionary(x => x.Key, x => uncertainArms.Contains(x.Key) ? (decimal?)null : x.Value),
            Resolved = resolved,
            Groups = groups,
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }, token);
        Console.WriteLine(FormattableString.Invariant($"Soniox usage matched {matchedIds.Count}/{expected.Length} successful requests, ${total:F8} matched. No audio sent."));
        return matchedIds.Count == expected.Length ? 0 : 1;
    }

    private static bool HasPerfectMatch(List<int> requests, HashSet<int>[] candidates)
    {
        var matched = new Dictionary<int, int>();
        return requests.All(r => Reserve(r, []));
        bool Reserve(int request, HashSet<int> seen)
        {
            foreach (var receipt in candidates[request])
            {
                if (!seen.Add(receipt)) continue;
                if (!matched.TryGetValue(receipt, out var other) || Reserve(other, seen))
                { matched[receipt] = request; return true; }
            }
            return false;
        }
    }

    private static List<Attempt> ReadAttempts(string path)
    {
        var open = new Dictionary<(string Arm, string Segment, string Number, string Kind), (DateTimeOffset Began, double Seconds)>();
        var done = new List<Attempt>();
        foreach (var row in File.ReadLines(path).Skip(1))
        {
            var fields = row.Split('\t');
            var id = (fields[2], fields[3], fields[4], fields[5]);
            if (id.Item4 == "upload-only") continue;
            var time = DateTimeOffset.Parse(fields[0], CultureInfo.InvariantCulture);
            if (fields[1] == "before") open.Add(id, (time, double.Parse(fields[6], CultureInfo.InvariantCulture)));
            else if (open.Remove(id, out var start))
            {
                var seconds = id.Item4 == "async" ? start.Seconds : double.Parse(fields[6], CultureInfo.InvariantCulture);
                done.Add(new(id.Item1, id.Item4, int.TryParse(id.Item2, out var segment) ? segment : null,
                    int.Parse(id.Item3, CultureInfo.InvariantCulture), seconds * 1000, start.Began, time, fields[10]));
            }
        }
        return done;
    }
}
