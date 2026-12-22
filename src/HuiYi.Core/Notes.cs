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
public static class NotesPrompt
{
    internal const int MaxTopicPoints = 4;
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

    private static void AppendConfigurableRules(StringBuilder p, NoteTemplate template, string language)
    {
        var topic = template.TopicSections();
        var meeting = template.MeetingSections();
        static string Columns(IEnumerable<TemplateSection> sections) => string.Join(", ", sections.Select(s =>
            $"{JsonSerializer.Serialize(s.Key)}: [{{\"text\": \"short item\", \"evidence\": [\"L7\"]" +
            (s.Owner ? ", \"owner\": null" : "") + (s.Due ? ", \"due\": null" : "") +
            (s.Style == "todo" ? ", \"accepted\": true" : "") + "}]"));
        var shape = new List<string> { "\"title\": \"short meeting title\"" };
        if (template.Summary) shape.Add("\"summary\": \"at most 3 short sentences for the whole meeting\"");
        if (template.Topics)
        {
            shape.Add("\"topics\": [{\"title\": \"short topic title\", \"id\": \"L3\", \"evidence\": [\"L3\"]" + DiscussionShape +
                (topic.Count == 0 ? "" : $", \"sections\": {{{Columns(topic)}}}") + "}]");
        }
        if (meeting.Count > 0) shape.Add($"\"sections\": {{{Columns(meeting)}}}");
        if (template.Terms) shape.Add("\"terms\": [{\"name\": \"correct spelling\", \"note\": \"who or what\", \"heard\": [\"misheard form\"]}]");
        p.Append("\n\nReturn the full notes as one JSON object. Use only this shape:\n{\n " + string.Join(",\n ", shape) + "\n}\n");
        if (!string.IsNullOrWhiteSpace(template.Focus)) p.Append($"- Focus: {template.Focus}\n");
        if (template.Topics) AppendDiscussionRules(p, configurable: true);
        else p.Append("- Do not output topics.\n");
        if (topic.Count > 0) p.Append("- Fill these columns only in topics[].sections, once per relevant topic:\n");
        AppendColumns(topic);
        if (meeting.Count > 0) p.Append("- Fill these columns only in the root sections, once for the whole meeting after the timeline:\n");
        AppendColumns(meeting);
        void AppendColumns(IEnumerable<TemplateSection> sections)
        {
            foreach (var section in sections)
                p.Append($"  - {section.Key} ({section.Title}): {section.Instruction}. Omit the column if it has no supported items.\n");
        }
        if (template.Sections.Any(s => s.Style == "todo"))
            p.Append("- For to-do columns, include only specific actions someone explicitly accepted. Set accepted to true only when the cited transcript lines establish acceptance. An unassigned request, suggestion or proposed action is not a task. Include each action only once across topic and meeting-wide columns.\n");
        if (template.Sections.Any(s => s.Owner)) p.Append("- owner: use only the name or label of the actual assignee stated or clearly identified in the transcript; otherwise null. Never guess.\n");
        if (template.Sections.Any(s => s.Due)) p.Append("- due: use the stated deadline, retaining relative wording if there is no explicit calendar date; use null if none is stated. Never invent a date.\n");
        p.Append("- Keep previously cited items in their original columns unless new evidence corrects them. Cite original L line ids for each topic and each item. Do not turn suggestions into decisions, invent dates or names, or add unsupported facts.\n");
        if (template.Terms) p.Append("- terms: once for the whole meeting; prioritize misheard names, then unfamiliar names and terminology. At most 10 entries.\n");
        p.Append($"- Write in {language}; keep term names in the transcript's spelling. Use [] for an empty topic or term list, and {{}} for an empty sections object. No markdown or text outside the JSON.");
    }

    private static string[] Evidence(List<int>? ids) => ids?.Select(id => $"L{id}").ToArray() ?? [];

    private static JsonObject TopicContext(NoteTopic topic, Func<NoteTopic, int, string>? pointSource) => new()
    {
        ["title"] = topic.Title,
        ["id"] = topic.FirstLine is { } id ? $"L{id}" : null,
        ["evidence"] = JsonSerializer.SerializeToNode(Evidence(topic.EvidenceLines), Json.Options),
        ["summary"] = topic.Summary,
        ["points"] = new JsonArray(topic.Points.Select((text, i) =>
        {
            var point = new JsonObject { ["text"] = text,
                ["evidence"] = JsonSerializer.SerializeToNode(Evidence(topic.PointEvidenceLines?.ElementAtOrDefault(i)), Json.Options) };
            if (pointSource != null) point["source"] = pointSource(topic, i);
            return point;
        }).ToArray()),
    };

    internal static string DiscussionContext(IEnumerable<NoteTopic> topics, Func<NoteTopic, int, string>? pointSource = null) => new JsonObject
    {
        ["topics"] = new JsonArray(topics.Select(topic => TopicContext(topic, pointSource)).ToArray()),
    }.ToJsonString(Json.Options);

    internal static string Context(MeetingNotes notes, NoteTemplate template, Func<NoteTopic, int, string>? pointSource = null)
    {
        var topic = template.TopicSections();
        var meeting = template.MeetingSections();
        JsonObject Sections(IEnumerable<NoteSection> parts, IEnumerable<TemplateSection> columns)
        {
            var selected = new JsonObject();
            foreach (var s in columns)
            {
                if (parts.FirstOrDefault(x => x.Key == s.Key && x.Style == s.Style) is not { } part) continue;
                selected[s.Key] = JsonSerializer.SerializeToNode(part.Items.Select(i => new
                {
                    text = i.Text, evidence = Evidence(i.EvidenceLines), owner = s.Owner ? i.Owner : null,
                    due = s.Due ? i.Due : null, accepted = s.Style == "todo" ? true : (bool?)null,
                }), Json.Options);
            }
            return selected;
        }
        var current = new JsonObject { ["title"] = notes.Title };
        if (!template.Configurable || template.Summary) current["summary"] = notes.Summary;
        if (template.Topics)
            current["topics"] = new JsonArray(notes.Topics.Select(t =>
            {
                var node = TopicContext(t, pointSource);
                if (!template.Configurable) node["start"] = t.Start;
                if (topic.Count > 0) node["sections"] = Sections(t.Sections ?? [], topic);
                return node;
            }).ToArray());
        if (template.Configurable && meeting.Count > 0) current["sections"] = Sections(notes.Parts(), meeting);
        else if (!template.Configurable)
            foreach (var part in notes.Parts())
                current[part.Key] = JsonSerializer.SerializeToNode(part.Items.Select(i => new
                {
                    text = i.Text, owner = i.Owner, due = i.Due, evidence = Evidence(i.EvidenceLines),
                }), Json.Options);
        if (template.Terms) current["terms"] = JsonSerializer.SerializeToNode(notes.Terms, Json.Options);
        return current.ToJsonString(Json.Options);
    }

    private static string? Layout(NoteTemplate template, List<TemplateSection> topic, List<TemplateSection> meeting) =>
        !template.Configurable && !template.Topics ? null : JsonSerializer.Serialize(new
        {
            template.Summary, template.Topics, template.Terms, template.Configurable,
            discussion = template.Topics,
            topic = topic.Select(s => s.Key), meeting = meeting.Select(s => s.Key),
        }, Json.Options);

    internal static bool FitsTemplate(MeetingNotes notes, NoteTemplate template)
    {
        var topic = template.TopicSections();
        var meeting = template.MeetingSections();
        static bool Fits(IEnumerable<NoteSection> parts, IEnumerable<TemplateSection> expected) => parts.All(p =>
            expected.Any(s => s.Key == p.Key && s.Title == p.Title && s.Style == p.Style && s.Owner == p.Owner && s.Due == p.Due));
        if (!template.Configurable && notes.TemplateLayout == null && notes.Topics.Count == 0) return true;
        var layoutMatches = notes.TemplateLayout == Layout(template, topic, meeting);
        if (!layoutMatches && template.Configurable && !template.Topics && notes.Topics.Count == 0)
        {
            // The earlier signature's fishbone option never affected a template with the timeline off.
            layoutMatches = notes.TemplateLayout == JsonSerializer.Serialize(new
            {
                template.Summary, template.Topics, Fishbone = false, template.Terms,
                topic = topic.Select(s => s.Key), meeting = meeting.Select(s => s.Key),
            }, Json.Options);
        }
        return layoutMatches && (!template.Configurable || Fits(notes.Parts(), meeting) && notes.Topics.All(t => Fits(t.Sections ?? [], topic)));
    }

    internal static string FactText(string? value) => value == null ? "" :
        string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();

    internal static (string Text, string Owner, string Due) ItemIdentity(NoteItem item) =>
        (FactText(item.Text), FactText(item.Owner), FactText(item.Due));

    // Format-only comparison: whitespace, case and an optional sentence-ending full stop.
    // Keep all wording, internal punctuation, question marks and ellipses significant.
    internal static string DiscussionFact(string text)
    {
        var literal = FactText(text);
        return literal.Length > 1 && (literal[^1] == '.' && literal[^2] != '.' || literal[^1] == '。' && literal[^2] != '。')
            ? literal[..^1].TrimEnd() : literal;
    }

    // A later fragment can start an issue before it knows the earlier id. Require its evidence,
    // not an identical title, to establish that it belongs to the earlier discussion.
    internal static bool SameTopic(NoteTopic source, NoteTopic result) => source.FirstLine == result.FirstLine
        || result.FirstLine < source.FirstLine && source.EvidenceLines!.All(result.EvidenceLines!.Contains);

    internal static bool KeepsDiscussion(IEnumerable<NoteTopic> previous, MeetingNotes result, int? previouslyCovered = null,
        bool configurable = false)
    {
        var sourcesByTopic = new Dictionary<NoteTopic, List<NoteTopic>>();
        foreach (var source in previous)
        {
            var candidates = result.Topics.Where(t => SameTopic(source, t)
                && source.EvidenceLines!.All(t.EvidenceLines!.Contains)).ToList();
            var candidate = candidates.FirstOrDefault(t => t.FirstLine == source.FirstLine) ?? candidates.FirstOrDefault();
            if (candidate == null) return false;
            if (!sourcesByTopic.TryGetValue(candidate, out var sources)) sourcesByTopic[candidate] = sources = [];
            sources.Add(source);
        }
        return sourcesByTopic.All(group => KeepsPoints(group.Value, group.Key, previouslyCovered, configurable));
    }

    internal static IEnumerable<(string Text, List<int> Evidence)> DistinctPoints(IEnumerable<NoteTopic> topics,
        Func<string, string>? fact = null) =>
        topics.SelectMany(t => t.Points.Select((text, i) => (Text: text, Evidence: t.PointEvidenceLines![i])))
            .GroupBy(p => fact == null ? FactText(p.Text) : fact(p.Text))
            .Select(same => (same.First().Text, same.SelectMany(p => p.Evidence).Distinct().Order().ToList()));

    private static bool KeepsPoints(IEnumerable<NoteTopic> sources, NoteTopic result, int? previouslyCovered, bool configurable)
    {
        string Fact(string text) => configurable ? DiscussionFact(text) : FactText(text);
        Dictionary<string, List<int>> ByFact(IEnumerable<NoteTopic> topics) => DistinctPoints(topics).GroupBy(p => Fact(p.Text))
            .ToDictionary(g => g.Key, g => g.SelectMany(p => p.Evidence).Distinct().Order().ToList());
        var known = ByFact(sources);
        var returned = ByFact([result]);
        var changed = returned.Where(p => !known.ContainsKey(p.Key)).ToList();
        // Only a distinct point with evidence from newly covered transcript lines can displace an
        // old point. A new citation for the same text does not consume an extra slot.
        var additions = previouslyCovered is { } covered ? changed.Count(p => p.Value.Exists(id => id > covered)) : 0;
        var needed = Math.Min(known.Count, MaxTopicPoints - additions);
        // A rewritten point may combine distinct facts supported by the same line. An unchanged
        // point only preserves its own fact, even when it shares citations with other points.
        var combinedEvidence = configurable ? new HashSet<int>() : changed.SelectMany(p => p.Value).ToHashSet();
        return known.Count(p => returned.TryGetValue(p.Key, out var ids) && p.Value.Any(ids.Contains)
            || p.Value.Any(combinedEvidence.Contains)) >= needed;
    }

    private static bool NormalizeTopics(MeetingNotes notes, IReadOnlyList<TemplateSection> topicSections, IReadOnlyList<double> times,
        bool configurable, BatchEvidence? batch, bool strictTodoPlacements)
    {
        // The first evidence line is the topic identity. Identical titles can describe separate issues.
        var ordered = notes.Topics.OrderBy(t => t.FirstLine).GroupBy(t => t.FirstLine);
        var topics = new List<NoteTopic>();
        foreach (var group in ordered)
        {
            var first = group.OrderBy(t => t.EvidenceLines![0]).First();
            first.EvidenceLines = group.SelectMany(t => t.EvidenceLines!).Distinct().Order().ToList();
            // Cap in reply order if the model overshoots, then display the chosen points in time order.
            var distinct = DistinctPoints(group, configurable ? DiscussionFact : null)
                .Select(p => (p.Text, p.Evidence, Time: p.Evidence.Count == 0 ? null : (double?)times[p.Evidence[0] - 1]));
            // A merge must check the citations of overflow points too, but only the first four can count as kept.
            var points = (batch is { TranscriptPart: null } ? distinct
                : distinct.Take(MaxTopicPoints).OrderBy(p => p.Time).ThenBy(p => p.Evidence[0])).ToList();
            first.Points = points.Select(p => p.Text).ToList();
            first.PointTimes = points.Count == 0 ? null : points.Select(p => p.Time).ToList();
            first.PointEvidenceLines = points.Count == 0 ? null : points.Select(p => p.Evidence).ToList();
            if (configurable)
            {
                var byKey = group.SelectMany(t => t.Sections!).ToLookup(s => s.Key);
                first.Sections = topicSections.Where(s => byKey.Contains(s.Key)).Select(s =>
                {
                    var columns = byKey[s.Key].ToList();
                    var column = columns[0];
                    column.Items = columns.SelectMany(c => c.Items).ToList();
                    return column;
                }).ToList();
            }
            topics.Add(first);
        }
        notes.Topics = topics;
        if (!configurable) return true;
        if (strictTodoPlacements)
        {
            var actions = notes.AllParts().Where(TodoCenter.IsTodoSection)
                .SelectMany(part => part.Items.Select(item => (Part: part, Item: item))).GroupBy(entry => ItemIdentity(entry.Item));
            foreach (var group in actions)
            {
                var placements = group.GroupBy(entry => entry.Part).ToList();
                if (placements.Count <= 1) continue;
                var shared = placements.Select(placement => placement.SelectMany(entry => entry.Item.EvidenceLines!).ToHashSet())
                    .Aggregate((a, b) => { a.IntersectWith(b); return a; });
                if (placements.Select(p => p.Key.Key).Distinct().Count() != 1 || shared.Count == 0) return false;
            }
        }
        var todos = new Dictionary<(string Text, string Owner, string Due), NoteItem>();
        foreach (var part in notes.AllParts())
        {
            var seen = (batch == null || strictTodoPlacements) && TodoCenter.IsTodoSection(part) ? todos : new Dictionary<(string Text, string Owner, string Due), NoteItem>();
            var items = new List<NoteItem>();
            foreach (var item in part.Items.OrderBy(i => i.T))
            {
                var key = ItemIdentity(item);
                if (seen.TryAdd(key, item)) items.Add(item);
                else
                {
                    var prior = seen[key];
                    prior.EvidenceLines = (prior.EvidenceLines ?? []).Union(item.EvidenceLines ?? []).Order().ToList();
                    prior.Support = prior.EvidenceLines.Count;
                    if (item.T is { } time && (prior.T == null || time < prior.T)) prior.T = time;
                }
            }
            part.Items = items.OrderBy(i => i.T).ToList();
        }
        notes.Sections!.RemoveAll(s => s.Items.Count == 0);
        foreach (var topic in notes.Topics) topic.Sections!.RemoveAll(s => s.Items.Count == 0);
        return true;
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
        Parse(raw, times, template ?? NoteTemplates.BuiltIn[0], out _, allowEmptyPart);

    internal sealed class BatchEvidence(IReadOnlySet<int>? transcriptPart,
        IReadOnlyDictionary<string, (NoteTopic Topic, int Point)>? pointSources = null)
    {
        internal IReadOnlySet<int>? TranscriptPart { get; } = transcriptPart;
        internal IReadOnlyDictionary<string, (NoteTopic Topic, int Point)>? PointSources { get; } = pointSources;
        internal Dictionary<int, HashSet<NoteTopic>> PointOrigins { get; } = [];
        internal bool IsMerge => TranscriptPart == null;
        internal int Invalid { get; set; }
    }

    internal static MeetingNotes? Parse(string raw, IReadOnlyList<double> times, NoteTemplate template,
        out bool incompleteDiscussion, bool allowEmptyPart = false, BatchEvidence? batch = null, bool strictTodoPlacements = false)
    {
        incompleteDiscussion = false;
        var a = raw.IndexOf('{');
        var b = raw.LastIndexOf('}');
        if (a < 0 || b <= a) return null;
        // A bracket out of place is put right here rather than asking again (issue #4).
        var root = JsonMend.Object(raw[a..(b + 1)], out var mended);
        if (root == null) return null;
        if (mended != null) Log.Debug($"notes: reply JSON mended ({mended}, {raw.Length} chars)");

        static string Str(JsonNode? v) => v is JsonValue jv && jv.TryGetValue<string>(out var s) ? s.Trim() : "";
        List<int> LineNumbers(JsonNode? v)
        {
            var set = new HashSet<int>();
            if (v is not JsonArray arr)
            {
                if (v != null && batch != null) batch.Invalid++;
                return [];
            }
            foreach (var x in arr)
            {
                var id = Str(x);
                if (template.Configurable && !id.StartsWith("L", StringComparison.OrdinalIgnoreCase))
                {
                    if (batch != null) batch.Invalid++;
                    continue;
                }
                var digits = template.Configurable ? id.AsSpan(1) : id.AsSpan(id.TakeWhile(c => !char.IsDigit(c)).Count());
                if (int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= 1 && n <= times.Count
                    && (batch?.TranscriptPart == null || batch.TranscriptPart.Contains(n))) set.Add(n);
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
            incompleteDiscussion = true;
            return null;
        }
        foreach (var tn in template.Topics ? root["topics"] as JsonArray ?? [] : [])
        {
            if (tn is not JsonObject t)
            {
                incompleteDiscussion = true;
                return null;
            }
            var tt = Str(t["title"]);
            var summary = Str(t["summary"]);
            if (tt.Length == 0 || summary.Length == 0 || t["points"] is not JsonArray entries)
            {
                incompleteDiscussion = true;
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
                var cited = LineNumbers(point["evidence"]);
                if (template.Configurable && point.TryGetPropertyValue("source", out var reference))
                {
                    if (batch?.PointSources == null || !batch.PointSources.TryGetValue(Str(reference), out var source))
                    {
                        incompleteDiscussion = true;
                        return null;
                    }
                    var original = source.Topic.Points[source.Point];
                    var originalEvidence = source.Topic.PointEvidenceLines![source.Point];
                    // A reference selects an existing point. It does not authorize a new factual
                    // claim or citations; even an echoed text must match without semantic guessing.
                    if (point.ContainsKey("text") && (text.Length == 0 || DiscussionFact(text) != DiscussionFact(original))
                        || cited.Any(id => !originalEvidence.Contains(id)))
                    {
                        incompleteDiscussion = true;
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
            var topicEvidence = LineNumbers(t["evidence"]);
            // Some old-style replies cite only the points; those lines can establish the topic too.
            if (!template.Configurable && topicEvidence.Count == 0)
                topicEvidence = pointEvidence.SelectMany(ids => ids).Distinct().Order().ToList();
            if (topicEvidence.Count == 0 || entries.Count > 0 && points.Count == 0)
            {
                incompleteDiscussion = true;
                return null;
            }
            var first = topicEvidence[0];
            // A return to an earlier discussion keeps its original id, but a leaf only knows its own lines.
            var id = Str(t["id"]);
            if (id.StartsWith("L", StringComparison.OrdinalIgnoreCase) && int.TryParse(id.AsSpan(1), NumberStyles.None,
                CultureInfo.InvariantCulture, out var origin) && origin >= 1 && origin <= first
                && (batch?.TranscriptPart == null || batch.TranscriptPart.Contains(origin))) first = origin;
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
        if (!NormalizeTopics(n, topicSections, times, template.Configurable, batch, strictTodoPlacements)) return null;
        n.Conclusions = n.AllParts().Where(s => template.Configurable ? s.Style == "check" : s.Key == "conclusions")
            .SelectMany(s => s.Items).ToList();
        n.Todos = template.Configurable ? n.AllParts().Where(TodoCenter.IsTodoSection).SelectMany(s => s.Items).ToList()
            : n.Sections.FirstOrDefault(s => s.Key == "todos")?.Items ?? [];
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
        // All selected sections have been validated. Empty batch fragments are legitimate; an
        // empty final/live response must not replace the previous notes.
        return !n.IsEmpty || allowEmptyPart && (template.Configurable || template.Topics && root["topics"] is JsonArray
            || root["summary"] is JsonValue value && value.TryGetValue<string>(out _)) ? n : null;
    }

    /// Legacy columns can echo an item without evidence. Topic points always use their verified line times.
    public static void CarryTimes(MeetingNotes old, MeetingNotes next)
    {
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
                if (final) { pendingFinal = id; GeneratingId = id; queuedWhileBusy = true; }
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
            var stamps = NotesInput.LineStamps(lines, names);
            var saved = session.Notes;
            var fits = saved is { IsEmpty: false } && (saved.TemplateId ?? NoteTemplates.DefaultId) == template.Id
                && NotesPrompt.FitsTemplate(saved, template);
            var samePrefix = fits && saved!.InputLineStamps is { } prior && saved.Covered == prior.Count
                && prior.Count <= stamps.Count && prior.SequenceEqual(stamps.Take(prior.Count));
            var previous = fits ? NotesInput.VerifiedDiscussion(saved!, stamps, lines, final) : new MeetingNotes();
            var based = !final && fits && session.LocalTranscript?.NotesStale != true
                && (samePrefix || saved!.InputLineStamps == null && saved.Topics.Count == 0 && displayMode != SpeakerDisplayMode.NumberOnly)
                ? saved! : new MeetingNotes();
            var from = Math.Min(based.Covered, lines.Count);
            var started = DateTime.Now;
            // Avoid constructing an unbounded live prompt from accumulated notes or transcript.
            var estimate = lines.Skip(Math.Max(0, from - 2)).Sum(l => (long)l.Src.Length + 100)
                + (final || based.IsEmpty ? 0 : NotesPrompt.Context(based, template).Length);
            // Capture exactly the effective hints sent, not an unrelated library revision.
            var glossaryEnabled = UseGlossary();
            var glossarySource = Terms;
            var transcriptText = string.Join("\n", lines.Select(l => l.Src));
            var mine = glossaryEnabled ? glossarySource?.ForNotes(transcriptText, template.Id, GlossaryProject(session)) ?? [] : [];
            var glossary = mine.Count == 0 ? ""
                : "\n\nThe user's glossary — always write these exactly so; a word that sounds like one of them is that word: " + string.Join("; ", mine);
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
                ? NotesPrompt.Build(based, lines, from, lang, final, names, template, session.StartedAt, userNotes: mergedUserNotes) + glossary : null;
            if (final && store.IsTranscriptEndingPending(id)) { Status = State.Idle; return; }
            MeetingNotes? next = null;
            if (prompt == null || prompt.Length > NotesBatch.MaxPromptChars)
            {
                next = await NotesBatch.Generate(lines, lang, names, template, session.StartedAt,
                    // No token limit: notes are used however long they come. A limit cut long replies off
                    // mid-JSON, and a cut-off reply is no notes at all (issue #4).
                    p => ai.Chat(p + glossary + userNotesExtra, $"Update the notes. Write them in {lang}. Keep the entire JSON under 4500 characters.",
                        AiClient.Priority.Notes, json: true, maxTokens: null, timeout: NotesTimeout),
                    finalChat: p => ai.Chat(p + glossary + userNotesExtra, $"Update the notes. Write them in {lang}.",
                        AiClient.Priority.Notes, json: true, maxTokens: null, timeout: NotesTimeout), previous: previous);
            }
            else
            {
                var times = lines.Select(l => l.T).ToList();
                var retryHint = "";
                for (var attempt = 1; attempt <= (final ? 2 : 1); attempt++)
                {
                    var raw = await ai.Chat(prompt + retryHint, $"Update the notes. Write them in {lang}.", AiClient.Priority.Notes,
                        json: true, maxTokens: null, timeout: NotesTimeout);
                    var parsed = NotesPrompt.Parse(raw, times, template, out var incompleteDiscussion, strictTodoPlacements: true);
                    if (parsed != null && !NotesPrompt.KeepsDiscussion(previous.Topics, parsed, previous.Covered, template.Configurable))
                        incompleteDiscussion = true;
                    if (incompleteDiscussion)
                    {
                        retryHint = NotesPrompt.DiscussionRetry(template.Configurable);
                        if (final && previous.Topics.Count > 0)
                            retryHint += "Earlier verified discussion (JSON):\n" + NotesPrompt.DiscussionContext(previous.Topics) + "\n";
                        Log.Debug($"notes: reply omitted topic discussion (attempt {attempt}), dropped");
                        continue;
                    }
                    if (parsed == null) break;
                    if (NotesPrompt.Written(parsed, lang)) { next = parsed; break; }
                    Log.Debug($"notes: reply not in {lang} (attempt {attempt}), dropped");
                }
            }
            if (next == null)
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
            next.Covered = lines.Count;
            next.UpdatedAt = DateTime.UtcNow;
            next.Final = final;
            bool WithSelectedInput(Func<Func<Session, bool>, bool> use)
            {
                var project = GlossaryProject(session);
                bool StillSelected(Session current) => displayMode == SpeakerDisplay(current) && lang == Language()
                    && templateInput == JsonSerializer.Serialize(Template(current), Json.Options)
                    && UseGlossary() == glossaryEnabled && ReferenceEquals(Terms, glossarySource)
                    && (!glossaryEnabled || GlossaryProject(current) == project);
                if (!glossaryEnabled || glossarySource == null) return use(StillSelected);
                // Corrections also acquire glossary before store. Recompute the hints outside the
                // store gate, then keep the glossary stable through the short commit validation.
                return glossarySource.WithCorrectionTerms(new(new(template.Id, project), glossaryEnabled), _ =>
                    mine.SequenceEqual(glossarySource.ForNotes(transcriptText, template.Id, project)) && use(StillSelected));
            }
            Action? publish = null;
            if (!WithSelectedInput(check => store.TrySetGeneratedNotes(session, next, check, out publish)))
            {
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
