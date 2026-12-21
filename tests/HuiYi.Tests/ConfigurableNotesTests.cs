using System.Text.Json;
using System.Text.Json.Nodes;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using DocumentFormat.OpenXml.Wordprocessing;
using HuiYi;
using HuiYi.Cli;
using HuiYi.Sync;

namespace HuiYi.Tests;

public sealed class ConfigurableNotesTests
{
    private static readonly DateTime Start = new(2026, 11, 4, 14, 0, 0, DateTimeKind.Local);
    private static readonly double[] Times = [0, 65, 120, 180];

    private static NoteTemplate Template()
    {
        return new NoteTemplate
        {
            Id = "my-delivery", Name = "Delivery handbook", Configurable = true, Summary = false, Terms = false,
            Sections =
            [
                new() { Key = "todos", Title = "Next steps", Style = "todo", Owner = true },
                new() { Key = "decisions", Title = "Decisions", Style = "check" },
                new() { Key = "conclusions", Title = "Conclusions", Style = "check" },
                new() { Key = "p1", Title = "Dependencies", Instruction = "Record blocked dependencies" },
            ],
        };
    }

    private const string TopicReply = """
        {"summary":"Drop overview", "terms":[{"name":"Drop term"}],
         "sections":{"unknown_flat":[{"text":"Discard flat list", "evidence":["L1"]}]},
         "topics":[
          {"title":"Release", "id":"L1", "start":800, "evidence":["L4"], "sections":{
           "todos":[{"text":"Send the report", "owner":"Speaker 1", "due":"November 9", "accepted":true, "evidence":["L4"]}],
           "p1":[{"text":"Blocked by signing", "evidence":["L4"]}]}},
          {"title":"Backup", "evidence":["L3"], "sections":{
           "todos":[{"text":"Someone should call", "accepted":false, "evidence":["L3"]}],
           "conclusions":[{"text":"Nightly backup is healthy", "evidence":["L3"]}]}},
          {"title":"Release", "id":"L1", "evidence":["L1"], "sections":{
           "todos":[{"text":"Send the report", "owner":"Speaker 1", "accepted":true, "evidence":["L2", "L4"]}],
           "decisions":[], "causes":[{"text":"Deleted reason", "evidence":["L2"]}],
           "p1":[{"text":"Uncited claim", "evidence":["L999"]}]}}
         ]}
        """;

    [Fact]
    public void OldUpstreamCopyKeepsTheStandardTimelineWhileAnOldLocalTemplateKeepsItsOriginalScope()
    {
        var upstream = NoteTemplates.Find("general", []);
        var mine = upstream.CopyAsMine("My copy");
        Assert.True(mine.Configurable);
        Assert.True(mine.Fishbone);
        Assert.All(upstream.Sections, s => Assert.Null(s.Placement));
        Assert.All(mine.Sections, s => Assert.Equal(NoteSectionPlacement.Meeting, s.Placement));
        const string sample = """
            {"summary":"Deployment planning","terms":[],"topics":[{"title":"Deployment","evidence":["L1"],"points":[{"text":"Ship in stages","evidence":["L2"]}],
                        "fishbone":{"question":"Why wait?","branches":[{"label":"Signing","evidence":["L2"]},{"label":"Release review","evidence":["L3"]}]}}],
             "sections":{"todos":[{"text":"Ship the pilot","evidence":["L2"],"accepted":true}]}}
            """;
        var notes = NotesPrompt.Parse(sample, Times, 0, mine)!;
        Assert.Null(NotesPrompt.Parse(sample.Replace("\"summary\":\"Deployment planning\",", ""), Times, 0, mine));
        Assert.Null(NotesPrompt.Parse(sample.Replace("\"terms\":[],", ""), Times, 0, mine));
        Assert.Equal("Ship in stages", Assert.Single(Assert.Single(notes.Topics).Points));
        Assert.Equal(65, notes.Topics[0].PointTime(0));
        Assert.Equal(2, notes.Topics[0].Fishbone!.Branches.Count);
        Assert.Empty(notes.Topics[0].Sections!);
        Assert.Single(notes.Parts());
        var update = NotesPrompt.Build(notes, Times.Select(t => new TranscriptLine { T = t, Src = "Deployment" }).ToList(),
            3, "English", false, template: mine);
        Assert.Contains("\"text\":\"Ship in stages\",\"evidence\":[\"L2\"]", update);

        foreach (var wasEnabled in new[] { true, false })
        {
            var legacy = JsonSerializer.Deserialize<NoteTemplate>("""
                {"configurable":true,"sections":[{"key":"risk","title":"Risk","style":"warn"}]}
                """, Json.Options)!;
            legacy.Topics = wasEnabled;
            var section = Assert.Single(legacy.Sections);
            Assert.Null(section.Placement);
            legacy.SetTimeline(false);
            legacy.SetTimeline(true);
            Assert.Equal(wasEnabled ? NoteSectionPlacement.Topic : NoteSectionPlacement.Meeting, section.Placement);
        }
    }

    [Fact]
    public void HistoricalNotesKeepTheirStoredOrderAndCompatibilityLists()
    {
        var old = JsonSerializer.Deserialize<MeetingNotes>("""
            {"templateId":"general","topics":[{"title":"Planning","points":["Rollout plan"]}],
             "sections":[{"key":"todos","title":"Action items","items":[{"text":"Review the plan"}]},
                         {"key":"conclusions","title":"Decisions","items":[{"text":"Proceed"}]}],
             "todos":[{"text":"Review the plan"}],"conclusions":[{"text":"Proceed"}]}
            """, Json.Options)!;
        Assert.Equal(["todos", "conclusions"], old.Parts().Select(s => s.Key));
        Assert.Null(Assert.Single(old.Topics).Sections);
        var nested = JsonSerializer.Deserialize<MeetingNotes>("""
            {"topics":[{"title":"Planning","sections":[{"key":"follow_up","title":"Actions","style":"todo","items":[{"text":"Review the plan"}]}]}],
             "todos":[{"text":"Review the plan"}]}
            """, Json.Options)!;
        Assert.Empty(nested.Parts());
        Assert.Single(TodoCenter.Items(nested));
    }

    [Fact]
    public void MixedScopeSurvivesSyncRoundTripTimelineSwitchAndReaders()
    {
        var template = Template();
        template.Sections[0].Placement = NoteSectionPlacement.Meeting;
        template.Sections.Add(new() { Key = "review", Title = "Review actions", Style = "todo" });
        template = template.EditableCopy();
        var wire = JsonSerializer.Serialize(new SyncTemplatesPayload { Templates = [template] }, Json.Options);
        var t = Assert.Single(JsonSerializer.Deserialize<SyncTemplatesPayload>(wire, Json.Options)!.Templates);
        const string reply = """
            {"topics":[{"title":"Release","evidence":["L1"],"sections":{
                          "decisions":[{"text":"Ship to the pilot group","evidence":["L1"]}],
                          "review":[{"text":"Check the signing key","evidence":["L2"],"accepted":true}]}},
                       {"title":"Backup","evidence":["L3"],"sections":{"p1":[{"text":"Backup window","evidence":["L3"]}]}}],
             "sections":{"todos":[{"text":"Send the meeting report","owner":"发言人1","evidence":["L4"],"accepted":true}]}}
            """;
        var notes = NotesPrompt.Parse(reply, Times, 0, t)!;
        Assert.True(NotesPrompt.FitsTemplate(notes, t));
        Assert.Equal(["decisions", "review"], notes.Topics[0].Sections!.Select(s => s.Key));
        Assert.Equal("todos", Assert.Single(notes.Parts()).Key);
        Assert.Equal(2, TodoCenter.Items(notes).Count);
        Assert.Null(NotesPrompt.Parse(reply.Replace("\"review\":[", "\"todos\":["), Times, 0, t));
        Assert.Null(NotesPrompt.Parse(reply.Replace("\"sections\":{\"todos\":[", "\"sections\":{\"p1\":["), Times, 0, t));
        var tailIndex = reply.IndexOf("\"sections\":{\"todos\":[", StringComparison.Ordinal);
        Assert.Null(NotesPrompt.Parse(reply[..tailIndex].TrimEnd().TrimEnd(',') + "}", Times, 0, t));
        t.SetTimeline(false);
        Assert.False(NotesPrompt.FitsTemplate(notes, t));
        var flat = NotesPrompt.Parse("""
            {"sections":{"todos":[{"text":"Send the meeting report","evidence":["L4"],"accepted":true}],
                         "decisions":[{"text":"Ship to the pilot group","evidence":["L1"]}]}}
            """, Times, 0, t)!;
        Assert.Equal(["decisions", "todos"], flat.Parts().Select(s => s.Key));
        t.SetTimeline(true);
        Assert.True(NotesPrompt.FitsTemplate(notes, t));
        Assert.False(NotesPrompt.FitsTemplate(flat, t));
        Assert.Equal(["decisions", "conclusions", "p1", "review"], t.TopicSections().Select(s => s.Key));
        var reloaded = JsonSerializer.Deserialize<MeetingNotes>(JsonSerializer.Serialize(notes, Json.Options), Json.Options)!;
        Assert.Equal(["decisions", "review"], reloaded.Topics[0].Sections!.Select(s => s.Key));
        Assert.Equal("todos", Assert.Single(reloaded.Parts()).Key);

        notes.Parts()[0].Items[0].Done = true;
        var session = new Session { Title = "Review", StartedAt = Start, Notes = notes,
            Lines = [new() { Speaker = "them", Voice = 1, Src = "Transcript-only marker" }] };
        Assert.True(SessionSearch.Matches(session, "Backup window"));
        Assert.True(SessionSearch.Matches(session, "Send the meeting report"));
        var markdown = TranscriptExport.Markdown(session);
        Assert.Contains("##### Review actions", markdown);
        Assert.Contains("### Next steps", markdown);
        using var doc = WordprocessingDocument.Open(new MemoryStream(WordExport.Create(session)), false);
        Assert.Empty(new OpenXmlValidator().Validate(doc));
        var children = doc.MainDocumentPart!.Document!.Body!.ChildElements.ToList();
        int At(string title) => children.FindIndex(p => p.InnerText == title);
        Assert.Equal("Heading3", ((Paragraph)children[At("Review actions")]).ParagraphProperties!.ParagraphStyleId!.Val);
        Assert.Equal("Heading2", ((Paragraph)children[At("Next steps")]).ParagraphProperties!.ParagraphStyleId!.Val);
        Assert.True(At("Review actions") < At("14:02 Backup") && At("14:02 Backup") < At("Next steps"));
        Assert.Contains("✓ Send the meeting report（14:03）", Assert.IsType<Table>(children[At("Next steps") + 1]).InnerText);
    }

    [Fact]
    public void WholeMeetingIgnoresStrayTopicsAndCanKeepTermsAlone()
    {
        var t = Template();
        t.Topics = false;
        var notes = NotesPrompt.Parse("""
            {"summary":"Ignore", "topics":[{"title":"Ignore topic","evidence":["L1"]}],
             "sections":{"p1":[{"text":"Signing is blocked", "evidence":["L2"]}],"extra":["Ignore extra"],
                         "todos":[{"text":"Unclaimed", "owner":"Someone", "evidence":["L2"]}]}}
            """, Times, 0, t)!;
        Assert.Empty(notes.Topics);
        Assert.Empty(notes.Summary);
        Assert.Empty(TodoCenter.Items(notes));
        Assert.Equal("Signing is blocked", Assert.Single(Assert.Single(notes.Parts()).Items).Text);
        Assert.Null(NotesPrompt.Parse(TopicReply.Replace("\"sections\":{\"unknown_flat\":[{\"text\":\"Discard flat list\", \"evidence\":[\"L1\"]}]},", ""), Times, 0, t));
        t.Terms = true;
        t.Sections.Clear();
        notes = NotesPrompt.Parse("""{"title":"Review", "terms":[{"name":"SLA", "note":"service agreement"}]}""", Times, 0, t)!;
        Assert.False(notes.IsEmpty);
        Assert.Equal("SLA", Assert.Single(notes.Terms).Name);
    }

    [Fact]
    public void TopicRevisitsKeepFirstEvidenceAndExportOnlyOnceUnderTheActualTopic()
    {
        var notes = NotesPrompt.Parse(TopicReply, Times, 0, Template())!;
        Assert.Empty(notes.Parts());
        Assert.Empty(notes.Terms);
        Assert.Empty(notes.Summary);
        Assert.Equal([0d, 120d], notes.Topics.Select(t => t.Start));
        Assert.Equal(["Next steps", "Dependencies"], notes.Topics[0].Sections!.Select(s => s.Title));
        var task = Assert.Single(TodoCenter.Items(notes));
        Assert.Equal(65, task.T);
        Assert.Null(task.Due);
        Assert.Equal("Speaker 1", task.Owner);
        Assert.Empty(notes.Topics[1].Sections!.Where(TodoCenter.IsTodoSection));
        var lines = Times.Select(t => new TranscriptLine { T = t, Src = "Synthetic discussion" }).ToList();
        var update = NotesPrompt.Build(notes, lines, 3, "English", final: false, template: Template(), meetingStart: Start);
        Assert.Contains("\"evidence\":[\"L2\",\"L4\"]", update);

        var s = new Session { Id = "meeting", Title = "Verification", StartedAt = Start, Notes = notes };
        var md = TranscriptExport.Markdown(s);
        var text = CliFormat.Notes(s, "txt");
        Assert.Contains("#### 14:00 Release", md);
        Assert.Contains("##### Next steps", md);
        Assert.Contains("| 事项 | 负责人 |", md);
        Assert.DoesNotContain("截止时间", md);
        Assert.Contains("Send the report（14:01）", md);
        Assert.Contains("  【Next steps】", text);
        foreach (var output in new[] { md, text })
        {
            Assert.Equal(1, output.Split("Send the report").Length - 1);
            Assert.DoesNotContain("Discard flat list", output);
            Assert.DoesNotContain("Deleted reason", output);
            Assert.DoesNotContain("Uncited claim", output);
            Assert.DoesNotContain("Someone should call", output);
        }

        using var doc = WordprocessingDocument.Open(new MemoryStream(WordExport.Create(s)), false);
        Assert.Empty(new OpenXmlValidator().Validate(doc));
        var body = doc.MainDocumentPart!.Document!.Body!;
        var heading = body.Elements<Paragraph>().Single(p => p.InnerText == "Next steps");
        Assert.Equal("Heading3", heading.ParagraphProperties!.ParagraphStyleId!.Val);
        var table = Assert.Single(body.Elements<Table>());
        Assert.Equal(2, table.Elements<TableRow>().First().Elements<TableCell>().Count());
        Assert.Contains("Send the report（14:01）", table.InnerText);
        Assert.Equal(1, body.InnerText.Split("Send the report").Length - 1);
    }

    [Fact]
    public void MalformedConfiguredColumnsAreRejectedEvenWithOtherContentAndSameTitlesStaySeparate()
    {
        var t = Template();
        const string valid = """
            {"topics":[{"title":"Review","evidence":["L1"],"sections":{"p1":[{"text":"Waiting on signing","evidence":["L1"]}]}},
                       {"title":"Review","evidence":["L2"],"sections":{"todos":[]}}]}
            """;
        var parsed = NotesPrompt.Parse(valid, Times, 0, t)!;
        Assert.Equal([0d, 65d], parsed.Topics.Select(p => p.Start));
        Assert.Null(NotesPrompt.Parse(valid.Replace("\"todos\":[]", "\"todos\":{\"text\":\"Broken structure\"}"), Times, 0, t));
        t.Topics = false;
        t.Summary = true;
        Assert.Null(NotesPrompt.Parse("""{"summary":"Valid prose", "sections":{"todos":{}}}""", Times, 0, t));
    }

    [Fact]
    public void RepeatedTopicMergesFishboneBranchesAndRejectsDifferentQuestions()
    {
        var t = NoteTemplates.Find("general", []).CopyAsMine("Release review");
        t.Summary = false;
        t.Terms = false;
        const string sample = """
            {"topics":[
                {"id":"L1","title":"Release","evidence":["L1"],"fishbone":{"question":"Why wait?","branches":[
                    {"label":"Signing","detail":"Certificate expired","evidence":["L1"]},
                    {"label":"Review","detail":"No approval","evidence":["L2"]}]}},
                {"id":"L1","title":"Release","evidence":["L3"],"fishbone":{"question":"why wait?","branches":[
                    {"label":"signing","detail":"Certificate expired","evidence":["L3"]},
                    {"label":"Restore","detail":"Backup not tested","evidence":["L4"]}]}}
            ],"sections":{}}
            """;
        var notes = NotesPrompt.Parse(sample, Times, 0, t)!;
        var fish = Assert.IsType<Fishbone>(Assert.Single(notes.Topics).Fishbone);
        Assert.Equal("Why wait?", fish.Question);
        Assert.Equal(["Signing", "Review", "Restore"], fish.Branches.Select(b => b.Label));
        Assert.Equal([1, 3], fish.Branches[0].EvidenceLines);
        Assert.Equal(2, fish.Branches[0].Support);
        Assert.Equal(0d, fish.Branches[0].T);
        Assert.Null(NotesPrompt.Parse(sample.Replace("why wait?", "Why restore?", StringComparison.Ordinal), Times, 0, t));
    }

    [Fact]
    public async Task LongMixedMeetingRetriesMissingFactsAndDeduplicatesMeetingActionsAcrossLevels()
    {
        var t = Template();
        t.Sections[0].Placement = NoteSectionPlacement.Meeting;
        t.Fishbone = true;
        var lines = Enumerable.Range(1, 6).Select(i => new TranscriptLine
        {
            Id = $"line{i}", T = 60 * i, Src = $"|fragment-{i}| " + new string('x', 19000),
        }).ToList();
        var mapCalls = 0;
        var merges = 0;
        var finalCalls = 0;
        var incompleteIntermediate = 0;
        string Answer(string prompt, bool final = false)
        {
            var topics = new JsonArray();
            var todos = new JsonArray();
            if (!prompt.Contains("Ordered partial notes (JSON)"))
            {
                Interlocked.Increment(ref mapCalls);
                foreach (var id in Enumerable.Range(1, 6).Where(i => prompt.Contains($"|fragment-{i}|")))
                {
                    var first = id % 2 == 1 ? 1 : 2;
                    topics.Add(JsonSerializer.SerializeToNode(new
                    {
                        title = first == 1 ? "Release" : "Backup",
                        id = $"L{id}", evidence = new[] { $"L{id}" },
                        sections = new { conclusions = new[] { new { text = $"Decision {id}", evidence = new[] { $"L{id}" } } } },
                        fishbone = new
                        {
                            question = "What is blocking progress?",
                            branches = new[]
                            {
                                new { label = "Approval", evidence = new[] { $"L{id}" } },
                                new { label = $"Blocker {id}", evidence = new[] { $"L{id}" } },
                            },
                        },
                    }));
                    if (id is 1 or 3 or 6)
                        todos.Add(JsonSerializer.SerializeToNode(new
                        {
                            text = id == 6 ? "Schedule restore" : id == 3 ? "publish  check results" : "Publish check results",
                            accepted = true, evidence = new[] { $"L{id}" },
                        }));
                }
            }
            else
            {
                Interlocked.Increment(ref merges);
                Assert.Contains("topics[].sections", prompt);
                Assert.Contains("Merge meeting-wide columns into the root sections once", prompt);
                var replies = prompt.Split('\n').Where(s => s.StartsWith("{\"title\":"));
                foreach (var reply in replies)
                {
                    var parsed = JsonNode.Parse(reply)!;
                    foreach (var topic in parsed["topics"]!.AsArray()) topics.Add(topic!.DeepClone());
                    foreach (var item in parsed["sections"]?["todos"]?.AsArray() ?? new JsonArray()) todos.Add(item!.DeepClone());
                }
                // Leaf requests have not seen the earlier discussion. The reducer links the related fragments.
                foreach (var group in topics.GroupBy(topic => topic!["title"]!.GetValue<string>()))
                {
                    var earliest = group.Min(topic => int.Parse(topic!["id"]!.GetValue<string>()[1..]));
                    foreach (var topic in group) topic!["id"] = $"L{earliest}";
                }
            }
            if (!final && prompt.Contains("Ordered partial notes (JSON)") && topics.Count > 0
                && Interlocked.CompareExchange(ref incompleteIntermediate, 1, 0) == 0)
                topics[0]!["sections"] = new JsonObject(); // Structurally valid, but drops a verified topic column.
            if (final && finalCalls == 2)
                foreach (var topic in topics) topic!["fishbone"] = null; // Columns and tasks are intact, but the causes were dropped.
            var tail = final && finalCalls == 1 ? new JsonObject() : new JsonObject { ["todos"] = todos };
            return new JsonObject { ["topics"] = topics, ["sections"] = tail }.ToJsonString();
        }
        var notes = await NotesBatch.Generate(lines, "English", null, t, Start, prompt => Task.FromResult(Answer(prompt)),
            finalChat: prompt => { finalCalls++; return Task.FromResult(Answer(prompt, final: true)); });
        Assert.True(mapCalls >= 5);
        Assert.True(merges >= 3);
        Assert.Equal(1, incompleteIntermediate);
        Assert.Equal(3, finalCalls);
        Assert.Equal([60d, 120d], notes.Topics.Select(x => x.Start));
        Assert.Equal(["Decision 1", "Decision 3", "Decision 5"], notes.Topics[0].Sections![0].Items.Select(x => x.Text));
        Assert.Equal(["Decision 2", "Decision 4", "Decision 6"], notes.Topics[1].Sections![0].Items.Select(x => x.Text));
        Assert.Equal(["Approval", "Blocker 1", "Blocker 3", "Blocker 5"], notes.Topics[0].Fishbone!.Branches.Select(x => x.Label));
        Assert.Equal([1, 3, 5], notes.Topics[0].Fishbone!.Branches[0].EvidenceLines);
        var tasks = Assert.Single(notes.Parts()).Items;
        Assert.Equal(["Publish check results", "Schedule restore"], tasks.Select(x => x.Text));
        Assert.Equal([1, 3], tasks[0].EvidenceLines);
        Assert.Equal([6], tasks[1].EvidenceLines);
        Assert.Equal(2, TodoCenter.Items(notes).Count);
    }

    [Fact]
    public async Task LongMeetingAllowsEmptyPartAndKeepsOriginalTopicEvidenceThroughMerge()
    {
        var lines = Enumerable.Range(0, 4).Select(i => new TranscriptLine { Id = $"line{i}", T = Times[i], Src = new string('x', 9000) + $" end{i}" }).ToList();
        var t = Template();
        var emptyParts = 0;
        var rootCalls = 0;
        var notes = await NotesBatch.Generate(lines, "English", null, t, Start, prompt =>
        {
            Assert.Contains("\"topics\":", prompt);
            Assert.Contains("Record blocked dependencies", prompt);
            if (!prompt.Contains("Ordered partial notes (JSON)") && !prompt.Contains("[L4 "))
            {
                Interlocked.Increment(ref emptyParts);
                return Task.FromResult("{\"topics\":[]}");
            }
            return Task.FromResult(TopicReply);
        }, finalChat: prompt =>
        {
            rootCalls++;
            Assert.Contains("original evidence for accepted tasks", prompt);
            Assert.Contains("\"topics\":[]", prompt);
            return Task.FromResult(TopicReply);
        });
        Assert.True(emptyParts > 0);
        Assert.Equal(1, rootCalls);
        Assert.Equal(65, Assert.Single(TodoCenter.Items(notes)).T);
        Assert.Equal(0, notes.Topics[0].Start);
    }
}
