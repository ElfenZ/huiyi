using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Runtime.ExceptionServices;
using System.Text;

namespace HuiYi;

/// Bounded map/reduce over original evidence ids. Nothing is persisted until the root succeeds.
internal static class NotesBatch
{
    /// The transcript's share of a request is bounded by this; merge requests are not (see `Request`).
    internal const int MaxPromptChars = 24000;
    /// The room kept for two parts' notes beside the transcript. Only asked of the AI, never enforced:
    /// a longer reply is used as it is (issue #4: DeepSeek wrote 6600–7500 characters every time,
    /// and refusing them failed the whole notes). No token limit is sent either.
    private const int MaxResultChars = 6000;
    /// Tries per request. DeepSeek (deepseek-flash) now and then writes a long reply with a bracket
    /// out of place: one part in about fifteen in tests, right again when asked anew (issue #4).
    private const int Attempts = 3;
    private const string Output = "\nKeep the entire JSON under 4500 characters, including all keys. Use short phrases and fewer items as needed, retaining every template section and original evidence ids.\n";
    private const string Merge = "\nOrdered partial notes (JSON), earliest first. Merge these into full meeting notes. Preserve original L evidence ids and seconds from the original meeting start, never rebase times. ";
    private const string MergeOutput = "\nKeep the JSON under 4500 characters if possible by shortening summaries. Keep every validated item and its evidence even if the JSON must be longer.\n";

    internal sealed record CachedReply(string Json, MeetingNotes Notes);
    private sealed record Input(string Content, MeetingNotes[]? Parts = null, Dictionary<int, string>? TranscriptPart = null);
    private sealed record Reply(string Json, MeetingNotes Notes);
    private sealed record Entry(NoteTopic? Topic, NoteSection Column, NoteItem Item);

    // A short response contract, not a correction appended to the full timeline schema.
    // Keep the verified child notes as input so summaries can still use the discussion.
    private static string CompactMergePrompt(string content, NoteTemplate template, string language, DateTime start)
    {
        var columns = template.Configurable ? template.MeetingSections() : template.Sections;
        var fields = new List<string> { "\"title\": \"short meeting title\"", "\"topics\": []" };
        if (!template.Configurable || template.Summary)
            fields.Add("\"summary\": \"two or three short sentences about the whole meeting\"");
        var items = columns.Select(s => System.Text.Json.JsonSerializer.Serialize(s.Key)
            + ": [{\"text\": \"original item\", \"evidence\": [\"L7\"]"
            + (s.Owner ? ", \"owner\": null" : "") + (s.Due ? ", \"due\": null" : "")
            + (template.Configurable && s.Style == "todo" ? ", \"accepted\": true" : "") + "}]");
        if (!template.Configurable) fields.AddRange(items);
        else if (columns.Count > 0) fields.Add("\"sections\": {" + string.Join(", ", items) + "}");
        if (template.Terms)
            fields.Add("\"terms\": [{\"name\": \"term\", \"note\": \"brief meaning\", \"heard\": []}]");

        var p = new StringBuilder();
        p.AppendLine($"Merge only meeting-level fields in {language}. Meeting start: {NotesPrompt.When(start.ToLocalTime())}.");
        p.AppendLine("The client restores the verified timeline and its columns. Return topics as [] without copying any discussion.");
        p.AppendLine("Keep all meeting-wide items in their original columns with exact text, owner, due date and original L evidence ids. Use [] for empty lists. Never invent facts or tasks.");
        if (template.Focus.Length > 0) p.AppendLine($"Focus: {template.Focus}");
        foreach (var s in columns) p.AppendLine($"- {s.Key} ({s.Title}): {s.Instruction}");
        p.AppendLine("Return one JSON object with this shape, without markdown:");
        p.AppendLine("{" + string.Join(", ", fields) + "}");
        p.AppendLine("Ordered partial notes (JSON), earliest first:");
        return p.Append(content).ToString();
    }

    internal static async Task<MeetingNotes> Generate(IReadOnlyList<TranscriptLine> lines, string language,
        IReadOnlyDictionary<int, string>? names, NoteTemplate template, DateTime start, Func<string, Task<string>> chat,
        Func<string, Task<string>>? finalChat = null, MeetingNotes? previous = null,
        ConcurrentDictionary<string, CachedReply>? cache = null)
    {
        var skeleton = NotesPrompt.Build(new MeetingNotes(), lines, 0, language, true, names, template, start, "") + Output;
        // Reserve room for two typical child replies when sizing transcript chunks.
        var mergeRules = Merge;
        if (template.Topics)
            mergeRules += "Keep each topic's one-sentence overview and its discussion separate from its columns. For this merge, preserving sources takes precedence over topic count and length targets. Keep every source topic id and its full topic-level evidence array. When combining returns to the same issue use its earliest id and the union of all source evidence arrays. Identical titles do not establish that two issues are the same. Keep all distinct points if they fit within four; otherwise choose the most important. If you combine distinct points, cite the original lines for each.\n";
        if (template.Configurable)
        {
            mergeRules += "Keep every evidenced item with its original text, owner, deadline and column. Combine duplicates only when those fields match, retaining all cited lines.\n";
            if (template.TopicSections().Count > 0)
                mergeRules += "Merge topic columns into topics[].sections under their actual topic.\n";
            if (template.MeetingSections().Count > 0)
                mergeRules += "Merge meeting-wide columns into the root sections once across all parts, never under a topic.\n";
            mergeRules += "Deduplicate repeated tasks across the parts without dropping distinct actions; retain original evidence for accepted tasks.\n";
        }
        else mergeRules += "Preserve decisions, owners, deadlines and every template section.\n";
        var capacity = MaxPromptChars - skeleton.Length - mergeRules.Length;
        if (capacity < 2 * MaxResultChars + 2) throw new AiException(AiFailure.Parse);
        var numbers = SpeakerLabels.Numbers(lines);
        var chunks = new List<Input>();
        var buffer = new StringBuilder();
        var citations = new Dictionary<int, string>();
        void FlushPart()
        {
            chunks.Add(new Input(buffer.ToString(0, buffer.Length - 1), TranscriptPart: citations));
            buffer.Clear();
            citations = [];
        }
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var who = line.Speaker == "me" ? "你" : numbers.TryGetValue(line.Id, out var n)
                ? names != null && names.TryGetValue(n, out var name) ? name : $"发言人{n}"
                : numbers.Count == 0 ? "对方" : "未识别";
            var star = line.Starred == true ? " ★" : "";
            var prefix = $"[L{i + 1}{star} {TranscriptExport.Clock(line.T)} {who}] ";
            if (prefix.Length + 2 >= capacity) throw new AiException(AiFailure.Parse);
            var offset = 0;
            while (true)
            {
                var room = capacity - buffer.Length - prefix.Length - 1;
                if (room < 2)
                {
                    FlushPart();
                    continue;
                }
                var count = Math.Min(room, line.Src.Length - offset);
                // Keep UTF-16 surrogate pairs intact across requests.
                if (count > 0 && offset + count < line.Src.Length && char.IsHighSurrogate(line.Src[offset + count - 1])) count--;
                buffer.Append(prefix).Append(line.Src, offset, count).Append('\n');
                citations.Add(i + 1, line.Src.Substring(offset, count));
                offset += count;
                if (offset < line.Src.Length) FlushPart();
                if (offset >= line.Src.Length) break;
            }
        }
        if (buffer.Length > 0) FlushPart();
        var times = lines.Select(l => l.T).ToList();
        // Carry only validated discussion, never old template columns, tasks or fishbones.
        // Ignore malformed legacy references before normalization indexes into the current times.
        bool InRange(int id) => id > 0 && id <= times.Count;
        var history = template.Topics ? NotesPrompt.VerifiedDiscussion(previous).ToArray() : [];
        var earlierDiscussion = history.Where(t => InRange(t.FirstLine!.Value)
                && t.EvidenceLines!.All(InRange) && (t.PointEvidenceLines ?? []).All(ids => ids.All(InRange)))
            .Select(t => new NoteTopic
            {
                FirstLine = t.FirstLine, Start = times[t.FirstLine!.Value - 1], Title = t.Title, Summary = t.Summary,
                EvidenceLines = t.EvidenceLines, Points = t.Points, PointEvidenceLines = t.PointEvidenceLines,
            }).ToArray();
        Log.Debug($"notes: batch parts={chunks.Count} history_topics={earlierDiscussion.Length} invalid_history={history.Length - earlierDiscussion.Length}");
        ExceptionDispatchInfo? failed = null;
        static string CacheKey(string stage, string prompt)
        {
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(prompt)));
            return $"{stage}:{hash}";
        }
        async Task<string> Partition(Input input, NoteTopic[] topics, string stage)
        {
            // Keep meeting columns intact. Group summaries are context only, never evidence.
            var content = new StringBuilder();
            foreach (var part in input.Parts!)
                content.AppendLine(NotesPrompt.Context(part, template, includeTopics: false));
            var index = 0;
            foreach (var group in NotesMergePlanner.Groups(topics))
            {
                var prompt = $"Summarize this discussion group in {language} in at most three short sentences. "
                    + "Use only the supplied facts. Return only a JSON object with a summary string.\n" + group;
                index++;
                try
                {
                    var digest = await Request(prompt, false, new Input(group), $"{stage} group {index}", digestOnly: true);
                    content.AppendLine(System.Text.Json.JsonSerializer.Serialize(new { summary = digest.Notes.Summary }, Json.Options));
                }
                catch (AiException e) when (e.Failure == AiFailure.Parse && Volatile.Read(ref failed) == null)
                {
                    // A digest is optional. Reuse verified input, never partial model output.
                    Log.Debug($"notes: {stage} group={index} fallback=verified_context");
                    content.AppendLine(group);
                }
            }
            Log.Debug($"notes: {stage} groups={index} reduced_chars={content.Length}");
            return content.ToString();
        }
        async Task<Reply> Request(string prompt, bool root, Input input, string stage, bool digestOnly = false)
        {
            // A merge holds two parts' notes, as long as they came.
            if (input.Parts == null && prompt.Length > MaxPromptChars) throw new AiException(AiFailure.Parse);
            var cacheKey = cache != null && !root ? CacheKey(digestOnly ? "discussion digest" : stage, prompt) : null;
            if (cacheKey != null && cache!.TryGetValue(cacheKey, out var cached))
            {
                Log.Debug($"notes: {stage} reused cached validated reply");
                return new Reply(cached.Json, cached.Notes);
            }
            var required = input.Parts?.SelectMany(part => Entries(part)).ToArray();
            var topics = input.Parts?.SelectMany(part => part.Topics).ToArray();
            int childCount = topics?.Length ?? 0;
            Dictionary<string, (NoteTopic Topic, int Point)>? pointSources = null;
            Func<NoteTopic, int, string>? pointSource = null;
            var mergeContent = input.Content;
            if (template.Configurable && topics != null)
            {
                var ids = new Dictionary<(NoteTopic, int), string>();
                pointSources = new(StringComparer.Ordinal);
                foreach (var topic in topics.Concat(root ? earlierDiscussion : []))
                    for (var i = 0; i < topic.Points.Count; i++)
                    {
                        var id = $"P{ids.Count + 1}";
                        if (ids.TryAdd((topic, i), id)) pointSources.Add(id, (topic, i));
                    }
                pointSource = (topic, i) => ids[(topic, i)];
                mergeContent = string.Join("\n", input.Parts!.Select(part => NotesPrompt.Context(part, template, pointSource)));
                prompt = prompt.Replace(input.Content, mergeContent, StringComparison.Ordinal);
                prompt += "\nSelect supplied discussion points by returning a point object with only its source identifier, for example {\"source\":\"P1\"}. Keep it under the topic that contains that source. Do not rewrite it or add evidence.\n";
            }
            var earlier = earlierDiscussion.Length > 0 && root
                ? "\nEarlier verified discussion (JSON): merge it with the partial topics under the same ids and point limit.\n"
                    + NotesPrompt.DiscussionContext(earlierDiscussion, pointSource) + "\n"
                : "";
            if (topics != null && earlier.Length > 0)
            {
                // Earlier notes contribute discussion to the final merge, not verified column entries.
                topics = [.. topics, .. earlierDiscussion];
                prompt += earlier;
            }
            var chars = mergeContent.Length + earlier.Length;
            var mode = NotesMergePlanner.Choose(topics?.Length ?? 0, chars);
            if (topics != null)
                Log.Debug($"notes: {stage} plan={mode} topics={topics.Length} context_chars={chars}");
            var compact = mode != MergeMode.Full;
            if (compact)
            {
                var content = mode == MergeMode.Partitioned
                    ? await Partition(input, topics!, stage)
                    : mergeContent + (earlier.Length == 0 ? "" : "\n" + NotesPrompt.DiscussionContext(earlierDiscussion));
                prompt = CompactMergePrompt(content, template, language, start);

            }
            var responseTemplate = digestOnly ? new NoteTemplate { Topics = false, Terms = false } : template;
            var retryHint = "";
            var failure = "json";
            for (var attempt = 0; attempt < Attempts; attempt++)
            {
                // Another part failed for good: the notes cannot be made, stop asking.
                Volatile.Read(ref failed)?.Throw();
                var last = attempt == Attempts - 1;
                try
                {
                    var raw = await (root ? finalChat ?? chat : chat)(prompt + retryHint);
                    var fragment = input.TranscriptPart?.Keys.ToHashSet();
                    var evidence = template.Configurable ? new NotesPrompt.BatchEvidence(fragment, pointSources)
                    {
                        IsMerge = input.Parts != null,
                    } : null;
                    var parsed = NotesPrompt.Parse(raw, times, responseTemplate, out NotesPrompt.DiscussionIssue? parseIssue,
                        allowEmptyPart: !root, batch: evidence, strictTodoPlacements: root && input.Parts == null, transcriptPart: fragment);
                    string reason;
                    var mapped = new Dictionary<NoteTopic, NoteTopic>();
                    NotesPrompt.DiscussionIssue? mergeIssue = null;
                    var conflicts = evidence != null && parsed != null && input.TranscriptPart != null
                        ? ConflictingCitations(parsed, input.TranscriptPart) : 0;
                    if ((evidence?.Invalid ?? 0) + conflicts > 0)
                        parseIssue = new("invalid_evidence", $"invalid={evidence?.Invalid ?? 0} conflicts={conflicts}",
                            "Use only supported, original L evidence from the supplied fragment.\n");
                    if (compact && parsed != null)
                    {
                        if (parsed.Topics.Count != 0)
                            parseIssue = new("compact_unexpected_topics", $"count={parsed.Topics.Count}");
                        else if ((!template.Configurable || template.Summary) && parsed.Summary.Length == 0)
                            parseIssue = new("compact_missing_summary", "required=true");
                    }
                    if (parsed != null && topics != null && parseIssue == null)
                    {
                        if (!compact)
                        {
                            if (template.Configurable)
                            {
                                // An explicit empty timeline contains no assertions to distrust. Retry it
                                // as an omission; a nonempty timeline must still pass strict source checks.
                                if (parsed.Topics.Count == 0 && topics.Length > 0)
                                    mergeIssue = new("merge_topic_dropped", $"count={topics.Length}");
                                else
                                {
                                    var errors = ReconcileDiscussion(topics, parsed, times, mapped, true, evidence!.PointOrigins);
                                    if (errors > 0) mergeIssue = new("merge_discussion_unverified", $"count={errors}");
                                }
                            }
                            else
                            {
                                RestorePartialCitations(topics, parsed);
                                mergeIssue = CheckTopicDiscussion(topics, parsed);
                            }
                        }
                        if (compact || last && mergeIssue?.Code is "merge_topic_dropped" or "merge_points_dropped")
                        {
                            var cause = compact ? "compact" : mergeIssue!.Code;
                            // Partial history without the original overview may guide the model,
                            // but cannot create a blank topic during deterministic recovery.
                            var restorable = topics.Where(t => t.Title.Length > 0 && t.Summary.Length > 0 ||
                                topics.Any(t2 => t2.FirstLine == t.FirstLine && t2.Title.Length > 0 && t2.Summary.Length > 0))
                                .OrderByDescending(t => t.Title.Length > 0 && t.Summary.Length > 0).ToArray();
                            NotesPrompt.RestoreTimeline(parsed, restorable, template, times);
                            mergeIssue = CheckTopicDiscussion(restorable, parsed, template.Configurable);
                            mapped.Clear();
                            foreach (var source in restorable)
                                mapped[source] = parsed.Topics.Single(t => t.FirstLine == source.FirstLine);
                            Log.Debug($"notes: {stage} restored source timeline (topics={parsed.Topics.Count}, discussion_ok={mergeIssue == null}, cause={cause}, child_topics={childCount}, history_topics={topics.Length - childCount})");
                        }
                    }
                    if (parseIssue != null || mergeIssue != null)
                    {
                        var issue = parseIssue ?? mergeIssue!;
                        failure = issue.Code == "invalid_evidence" ? "evidence" : "discussion";
                        reason = $"{issue.Code} ({issue.Detail})";
                        retryHint = compact ? "\nReturn all required meeting-level fields with an empty topics array.\n"
                            : NotesPrompt.DiscussionRetry(template.Configurable) + (issue.RetryHint ?? "") + (topics == null ? earlier : "");
                    }
                    else if (parsed == null || digestOnly && string.IsNullOrWhiteSpace(parsed.Summary)) reason = "not notes JSON";
                    else if (!NotesPrompt.Written(parsed, language)) reason = "not in " + language;
                    else if (root && topics == null && NotesPrompt.CheckDiscussion(earlierDiscussion, parsed, previous?.Covered, template.Configurable) is { } earlierIssue)
                    {
                        failure = "discussion";
                        reason = $"{earlierIssue.Code} ({earlierIssue.Detail})";
                        retryHint = NotesPrompt.DiscussionRetry(template.Configurable) + (earlierIssue.RetryHint ?? "") + earlier;
                    }
                    else if (required != null && (template.Configurable
                        ? ReconcileEntries(required, parsed, mapped, times, lines) > 0
                        : !KeepsEntries(required.ToLookup(entry => NotesPrompt.ItemIdentity(entry.Item)), parsed)))
                    {
                        failure = "items";
                        reason = "verified items or evidence missing";
                        retryHint = "\nThe previous response omitted verified items or their evidence. Keep them in their original columns and keep every cited line when deduplicating.\n";
                    }
                    else
                    {
                        if (!root && raw.Length > MaxResultChars) Log.Debug($"notes: {stage} reply longer than asked ({raw.Length} chars), used");
                        // Both template types pass only validated, selected fields to the next merge.
                        var reply = new Reply(root || digestOnly ? "" : NotesPrompt.Context(parsed, template), parsed);
                        if (cacheKey != null) cache![cacheKey] = new CachedReply(reply.Json, reply.Notes);
                        return reply;
                    }
                    Log.Debug($"notes: {stage} reply not used ({raw.Length} chars, {reason}, attempt {attempt + 1})");
                }
                catch (AiException e) when (!last && !compact && e.OutputTruncated
                    && input.Parts != null && input.Parts.Any(part => part.Topics.Count > 0))
                {
                    // A retry must fit the original attempt budget. Never parse the truncated response.
                    compact = true;
                    prompt = CompactMergePrompt(mergeContent, template, language, start);
                    retryHint = "";

                    Log.Debug($"notes: {stage} retrying truncated merge with meeting-level fields only (attempt={attempt + 1}, remaining={Attempts - attempt - 1})");
                }
                catch (AiException e)
                {
                    Log.Debug($"notes: {stage} request failed reason={e.Failure} truncated={e.OutputTruncated} compact={compact} attempt={attempt + 1}");
                    if (digestOnly && e.OutputTruncated) throw;
                    if (last || e.Failure is not (AiFailure.Timeout or AiFailure.Network or AiFailure.Parse)) throw;
                }
                if (!last) await Task.Delay(250);
            }
            throw new AiException(AiFailure.Parse, detail: $"notes:{(root ? "final" : input.Parts == null ? "segment" : "merge")}:{failure}");
        }
        async Task<List<Reply>> Run(IReadOnlyList<Input> inputs, int levelIndex, bool finalLevel)
        {
            var root = finalLevel;
            var results = new Reply[inputs.Count];
            // Fixed workers bound both active requests and task allocation for very long meetings.
            var index = -1;
            await Task.WhenAll(Enumerable.Range(0, Math.Min(2, inputs.Count)).Select(async _ =>
            {
                int i;
                while (Volatile.Read(ref failed) == null && (i = Interlocked.Increment(ref index)) < inputs.Count)
                {
                    var input = inputs[i];
                    var merge = input.Parts != null;
                    var stage = root ? "final" : merge ? $"merge L{levelIndex} {i + 1}/{inputs.Count}" : $"part {i + 1}/{inputs.Count}";
                    var prompt = NotesPrompt.Build(new MeetingNotes(), lines, 0, language, true, names, template, start,
                        merge ? mergeRules + input.Content : input.Content);
                    if (!root) prompt += merge ? MergeOutput : Output;
                    try { results[i] = await Request(prompt, root, input, stage); }
                    catch (Exception error)
                    {
                        if (error is ArgumentException)
                        {
                            // Exception messages and parameter names may contain raw model text.
                            var site = error.TargetSite;
                            Log.Debug($"notes: {stage} {error.GetType().Name} at {site?.DeclaringType?.Name}.{site?.Name}");
                        }
                        Interlocked.CompareExchange(ref failed, ExceptionDispatchInfo.Capture(error), null);
                    }
                }
            }));
            Volatile.Read(ref failed)?.Throw();
            return results.ToList();
        }
        var level = await Run(chunks, 0, finalLevel: chunks.Count == 1);
        var mergeLevel = 1;
        while (level.Count > 1)
        {
            var groups = new List<Input>();
            for (var i = 0; i + 1 < level.Count; i += 2)
            {
                var pair = level.Skip(i).Take(2).ToArray();
                groups.Add(new Input(string.Join("\n", pair.Select(reply => reply.Json)), pair.Select(reply => reply.Notes).ToArray()));
            }
            // Carry an unpaired child unchanged. With three children the only pair is still
            // an intermediate merge: it needs a cache entry and serialized context, not finalChat.
            var next = await Run(groups, mergeLevel++, finalLevel: level.Count == 2);
            if (level.Count % 2 != 0) next.Add(level[^1]);
            level = next;
        }
        return level[0].Notes;
    }

    internal static int ConflictingCitations(MeetingNotes notes, IReadOnlyDictionary<int, string> part)
    {
        var textByLine = part.ToDictionary(p => p.Key, p => NotesPrompt.FactText(p.Value));
        bool Mismatched(string text, List<int> cited)
        {
            var anchor = NotesPrompt.FactText(text.TrimEnd('.', '。'));
            if (anchor.Length == 0 || cited.Any(id => !textByLine.ContainsKey(id))) return false;
            // This only detects a missing verbatim anchor elsewhere in the received slices.
            // A citation set containing that anchor is not semantically verified: other cited
            // lines may establish the owner, deadline or acceptance in separate turns. Do not
            // infer from missing words that those additional lines are either valid or invalid.
            return !cited.Any(id => NotesInput.ContainsLiteral(textByLine[id], anchor))
                && textByLine.Values.Any(line => NotesInput.ContainsLiteral(line, anchor));
        }
        return Entries(notes).Count(entry => Mismatched(entry.Item.Text, entry.Item.EvidenceLines!))
            + notes.Topics.Sum(topic => NotesPrompt.DistinctPoints([topic]).Count(point => Mismatched(point.Text, point.Evidence)));
    }

    private static IEnumerable<Entry> Entries(MeetingNotes notes, bool includeUncited = false)
    {
        foreach (var topic in notes.Topics)
            foreach (var column in topic.Sections ?? [])
                foreach (var item in column.Items.Where(i => includeUncited && column.Owner != null || i.EvidenceLines is { Count: > 0 }))
                    yield return new Entry(topic, column, item);
        foreach (var column in notes.Parts())
            foreach (var item in column.Items.Where(i => includeUncited && column.Owner != null || i.EvidenceLines is { Count: > 0 }))
                yield return new Entry(null, column, item);
    }

    private static int ReconcileEntries(Entry[] required, MeetingNotes result,
        IReadOnlyDictionary<NoteTopic, NoteTopic> mapped, IReadOnlyList<double> times, IReadOnlyList<TranscriptLine> transcript)
    {
        static (NoteTopic? Topic, string Column, (string, string, string) Identity) Key(Entry entry) =>
            (entry.Topic, entry.Column.Key, NotesPrompt.ItemIdentity(entry.Item));
        var sources = required.Select(source => source with { Topic = source.Topic == null ? null : mapped[source.Topic] }).ToList();
        var placements = sources.GroupBy(Key).ToDictionary(g => g.Key, g => g.ToList());
        var requirements = placements.Values.ToHashSet();
        var errors = 0;
        foreach (var sameTask in sources.Where(s => TodoCenter.IsTodoSection(s.Column)).GroupBy(s => NotesPrompt.ItemIdentity(s.Item)))
        {
            var keys = sameTask.Select(Key).Distinct().ToList();
            if (keys.Count <= 1) continue;
            var across = keys.Select(k => placements[k]).ToList();
            // The todo center's wire identity is the three fields. Never publish two distinct
            // placements with that identity, or infer that disjoint references are the same action.
            var shared = across.Select(group => group.SelectMany(s => s.Item.EvidenceLines!).ToHashSet())
                .Aggregate((a, b) => { a.IntersectWith(b); return a; });
            if (keys.Any(k => k.Topic == null) || keys.Select(k => k.Column).Distinct().Count() != 1
                || !shared.Any(id => NotesInput.ContainsLiteral(NotesPrompt.FactText(transcript[id - 1].Src), sameTask.Key.Text)))
            {
                errors++;
                continue;
            }
            var combined = across.SelectMany(x => x).ToList();
            foreach (var original in across) requirements.Remove(original);
            requirements.Add(combined);
            foreach (var key in keys) placements[key] = combined;
        }
        var seen = new HashSet<List<Entry>>();
        foreach (var output in Entries(result, includeUncited: true).ToList())
        {
            var key = Key(output);
            if (!placements.TryGetValue(key, out var originals)) { errors++; continue; }
            var ids = originals.SelectMany(s => s.Item.EvidenceLines!).Distinct().Order().ToList();
            if (output.Item.EvidenceLines?.All(ids.Contains) == false) { errors++; continue; }
            if (!seen.Add(originals)) { output.Column.Items.Remove(output.Item); continue; }
            // Restore the original fields and full citation set, including an empty merge citation.
            var original = originals[0].Item;
            output.Item.Text = original.Text;
            output.Item.Owner = original.Owner;
            output.Item.Due = original.Due;
            output.Item.EvidenceLines = ids;
            output.Item.Support = ids.Count;
            output.Item.T = times[ids[0] - 1];
        }
        if (result.Sections != null)
            foreach (var section in result.AllParts()) section.Items = section.Items.OrderBy(i => i.T).ToList();
        result.Conclusions = result.AllParts().Where(s => s.Style == "check").SelectMany(s => s.Items).ToList();
        result.Todos = result.AllParts().Where(TodoCenter.IsTodoSection).SelectMany(s => s.Items).ToList();
        return errors + requirements.Count(group => !seen.Contains(group));
    }

    private static int ReconcileDiscussion(NoteTopic[] sources, MeetingNotes result, IReadOnlyList<double> times,
        Dictionary<NoteTopic, NoteTopic> mapped, bool configurable,
        IReadOnlyDictionary<int, HashSet<NoteTopic>> pointOrigins)
    {
        var errors = 0;
        foreach (var source in sources)
        {
            var exact = result.Topics.SingleOrDefault(t => t.FirstLine == source.FirstLine);
            // A same-id reply must still cite an original anchor. A reparented fragment
            // must supply all its topic evidence to establish the link.
            var candidates = exact == null ? result.Topics.Where(t => NotesPrompt.SameTopic(source, t)).Take(2).ToArray() : [];
            var target = exact != null && source.EvidenceLines!.Any(exact.EvidenceLines!.Contains) ? exact
                : candidates.Length == 1 ? candidates[0] : null;
            if (target == null) errors++;
            else mapped[source] = target;
        }
        foreach (var topic in result.Topics)
        {
            var matched = sources.Where(source => mapped.GetValueOrDefault(source) == topic).ToList();
            var anchors = matched.SelectMany(source => source.EvidenceLines!).Distinct().Order().ToList();
            if (!matched.Any(source => source.FirstLine == topic.FirstLine) || !topic.EvidenceLines!.All(anchors.Contains)
                || pointOrigins.TryGetValue(topic.FirstLine!.Value, out var origins) && !origins.IsSubsetOf(matched))
            {
                errors++;
                continue;
            }
            topic.EvidenceLines = anchors;
            string Fact(string text) => configurable ? NotesPrompt.DiscussionFact(text) : NotesPrompt.FactText(text);
            var known = NotesPrompt.DistinctPoints(matched).GroupBy(p => Fact(p.Text)).ToDictionary(g => g.Key,
                g => (g.First().Text, Evidence: g.SelectMany(p => p.Evidence).Distinct().Order().ToList()));
            var allPointIds = known.Values.SelectMany(p => p.Evidence).ToHashSet();
            var kept = new List<(string Text, List<int> Ids)>();
            var coveredFacts = new HashSet<string>();
            var legacyCombinedEvidence = new HashSet<int>();
            var position = 0;
            foreach (var point in NotesPrompt.DistinctPoints([topic]))
            {
                var displayed = position++ < NotesPrompt.MaxTopicPoints;
                var key = Fact(point.Text);
                if (known.TryGetValue(key, out var source))
                {
                    if (!point.Evidence.All(source.Evidence.Contains)) errors++;
                    else if (displayed && coveredFacts.Add(key)) kept.Add((source.Text, source.Evidence));
                }
                else if (!configurable && point.Evidence.Count > 0 && point.Evidence.All(allPointIds.Contains))
                {
                    // Preserve the stock templates' existing consolidation behavior. A
                    // configurable template instead needs a unique, verified source wording.
                    if (displayed)
                    {
                        kept.Add((point.Text, point.Evidence));
                        legacyCombinedEvidence.UnionWith(point.Evidence);
                    }
                }
                else errors++;
            }
            foreach (var (key, source) in known)
                if (source.Evidence.Any(legacyCombinedEvidence.Contains)) coveredFacts.Add(key);
            errors += Math.Max(0, Math.Min(known.Count, NotesPrompt.MaxTopicPoints) - coveredFacts.Count);
            var ordered = kept.OrderBy(point => times[point.Ids[0] - 1]).ThenBy(point => point.Ids[0]).ToList();
            topic.Points = ordered.Select(p => p.Text).ToList();
            topic.PointEvidenceLines = ordered.Count == 0 ? null : ordered.Select(p => p.Ids).ToList();
            topic.PointTimes = ordered.Count == 0 ? null : ordered.Select(p => (double?)times[p.Ids[0] - 1]).ToList();
        }
        return errors;
    }

    private static bool KeepsEntries(ILookup<(string Text, string Owner, string Due), Entry> required, MeetingNotes result)
    {
        var output = Entries(result).ToLookup(entry => NotesPrompt.ItemIdentity(entry.Item));
        foreach (var group in required)
        {
            var candidates = output[group.Key];
            foreach (var source in group)
            {
                bool PreservedBy(Entry candidate)
                {
                    if (!source.Item.EvidenceLines!.All(candidate.Item.EvidenceLines!.Contains)) return false;
                    if (SameColumn(source, candidate)) return true;
                    // A repeated task may appear once in another column, but it must already have been accepted there.
                    return TodoCenter.IsTodoSection(source.Column) && TodoCenter.IsTodoSection(candidate.Column)
                        && group.Any(duplicate => TodoCenter.IsTodoSection(duplicate.Column) && SameColumn(duplicate, candidate));
                }
                if (!candidates.Any(PreservedBy)) return false;
            }
        }
        return true;

        static bool SameColumn(Entry source, Entry candidate) => source.Column.Key == candidate.Column.Key
            && (source.Topic == null ? candidate.Topic == null : candidate.Topic != null && NotesPrompt.SameTopic(source.Topic, candidate.Topic));
    }

    private static void RestorePartialCitations(NoteTopic[] sources, MeetingNotes result)
    {
        // Never infer identity from a title, attach citations to rewritten points or
        // remove unknown ids. Only complete a subset for the same verified topic.
        foreach (var topic in result.Topics)
        {
            var cited = topic.EvidenceLines!;
            var known = sources.Where(s => s.FirstLine == topic.FirstLine)
                .SelectMany(s => s.EvidenceLines!).ToHashSet();
            if (cited.Count > 0 && cited.Count < known.Count && cited.All(known.Contains))
                topic.EvidenceLines = known.Order().ToList();
        }
    }

    private static NotesPrompt.DiscussionIssue? CheckTopicDiscussion(NoteTopic[] sources, MeetingNotes result, bool configurable = false)
    {
        if (NotesPrompt.CheckDiscussion(sources, result, configurable: configurable) is { } issue) return issue;
        foreach (var topic in result.Topics)
        {
            var matched = sources.Where(source => NotesPrompt.SameTopic(source, topic)).ToList();
            var topicId = topic.FirstLine is { } fl ? $"L{fl}" : "?";
            if (!matched.Any(source => source.FirstLine == topic.FirstLine))
                return new("merge_firstline_missing", $"topic={topicId} matched={matched.Count}",
                    $"Merged topic id {topicId} must match one of the source topics' earliest L ids.\n");
            var allowed = matched.SelectMany(source => source.EvidenceLines!
                .Concat((source.PointEvidenceLines ?? []).SelectMany(ids => ids))).ToHashSet();
            var badTopic = topic.EvidenceLines!.Count(id => !allowed.Contains(id));
            var badPoints = (topic.PointEvidenceLines ?? []).SelectMany(ids => ids).Count(id => !allowed.Contains(id));
            if (badTopic > 0 || badPoints > 0)
                return new("merge_evidence_outside_sources", $"topic={topicId} bad_topic={badTopic} bad_points={badPoints} allowed={allowed.Count}",
                    $"Merged topic {topicId} cited evidence ids not present in its source topics. Keep only the exact L line ids from the merged source topics.\n");
        }
        return null;
    }
}
