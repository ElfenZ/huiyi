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
    private const string Merge = "\nOrdered partial notes (JSON), earliest first. Merge these into full meeting notes. Preserve original L evidence ids and seconds from the original meeting start, never rebase times. Keep every evidenced item with its original text, owner, deadline and column. Combine duplicates only when those fields match, retaining all cited lines. Keep tasks in their original topic unless they share evidence of the same action across topics.\n";
    private const string MergeOutput = "\nKeep the JSON under 4500 characters if possible by shortening summaries. Keep every validated item and its evidence even if the JSON must be longer.\n";

    private sealed record Input(string Content = "", MeetingNotes[]? Parts = null, Dictionary<int, string>? TranscriptPart = null);
    private sealed record Entry(NoteTopic? Topic, NoteSection Column, NoteItem Item);

    internal static async Task<MeetingNotes> Generate(IReadOnlyList<TranscriptLine> lines, string language,
        IReadOnlyDictionary<int, string>? names, NoteTemplate template, DateTime start, Func<string, Task<string>> chat,
        Func<string, Task<string>>? finalChat = null, MeetingNotes? previous = null)
    {
        var skeleton = NotesPrompt.Build(new MeetingNotes(), lines, 0, language, true, names, template, start, "") + Output;
        // Two maximum-size child replies must fit at every reduction level.
        var mergeRules = Merge;
        if (template.Topics)
            mergeRules += "Keep each topic's one-sentence overview and its supported discussion separate from its columns. Combine later discussion of the same issue under its earliest topic id; retain its topic evidence. Deduplicate points across fragments before choosing up to four for the topic. Identical titles do not establish that two issues are the same.\n"
                + (template.Configurable
                    ? "Select supplied discussion points by returning a point object with only its source identifier, for example {\"source\":\"P1\"}. Put it under the topic that contains that source. The source already supplies the exact wording and original L evidence: do not rewrite it or add citations. If more than four distinct points compete, choose four.\n"
                    : "If you combine distinct points, cite the original lines for each of them.\n");
        if (template.Configurable)
        {
            if (template.TopicSections().Count > 0)
                mergeRules += "Merge topic columns into topics[].sections under their actual topic.\n";
            if (template.MeetingSections().Count > 0)
                mergeRules += "Merge meeting-wide columns into the root sections once across all parts, never under a topic.\n";
            mergeRules += "Deduplicate repeated tasks across the parts without dropping distinct actions; retain original evidence for accepted tasks.\n";
        }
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
                if (offset < line.Src.Length)
                {
                    FlushPart();
                }
                if (offset >= line.Src.Length) break;
            }
        }
        if (buffer.Length > 0) FlushPart();
        var times = lines.Select(l => l.T).ToList();
        ExceptionDispatchInfo? failed = null;
        async Task<MeetingNotes> Request(bool root, Input input)
        {
            var merge = input.Parts != null;
            var required = input.Parts?.SelectMany(part => Entries(part)).ToArray();
            var stage = root ? "final" : !merge ? "segment" : "merge";
            var topics = input.Parts?.SelectMany(part => part.Topics).ToArray();
            var earlier = root && merge && previous is { Topics.Count: > 0 } ? previous.Topics : null;
            // Earlier verified discussion is a topic source, not a source of column entries.
            if (topics != null && earlier != null) topics = [.. topics, .. earlier];
            Dictionary<string, (NoteTopic Topic, int Point)>? pointSources = null;
            Func<NoteTopic, int, string>? pointSource = null;
            if (template.Configurable && topics != null)
            {
                // Prompt-local, deterministic ids shared by the children and earlier discussion.
                // Reuse the same ids on retries. Do not store them in notes or send them to leaves.
                var ids = new Dictionary<(NoteTopic, int), string>();
                pointSources = new(StringComparer.Ordinal);
                foreach (var topic in topics)
                    for (var i = 0; i < topic.Points.Count; i++)
                    {
                        var id = $"P{ids.Count + 1}";
                        if (ids.TryAdd((topic, i), id)) pointSources.Add(id, (topic, i));
                    }
                pointSource = (topic, i) => ids[(topic, i)];
            }
            var content = merge ? mergeRules + string.Join("\n", input.Parts!.Select(part => NotesPrompt.Context(part, template, pointSource)))
                : input.Content;
            var prompt = NotesPrompt.Build(new MeetingNotes(), lines, 0, language, true, names, template, start, content);
            if (!root) prompt += merge ? MergeOutput : Output;
            // A merge holds two parts' notes, as long as they came.
            if (!merge && prompt.Length > MaxPromptChars) throw new AiException(AiFailure.Parse);
            if (earlier != null)
                prompt += "\nEarlier verified discussion (JSON): merge it with the partial topics, under the same ids and point limit.\n"
                    + NotesPrompt.DiscussionContext(earlier, pointSource) + "\n";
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
                    var evidence = new NotesPrompt.BatchEvidence(input.TranscriptPart?.Keys.ToHashSet(), pointSources);
                    var parsed = NotesPrompt.Parse(raw, times, template, out var incompleteDiscussion,
                        allowEmptyPart: !root, batch: evidence, strictTodoPlacements: root && input.Parts == null);
                    string reason;
                    var count = 0;
                    var mapped = new Dictionary<NoteTopic, NoteTopic>();
                    var conflicts = parsed != null && input.TranscriptPart != null
                        ? ConflictingCitations(parsed, input.TranscriptPart) : 0;
                    if (evidence.Invalid > 0 || conflicts > 0)
                    {
                        failure = "evidence";
                        reason = "out-of-scope or mismatched evidence";
                        count = evidence.Invalid + conflicts;
                        retryHint = "\nUse only the original L evidence supplied for each fact. Remove unrelated citations and keep the supported facts.\n";
                    }
                    else if (incompleteDiscussion || parsed != null && topics != null
                        && (count = ReconcileDiscussion(topics, parsed, times, mapped, template.Configurable, evidence.PointOrigins)) > 0)
                    {
                        failure = "discussion";
                        reason = "topic discussion or evidence missing";
                        retryHint = NotesPrompt.DiscussionRetry(template.Configurable);
                        if (pointSources != null) retryHint += "Use only a supplied source identifier under its matching topic, without rewritten text or added evidence.\n";
                    }
                    else if (parsed == null) { failure = "json"; reason = "not notes JSON"; }
                    else if (!NotesPrompt.Written(parsed, language)) { failure = "language"; reason = "wrong output language"; }
                    else if (root && topics == null && previous is { Topics.Count: > 0 }
                        && !NotesPrompt.KeepsDiscussion(previous.Topics, parsed, previous.Covered, template.Configurable))
                    {
                        failure = "discussion";
                        reason = "earlier topic discussion missing";
                        count = previous.Topics.Count;
                        retryHint = NotesPrompt.DiscussionRetry(template.Configurable) + "Earlier verified discussion (JSON):\n" + NotesPrompt.DiscussionContext(previous.Topics) + "\n";
                    }
                    else if (required != null && (count = ReconcileEntries(required, parsed, mapped, times, lines)) > 0)
                    {
                        failure = "items";
                        reason = "verified items or evidence missing";
                        retryHint = "\nThe previous response omitted verified items or changed their fields or evidence. Keep the exact text, owner, due date, topic and column, with only that item's original citations.\n";
                    }
                    else
                    {
                        if (!root && raw.Length > MaxResultChars) Log.Debug($"notes: part reply longer than asked ({raw.Length} chars), used");
                        return parsed;
                    }
                    Log.Debug($"notes: {stage} reply not used ({raw.Length} chars, {reason}, count {Math.Max(1, count)}, attempt {attempt + 1}/{Attempts})");
                }
                catch (AiException e) when (!last && e.Failure is AiFailure.Timeout or AiFailure.Network or AiFailure.Parse) { }
                if (!last) await Task.Delay(250);
            }
            throw new AiException(AiFailure.Parse, detail: $"notes:{stage}:{failure}");
        }
        async Task<List<MeetingNotes>> Run(IReadOnlyList<Input> inputs)
        {
            var root = inputs.Count == 1;
            var results = new MeetingNotes[inputs.Count];
            // Fixed workers bound both active requests and task allocation for very long meetings.
            var index = -1;
            await Task.WhenAll(Enumerable.Range(0, Math.Min(2, inputs.Count)).Select(async _ =>
            {
                int i;
                while (Volatile.Read(ref failed) == null && (i = Interlocked.Increment(ref index)) < inputs.Count)
                {
                    try { results[i] = await Request(root, inputs[i]); }
                    catch (Exception error)
                    {
                        Interlocked.CompareExchange(ref failed, ExceptionDispatchInfo.Capture(error), null);
                    }
                }
            }));
            // A stopped worker must not mask the actual validation error from the first failed request.
            Volatile.Read(ref failed)?.Throw();
            return results.ToList();
        }
        var level = await Run(chunks);
        while (level.Count > 1)
        {
            var groups = new List<Input>();
            for (var i = 0; i < level.Count; i += 2)
            {
                groups.Add(new Input(Parts: level.Skip(i).Take(2).ToArray()));
            }
            level = await Run(groups);
        }
        return level[0];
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
}
