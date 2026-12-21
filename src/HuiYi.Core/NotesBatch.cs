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

    private sealed record Input(string Content, MeetingNotes[]? Parts = null, HashSet<int>? TranscriptPart = null);
    private sealed record Reply(string Json, MeetingNotes Notes);
    private sealed record Entry(NoteTopic? Topic, NoteSection Column, NoteItem Item);

    internal static async Task<MeetingNotes> Generate(IReadOnlyList<TranscriptLine> lines, string language,
        IReadOnlyDictionary<int, string>? names, NoteTemplate template, DateTime start, Func<string, Task<string>> chat,
        Func<string, Task<string>>? finalChat = null, MeetingNotes? previous = null)
    {
        var skeleton = NotesPrompt.Build(new MeetingNotes(), lines, 0, language, true, names, template, start, "") + Output;
        // Two maximum-size child replies must fit at every reduction level.
        var mergeRules = Merge;
        if (template.Topics)
            mergeRules += "Keep each topic's one-sentence overview and its discussion separate from its columns. Merge returns to the same issue under its earliest topic id, retaining its evidence. Identical titles do not establish that two issues are the same. Keep all distinct points if they fit within four; otherwise choose the most important. If you combine distinct points, cite the original lines for each.\n";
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
        var citations = new HashSet<int>();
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
                citations.Add(i + 1);
                offset += count;
                if (offset < line.Src.Length) FlushPart();
                if (offset >= line.Src.Length) break;
            }
        }
        if (buffer.Length > 0) FlushPart();
        var times = lines.Select(l => l.T).ToList();
        var earlierDiscussion = template.Topics ? NotesPrompt.VerifiedDiscussion(previous).ToArray() : [];
        var failed = 0;
        async Task<Reply> Request(string prompt, bool root, Input input)
        {
            // A merge holds two parts' notes, as long as they came.
            if (input.Parts == null && prompt.Length > MaxPromptChars) throw new AiException(AiFailure.Parse);
            var required = template.Configurable ? input.Parts?.SelectMany(Entries).ToLookup(entry => NotesPrompt.ItemIdentity(entry.Item)) : null;
            var topics = input.Parts?.SelectMany(part => part.Topics).ToArray();
            var earlier = earlierDiscussion.Length > 0 && root
                ? "\nEarlier verified discussion (JSON): merge it with the partial topics under the same ids and point limit.\n"
                    + NotesPrompt.DiscussionContext(earlierDiscussion) + "\n"
                : "";
            if (topics != null && earlier.Length > 0)
            {
                // Earlier notes contribute discussion to the final merge, not verified column entries.
                topics = [.. topics, .. earlierDiscussion];
                prompt += earlier;
            }
            var retryHint = "";
            for (var attempt = 0; attempt < Attempts; attempt++)
            {
                // Another part failed for good: the notes cannot be made, stop asking.
                if (Volatile.Read(ref failed) != 0) throw new AiException(AiFailure.Parse);
                var last = attempt == Attempts - 1;
                try
                {
                    var raw = await (root ? finalChat ?? chat : chat)(prompt + retryHint);
                    var parsed = NotesPrompt.Parse(raw, times, template, out var incompleteDiscussion,
                        allowEmptyPart: !root, transcriptPart: input.TranscriptPart);
                    string reason;
                    if (incompleteDiscussion || parsed != null && topics != null && !KeepsTopicDiscussion(topics, parsed))
                    {
                        reason = "topic discussion or evidence missing";
                        retryHint = NotesPrompt.DiscussionRetry + (topics == null ? earlier : "");
                    }
                    else if (parsed == null) reason = "not notes JSON";
                    else if (!NotesPrompt.Written(parsed, language)) reason = "not in " + language;
                    else if (root && topics == null && !NotesPrompt.KeepsDiscussion(earlierDiscussion, parsed, previous?.Covered))
                    {
                        reason = "earlier topic discussion missing";
                        retryHint = NotesPrompt.DiscussionRetry + earlier;
                    }
                    else if (required != null && !KeepsEntries(required, parsed))
                    {
                        reason = "verified items or evidence missing";
                        retryHint = "\nThe previous response omitted verified items or their evidence. Keep them in their original columns and keep every cited line when deduplicating.\n";
                    }
                    else
                    {
                        if (!root && raw.Length > MaxResultChars) Log.Debug($"notes: part reply longer than asked ({raw.Length} chars), used");
                        // Both template types pass only validated, selected fields to the next merge.
                        return new Reply(root ? "" : NotesPrompt.Context(parsed, template, lines), parsed);
                    }
                    Log.Debug($"notes: {(root ? "final" : "part")} reply not used ({raw.Length} chars, {reason}, attempt {attempt + 1})");
                }
                catch (AiException e) when (!last && e.Failure is AiFailure.Timeout or AiFailure.Network or AiFailure.Parse) { }
                if (!last) await Task.Delay(250);
            }
            throw new AiException(AiFailure.Parse);
        }
        async Task<List<Reply>> Run(IReadOnlyList<Input> inputs)
        {
            var root = inputs.Count == 1;
            var results = new Reply[inputs.Count];
            // Fixed workers bound both active requests and task allocation for very long meetings.
            var index = -1;
            await Task.WhenAll(Enumerable.Range(0, Math.Min(2, inputs.Count)).Select(async _ =>
            {
                int i;
                while (Volatile.Read(ref failed) == 0 && (i = Interlocked.Increment(ref index)) < inputs.Count)
                {
                    var input = inputs[i];
                    var merge = input.Parts != null;
                    var prompt = NotesPrompt.Build(new MeetingNotes(), lines, 0, language, true, names, template, start,
                        merge ? mergeRules + input.Content : input.Content);
                    if (!root) prompt += merge ? MergeOutput : Output;
                    try { results[i] = await Request(prompt, root, input); }
                    catch
                    {
                        Volatile.Write(ref failed, 1);
                        throw;
                    }
                }
            }));
            return results.ToList();
        }
        var level = await Run(chunks);
        while (level.Count > 1)
        {
            var groups = new List<Input>();
            for (var i = 0; i < level.Count; i += 2)
            {
                var pair = level.Skip(i).Take(2).ToArray();
                groups.Add(new Input(string.Join("\n", pair.Select(reply => reply.Json)), pair.Select(reply => reply.Notes).ToArray()));
            }
            level = await Run(groups);
        }
        return level[0].Notes;
    }

    private static IEnumerable<Entry> Entries(MeetingNotes notes)
    {
        foreach (var topic in notes.Topics)
            foreach (var column in topic.Sections ?? [])
                foreach (var item in column.Items.Where(i => i.EvidenceLines is { Count: > 0 }))
                    yield return new Entry(topic, column, item);
        foreach (var column in notes.Parts())
            foreach (var item in column.Items.Where(i => i.EvidenceLines is { Count: > 0 }))
                yield return new Entry(null, column, item);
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

    private static bool KeepsTopicDiscussion(NoteTopic[] sources, MeetingNotes result)
    {
        if (!NotesPrompt.KeepsDiscussion(sources, result)) return false;
        foreach (var topic in result.Topics)
        {
            var matched = sources.Where(source => NotesPrompt.SameTopic(source, topic)).ToList();
            if (!matched.Any(source => source.FirstLine == topic.FirstLine)) return false;
            var allowed = matched.SelectMany(source => source.EvidenceLines!
                .Concat((source.PointEvidenceLines ?? []).SelectMany(ids => ids))).ToHashSet();
            if (topic.EvidenceLines!.Any(id => !allowed.Contains(id))
                || (topic.PointEvidenceLines ?? []).SelectMany(ids => ids).Any(id => !allowed.Contains(id))) return false;
        }
        return true;
    }
}
