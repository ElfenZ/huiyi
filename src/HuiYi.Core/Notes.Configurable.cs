using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HuiYi;

public static partial class NotesPrompt
{
    private static void AppendConfigurableRules(StringBuilder p, NoteTemplate template, string language, DateTime start)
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
            var timeline = topic.Count == 0
                ? ", \"summary\": \"one sentence\", \"points\": [{\"text\": \"key point\", \"evidence\": [\"L4\"]}]" : "";
            var fishbone = template.Fishbone
                ? ", \"fishbone\": null or {\"question\": \"the problem or question\", \"branches\": [{\"label\": \"2-6 words\", \"detail\": \"one short line\", \"evidence\": [\"L5\"]}]}" : "";
            shape.Add("\"topics\": [{\"title\": \"short topic title\", \"id\": \"L3\", \"evidence\": [\"L3\"]" + timeline + fishbone +
                (topic.Count == 0 ? "" : $", \"sections\": {{{Columns(topic)}}}") + "}]");
        }
        if (meeting.Count > 0) shape.Add($"\"sections\": {{{Columns(meeting)}}}");
        if (template.Terms) shape.Add("\"terms\": [{\"name\": \"correct spelling\", \"note\": \"who or what\", \"heard\": [\"misheard form\"]}]");
        p.Append("\n\nReturn the full notes as one JSON object. Use only this shape:\n{\n " + string.Join(",\n ", shape) + "\n}\n");
        if (!string.IsNullOrWhiteSpace(template.Focus)) p.Append($"- Focus: {template.Focus}\n");
        if (template.Topics)
        {
            p.Append("- Order topics by their first substantive discussion. Merge later returns to the same issue into its original topic. Use the first substantive L line as its id and keep that id on a return; same titles alone do not imply the same issue.\n");
            if (topic.Count == 0) p.Append("- Give each topic a one-sentence summary and at most 4 short, distinct key points.\n");
            if (template.Fishbone) p.Append("- Add a fishbone only to topics that discuss causes or factors (3-5 branches); otherwise null.\n");
        }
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
        if (template.Sections.Any(s => s.Due))
            p.Append($"- due: resolve stated deadlines against the meeting date {start:yyyy-MM-dd}. Keep any stated clock time. Use null if no deadline was stated; never invent one.\n");
        p.Append("- Keep previously cited items in their original columns unless new evidence corrects them. Cite original L line ids for each topic and each item. Do not turn suggestions into decisions, invent dates or names, or add unsupported facts.\n");
        if (template.Terms) p.Append("- terms: once for the whole meeting; prioritize misheard names, then unfamiliar names and terminology. At most 10 entries.\n");
        p.Append($"- Write in {language}; keep term names in the transcript's spelling. Use [] for an empty topic or term list, and {{}} for an empty sections object. No markdown or text outside the JSON.");
    }

    internal static string ConfigurableContext(MeetingNotes notes, NoteTemplate template, IReadOnlyList<TranscriptLine> lines)
    {
        Dictionary<double, int>? byTime = null;
        string[] Evidence(List<int>? ids, double? time)
        {
            if (ids != null) return ids.Select(id => $"L{id}").ToArray();
            if (time is not { } t) return [];
            if (byTime == null)
            {
                byTime = [];
                for (var i = 0; i < lines.Count; i++) byTime.TryAdd(lines[i].T, i + 1);
            }
            return byTime.TryGetValue(t, out var id) ? [$"L{id}"] : [];
        }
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
                    text = i.Text, evidence = Evidence(i.EvidenceLines, i.T), owner = s.Owner ? i.Owner : null,
                    due = s.Due ? i.Due : null, accepted = s.Style == "todo" ? true : (bool?)null,
                }), Json.Options);
            }
            return selected;
        }
        var current = new JsonObject { ["title"] = notes.Title };
        if (template.Summary) current["summary"] = notes.Summary;
        if (template.Topics)
            current["topics"] = new JsonArray(notes.Topics.Select(t =>
            {
                var evidence = Evidence(t.EvidenceLines, t.Start);
                var node = new JsonObject
                {
                    ["title"] = t.Title,
                    ["id"] = t.FirstLine is { } id ? $"L{id}" : evidence.FirstOrDefault(),
                    ["evidence"] = JsonSerializer.SerializeToNode(evidence, Json.Options),
                };
                if (topic.Count > 0) node["sections"] = Sections(t.Sections ?? [], topic);
                else
                {
                    node["summary"] = t.Summary;
                    node["points"] = JsonSerializer.SerializeToNode(t.Points.Select((text, i) =>
                        new { text, evidence = Evidence(t.PointEvidenceLines?.ElementAtOrDefault(i), t.PointTime(i)) }), Json.Options);
                }
                if (template.Fishbone && t.Fishbone is { } f)
                    node["fishbone"] = JsonSerializer.SerializeToNode(new
                    {
                        question = f.Question,
                        branches = f.Branches.Select(b => new { label = b.Label, detail = b.Detail, evidence = Evidence(b.EvidenceLines, b.T) }),
                    }, Json.Options);
                return node;
            }).ToArray());
        if (meeting.Count > 0) current["sections"] = Sections(notes.Parts(), meeting);
        if (template.Terms) current["terms"] = JsonSerializer.SerializeToNode(notes.Terms, Json.Options);
        return current.ToJsonString(Json.Options);
    }

    private static string Layout(NoteTemplate template, List<TemplateSection> topic, List<TemplateSection> meeting) =>
        JsonSerializer.Serialize(new
        {
            template.Summary, template.Topics, Fishbone = template.Topics && template.Fishbone, template.Terms,
            topic = topic.Select(s => s.Key), meeting = meeting.Select(s => s.Key),
        }, Json.Options);

    internal static bool FitsTemplate(MeetingNotes notes, NoteTemplate template)
    {
        var topic = template.TopicSections();
        var meeting = template.MeetingSections();
        static bool Fits(IEnumerable<NoteSection> parts, IEnumerable<TemplateSection> expected) => parts.All(p =>
            expected.Any(s => s.Key == p.Key && s.Title == p.Title && s.Style == p.Style && s.Owner == p.Owner && s.Due == p.Due));
        return notes.TemplateLayout == Layout(template, topic, meeting)
            && Fits(notes.Parts(), meeting) && notes.Topics.All(t => Fits(t.Sections ?? [], topic));
    }

    internal static string FactText(string? value) => value == null ? "" :
        string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();

    internal static (string Text, string Owner, string Due) ItemIdentity(NoteItem item) =>
        (FactText(item.Text), FactText(item.Owner), FactText(item.Due));

    private static bool NormalizeTopics(MeetingNotes notes, IReadOnlyList<TemplateSection> topicSections)
    {
        // The first evidence line is the topic identity. Identical titles can describe separate issues.
        var ordered = notes.Topics.OrderBy(t => t.Start).GroupBy(t => t.FirstLine);
        var topics = new List<NoteTopic>();
        foreach (var group in ordered)
        {
            var first = group.First();
            first.EvidenceLines = group.SelectMany(t => t.EvidenceLines!).Distinct().Order().ToList();
            if (topicSections.Count == 0)
            {
                var points = group.SelectMany(t => t.Points.Select((text, i) => (text, time: t.PointTime(i), ids: t.PointEvidenceLines![i])))
                    .OrderBy(p => p.time)
                    .GroupBy(p => p.text)
                    .Select(same => (
                        text: same.Key,
                        time: same.Min(p => p.time),
                        ids: same.SelectMany(p => p.ids).Distinct().Order().ToList()))
                    .ToList();
                first.Points = points.Select(p => p.text).ToList();
                first.PointTimes = points.Count > 0 ? points.Select(p => p.time).ToList() : null;
                first.PointEvidenceLines = points.Count > 0 ? points.Select(p => p.ids).ToList() : null;
                first.Summary = group.Select(t => t.Summary).FirstOrDefault(s => s.Length > 0) ?? "";
            }
            var fishbones = group.Select(t => t.Fishbone).OfType<Fishbone>().ToList();
            if (fishbones.Count > 0)
            {
                var question = fishbones[0].Question;
                // One topic has room for one question. Combining branches of different questions would change their meaning.
                if (fishbones.Any(f => FactText(f.Question) != FactText(question))) return false;
                var branches = fishbones.SelectMany(f => f.Branches).OrderBy(b => b.T)
                    .GroupBy(b => (FactText(b.Label), FactText(b.Detail))).Select(same =>
                    {
                        var branch = same.First();
                        branch.EvidenceLines = same.SelectMany(b => b.EvidenceLines!).Distinct().Order().ToList();
                        branch.Support = branch.EvidenceLines.Count;
                        return branch;
                    }).ToList();
                if (branches.Count < 2) return false;
                first.Fishbone = new Fishbone { Question = question, Branches = branches };
            }
            var byKey = group.SelectMany(t => t.Sections ?? []).ToLookup(s => s.Key);
            first.Sections = topicSections.Where(s => byKey.Contains(s.Key)).Select(s =>
            {
                var columns = byKey[s.Key].ToList();
                var column = columns[0];
                column.Items = columns.SelectMany(c => c.Items).ToList();
                return column;
            }).ToList();
            topics.Add(first);
        }
        notes.Topics = topics;
        var todos = new Dictionary<(string Text, string Owner, string Due), NoteItem>();
        foreach (var part in notes.AllParts())
        {
            var seen = TodoCenter.IsTodoSection(part) ? todos : new Dictionary<(string Text, string Owner, string Due), NoteItem>();
            var items = new List<NoteItem>();
            foreach (var item in part.Items.OrderBy(i => i.T))
            {
                var key = ItemIdentity(item);
                if (seen.TryAdd(key, item)) items.Add(item);
                else
                {
                    var prior = seen[key];
                    prior.EvidenceLines = prior.EvidenceLines!.Union(item.EvidenceLines!).Order().ToList();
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
}
