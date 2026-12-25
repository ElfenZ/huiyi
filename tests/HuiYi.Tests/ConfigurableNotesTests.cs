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
        var t = NoteTemplates.Find("project-delivery", []).CopyAsMine("Delivery handbook");
        t.Summary = false;
        t.Terms = false;
        t.Sections.RemoveAll(s => s.Key == "causes");
        var todos = t.Sections.Single(s => s.Key == "todos");
        todos.Title = "Next steps";
        todos.Due = false;
        t.Sections.Remove(todos);
        t.Sections.Insert(0, todos);
        t.Sections.Add(new() { Key = "p1", Title = "Dependencies", Instruction = "Record blocked dependencies" });
        return t;
    }

    private const string TopicReply = """
        {"summary":"Drop overview", "terms":[{"name":"Drop term"}],
         "sections":{"unknown_flat":[{"text":"Discard flat list", "evidence":["L1"]}]},
         "topics":[
          {"title":"Release", "id":"L1", "start":800, "evidence":["L4"], "summary":"They agreed to share the update.", "points":[{"text":"The pilot team asked for rollout numbers", "evidence":["L4"]}], "sections":{
           "todos":[{"text":"Send the report", "owner":"Speaker 1", "due":"November 9", "accepted":true, "evidence":["L4"]}],
           "p1":[{"text":"Blocked by signing", "evidence":["L4"]}]}},
          {"title":"Backup", "evidence":["L3"], "summary":"They reviewed the backup status.", "points":[{"text":"No errors in the nightly check", "evidence":["L3"]}], "sections":{
           "todos":[{"text":"Someone should call", "accepted":false, "evidence":["L3"]}],
           "conclusions":[{"text":"Nightly backup is healthy", "evidence":["L3"]}]}},
          {"title":"Release", "id":"L1", "evidence":["L1"], "summary":"They reviewed options for the pilot.", "points":[{"text":"A staged rollout limits exposure", "evidence":["L1"]}], "sections":{
           "todos":[{"text":"Send the report", "owner":"Speaker 1", "accepted":true, "evidence":["L2", "L4"]}],
           "decisions":[], "causes":[{"text":"Deleted reason", "evidence":["L2"]}],
           "p1":[{"text":"Uncited claim", "evidence":["L999"]}]}}
         ]}
        """;

    [Fact]
    public void PresetAndLayoutSurviveEditRoundTripWithoutInventingColumns()
    {
        var preset = NoteTemplates.Find("project-delivery", []);
        Assert.True(preset.Topics);
        Assert.Equal(["decisions", "causes", "conclusions", "todos"], preset.Sections.Select(s => s.Key));
        var t = Template();
        t.Topics = false;
        var roundTrip = JsonSerializer.Deserialize<NoteTemplate>(JsonSerializer.Serialize(t, Json.Options), Json.Options)!;
        Assert.True(roundTrip.Configurable);
        Assert.False(roundTrip.Topics);
        Assert.False(roundTrip.Summary);
        Assert.False(roundTrip.Terms);
        roundTrip.Topics = true;
        Assert.Equal(["todos", "decisions", "conclusions", "p1"], roundTrip.Sections.Select(s => s.Key));
        Assert.Equal("Next steps", roundTrip.Sections[0].Title);
        Assert.Equal("todo", roundTrip.Sections[0].Style);
        Assert.False(roundTrip.Sections[0].Due);
        var legacy = JsonSerializer.Deserialize<NoteTemplate>("{\"id\":\"old\",\"topics\":true,\"fishbone\":true}", Json.Options)!;
        Assert.False(legacy.Configurable);
        Assert.True(legacy.Summary);
        Assert.DoesNotContain("fishbone", JsonSerializer.Serialize(legacy, Json.Options));
    }

    [Fact]
    public void OldUpstreamCopyKeepsTheStandardTimelineWhileAnOldLocalTemplateKeepsItsOriginalScope()
    {
        var upstream = NoteTemplates.Find("general", []);
        var mine = upstream.CopyAsMine("My copy");
        Assert.True(mine.Configurable);
        Assert.All(upstream.Sections, s => Assert.Null(s.Placement));
        Assert.All(mine.Sections, s => Assert.Equal(NoteSectionPlacement.Meeting, s.Placement));
        const string sample = """
            {"summary":"Deployment planning","terms":[],"topics":[{"title":"Deployment","evidence":["L1"],"summary":"They agreed on a staged deployment.","points":[{"text":"Ship in stages","evidence":["L2"]}],
                        "fishbone":{"question":"Why wait?","branches":[{"label":"Signing","evidence":["L2"]},{"label":"Release review","evidence":["L3"]}]}}],
             "sections":{"todos":[{"text":"Ship the pilot","evidence":["L2"],"accepted":true}]}}
            """;
        var notes = NotesPrompt.Parse(sample, Times, 0, mine)!;
        Assert.Null(NotesPrompt.Parse(sample.Replace("\"summary\":\"Deployment planning\",", ""), Times, 0, mine));
        Assert.Null(NotesPrompt.Parse(sample.Replace("\"terms\":[],", ""), Times, 0, mine));
        Assert.Equal("Ship in stages", Assert.Single(Assert.Single(notes.Topics).Points));
        Assert.Equal(65, notes.Topics[0].PointTime(0));
        Assert.Null(notes.Topics[0].Fishbone);
        Assert.Empty(notes.Topics[0].Sections!);
        Assert.Single(notes.Parts());
        var update = NotesPrompt.Build(notes, Times.Select(t => new TranscriptLine { T = t, Src = "Deployment" }).ToList(),
            3, "English", false, template: mine);
        Assert.Contains("\"text\":\"Ship in stages\",\"evidence\":[\"L2\"]", update);
        Assert.DoesNotContain("fishbone", update);
        notes.TemplateLayout = "{\"topics\":true,\"fishbone\":true}";
        Assert.False(NotesPrompt.FitsTemplate(notes, mine));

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
    public void MixedScopeSurvivesSyncRoundTripTimelineSwitchAndReaders()
    {
        var template = Template();
        template.Sections[0].Placement = NoteSectionPlacement.Meeting;
        template.Sections.Add(new() { Key = "review", Title = "Review actions", Style = "todo" });
        template = template.EditableCopy();
        var wire = JsonSerializer.Serialize(new SyncTemplatesPayload { Templates = [template] }, Json.Options);
        var t = Assert.Single(JsonSerializer.Deserialize<SyncTemplatesPayload>(wire, Json.Options)!.Templates);
        const string reply = """
            {"topics":[{"title":"Release","evidence":["L1"],"summary":"They agreed how to start the release.","points":[{"text":"A pilot would reduce the initial risk","evidence":["L1"]}],"sections":{
                          "decisions":[{"text":"Ship to the pilot group","evidence":["L1"]}],
                          "review":[{"text":"Check the signing key","evidence":["L2"],"accepted":true}]}},
                       {"title":"Backup","evidence":["L3"],"summary":"They reviewed the backup window.","points":[],"sections":{"p1":[{"text":"Backup window","evidence":["L3"]}]}}],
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

        notes.Parts()[0].Items[0].Done = true;
        var session = new Session { Title = "Review", StartedAt = Start, Notes = notes,
            SpeakerDisplay = SpeakerDisplayMode.NumberOnly, Lines = [new() { Speaker = "them", Voice = 1, Src = "Transcript-only marker" }],
            VoiceNames = new() { ["1"] = "Alice" } };
        Assert.True(SessionSearch.Matches(session, "Backup window"));
        Assert.True(SessionSearch.Matches(session, "Send the meeting report"));
        Assert.False(SessionSearch.Matches(session, "Alice"));
        var markdown = TranscriptExport.Markdown(session, MeetingDraft.Notes)!;
        Assert.Contains("##### Review actions", markdown);
        Assert.Contains("### Next steps", markdown);
        Assert.DoesNotContain("Transcript-only marker", markdown);
        using var doc = WordprocessingDocument.Open(new MemoryStream(WordExport.Create(session)), false);
        Assert.Empty(new OpenXmlValidator().Validate(doc));
        var children = doc.MainDocumentPart!.Document!.Body!.ChildElements.ToList();
        int At(string title) => children.FindIndex(p => p.InnerText == title);
        Assert.Equal("Heading3", ((Paragraph)children[At("Review actions")]).ParagraphProperties!.ParagraphStyleId!.Val);
        Assert.True(At("14:00 Release") < At("They agreed how to start the release.") &&
            At("They agreed how to start the release.") < At("A pilot would reduce the initial risk（14:00）") &&
            At("A pilot would reduce the initial risk（14:00）") < At("Review actions"));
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
        notes.TemplateLayout = """{"summary":false,"topics":false,"fishbone":false,"terms":false,"topic":[],"meeting":["todos","decisions","conclusions","p1"]}""";
        Assert.True(NotesPrompt.FitsTemplate(notes, t));
        Assert.Null(NotesPrompt.Parse(TopicReply.Replace("\"sections\":{\"unknown_flat\":[{\"text\":\"Discard flat list\", \"evidence\":[\"L1\"]}]},", ""), Times, 0, t));
        t.Terms = true;
        t.Sections.Clear();
        notes = NotesPrompt.Parse("""{"title":"Review", "terms":[{"name":"SLA", "note":"service agreement"}]}""", Times, 0, t)!;
        Assert.False(notes.IsEmpty);
        Assert.False(TranscriptExport.HasNotesBody(notes));
        Assert.Equal("SLA", Assert.Single(notes.Terms).Name);
    }

    [Fact]
    public void NotesExportBodyIncludesAnyRenderedLegacyOrConfiguredContent()
    {
        Assert.False(TranscriptExport.HasNotesBody(null));
        Assert.False(TranscriptExport.HasNotesBody(new MeetingNotes { Summary = " ", Sections = [new() { Title = "人名与术语" }] }));
        MeetingNotes[] examples =
        [
            new() { Summary = "概要" },
            new() { Topics = [new() { Title = "议题" }] },
            new() { Conclusions = [new() { Text = "旧版结论" }] },
            new() { Todos = [new() { Text = "旧版待办" }] },
            new() { Sections = [new() { Title = "人名与术语", Items = [new() { Text = "自定义正文" }] }] },
        ];
        foreach (var notes in examples)
            Assert.True(TranscriptExport.IsAvailable(new Session { Notes = notes }, MeetingDraft.Notes));
    }

    [Fact]
    public void TopicRevisitsKeepFirstEvidenceAndExportOnlyOnceUnderTheActualTopic()
    {
        var notes = NotesPrompt.Parse(TopicReply, Times, 0, Template())!;
        Assert.Empty(notes.Parts());
        Assert.Empty(notes.Terms);
        Assert.Empty(notes.Summary);
        Assert.Equal([0d, 120d], notes.Topics.Select(t => t.Start));
        Assert.Equal("They reviewed options for the pilot.", notes.Topics[0].Summary);
        Assert.Equal([0d, 180d], notes.Topics[0].PointTimes);
        Assert.Collection(notes.Topics[0].PointEvidenceLines!, ids => Assert.Equal([1], ids), ids => Assert.Equal([4], ids));
        Assert.Equal(["Next steps", "Dependencies"], notes.Topics[0].Sections!.Select(s => s.Title));
        var task = Assert.Single(TodoCenter.Items(notes));
        Assert.Equal(65, task.T);
        Assert.Null(task.Due);
        Assert.Equal("Speaker 1", task.Owner);
        Assert.Empty(notes.Topics[1].Sections!.Where(TodoCenter.IsTodoSection));
        var lines = Times.Select(t => new TranscriptLine { T = t, Src = "Synthetic discussion" }).ToList();
        var update = NotesPrompt.Build(notes, lines, 3, "English", final: false, template: Template(), meetingStart: Start);
        Assert.Contains("\"evidence\":[\"L2\",\"L4\"]", update);
        Assert.Contains("\"text\":\"A staged rollout limits exposure\",\"evidence\":[\"L1\"]", update);
        Assert.Contains("\"summary\":\"They reviewed options for the pilot.\"", update);
        Assert.Contains("\"sections\":{\"todos\":", update);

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
            Assert.True(output.IndexOf("14:00 Release", StringComparison.Ordinal) < output.IndexOf("They reviewed options for the pilot.", StringComparison.Ordinal));
            Assert.True(output.IndexOf("They reviewed options for the pilot.", StringComparison.Ordinal) < output.IndexOf("A staged rollout limits exposure（14:00）", StringComparison.Ordinal));
            Assert.True(output.IndexOf("A staged rollout limits exposure（14:00）", StringComparison.Ordinal) < output.IndexOf("Next steps", StringComparison.Ordinal));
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
            {"topics":[{"title":"Review","evidence":["L1"],"summary":"They reviewed signing.","points":[],"sections":{"p1":[{"text":"Waiting on signing","evidence":["L1"]}]}},
                       {"title":"Review","evidence":["L2"],"summary":"They reviewed delivery.","points":[],"sections":{"todos":[]}}]}
            """;
        var parsed = NotesPrompt.Parse(valid, Times, 0, t)!;
        Assert.Equal([0d, 65d], parsed.Topics.Select(p => p.Start));
        Assert.Null(NotesPrompt.Parse(valid.Replace("\"todos\":[]", "\"todos\":{\"text\":\"Broken structure\"}"), Times, 0, t));
        t.Topics = false;
        t.Summary = true;
        Assert.Null(NotesPrompt.Parse("""{"summary":"Valid prose", "sections":{"todos":{}}}""", Times, 0, t));
    }

    [Fact]
    public void SyncAndRegenerationKeepCompletionAcrossNestedAndCompatibilityViews()
    {
        var dir = Directory.CreateTempSubdirectory("huiyi-template-tests-");
        try
        {
            var store = new SessionStore(dir.FullName);
            var session = store.Begin();
            var t = Template();
            t.Sections.Add(new TemplateSection { Key = "followup", Title = "Follow-up", Style = "todo", Placement = NoteSectionPlacement.Meeting });
            MeetingNotes Read() => NotesPrompt.Parse(TopicReply.Replace("\"unknown_flat\":[{\"text\":\"Discard flat list\", \"evidence\":[\"L1\"]}]",
                "\"followup\":[{\"text\":\"Review the handover\",\"evidence\":[\"L3\"],\"accepted\":true}]"), Times, 0, t)!;
            store.Mutate(session.Id, s => s.Lines.AddRange(Times.Select((time, i) => new TranscriptLine { Id = $"line{i}", T = time, Src = "Synthetic discussion" })));
            store.SetNotes(session.Id, Read());
            store.End();
            Assert.True(store.TrySetTodoCenterInclusion(session.Id, true));
            Assert.True(store.SetTodoDone(session.Id, "Send the report", "Speaker 1", null, true));
            Assert.True(store.SetTodoDone(session.Id, "Review the handover", null, null, true));
            var checkedSession = new SessionStore(dir.FullName).Snapshot(session.Id)!;
            Assert.All(TodoCenter.RawItems(checkedSession.Notes!), item => Assert.True(item.Done));
            Assert.True(store.TrySetGeneratedNotes(store.Snapshot(session.Id)!, Read()));
            Assert.Equal(2, TodoCenter.Collect(store).Count(entry => entry.Done));

            Assert.True(store.SetTodoDone(session.Id, "Send the report", "Speaker 1", null, false));
            var reopened = store.Snapshot(session.Id)!;
            var merged = SyncEngine.MergeSessions(reopened, checkedSession, preferLocal: false);
            var mergedItems = TodoCenter.Items(merged.Notes!).ToDictionary(item => item.Text);
            Assert.Null(mergedItems["Send the report"].Done);
            Assert.True(mergedItems["Review the handover"].Done);
            Assert.All(TodoCenter.RawItems(merged.Notes!), item => Assert.Equal(mergedItems[item.Text].Done, item.Done));
            Assert.True(store.TrySetGeneratedNotes(store.Snapshot(session.Id)!, Read()));
            var tasks = TodoCenter.Collect(store).ToDictionary(item => item.Text);
            Assert.False(tasks["Send the report"].Done);
            Assert.True(tasks["Review the handover"].Done);
            store.Flush();
        }
        finally { dir.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void RegenerationOnlyTransfersMaskedTodoCompletionForAnUnambiguousMatch(bool done, bool ambiguous)
    {
        var dir = Directory.CreateTempSubdirectory("huiyi-template-todo-mask-");
        try
        {
            var store = new SessionStore(dir.FullName);
            var session = store.Begin();
            store.Mutate(session.Id, s => s.Lines.Add(new() { Id = "line", Src = "Synthetic discussion" }));
            var old = new MeetingNotes { Todos = [new() { Text = "Run tests", Owner = "Alice", Due = "Friday", Done = !done }] };
            if (ambiguous) old.Todos.Add(new() { Text = "Run tests", Owner = "Bo", Due = "Saturday" });
            store.SetNotes(session.Id, old);
            Assert.True(store.SetTodoDone(session.Id, "Run tests", "Alice", "Friday", done));
            var t = Template();
            t.Sections[0].Owner = false;
            var next = NotesPrompt.Parse("""
                {"topics":[{"id":"L1","title":"Review","evidence":["L1"],"summary":"They agreed who will test.","points":[],"sections":{
                    "todos":[{"text":"Run tests","evidence":["L1"],"accepted":true}]}}]}
                """, [0], 0, t)!;
            Assert.True(store.TrySetGeneratedNotes(store.Snapshot(session.Id)!, next));
            store.End();
            store.Flush();
            var reopened = new SessionStore(dir.FullName).Snapshot(session.Id)!;
            Assert.Equal(done && !ambiguous, Assert.Single(TodoCenter.Items(reopened.Notes!)).Done == true);
            var edit = reopened.TodoCompletionEdits?.GetValueOrDefault(TodoCenter.ItemKey("Run tests", null, null));
            if (ambiguous) Assert.Null(edit);
            else Assert.Equal(done, edit?.Done);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public void OldTemplateFlagAndUnexpectedFishboneDoNotAffectDiscussionOrCauseColumns()
    {
        var preset = NoteTemplates.Find("project-delivery", []);
        var oldTemplate = JsonSerializer.SerializeToNode(preset, Json.Options)!.AsObject();
        oldTemplate["fishbone"] = true;
        var t = oldTemplate.Deserialize<NoteTemplate>(Json.Options)!;
        t.Summary = false;
        t.Terms = false;
        const string sample = """
            {"topics":[
                {"id":"L1","title":"Release","evidence":["L1"],"summary":"They reviewed the delayed shipment.","points":[
                    {"text":"Restore needs a test","evidence":["L4"]},{"text":"Expired certificate","evidence":["L1"]},
                    {"text":"Ship by region","evidence":["L3"]},{"text":"Uncited claim","t":42}],
                 "fishbone":{"question":"Why wait?","branches":[{"label":"Ignore me"}]},
                 "sections":{"causes":[{"text":"The certificate expired","evidence":["L1"]}]}},
                {"id":"L1","title":"Release","evidence":["L3","L4"],"summary":"They returned to the delay.","points":[
                    {"text":"expired   certificate","evidence":["L3"]},{"text":"Review still pending","evidence":["L2"]},
                    {"text":"A lower-priority early point","evidence":["L2"]}],
                 "fishbone":{"question":"Why restore?"},
                 "sections":{"causes":[{"text":"The approval was late","evidence":["L2"]},
                    {"text":"Restore was untested","evidence":["L3"]},{"text":"Coverage was limited","evidence":["L3"]},
                    {"text":"The pilot was too small","evidence":["L4"]}]}}
            ]}
            """;
        var notes = NotesPrompt.Parse(sample, Times, 0, t)!;
        var topic = Assert.Single(notes.Topics);
        Assert.Equal("They reviewed the delayed shipment.", topic.Summary);
        Assert.Equal(["Expired certificate", "Review still pending", "Ship by region", "Restore needs a test"], topic.Points);
        Assert.Equal([0d, 65d, 120d, 180d], topic.PointTimes);
        Assert.Collection(topic.PointEvidenceLines!, ids => Assert.Equal([1, 3], ids), ids => Assert.Equal([2], ids),
            ids => Assert.Equal([3], ids), ids => Assert.Equal([4], ids));
        var causes = Assert.Single(topic.Sections!);
        Assert.Equal("原因分析", causes.Title);
        Assert.Equal(5, causes.Items.Count);
        Assert.Empty(notes.Summary);
        Assert.Null(topic.Fishbone);
        Assert.DoesNotContain("fishbone", JsonSerializer.Serialize(notes, Json.Options));
        Assert.DoesNotContain("fishbone", NotesPrompt.Context(notes, t));
    }

    [Fact]
    public void PreviouslySavedFishboneStillDeserializesAndExports()
    {
        var notes = JsonSerializer.Deserialize<MeetingNotes>("""
            {"topics":[{"title":"Release review","start":12,"fishbone":{"question":"Why did the launch slip?",
              "branches":[{"label":"Signing","detail":"The certificate expired","t":65,"support":1,"evidenceLines":[2]}]}}]}
            """, Json.Options)!;
        Assert.Equal([2], Assert.Single(Assert.Single(notes.Topics).Fishbone!.Branches).EvidenceLines);
        var session = new Session { StartedAt = Start, Notes = notes };
        foreach (var text in new[] { TranscriptExport.Markdown(session), CliFormat.Notes(session, "txt") })
        {
            Assert.Contains("Why did the launch slip?", text);
            Assert.Contains("The certificate expired", text);
        }
        using var doc = WordprocessingDocument.Open(new MemoryStream(WordExport.Create(session)), false);
        Assert.Empty(new OpenXmlValidator().Validate(doc));
        var body = doc.MainDocumentPart!.Document!.Body!;
        Assert.Contains("Why did the launch slip?", body.InnerText);
        Assert.Contains("The certificate expired", body.InnerText);
    }

    [Fact]
    public async Task LongMixedMeetingRetriesMissingFactsAndDeduplicatesMeetingActionsAcrossLevels()
    {
        var t = Template();
        t.Sections[0].Placement = NoteSectionPlacement.Meeting;
        var lines = Enumerable.Range(1, 6).Select(i => new TranscriptLine
        {
            Id = $"line{i}", T = 60 * i, Src = $"|fragment-{i}| " + new string('x', 19000),
        }).ToList();
        var mapCalls = 0;
        var merges = 0;
        var finalCalls = 0;
        var incompleteIntermediate = 0;
        var retriedDiscussion = 0;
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
                        summary = first == 1 ? "They reviewed the release." : "They reviewed backup readiness.",
                        points = new[] { new { text = $"Discuss option {id}", evidence = new[] { $"L{id}" } } },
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
                Assert.DoesNotContain("fishbone", prompt);
                if (!final && prompt.Contains("previous response omitted topic discussion")) Interlocked.Increment(ref retriedDiscussion);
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
                foreach (var topic in topics) topic!["points"] = new JsonArray(); // Verified columns and tasks are intact.
            if (final && finalCalls == 2)
                foreach (var topic in topics) topic!.AsObject().Remove("summary");
            var tail = final && finalCalls == 1 ? new JsonObject() : new JsonObject { ["todos"] = todos };
            return new JsonObject { ["topics"] = topics, ["sections"] = tail }.ToJsonString();
        }
        var notes = await NotesBatch.Generate(lines, "English", null, t, Start, prompt => Task.FromResult(Answer(prompt)),
            finalChat: prompt => { finalCalls++; return Task.FromResult(Answer(prompt, final: true)); });
        Assert.True(mapCalls >= 5);
        Assert.True(merges >= 3);
        Assert.Equal(1, incompleteIntermediate);
        Assert.Equal(1, retriedDiscussion);
        Assert.Equal(3, finalCalls);
        Assert.Equal([60d, 120d], notes.Topics.Select(x => x.Start));
        Assert.Equal(["Decision 1", "Decision 3", "Decision 5"], notes.Topics[0].Sections![0].Items.Select(x => x.Text));
        Assert.Equal(["Decision 2", "Decision 4", "Decision 6"], notes.Topics[1].Sections![0].Items.Select(x => x.Text));
        Assert.All(notes.Topics, topic => Assert.Null(topic.Fishbone));
        Assert.Equal("They reviewed the release.", notes.Topics[0].Summary);
        Assert.Equal(["Discuss option 1", "Discuss option 3", "Discuss option 5"], notes.Topics[0].Points);
        Assert.Equal([60d, 180d, 300d], notes.Topics[0].PointTimes);
        Assert.Collection(notes.Topics[0].PointEvidenceLines!, ids => Assert.Equal([1], ids), ids => Assert.Equal([3], ids), ids => Assert.Equal([5], ids));
        var tasks = Assert.Single(notes.Parts()).Items;
        Assert.Equal(["Publish check results", "Schedule restore"], tasks.Select(x => x.Text));
        Assert.Equal([1, 3], tasks[0].EvidenceLines);
        Assert.Equal([6], tasks[1].EvidenceLines);
        Assert.Equal(2, TodoCenter.Items(notes).Count);
    }

    [Fact]
    public async Task LongMeetingAllowsEmptyPartAndKeepsOriginalTopicEvidenceThroughMerge()
    {
        var lines = Enumerable.Range(0, 4).Select(i => new TranscriptLine
        {
            Id = $"line{i}", T = Times[i], Src = i < 3 ? new string('x', 9000) : "The pilot needs one more test; I will run it.",
        }).ToList();
        var t = Template();
        var emptyParts = 0;
        var rootCalls = 0;
        const string substantive = """
            {"topics":[{"id":"L4","title":"Pilot readiness","evidence":["L4"],"summary":"They reviewed pilot readiness.",
                "points":[{"text":"One more test before the pilot","evidence":["L4"]}],
                "sections":{"todos":[{"text":"Run the test","accepted":true,"evidence":["L4"]}]}}]}
            """;
        var notes = await NotesBatch.Generate(lines, "English", null, t, Start, prompt =>
        {
            Assert.Contains("\"topics\":", prompt);
            Assert.Contains("Record blocked dependencies", prompt);
            if (prompt.Contains("[L4 ") || prompt.Contains("\"id\":\"L4\"")) return Task.FromResult(substantive);
            Interlocked.Increment(ref emptyParts);
            return Task.FromResult("{\"topics\":[]}");
        }, finalChat: prompt =>
        {
            rootCalls++;
            Assert.Contains("original evidence for accepted tasks", prompt);
            Assert.Contains("\"topics\":[]", prompt);
            return Task.FromResult(substantive);
        });
        Assert.True(emptyParts > 0);
        Assert.Equal(1, rootCalls);
        Assert.Equal(180, Assert.Single(TodoCenter.Items(notes)).T);
        Assert.Equal(180, Assert.Single(notes.Topics).Start);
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
    public void HistoricalFishboneStillLoadsAndExportsButIsNotSentBackToTheModel()
    {
        var notes = JsonSerializer.Deserialize<MeetingNotes>("""
            {"topics":[{"title":"Release","summary":"The release was postponed.","points":["The pilot is postponed"],
              "fishbone":{"question":"Why postpone?","branches":[{"label":"Signing","detail":"The certificate expired"}]}}]}
            """, Json.Options)!;
        Assert.Equal("Why postpone?", Assert.Single(notes.Topics).Fishbone!.Question);
        var meeting = new Session { Title = "Release review", StartedAt = Start, Notes = notes };
        foreach (var output in new[] { TranscriptExport.Markdown(meeting), CliFormat.Notes(meeting, "md"), CliFormat.Notes(meeting, "txt") })
        {
            Assert.Contains("Why postpone?", output);
            Assert.Contains("The certificate expired", output);
        }
        using var doc = WordprocessingDocument.Open(new MemoryStream(WordExport.Create(meeting)), false);
        Assert.Empty(new OpenXmlValidator().Validate(doc));
        var content = doc.MainDocumentPart!.Document!.Body!.InnerText;
        Assert.Contains("Why postpone?", content);
        Assert.Contains("The certificate expired", content);
        var prompt = NotesPrompt.Build(notes, [new() { Src = "The pilot is postponed." }], 0, "English", final: false);
        Assert.DoesNotContain("fishbone", prompt);
        Assert.DoesNotContain("Why postpone?", prompt);
    }

    [Fact]
    public void RepeatedTopicKeepsFourTimedPointsAndTheCustomCauseColumnButIgnoresModelFishbone()
    {
        var t = new NoteTemplate { Configurable = true, Summary = false, Terms = false,
            Sections = [new() { Key = "causes", Title = "原因分析" }] };
        const string sample = """
            {"topics":[
                {"id":"L1","title":"Release","evidence":["L1"],"summary":"The team reviewed a delayed release.","points":[
                    {"text":"Pilot requested","evidence":["L2"]},{"text":"Schedule moved","evidence":["L1"]}],
                 "fishbone":{"question":"Why wait?","branches":[{"label":"Signing","evidence":["L1"]},{"label":"Review","evidence":["L2"]}]},
                 "sections":{"causes":[{"text":"Certificate expired","evidence":["L1"]}]}},
                {"id":"L1","title":"Release","evidence":["L3"],"summary":"Additional release options were discussed.","points":[
                    {"text":"pilot requested","evidence":["L3"]},{"text":"Add approval","evidence":["L3"]},
                    {"text":"Test restore","evidence":["L4"]},{"text":"Assign a reviewer","evidence":["L4"]}],
                 "fishbone":{"question":"Why restore?","branches":[{"label":"Disk","evidence":["L3"]},{"label":"Tests","evidence":["L4"]}]},
                 "sections":{}}
            ]}
            """;
        var notes = NotesPrompt.Parse(sample, Times, 0, t)!;
        Assert.Empty(notes.Summary);
        var topic = Assert.Single(notes.Topics);
        Assert.Equal("The team reviewed a delayed release.", topic.Summary);
        Assert.Equal(["Schedule moved", "Pilot requested", "Add approval", "Test restore"], topic.Points);
        Assert.Equal([0d, 65d, 120d, 180d], topic.PointTimes);
        Assert.Equal([2, 3], topic.PointEvidenceLines![1]);
        Assert.Null(topic.Fishbone);
        var cause = Assert.Single(topic.Sections!);
        Assert.Equal("原因分析", cause.Title);
        Assert.Equal("Certificate expired", Assert.Single(cause.Items).Text);
        var lines = Times.Select(time => new TranscriptLine { T = time }).ToList();
        var prompt = NotesPrompt.Build(notes, lines, 4, "English", false, template: t);
        Assert.Contains("原因分析", prompt);
        Assert.DoesNotContain("fishbone", prompt);
    }
}
