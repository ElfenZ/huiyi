using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HuiYi;

/// Meeting notes kept with the session (session.json › notes). Written by the AI while the meeting
/// runs and rewritten once over the whole transcript when it ends, in the shape a template asks for.
/// `Conclusions` and `Todos` stay filled as well, so the record keeps Cicada's format.
public sealed class MeetingNotes
{
    internal MeetingNotes ShallowCopy() => (MeetingNotes)MemberwiseClone();

    public string? Title { get; set; }
    public string Summary { get; set; } = "";
    public List<NoteTopic> Topics { get; set; } = [];
    public List<NoteItem> Conclusions { get; set; } = [];
    public List<NoteItem> Todos { get; set; } = [];
    public List<NoteTerm> Terms { get; set; } = [];
    /// The template's parts in its order (decisions and to-dos included), as written.
    public List<NoteSection>? Sections { get; set; }
    public string? TemplateId { get; set; }
    /// The effective layout used to generate these notes, for live updates only.
    public string? TemplateLayout { get; set; }
    public int Covered { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public bool Final { get; set; }
    /// Binds positional citations to the transcript and speaker labels used to generate this draft.
    public List<string>? InputLineStamps { get; set; }
    // Provenance written by 0.8.9 before per-line stamps; preserve it when reading old notes.
    public string? TranscriptFingerprint { get; set; }
    // Set by sync when this draft is kept beside a different transcript; older drafts omit it.
    public string? SyncTranscriptSource { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsEmpty => Summary.Length == 0 && Topics.Count == 0 && Terms.Count == 0 && Parts().All(s => s.Items.Count == 0);

    /// The parts to show, in order: the template's, or decisions and to-dos for older notes.
    public List<NoteSection> Parts()
    {
        if (Sections is { Count: > 0 }) return Sections;
        if (Topics.Any(t => t.Sections != null) || Sections != null && Conclusions.Count == 0 && Todos.Count == 0) return [];
        return
        [
            new() { Key = "conclusions", Title = "已经定下的", Style = "check", Items = Conclusions },
            new() { Key = "todos", Title = "待办事项", Style = "todo", Items = Todos },
        ];
    }

    public IEnumerable<NoteSection> AllParts() => Topics.SelectMany(t => t.Sections ?? []).Concat(Parts());
}

public sealed class NoteSection
{
    public string Key { get; set; } = "";
    public string Title { get; set; } = "";
    public string Style { get; set; } = "dot";
    // Explicit metadata for configurable columns; null preserves legacy export and todo behavior.
    public bool? Owner { get; set; }
    public bool? Due { get; set; }
    public List<NoteItem> Items { get; set; } = [];
}

public sealed class NoteTopic
{
    public double Start { get; set; }
    public string Title { get; set; } = "";
    public string Summary { get; set; } = "";
    public List<string> Points { get; set; } = [];
    public Fishbone? Fishbone { get; set; }
    public List<double?>? PointTimes { get; set; }
    public List<List<int>>? PointEvidenceLines { get; set; }
    public int? FirstLine { get; set; }
    public List<int>? EvidenceLines { get; set; }
    public List<NoteSection>? Sections { get; set; }

    public double? PointTime(int i) => PointTimes != null && i < PointTimes.Count ? PointTimes[i] : null;
}

public sealed class Fishbone
{
    public string Question { get; set; } = "";
    public List<FishboneBranch> Branches { get; set; } = [];
}

public sealed class FishboneBranch
{
    public string Label { get; set; } = "";
    public string Detail { get; set; } = "";
    public double? T { get; set; }
    public int Support { get; set; }
    public List<int>? EvidenceLines { get; set; }
}

public sealed class NoteItem
{
    /// Stable identifier for action items so completion toggles survive speaker merges and sync merges (omitted when null).
    public string? Id { get; set; }
    public string Text { get; set; } = "";
    public string? Owner { get; set; }
    /// The deadline as stated; a concrete date only when the meeting provides one.
    public string? Due { get; set; }
    public int Support { get; set; }
    public double? T { get; set; }
    /// Original transcript line numbers, including separate evidence of task acceptance.
    public List<int>? EvidenceLines { get; set; }
    /// Cicada-compatible checkmark. Explicit reopen operations are tracked on the session, not in this field.
    public bool? Done { get; set; }
    /// UTC timestamp of the last completion toggle (check or uncheck) for field-level LWW sync merges (omitted when null).
    public DateTime? DoneAt { get; set; }
}

public sealed class NoteTerm
{
    public string Name { get; set; } = "";
    public string Note { get; set; } = "";
    public List<string> Heard { get; set; } = [];

    /// Corrected spellings first: what a reader can't work out alone.
    public static List<NoteTerm> Ordered(IEnumerable<NoteTerm> terms)
    {
        var list = terms.ToList();
        return list.Where(t => t.Heard.Count > 0).Concat(list.Where(t => t.Heard.Count == 0)).ToList();
    }
}

/// The notes prompt (shaped by a template) and the lenient parser. The approach (content in the
/// system message, evidence ids checked against the transcript, one topic at a time) follows
/// Cicada's Notes.swift.
public static partial class NotesPrompt
{
    internal const int MaxTopicPoints = 4;
    internal sealed record DiscussionIssue(string Code, string Detail, string? RetryHint = null);
    internal static string DiscussionRetry(bool configurable) =>
        "\nThe previous response omitted topic discussion. Return a topics array ([] if there are no substantive topics). For each topic, supply a one-sentence overview and up to four distinct key points supported by original L lines, separate from the columns. Keep the original topic ids and evidence. "
        + (configurable ? "Keep the exact wording of each verified point you retain rather than combining or rewriting it. "
            : "Preserve each distinct discussion point or cite its original lines in a combined point. ")
        + "If more than four points compete, choose the most important, including significant new developments. Use an empty points array only when there are no supported points.\n";
    private static readonly string[] Weekdays = ["周日", "周一", "周二", "周三", "周四", "周五", "周六"];

    /// "2026年11月4日（周三）14:05", the meeting's start as the AI should date things from.
    public static string When(DateTime localStart) =>
        $"{localStart:yyyy年M月d日}（{Weekdays[(int)localStart.DayOfWeek]}）{localStart:HH:mm}";

    /// A moment of the meeting as a real clock time: the start plus seconds in ("14:05").
    public static string ClockAt(DateTime localStart, double seconds) =>
        localStart.AddSeconds(seconds).ToString("HH:mm", CultureInfo.InvariantCulture);

    public static string Build(MeetingNotes notes, IReadOnlyList<TranscriptLine> lines, int from, string language, bool final,
        IReadOnlyDictionary<int, string>? names = null, NoteTemplate? template = null, DateTime? meetingStart = null, string? transcript = null, string? userNotes = null)
    {
        template ??= NoteTemplates.BuiltIn[0];
        var start = (meetingStart ?? DateTime.Now).ToLocalTime();
        var numbers = SpeakerLabels.Numbers(lines);
        names ??= new Dictionary<int, string>();
        string Line(int i)
        {
            var l = lines[i];
            // A named voice goes as its name: notes then say "George" rather than 发言人2.
            var who = l.Speaker == "me" ? "你"
                : numbers.TryGetValue(l.Id, out var n) ? (names.TryGetValue(n, out var nm) ? nm : $"发言人{n}")
                : numbers.Count == 0 ? "对方" : "未识别";
            var star = l.Starred == true ? " ★" : "";
            return $"[L{i + 1}{star} {TranscriptExport.Clock(l.T)} {who}] {l.Src}";
        }
        var current = !final && !notes.IsEmpty ? Context(notes, template) : "{}";
        var context = Math.Max(0, from - 2);
        var p = new StringBuilder();
        p.Append($"You keep notes for a meeting {(final ? "that has just ended. Rewrite them from the whole transcript" : "that is still going on. Update them with the new lines")}.\n");
        p.Append($"The meeting started {When(start)} (local time). Notes template: {template.Name}.\n");
        p.Append($"Write the notes in {language}. Return JSON only.\n\n");
        if (!final) p.Append($"Current notes (JSON):\n{current}\n\n");
        if (context < from)
            p.Append("Already covered (context only):\n" + string.Join("\n", Enumerable.Range(context, from - context).Select(Line)) + "\n\n");
        p.Append($"{(final ? "Transcript" : "New lines")} (id, mm:ss since the start, speaker 对方=the other side / 你=me / a name or 发言人N=one person on the other side, told apart by voice and possibly wrong / 未识别=someone on the other side not identified, text). Speech recognition makes mistakes, often in names: correct them from context, and write a public figure's name as the news spells it.\n");
        p.Append(transcript ?? string.Join("\n", Enumerable.Range(from, lines.Count - from).Select(Line)));
        var hasStarred = lines.Skip(from).Any(l => l.Starred == true);
        if (hasStarred)
            p.Append("\n\nUser highlights: lines marked with ★ were starred by the user as important. Always capture those points accurately in the notes, decisions, or action items.");
        if (!string.IsNullOrWhiteSpace(userNotes))
            p.Append($"\n\nUser's own scratchpad notes (HIGH PRIORITY — preserve and integrate these points, questions, and follow-ups while staying grounded in the transcript):\n{userNotes.Trim()}");
        if (template.Configurable)
        {
            AppendConfigurableRules(p, template, language);
            return p.ToString();
        }
        if (template.Topics)
        {
            if (final && lines.Count > 0)
            {
                var span = lines[^1].T - lines[0].T;
                var most = Math.Max(1, Math.Min(8, (int)(span / 180) + 1));
                p.Append($"\n\nThis meeting ran {TranscriptExport.Clock(span)}: use at most {most} topic{(most == 1 ? "" : "s")}.");
            }
            else if (!final && notes.Topics.Count > 0 && lines.Count > 0 && lines[^1].T - notes.Topics[^1].Start < 120)
            {
                var c = notes.Topics[^1];
                p.Append($"\n\nThe current topic \"{c.Title}\" started at {TranscriptExport.Clock(c.Start)}, under 2 minutes ago: do not start a new topic in this update; add the new lines to it.");
            }
            else if (!final && notes.Topics.Count == 0)
            {
                p.Append("\n\nThese are the first lines: make one topic.");
            }
        }

        var owner = numbers.Count == 0 ? "\"对方\" or \"你\" or null"
            : "the person's label from the transcript (a name like \"George\", or \"发言人2\"), \"你\", or null when unclear";
        var due = "a real date resolved against the meeting date, like \"11月6日（周三）\" or \"11月30日前\", or null when no deadline was said";

        // The shape: title and summary, then the template's parts.
        p.Append("\n\nReturn the full notes as one JSON object with exactly these keys:\n");
        p.Append("{\"title\": \"the meeting's name: what it is about, a few words\",\n");
        p.Append($" \"summary\": \"{(template.Topics ? "2-3 sentences on the whole meeting so far" : "3-5 sentences on the whole meeting so far")}\",\n");
        if (template.Topics)
            p.Append(" \"topics\": [{\"start\": seconds, \"title\": \"short title\", \"id\": \"L3\", \"evidence\": [\"L3\"]" + DiscussionShape + "}],\n");
        foreach (var s in template.Sections)
        {
            var fields = "\"text\": \"...\"" + (s.Owner ? $", \"owner\": {owner}" : "") + (s.Due ? $", \"due\": {due}" : "") + ", \"evidence\": [\"L7\"]";
            p.Append($" \"{s.Key}\": [{{{fields}}}],\n");
        }
        if (template.Terms)
            p.Append(" \"terms\": [{\"name\": \"correct spelling\", \"note\": \"who or what, a few words\", \"heard\": [\"how it was misrecognised\"]}],\n");
        p.Length -= 2;
        p.Append("}\n");

        p.Append("Rules (be brief: these notes are read at a glance during the meeting):\n");
        if (template.Focus.Length > 0) p.Append($"- Focus: {template.Focus}\n");
        p.Append("- title: a name for the whole meeting, like a calendar entry (at most 12 Chinese characters or 6 words; no date, no quotes, not \"会议\" alone). Keep the current title unless the meeting's subject has clearly changed.\n");
        p.Append($"- summary: at most {(template.Topics ? 3 : 5)} short sentences.\n");
        if (template.Topics)
        {
            p.Append($"- Topics in time order, at most 8 in total. A topic is a stretch of the meeting, usually 3-10 minutes, not a single remark: start a new one only when the subject clearly changes and the current topic started at least 2 minutes before the newest line{(final ? "" : "; add at most one new topic per update")}. Otherwise add to the current one, and merge small neighbouring topics. Keep earlier topics as they are unless new lines correct them. The last topic is the one being discussed now.\n");
            AppendDiscussionRules(p);
        }
        foreach (var s in template.Sections)
            p.Append($"- {s.Key} ({s.Title}): {s.Instruction}. At most 8 items, each one short line; [] when the meeting said nothing for it.\n");
        if (template.Sections.Any(s => s.Owner))
            p.Append("- owner: only someone the transcript names or clearly implies; never guess.\n");
        p.Append($"- Dates and times: whenever an item mentions when (a deadline, a milestone, the next meeting, \"tomorrow\", \"周三前\", \"下周一\", \"月底\"), write it as a real date resolved against the meeting date {start:yyyy年M月d日}（{Weekdays[(int)start.DayOfWeek]}）, e.g. \"11月6日（周三）\"; keep a clock time if one was said (\"11月6日 15:00\"). Never leave a relative word alone, and never invent a date that was not said.\n");
        p.Append("- Every topic, point and item needs evidence: the ids of the lines that say it. Never state anything the transcript does not say.\n");
        if (template.Terms)
            p.Append("- terms: at most 10 in total, replacing less useful ones rather than adding: first names the transcript misspells (heard), then the people, places and jargon a reader would not know. Leave out what everyone knows unless it was misheard. name is the correct spelling in the transcript's language; heard lists only the wrong forms the transcript used; note is a few words.\n");
        p.Append($"- Write the meeting title and every summary, title, point and item in {language}, even when the transcript is in another language. Only term names keep the transcript's spelling.\n");
        p.Append("- Write about what was said, never about the transcript or recognition quality.\n");
        p.Append("- Use empty arrays when there is nothing. No markdown, no text outside the JSON.");
        return p.ToString();
    }

    private const string DiscussionShape = ", \"summary\": \"one sentence\", \"points\": [{\"text\": \"key point\", \"evidence\": [\"L4\"]}]";

    private static void AppendDiscussionRules(StringBuilder p, bool configurable = false)
    {
        p.Append("- Give each substantive topic a one-sentence overview, even without a whole-meeting summary. Then give at most 4 short, distinct points about the discussion: facts, options, disagreements, suggestions or key changes. Do not simply repeat the columns. Cite original L lines for each point; its time comes from those lines. ");
        p.Append(configurable ? "Retain verified points in their original words. " : "Keep distinct supported points when they fit and cite their original lines if combining them. ");
        p.Append("If more than 4 compete, choose the most important, including significant new developments. Use [] if there are no supported points; do not fill space or invent times.\n");
        p.Append("- Use the first substantive L line as the topic id. Merge later returns to the same issue under that id, retaining cited lines; same titles alone do not imply the same issue. If there is no substantive topic, use an empty topics array.\n");
    }

    /// Whether the notes' own words are in `language`: Chinese, Japanese and Korean need a fair
    /// share of CJK, other languages must not be mostly CJK.
    public static bool Written(MeetingNotes notes, string language)
    {
        var text = notes.Summary + string.Concat(notes.Topics.Select(t => t.Title + t.Summary));
        if (text.Length < 8 || notes.Topics.Any(t => t.Sections != null) || notes.Parts().Any(s => s.Owner != null))
            text += string.Concat(notes.AllParts().SelectMany(s => s.Items).Select(i => i.Text)
                .Concat(notes.Topics.SelectMany(t => t.Points)).Take(5));
        var (cjk, letters) = Languages.CjkShare(text);
        if (letters == 0) return true;
        var wantsCjk = new[] { "Chinese", "Japanese", "Korean" }.Any(language.Contains);
        return wantsCjk ? cjk * 5 >= letters : cjk * 2 < letters;
    }

    /// Parse generated notes, checking the timeline shape and evidence against the transcript.
    public static MeetingNotes? Parse(string raw, IReadOnlyList<double> times, double startedAt, NoteTemplate? template = null, bool allowEmptyPart = false) =>
        Parse(raw, times, template ?? NoteTemplates.BuiltIn[0], out bool _, allowEmptyPart);

    internal sealed class BatchEvidence(IReadOnlySet<int>? transcriptPart,
        IReadOnlyDictionary<string, (NoteTopic Topic, int Point)>? pointSources = null)
    {
        internal IReadOnlySet<int>? TranscriptPart { get; } = transcriptPart;
        internal IReadOnlyDictionary<string, (NoteTopic Topic, int Point)>? PointSources { get; } = pointSources;
        internal Dictionary<int, HashSet<NoteTopic>> PointOrigins { get; } = [];
        internal bool IsMerge { get; init; } = transcriptPart == null;
        internal int Invalid { get; set; }
    }

    internal static MeetingNotes? Parse(string raw, IReadOnlyList<double> times, NoteTemplate template,
        out bool incompleteDiscussion, bool allowEmptyPart = false, BatchEvidence? batch = null,
        bool strictTodoPlacements = false, IReadOnlySet<int>? transcriptPart = null)
    {
        var parsed = Parse(raw, times, template, out DiscussionIssue? issue, allowEmptyPart, batch, strictTodoPlacements, transcriptPart);
        incompleteDiscussion = issue != null;
        return parsed;
    }

    internal static MeetingNotes? Parse(string raw, IReadOnlyList<double> times, NoteTemplate template,
        out DiscussionIssue? discussionIssue, bool allowEmptyPart = false, BatchEvidence? batch = null,
        bool strictTodoPlacements = false, IReadOnlySet<int>? transcriptPart = null)
    {
        discussionIssue = null;
        var part = batch?.TranscriptPart ?? transcriptPart;
        string ChunkRange() => part is { Count: > 0 } ? $"L{part.Min()}-L{part.Max()}" : $"L1-L{times.Count}";
        var a = raw.IndexOf('{');
        var b = raw.LastIndexOf('}');
        if (a < 0 || b <= a) return null;
        // A bracket out of place is put right here rather than asking again (issue #4).
        var root = JsonMend.Object(raw[a..(b + 1)], out var mended);
        if (root == null) return null;
        // JsonNode parses lazily. A duplicate key can throw ArgumentException only when
        // the first property is read. Reject that reply before consuming any of its fields.
        try { Materialize(root); }
        catch (ArgumentException)
        {
            discussionIssue = new("duplicate_json_key", "ambiguous object",
                "Return each JSON property only once per object. Combine repeated arrays under one key.\n");
            return null;
        }

        static void Materialize(JsonNode? node)
        {
            if (node is JsonObject obj)
                foreach (var pair in obj) Materialize(pair.Value);
            else if (node is JsonArray array)
                foreach (var child in array) Materialize(child);
        }
        if (mended != null) Log.Debug($"notes: reply JSON mended ({mended}, {raw.Length} chars)");

        static string Str(JsonNode? v) => v is JsonValue jv && jv.TryGetValue<string>(out var s) ? s.Trim() : "";
        List<int> LineNumbers(JsonNode? v, bool discussion = false)
        {
            var set = new HashSet<int>();
            if (v is not JsonArray arr)
            {
                if (v != null && batch != null) batch.Invalid++;
                return [];
            }
            foreach (var x in arr)
            {
                var id = Str(x).Trim('[', ']', ' ', '	');
                if (template.Configurable && !id.StartsWith("L", StringComparison.OrdinalIgnoreCase))
                {
                    if (batch != null) batch.Invalid++;
                    continue;
                }
                var digits = template.Configurable ? id.AsSpan(1) : id.AsSpan(id.TakeWhile(c => !char.IsDigit(c)).Count());
                if (int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= 1 && n <= times.Count
                    && (part == null || batch == null && !discussion || part.Contains(n))) set.Add(n);
                else if (batch != null) batch.Invalid++;
            }
            return set.Order().ToList();
        }
        var topicSections = template.TopicSections();
        var meetingSections = template.MeetingSections();
        bool SectionShape(JsonNode? node, List<TemplateSection> expected, List<TemplateSection> other)
        {
            if (node == null) return expected.Count == 0;
            return node is JsonObject columns && !other.Any(s => columns.ContainsKey(s.Key)) && expected.All(s =>
                !columns.TryGetPropertyValue(s.Key, out var value) || value is JsonArray entries && entries.All(x => x is JsonObject));
        }
        var n = new MeetingNotes
        {
            Summary = !template.Configurable || template.Summary ? Str(root["summary"]) : "",
            TemplateId = template.Id,
            TemplateLayout = Layout(template, topicSections, meetingSections),
        };
        var title = Str(root["title"]).Trim('"', '“', '”', '「', '」', '《', '》');
        n.Title = title.Length == 0 ? null : title;
        if (template.Topics && root["topics"] is not JsonArray)
        {
            discussionIssue = new("topics_missing", "field=topics");
            return null;
        }
        var topicIndex = 0;
        foreach (var tn in template.Topics ? root["topics"] as JsonArray ?? [] : [])
        {
            topicIndex++;
            if (tn is not JsonObject t)
            {
                discussionIssue = new("topic_fields_missing", $"topic={topicIndex} missing=object");
                return null;
            }
            var tt = Str(t["title"]);
            var summary = Str(t["summary"]);
            var entries = t["points"] as JsonArray;
            if (tt.Length == 0 || summary.Length == 0 || entries == null)
            {
                var missing = new List<string>(3);
                if (tt.Length == 0) missing.Add("title");
                if (summary.Length == 0) missing.Add("summary");
                if (entries == null) missing.Add("points");
                var missingText = string.Join(",", missing);
                discussionIssue = new("topic_fields_missing", $"topic={topicIndex} missing={missingText}",
                    $"Topic #{topicIndex} is missing required field(s): {missingText}. Include a non-empty title, a one-sentence summary, and a points array ([] if none).\n");
                return null;
            }
            if (template.Configurable && !SectionShape(t["sections"], topicSections, meetingSections)) return null;
            var points = new List<string>();
            var pointEvidence = new List<List<int>>();
            var pointOrigins = new HashSet<NoteTopic>();
            foreach (var entry in entries)
            {
                if (entry is not JsonObject point)
                {
                    if (batch != null) batch.Invalid++;
                    continue;
                }
                var text = Str(point["text"]);
                var cited = LineNumbers(point["evidence"], discussion: true);
                if (template.Configurable && point.TryGetPropertyValue("source", out var reference))
                {
                    if (batch?.PointSources == null || !batch.PointSources.TryGetValue(Str(reference), out var source))
                    {
                        discussionIssue = new("point_source_invalid", $"topic={topicIndex}");
                        return null;
                    }
                    var original = source.Topic.Points[source.Point];
                    var originalEvidence = source.Topic.PointEvidenceLines![source.Point];
                    // A reference selects an existing point. It does not authorize a new factual
                    // claim or citations; even an echoed text must match without semantic guessing.
                    if (point.ContainsKey("text") && (text.Length == 0 || DiscussionFact(text) != DiscussionFact(original))
                        || cited.Any(id => !originalEvidence.Contains(id)))
                    {
                        discussionIssue = new("point_source_invalid", $"topic={topicIndex}");
                        return null;
                    }
                    text = original;
                    cited = originalEvidence;
                    pointOrigins.Add(source.Topic);
                }
                if (text.Length == 0 || cited.Count == 0 && batch?.IsMerge != true)
                {
                    if (batch != null) batch.Invalid++;
                    continue;
                }
                points.Add(text);
                pointEvidence.Add(cited);
            }
            var rawTopicRefs = (t["evidence"] as JsonArray)?.Count ?? 0;
            var topicEvidence = LineNumbers(t["evidence"], discussion: true);
            // Fall back to valid point citations when a model only cited individual points.
            if (topicEvidence.Count == 0)
                topicEvidence = pointEvidence.SelectMany(ids => ids).Distinct().Order().ToList();
            if (topicEvidence.Count == 0)
            {
                var range = ChunkRange();
                discussionIssue = new("topic_evidence_missing", $"topic={topicIndex} raw={rawTopicRefs} valid=0 range={range}",
                    part != null
                        ? $"Topic #{topicIndex} has no valid evidence id in this transcript chunk. Cite only single L line ids within {range} (e.g. [\"L{part.Min()}\"]).\n"
                        : $"Topic #{topicIndex} has no valid evidence id. Cite single L line ids from the transcript within {range}.\n");
                return null;
            }
            if (entries.Count > 0 && points.Count == 0)
            {
                var range = ChunkRange();
                discussionIssue = new("point_evidence_missing", $"topic={topicIndex} raw={entries.Count} valid=0 range={range}",
                    part != null
                        ? $"Topic #{topicIndex} points have no valid evidence id in this transcript chunk. Cite only single L line ids within {range}, or return [] if no points are supported.\n"
                        : $"Topic #{topicIndex} points have no valid evidence id. Cite single L line ids from the transcript within {range}, or return [] if no points are supported.\n");
                return null;
            }
            var first = topicEvidence[0];
            // A return to an earlier discussion keeps its original id, but a leaf only knows its own lines.
            var id = Str(t["id"]).Trim('[', ']', ' ', '	');
            if (id.StartsWith("L", StringComparison.OrdinalIgnoreCase) && int.TryParse(id.AsSpan(1), NumberStyles.None,
                CultureInfo.InvariantCulture, out var origin) && origin >= 1 && origin <= first
                && (part == null || part.Contains(origin))) first = origin;
            else if (id.Length > 0 && batch != null) batch.Invalid++;
            if (pointOrigins.Count > 0)
            {
                if (!batch!.PointOrigins.TryGetValue(first, out var origins)) batch.PointOrigins[first] = origins = [];
                origins.UnionWith(pointOrigins);
            }
            n.Topics.Add(new NoteTopic
            {
                Start = times[first - 1], FirstLine = first, EvidenceLines = topicEvidence, Title = tt, Summary = summary,
                Points = points, PointEvidenceLines = pointEvidence,
                Sections = template.Configurable ? ReadSections(t["sections"] as JsonObject, topicSections) : null,
            });
        }
        if (template.Configurable)
        {
            if (template.Summary && (root["summary"] is not JsonValue summary || !summary.TryGetValue<string>(out _))
                || template.Terms && root["terms"] is not JsonArray
                || !SectionShape(root["sections"], meetingSections, topicSections)) return null;
            if (!template.Topics && root["topics"] is JsonArray ignoredTopics && ignoredTopics.OfType<JsonObject>().Any(t =>
                t["sections"] is JsonObject columns && meetingSections.Any(s => columns.ContainsKey(s.Key)))) return null;
        }
        List<NoteItem> Items(JsonArray? entries, TemplateSection section)
        {
            var list = new List<NoteItem>();
            foreach (var x in entries ?? [])
            {
                // Plain strings are fine too: some models flatten simple lists.
                if (x is JsonValue)
                {
                    var plain = Str(x);
                    if (!template.Configurable && plain.Length > 0) list.Add(new NoteItem { Text = plain });
                    continue;
                }
                if (x is not JsonObject i) continue;
                var text = Str(i["text"]);
                var owner = !template.Configurable || section.Owner ? Str(i["owner"]) : "";
                var due = !template.Configurable || section.Due ? Str(i["due"]) : "";
                var evidence = LineNumbers(i["evidence"]);
                if (template.Configurable && section.Style == "todo" &&
                    (i["accepted"] is not JsonValue accepted || !accepted.TryGetValue<bool>(out var yes) || !yes)) continue;
                if (evidence.Count == 0 && template.Configurable && batch?.IsMerge != true)
                {
                    if (text.Length > 0 && batch != null) batch.Invalid++;
                    continue;
                }
                if (text.Length > 0)
                    list.Add(new NoteItem
                    {
                        Text = text, Owner = owner.Length == 0 || owner == "null" ? null : owner,
                        Due = due.Length == 0 || due == "null" ? null : due,
                        Support = evidence.Count, T = evidence.Count == 0 ? null : times[evidence[0] - 1],
                        EvidenceLines = evidence.Count > 0 ? evidence : null,
                    });
            }
            return list;
        }
        List<NoteSection> ReadSections(JsonObject? source, IEnumerable<TemplateSection> sections) => sections.Select(s => new NoteSection
        {
            Key = s.Key, Title = s.Title, Style = s.Style,
            Owner = template.Configurable ? s.Owner : null, Due = template.Configurable ? s.Due : null,
            Items = Items(source?[s.Key] as JsonArray, s),
        }).Where(s => !template.Configurable || s.Items.Count > 0).ToList();

        n.Sections = template.Configurable ? ReadSections(root["sections"] as JsonObject, meetingSections) : ReadSections(root, template.Sections);
        if (!FinishTopics(n, template, times, batch, strictTodoPlacements))
        {
            discussionIssue = new("ambiguous_todo_placement", "the same task has incompatible placements");
            return null;
        }
        foreach (var x in template.Terms || !template.Configurable ? root["terms"] as JsonArray ?? [] : [])
        {
            if (x is not JsonObject t) continue;
            var name = Str(t["name"]);
            if (name.Length == 0) continue;
            var heard = (t["heard"] as JsonArray ?? []).Select(Str).Where(h => h.Length > 0 && h != name).ToList();
            n.Terms.Add(new NoteTerm { Name = name, Note = Str(t["note"]), Heard = heard });
        }
        // The model keeps every term it ever had: bound the glossary, keeping the misheard ones.
        if (n.Terms.Count > 20) n.Terms = NoteTerm.Ordered(n.Terms).Take(20).ToList();
        return !n.IsEmpty || template.Topics || allowEmptyPart && template.Configurable ? n : null;
    }

    // Normalization combines points and column items in place. Never mutate a cached child
    // or import older meeting-wide actions when recovering a rejected merge.
    internal static void RestoreTimeline(MeetingNotes result, IEnumerable<NoteTopic> children,
        NoteTemplate template, IReadOnlyList<double> times)
    {
        var copy = JsonSerializer.SerializeToUtf8Bytes(children.ToArray());
        result.Topics = JsonSerializer.Deserialize<List<NoteTopic>>(copy)!;
        // Keep topic/meeting columns separate until the batch validator checks action identities.
        FinishTopics(result, template, times, new BatchEvidence(null) { IsMerge = false }, strictTodoPlacements: false);
    }

    private static bool FinishTopics(MeetingNotes n, NoteTemplate template, IReadOnlyList<double> times,
        BatchEvidence? batch, bool strictTodoPlacements)
    {
        if (!NormalizeTopics(n, template.TopicSections(), times, template.Configurable, batch, strictTodoPlacements)) return false;
        n.Conclusions = n.AllParts().Where(s => template.Configurable ? s.Style == "check" : s.Key == "conclusions")
            .SelectMany(s => s.Items).ToList();
        n.Todos = template.Configurable ? n.AllParts().Where(TodoCenter.IsTodoSection).SelectMany(s => s.Items).ToList()
            : n.Sections!.FirstOrDefault(s => s.Key == "todos")?.Items ?? [];
        return true;
    }

    /// Legacy columns can echo an item without evidence. Topic points always use their verified line times.
    public static void CarryTimes(MeetingNotes old, MeetingNotes next)
    {
        if (next.TemplateLayout != null && next.AllParts().Any(p => p.Owner != null)) return;
        var items = new Dictionary<string, double>();
        foreach (var i in old.Parts().Where(s => s.Owner == null).SelectMany(s => s.Items))
            if (i.T is { } t && !items.ContainsKey(i.Text)) items[i.Text] = t;
        foreach (var i in next.Parts().Where(s => s.Owner == null).SelectMany(s => s.Items))
            if (items.TryGetValue(i.Text, out var t)) i.T = i.T is { } x ? Math.Min(x, t) : t;
    }
}

/// Keeps the live session's notes up to date: every ~45 s with new speech, one AI call sends the
/// current notes plus the new lines and gets the whole updated notes back as JSON. A failed or odd
/// reply never replaces good notes. UI-free; the notes window listens to `Changed`.
public sealed class NotesEngine
{
    public enum State { Idle, Updating, NoKey, InvalidKey, RateLimited, Failed }

    /// With no token limit a long reply takes longer to write: DeepSeek took 15 s for 3300 tokens.
    private static readonly TimeSpan NotesTimeout = TimeSpan.FromSeconds(180);

    private string? batchCacheKey;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, NotesBatch.CachedReply> batchCache = new();

    public MeetingNotes Notes { get; private set; } = new();
    public State Status { get; private set; } = State.Idle;
    public string? ShownId { get; private set; }
    public string? GeneratingId { get; private set; }
    /// Session id of the most recent failed notes generation, cleared once another generation starts or succeeds.
    public string? LastFailedId { get; private set; }
    /// Human-readable error description for the most recent failure (never contains secrets or transcript text).
    public string? LastError { get; private set; }
    public event Action? Changed;
    public Func<string, Task>? OnFinalNotes { get; set; }

    /// The language notes are written in (English name).
    public Func<string> Language = () => "Simplified Chinese";
    /// The user's glossary: notes use its spellings.
    public Glossary? Terms { get; set; }
    public Func<bool> UseGlossary { get; set; } = () => true;
    public Func<Session, string?> GlossaryProject { get; set; } = _ => null;

    /// The template a meeting's notes follow: the one picked for it, else the default.
    public Func<Session, NoteTemplate> Template = _ => NoteTemplates.BuiltIn[0];
    /// Speaker display mode for a meeting; when NumberOnly, names are kept out of AI notes prompts too.
    public Func<Session, SpeakerDisplayMode> SpeakerDisplay = s => s.SpeakerDisplay ?? SpeakerDisplayMode.Name;

    /// 开会时实时整理纪要: off, nothing goes to the AI while the meeting runs (the notes come once at
    /// the end, or when asked for).
    public Func<bool> Live = () => true;

    private readonly AiClient ai;
    private readonly SessionStore store;
    private readonly object stateGate = new();
    private string? sessionId;
    private Timer? timer;
    private int inFlight;
    private string? pendingFinal;
    private TaskCompletionSource? idleTcs;
    private DateTime lastAttempt = DateTime.MinValue;
    /// Live updates failed in a row (reset by one that works).
    private int failures;
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(45);

    public bool IsBusy
    {
        get { lock (stateGate) return inFlight == 1 || pendingFinal != null; }
    }

    /// Waits until all active and queued notes updates complete.
    public async Task WaitIdleAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        while (true)
        {
            Task? waitTask;
            lock (stateGate)
            {
                waitTask = idleTcs?.Task;
            }
            if (waitTask == null) return;
            await waitTask.WaitAsync(ct);
        }
    }

    public NotesEngine(AiClient ai, SessionStore store)
    {
        this.ai = ai;
        this.store = store;
        store.TodoCenterChanged += () =>
        {
            if (ShownId is not { } id || store.Get(id)?.Notes is not { } saved || ReferenceEquals(Notes, saved)) return;
            Notes = saved;
            Changed?.Invoke();
        };
    }

    /// Names for the translation glossary: "江充 (heard as 江松, 江冲)".
    public IReadOnlyList<string> Glossary => GlossaryFrom(Notes);

    public static IReadOnlyList<string> GlossaryFrom(MeetingNotes? notes) => (notes?.Terms ?? []).Take(30)
        .Select(t => t.Heard.Count == 0 ? $"{t.Name} ({t.Note})" : $"{t.Name} ({t.Note}; misheard as {string.Join(", ", t.Heard)})").ToList();

    public void Begin(string id)
    {
        sessionId = id;
        ShownId = id;
        Notes = store.Get(id)?.Notes ?? new MeetingNotes();
        Status = ai.HasKey ? State.Idle : State.NoKey;
        lastAttempt = DateTime.Now;
        failures = 0;
        timer?.Dispose();
        timer = new Timer(_ => Tick(), null, 5000, 5000);
        Changed?.Invoke();
    }

    public void Finish(bool generate = true)
    {
        timer?.Dispose();
        timer = null;
        var id = sessionId;
        sessionId = null;
        if (generate && id != null) _ = Update(id, final: true);
    }

    internal void Abort(string id)
    {
        if (sessionId != id) return;
        timer?.Dispose();
        timer = null;
        sessionId = null;
        if (ShownId == id)
        {
            ShownId = null;
            Notes = new MeetingNotes();
        }
    }

    public void Show(string id)
    {
        ShownId = id;
        Notes = store.Get(id)?.Notes ?? new MeetingNotes();
        Changed?.Invoke();
    }

    public void Generate(string id)
    {
        // A manual click should always retry even if an earlier outage/exhausted balance cached KeyState.Invalid.
        if (ai.HasKey && ai.State == AiClient.KeyState.Invalid)
            ai.Refresh();
        _ = Update(id, final: true);
    }

    public void UpdateNow()
    {
        if (sessionId is { } id) _ = Update(id, final: false);
    }

    private void Tick()
    {
        if (Status is State.NoKey or State.InvalidKey && ai.Usable) Status = State.Idle;
        if (Status == State.Idle && !ai.HasKey) { Status = State.NoKey; Changed?.Invoke(); }
        var id = sessionId;
        if (id == null || IsBusy || !Live()) return;
        var s = store.Get(id);
        if (s == null || s.Lines.Count <= (s.Notes?.Covered ?? 0)) return;
        // First notes as soon as there is something to say, then every 45 s. After failures (a slow
        // or overloaded service timing out) wait longer each time, up to 5 minutes, so the service
        // isn't kept busy with requests that will time out too.
        var backoff = failures == 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(Math.Min(300, Interval.TotalSeconds * Math.Pow(2, failures - 1)));
        var due = (s.Notes is not { IsEmpty: false } ? s.Lines.Count >= 3 || DateTime.Now - lastAttempt > TimeSpan.FromSeconds(20)
                                 : DateTime.Now - lastAttempt >= Interval)
                  && DateTime.Now - lastAttempt >= backoff;
        if (due) _ = Update(id, final: false);
    }

    public Task Update(string id, bool final)
    {
        if (final && store.IsTranscriptEndingPending(id)) return Task.CompletedTask;
        var queuedWhileBusy = false;
        lock (stateGate)
        {
            if (inFlight == 1)
            {
                // Never drop the end-of-meeting pass: queue it.
                if (!final) return Task.CompletedTask;
                pendingFinal = id;
                GeneratingId = id;
                queuedWhileBusy = true;
            }
            else
            {
                inFlight = 1;
                idleTcs ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
        if (queuedWhileBusy)
        {
            Changed?.Invoke();
            return Task.CompletedTask;
        }
        return RunUpdateAsync(id, final);
    }

    private async Task RunUpdateAsync(string id, bool final)
    {
        try
        {
            // A queued request can reach this point after end-of-meeting retranscription has started.
            if (final && store.IsTranscriptEndingPending(id)) return;
            var session = store.Snapshot(id);
            if (session == null || session.Lines.Count == 0)
            {
                if (final)
                {
                    Status = State.Failed;
                    LastFailedId = id;
                    LastError = HuiYi.Localization.L.T("这场会议还没有对话内容");
                }
                return;
            }
            if (!ai.HasKey)
            {
                Status = State.NoKey;
                if (final)
                {
                    LastFailedId = id;
                    LastError = HuiYi.Localization.L.T("在「设置 › AI 服务」里接入一个大模型后可以生成纪要。");
                }
                return;
            }
            lastAttempt = DateTime.Now;
            Status = State.Updating;
            if (final)
            {
                GeneratingId = id;
                if (LastFailedId == id) { LastFailedId = null; LastError = null; }
            }
            Changed?.Invoke();

            var lines = session.Lines;
            var template = Template(session).Clone();
            var templateInput = JsonSerializer.Serialize(template, Json.Options);
            var lang = Language();
            var displayMode = SpeakerDisplay(session);
            // When a meeting is set to anonymous (NumberOnly), keep speaker names out of the AI notes prompt too.
            var names = displayMode == SpeakerDisplayMode.NumberOnly
                ? new Dictionary<int, string>()
                : SpeakerLabels.Names(new Session { Lines = lines, VoiceNames = session.VoiceNames, VoiceGuesses = session.VoiceGuesses });
            // Apply only explicit, unambiguous corrections to a detached copy shared with cleanup.
            var glossaryEnabled = UseGlossary();
            var glossarySource = Terms;
            var project = glossaryEnabled ? GlossaryProject(session) : null;
            var glossaryInput = SessionStore.PrepareDraftGlossary(lines, glossaryEnabled
                ? glossarySource?.ActiveTerms(template.Id, project) ?? [] : []);
            var promptLines = glossaryInput.Lines;
            var glossaryInputStamp = glossaryInput.Stamp;
            var stamps = NotesInput.LineStamps(promptLines, names);
            static string Fingerprint(IEnumerable<TranscriptLine> source) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                JsonSerializer.SerializeToUtf8Bytes(source.Select(l => new { l.Id, l.Src, l.T, l.Speaker, l.Voice, l.Starred }))));
            var fingerprint = Fingerprint(promptLines);
            var saved = session.Notes;
            var fits = saved is { IsEmpty: false } && (saved.TemplateId ?? NoteTemplates.DefaultId) == template.Id
                && NotesPrompt.FitsTemplate(saved, template);
            var samePrefix = fits && saved!.InputLineStamps is { } prior && saved.Covered == prior.Count
                && prior.Count <= stamps.Count && prior.SequenceEqual(stamps.Take(prior.Count));
            // 0.8.9 fingerprints did not include names, so only reuse them without named speakers.
            var legacyVerified = fits && saved!.InputLineStamps == null && saved.TranscriptFingerprint != null
                && saved.Covered >= 1 && saved.Covered <= lines.Count && names.Count == 0
                && saved.TranscriptFingerprint == (saved.Covered == lines.Count ? fingerprint : Fingerprint(promptLines.Take(saved.Covered)));
            var previous = legacyVerified ? saved! : fits ? NotesInput.VerifiedDiscussion(saved!, stamps, promptLines, final) : new MeetingNotes();
            var based = !final && fits && !session.NotesAreStale
                && (samePrefix || legacyVerified || saved!.InputLineStamps == null && saved.Topics.Count == 0 && displayMode != SpeakerDisplayMode.NumberOnly)
                ? saved! : new MeetingNotes();
            if (template.Topics && based.Topics.Any(t => t.Summary.Length == 0 || t.FirstLine == null)) based = new MeetingNotes();
            var from = Math.Min(based.Covered, lines.Count);
            Log.Debug($"notes: start final={final} lines={lines.Count} covered={saved?.Covered ?? 0} prior_topics={previous.Topics.Count}");
            var started = DateTime.Now;
            // Avoid constructing an unbounded live prompt from accumulated notes or transcript.
            var estimate = promptLines.Skip(Math.Max(0, from - 2)).Sum(l => (long)l.Src.Length + 100)
                + (final || based.IsEmpty ? 0 : NotesPrompt.Context(based, template).Length);
            var glossary = glossaryInput.Hints.Count == 0 ? ""
                : "\n\nThese glossary spellings are already written in the transcript below. Preserve them when citing the term. Never substitute terms based on sound: " + string.Join("; ", glossaryInput.Hints);
            var userNotesParts = new List<string>();
            if (!string.IsNullOrWhiteSpace(session.UserNotes))
                userNotesParts.Add(session.UserNotes.Trim());
            if (session.Snapshots is { Count: > 0 })
            {
                var described = session.Snapshots
                    .Where(x => !string.IsNullOrWhiteSpace(x.Caption))
                    .OrderBy(x => x.T)
                    .Select(x => $"[{TranscriptExport.Clock(x.T)} 画面截图] {x.Caption!.Trim()}")
                    .ToList();
                if (described.Count > 0)
                    userNotesParts.Add("会议截图要点（多模态识图）：\n" + string.Join("\n", described));
            }
            var mergedUserNotes = userNotesParts.Count > 0 ? string.Join("\n\n", userNotesParts) : null;
            var userNotesExtra = mergedUserNotes == null ? ""
                : $"\n\nUser's own scratchpad notes (HIGH PRIORITY — preserve and integrate these points, questions, and follow-ups while staying grounded in the transcript):\n{mergedUserNotes}";
            var prompt = estimate <= NotesBatch.MaxPromptChars
                ? NotesPrompt.Build(based, promptLines, from, lang, final, names, template, session.StartedAt, userNotes: mergedUserNotes) + glossary : null;
            if (final && store.IsTranscriptEndingPending(id)) { Status = State.Idle; return; }
            MeetingNotes? next = null;
            var batched = prompt == null || prompt.Length > NotesBatch.MaxPromptChars;
            if (batched)
            {
                var currentKey = JsonSerializer.Serialize(new { id, templateInput, lang, Provider = ai.Current?.Id, Model = ai.Current?.Model, stamps, glossary, userNotesExtra });
                if (batchCacheKey != currentKey)
                {
                    if (!batchCache.IsEmpty) Log.Debug($"notes: cache invalidated entries={batchCache.Count} reason=input_or_settings_changed");
                    batchCache.Clear();
                    batchCacheKey = currentKey;
                }
                next = await NotesBatch.Generate(promptLines, lang, names, template, session.StartedAt,
                    // No token limit: notes are used however long they come. A limit cut long replies off
                    // mid-JSON, and a cut-off reply is no notes at all (issue #4).
                    p => ai.Chat(p + glossary + userNotesExtra, $"Update the notes. Write them in {lang}. Keep the entire JSON under 4500 characters.",
                        AiClient.Priority.Notes, json: true, maxTokens: null, timeout: NotesTimeout),
                    finalChat: p => ai.Chat(p + glossary + userNotesExtra, $"Update the notes. Write them in {lang}.",
                        AiClient.Priority.Notes, json: true, maxTokens: null, timeout: NotesTimeout), previous: previous, cache: batchCache);
                batchCache.Clear();
                batchCacheKey = null;
            }
            else
            {
                var times = lines.Select(l => l.T).ToList();
                var retryHint = "";
                for (var attempt = 1; attempt <= (final ? 2 : 1); attempt++)
                {
                    var raw = await ai.Chat(prompt + retryHint, $"Update the notes. Write them in {lang}.", AiClient.Priority.Notes,
                        json: true, maxTokens: null, timeout: NotesTimeout);
                    var parsed = NotesPrompt.Parse(raw, times, template, out NotesPrompt.DiscussionIssue? parseIssue, strictTodoPlacements: true);
                    var keepIssue = parsed == null ? null : NotesPrompt.CheckDiscussion(previous.Topics, parsed, previous.Covered, template.Configurable);
                    if ((parseIssue ?? keepIssue) is { } issue)
                    {
                        retryHint = NotesPrompt.DiscussionRetry(template.Configurable) + (issue.RetryHint ?? "");
                        if (final && previous.Topics.Count > 0)
                            retryHint += "Earlier verified discussion (JSON):\n" + NotesPrompt.DiscussionContext(previous.Topics) + "\n";
                        Log.Debug($"notes: single reply not used ({raw.Length} chars, {issue.Code} ({issue.Detail}), attempt {attempt})");
                        continue;
                    }
                    if (parsed == null) break;
                    if (!glossaryInput.NotesPreserveReviewedTerms(parsed, mergedUserNotes))
                    {
                        retryHint = "\nUse the spellings and numbers in the provided transcript; do not guess replacements.";
                        Log.Debug("notes: glossary wording was not supported by the input");
                        continue;
                    }
                    if (NotesPrompt.Written(parsed, lang)) { next = parsed; break; }
                    Log.Debug($"notes: reply not in {lang} (attempt {attempt}), dropped");
                }
            }
            if (next == null || next.IsEmpty && saved is { IsEmpty: false }
                || batched && !glossaryInput.NotesPreserveReviewedTerms(next, mergedUserNotes))
            {
                Log.Debug("notes: no usable reply, kept the previous notes");
                Status = State.Failed;
                if (final)
                {
                    LastFailedId = id;
                    LastError = HuiYi.Localization.L.T("AI 返回内容未能解析为有效纪要，请重试或切换模型");
                }
                if (!final) failures++;
                return;
            }
            if (!final) failures = 0;
            NotesPrompt.CarryTimes(based, next);
            if (next.Title == null && samePrefix && (!final || lines.Count == saved!.Covered)) next.Title = saved?.Title;
            next.InputLineStamps = stamps;
            next.TranscriptFingerprint = fingerprint;
            next.Covered = lines.Count;
            next.UpdatedAt = DateTime.UtcNow;
            next.Final = final;
            bool WithSelectedInput(Func<Func<Session, bool>, bool> use)
            {
                bool StillSelected(Session current) => displayMode == SpeakerDisplay(current) && lang == Language()
                    && templateInput == JsonSerializer.Serialize(Template(current), Json.Options)
                    && UseGlossary() == glossaryEnabled && ReferenceEquals(Terms, glossarySource)
                    && (!glossaryEnabled || GlossaryProject(current) == project);
                if (!glossaryEnabled || glossarySource == null) return use(StillSelected);
                // Corrections also acquire glossary before store. Keep the actual prompt input
                // stable through the commit; an unrelated library edit does not invalidate it.
                return glossarySource.WithCorrectionTerms(new(new(template.Id, project), glossaryEnabled), terms =>
                    SessionStore.PrepareDraftGlossary(lines, terms).Stamp == glossaryInputStamp && use(StillSelected));
            }
            Action? publish = null;
            if (!WithSelectedInput(check => store.TrySetGeneratedNotes(session, next, check, out publish)))
            {
                Log.Debug($"notes: discarded stale result final={final} input_lines={lines.Count} current_lines={store.Get(id)?.Lines.Count ?? 0}");
                Status = final ? State.Failed : State.Idle;
                if (final)
                {
                    LastFailedId = id;
                    LastError = HuiYi.Localization.L.T("纪要生成期间输入已变更，请重新整理。");
                }
                return;
            }
            publish?.Invoke();
            if (id == ShownId) Notes = store.Get(id)?.Notes ?? next;
            if (final && !next.IsEmpty && OnFinalNotes is { } onFinalNotes && WithSelectedInput(check => store.IsCurrentFinalNotesInput(session, check)))
            {
                try { await onFinalNotes(id); }
                catch (Exception e) { Log.Debug($"notes: post-save work failed ({e.GetType().Name})"); }
            }
            Status = State.Idle;
            if (LastFailedId == id) { LastFailedId = null; LastError = null; }
            Log.Debug($"notes: {(final ? "final" : "live")} update {lines.Count - from} new lines → {next.Topics.Count} topics in {(int)(DateTime.Now - started).TotalSeconds} s");
        }
        catch (AiException e)
        {
            Status = e.Failure switch
            {
                AiFailure.InvalidKey => State.InvalidKey,
                AiFailure.RateLimited => State.RateLimited,
                AiFailure.NoKey => State.NoKey,
                _ => State.Failed,
            };
            if (final)
            {
                LastFailedId = id;
                LastError = FormatNotesError(e);
            }
            if (!final) failures++;
            Log.Debug($"notes: update failed {e.Failure}" + (final ? "" : $" ({failures} in a row)"));
        }
        catch (Exception e)
        {
            Status = State.Failed;
            if (final)
            {
                LastFailedId = id;
                LastError = HuiYi.Localization.L.T(e is IOException or UnauthorizedAccessException
                    ? "纪要未能保存，请检查磁盘空间和文件权限后重试。" : "生成纪要时发生异常，请重试");
            }
            if (!final) failures++;
            Log.Debug($"notes: update failed {e.GetType().Name}");
        }
        finally
        {
            TaskCompletionSource? completedTcs = null;
            string? nextId = null;
            lock (stateGate)
            {
                if (final && GeneratingId == id) GeneratingId = null;
                if (pendingFinal is { } queued)
                {
                    pendingFinal = null;
                    nextId = queued;
                    GeneratingId = queued;
                    // Keep inFlight = 1 and idleTcs active across the handoff so WaitIdleAsync never sees an idle gap.
                }
                else
                {
                    inFlight = 0;
                    completedTcs = idleTcs;
                    idleTcs = null;
                }
            }
            try
            {
                Changed?.Invoke();
            }
            finally
            {
                if (nextId != null) _ = RunUpdateAsync(nextId, final: true);
                else completedTcs?.TrySetResult();
            }
        }
    }

    private static string FormatNotesError(AiException e) => e.Failure switch
    {
        AiFailure.NoKey => HuiYi.Localization.L.T("在「设置 › AI 服务」里接入一个大模型后可以生成纪要。"),
        AiFailure.InvalidKey => HuiYi.Localization.L.T("AI 服务的 API Key 无效或余额不足，请在「设置 › AI 服务」检查"),
        AiFailure.Forbidden => AiClient.FormatForbiddenError(e.Detail),
        AiFailure.RateLimited => HuiYi.Localization.L.T("请求太多，稍后再试"),
        AiFailure.Timeout => HuiYi.Localization.L.T("AI 生成纪要超时，请检查网络或切换模型后重试"),
        AiFailure.Network => HuiYi.Localization.L.T("无法连接 AI 服务，请检查网络或代理设置"),
        AiFailure.Http => HuiYi.Localization.L.F("AI 服务返回错误（{0}），请检查模型配置或额度", e.Message),
        AiFailure.Parse when e.Detail?.EndsWith(":items", StringComparison.Ordinal) == true =>
            HuiYi.Localization.L.T("合并时有条目缺失，或负责人、期限、原文依据不一致，请重试。"),
        AiFailure.Parse when e.Detail?.EndsWith(":discussion", StringComparison.Ordinal) == true =>
            HuiYi.Localization.L.T("议题讨论或原文依据不完整，请重试。"),
        AiFailure.Parse when e.Detail?.EndsWith(":evidence", StringComparison.Ordinal) == true =>
            HuiYi.Localization.L.T("纪要引用了不属于当前内容的逐字稿行，请重试。"),
        _ => HuiYi.Localization.L.T("AI 返回内容未能解析为有效纪要，请重试或切换模型"),
    };
}
