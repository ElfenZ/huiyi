using System.Text.Json;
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
         "sections":{"decisions":[{"text":"Discard flat list", "evidence":["L1"]}]},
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
        Assert.True(legacy.Fishbone);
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
        Assert.Null(NotesPrompt.Parse(TopicReply.Replace("\"sections\":{\"decisions\":[{\"text\":\"Discard flat list\", \"evidence\":[\"L1\"]}]},", ""), Times, 0, t));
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
    public void SyncAndRegenerationKeepCompletionAcrossNestedAndCompatibilityViews()
    {
        var dir = Directory.CreateTempSubdirectory("huiyi-template-tests-");
        try
        {
            var store = new SessionStore(dir.FullName);
            var session = store.Begin();
            var t = Template();
            MeetingNotes Read() => NotesPrompt.Parse(TopicReply, Times, 0, t)!;
            store.Mutate(session.Id, s => s.Lines.AddRange(Times.Select((time, i) => new TranscriptLine { Id = $"line{i}", T = time, Src = "Synthetic discussion" })));
            store.SetNotes(session.Id, Read());
            store.End();
            Assert.True(store.TrySetTodoCenterInclusion(session.Id, true));
            Assert.True(store.SetTodoDone(session.Id, "Send the report", "Speaker 1", null, true));
            var checkedSession = new SessionStore(dir.FullName).Snapshot(session.Id)!;
            Assert.All(TodoCenter.RawItems(checkedSession.Notes!), item => Assert.True(item.Done));
            Assert.True(store.TrySetGeneratedNotes(store.Snapshot(session.Id)!, Read()));
            Assert.True(Assert.Single(TodoCenter.Collect(store)).Done);

            Assert.True(store.SetTodoDone(session.Id, "Send the report", "Speaker 1", null, false));
            var reopened = store.Snapshot(session.Id)!;
            var merged = SyncEngine.MergeSessions(reopened, checkedSession, preferLocal: false);
            Assert.Null(Assert.Single(TodoCenter.Items(merged.Notes!)).Done);
            Assert.All(TodoCenter.RawItems(merged.Notes!), item => Assert.Null(item.Done));
            Assert.True(store.TrySetGeneratedNotes(store.Snapshot(session.Id)!, Read()));
            Assert.False(Assert.Single(TodoCenter.Collect(store)).Done);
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
                {"topics":[{"id":"L1","title":"Review","evidence":["L1"],"sections":{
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
