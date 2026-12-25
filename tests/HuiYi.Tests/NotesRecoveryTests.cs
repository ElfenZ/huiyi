using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HuiYi;

namespace HuiYi.Tests;

public class NotesRecoveryTests
{
    [Theory]
    [InlineData("unchanged", true)]
    [InlineData("changed evidence", false)]
    [InlineData("known stale", false)]
    [InlineData("ambiguous legacy", false)]
    public void UpgradeOnlyCarriesAUniqueExactLegacyTask(string variant, bool carries)
    {
        var folder = Directory.CreateTempSubdirectory("huiyi-notes-legacy-");
        try
        {
            var store = new SessionStore(folder.FullName);
            var session = store.Begin();
            session.Lines = [new() { Id = "one", T = 60, Src = "Mia will send the report Friday." },
                new() { Id = "two", T = 90, Src = "Mia will send the report Friday." }];
            store.End();
            var template = NoteTemplates.BuiltIn[0].CopyAsMine("Actions fixture");
            const string raw = """
                {"summary":"Delivery review","topics":[],"sections":{"todos":[{"text":"Send the report","owner":"Mia","due":"Friday","accepted":true,"evidence":["L1"]}]},"terms":[]}
                """;
            MeetingNotes Read(string json) => NotesPrompt.Parse(json, [60, 90], 0, template)!;
            var old = Read(raw);
            store.SetNotes(session.Id, old);
            Assert.True(store.SetTodoDone(session.Id, "Send the report", "Mia", "Friday", true));
            old = store.Get(session.Id)!.Notes!;
            if (variant == "ambiguous legacy")
                old.Sections!.Single(s => s.Key == "todos").Items.Add(new() { Text = "Send the report", Owner = "Mia", Due = "Friday", EvidenceLines = [2] });
            if (variant == "known stale")
                store.Get(session.Id)!.LocalTranscript = new(Guid.NewGuid(), null, true, GlossaryCorrectionDrafts: true);
            store.SaveNow(session.Id);
            store.Flush();
            store = new SessionStore(folder.FullName);
            var snapshot = store.Snapshot(session.Id)!;
            Assert.Null(snapshot.Notes!.InputLineStamps);
            var next = Read(variant == "changed evidence" ? raw.Replace("L1", "L2") : raw);
            next.InputLineStamps = NotesInput.LineStamps(snapshot.Lines, new Dictionary<int, string>());
            next.UpdatedAt = DateTime.UtcNow;
            next.Covered = 2;
            next.Final = true;
            Assert.True(store.TrySetGeneratedNotes(snapshot, next));
            var saved = new SessionStore(folder.FullName).Snapshot(session.Id)!;
            Assert.Equal(carries, Assert.Single(saved.Notes!.Todos).Done == true);
            store.Flush();
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void AStaleDraftAfterUndoDoesNotParticipateInTodoCenterReadsOrWrites()
    {
        var folder = Directory.CreateTempSubdirectory("huiyi-notes-todo-stale-");
        try
        {
            var store = new SessionStore(folder.FullName);
            var session = store.Begin();
            session.Lines = [new() { Id = "one", T = 1, Src = "I will check the report." }];
            store.SetNotes(session.Id, new MeetingNotes { Todos = [new() { Text = "Check the report" }] });
            store.End();
            Assert.True(store.TrySetTodoCenterInclusion(session.Id, true));
            var key = TodoIdentity.Of(Assert.Single(TodoCenter.Collect(store)));
            store.Get(session.Id)!.LocalTranscript = new(Guid.NewGuid(), null, true, GlossaryCorrectionDrafts: true);
            store.SaveNow(session.Id);
            store.Flush();
            store = new SessionStore(folder.FullName);
            Assert.Empty(TodoCenter.Collect(store));
            Assert.Equal(0, TodoCenter.CountIncludedPending(store));
            Assert.False(store.SetTodoDone(session.Id, "Check the report", null, null, true));
            Assert.False(store.TrySetTodoCenterInclusion(session.Id, false));
            var result = store.UpdateIncludedTodos([key], true);
            Assert.Equal(1, result.Skipped);
            Assert.Equal(0, result.Updated);
            Assert.Null(Assert.Single(store.Get(session.Id)!.Notes!.Todos).Done);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void AmbiguousImportedTasksCannotBeCheckedAsOneAction()
    {
        var folder = Directory.CreateTempSubdirectory("huiyi-notes-ambiguous-todo-");
        try
        {
            var store = new SessionStore(folder.FullName);
            var session = store.Begin();
            session.Lines = [new() { Id = "one", T = 1, Src = "I will send the operations report." },
                new() { Id = "two", T = 2, Src = "I will send the compliance report." }];
            store.End();
            NoteTopic Topic(int id) => new()
            {
                FirstLine = id, EvidenceLines = [id], Sections = [new() { Key = "todos", Style = "todo", Items =
                    [new() { Text = "Send the report", Owner = "Mia", Due = "Friday", EvidenceLines = [id] }] }],
            };
            store.SetNotes(session.Id, new MeetingNotes { Topics = [Topic(1), Topic(2)] });
            Assert.True(store.TrySetTodoCenterInclusion(session.Id, true));
            Assert.Empty(TodoCenter.Collect(store));
            Assert.Equal(0, TodoCenter.CountIncludedPending(store));
            Assert.False(store.SetTodoDone(session.Id, "Send the report", "Mia", "Friday", true));
            var identity = new TodoIdentity(session.Id, TodoCenter.ItemKey("Send the report", "Mia", "Friday"));
            Assert.Equal(1, store.UpdateIncludedTodos([identity], true).Skipped);
            Assert.All(TodoCenter.RawItems(store.Get(session.Id)!.Notes!), item => Assert.Null(item.Done));
            store.Flush();
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void FailedSaveDoesNotPublishAMigratedCompletionOperation()
    {
        var folder = Directory.CreateTempSubdirectory("huiyi-notes-atomic-");
        try
        {
            var store = new SessionStore(folder.FullName);
            var session = store.Begin();
            session.Lines = [new() { Id = "one", T = 60, Src = "Mia will send the report Friday." }];
            store.End();
            var template = NoteTemplates.BuiltIn[0].CopyAsMine("Actions fixture");
            const string raw = """
                {"summary":"Delivery review","topics":[],"sections":{"todos":[{"text":"Send the report","owner":"Mia","due":"Friday","accepted":true,"evidence":["L1"]}]},"terms":[]}
                """;
            MeetingNotes Output()
            {
                var notes = NotesPrompt.Parse(raw, [60], 0, template)!;
                notes.InputLineStamps = NotesInput.LineStamps(session.Lines, new Dictionary<int, string>());
                notes.UpdatedAt = DateTime.UtcNow;
                notes.Covered = 1;
                notes.Final = true;
                return notes;
            }
            Assert.True(store.TrySetGeneratedNotes(store.Snapshot(session.Id)!, Output()));
            Assert.True(store.SetTodoDone(session.Id, "Send the report", "Mia", "Friday", true));
            var old = store.Snapshot(session.Id)!;
            var file = Path.Combine(store.SessionFolder(session.Id), "session.json");
            var initial = File.ReadAllText(file);
            var version = store.MeetingEditVersion;
            var blocker = Directory.CreateDirectory(file + ".tmp");
            template.Sections.Single(s => s.Key == "todos").Owner = false;
            var error = Record.Exception(() => store.TrySetGeneratedNotes(old, Output()));
            Assert.True(error is IOException or UnauthorizedAccessException);
            Assert.Equal(version, store.MeetingEditVersion);
            Assert.Same(old.Notes, store.Get(session.Id)!.Notes);
            Assert.Equal(initial, File.ReadAllText(file));
            var targetKey = TodoCenter.ItemKey("Send the report", null, "Friday");
            Assert.DoesNotContain(targetKey, store.Get(session.Id)!.TodoCompletionEdits!.Keys);
            blocker.Delete();
            Assert.True(store.TrySetGeneratedNotes(old, Output()));
            var saved = new SessionStore(folder.FullName).Get(session.Id)!;
            Assert.True(saved.TodoCompletionEdits![targetKey].Done);
            var task = Assert.Single(saved.Notes!.Todos);
            Assert.Null(task.Owner);
            Assert.True(task.Done);
            store.Flush();
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public async Task SegmentRejectsAnOutOfScopeCitationEvenBesideAValidOne()
    {
        var template = NoteTemplates.BuiltIn[0].CopyAsMine("Actions fixture");
        var lines = new TranscriptLine[]
        {
            new() { Id = "one", Src = "Mia will send the report." + new string('x', 50000) },
            new() { Id = "two", Src = "A separate discussion." },
        };
        var invalid = 0;
        var failure = await Assert.ThrowsAsync<AiException>(() => NotesBatch.Generate(lines, "English", null, template,
            DateTime.UtcNow, prompt =>
            {
                if (prompt.Contains("[L2 ")) return Task.FromResult("""{"summary":"Meeting summary","topics":[],"sections":{},"terms":[]}""");
                Interlocked.Increment(ref invalid);
                return Task.FromResult("""
                    {"summary":"Meeting summary","topics":[],"sections":{"todos":[{"text":"Send the report","owner":"Mia","accepted":true,"evidence":["L1","L2"]}]},"terms":[]}
                    """);
            }));
        Assert.Equal(AiFailure.Parse, failure.Failure);
        Assert.Equal("notes:segment:evidence", failure.Detail);
        Assert.True(invalid >= 3); // A second worker may already be validating its own segment.
    }

    [Fact]
    public async Task SegmentRejectsACitationToAnUnrelatedLineInTheSamePart()
    {
        var template = NoteTemplates.BuiltIn[0].CopyAsMine("Actions fixture");
        var lines = new TranscriptLine[]
        {
            new() { Id = "one", Src = "Mia: I will send the report on Friday." },
            new() { Id = "two", Src = "The next discussion is about VPN accounts." },
        };
        var calls = 0;
        var failure = await Assert.ThrowsAsync<AiException>(() => NotesBatch.Generate(lines, "English", null, template,
            DateTime.UtcNow, prompt =>
            {
                calls++;
                Assert.Contains("[L1 ", prompt);
                Assert.Contains("[L2 ", prompt);
                return Task.FromResult("""
                    {"summary":"Meeting summary","topics":[],"sections":{"todos":[{"text":"Send the report","owner":"Mia","due":"Friday","accepted":true,"evidence":["L2"]}]},"terms":[]}
                    """);
            }));
        Assert.Equal("notes:final:evidence", failure.Detail);
        Assert.Equal(3, calls);
    }

    [Theory]
    [InlineData("Mia will send the report.", "Friday, I promise.")]
    [InlineData("Mia will send the report Friday.", "The VPN password expires Monday.")]
    public async Task SegmentChecksMixedCitationsStructurallyWithoutDemandingFullTextOnEachLine(string firstLine, string secondLine)
    {
        var template = NoteTemplates.BuiltIn[0].CopyAsMine("Citation shape fixture");
        var lines = new TranscriptLine[]
        {
            new() { Id = "one", T = 1, Src = firstLine },
            new() { Id = "two", T = 2, Src = secondLine },
        };
        var notes = await NotesBatch.Generate(lines, "English", null, template, DateTime.UtcNow, prompt =>
        {
            Assert.Contains("[L1 ", prompt);
            Assert.Contains("[L2 ", prompt);
            return Task.FromResult("""
                {"summary":"Meeting summary","topics":[],"sections":{"todos":[{"text":"Send the report","owner":"Mia","due":"Friday","accepted":true,"evidence":["L1","L2"]}]},"terms":[]}
                """);
        });
        // Both references exist and one contains the literal anchor; this alone cannot say if the
        // second line is part of the commitment or unrelated. Do not silently remove either one.
        Assert.Equal([1, 2], Assert.Single(notes.Todos).EvidenceLines);
    }

    [Theory]
    [InlineData("shared", true)]
    [InlineData("disjoint", false)]
    [InlineData("disjoint duplicates", false)]
    [InlineData("unrelated extra citation", false)]
    public async Task AcrossTopicsOneActionRequiresSharedOriginalEvidence(string variant, bool accepted)
    {
        var template = NoteTemplates.Find("project-delivery", []).CopyAsMine("Two topic fixture");
        template.Summary = false;
        template.Terms = false;
        var lines = new TranscriptLine[]
        {
            new() { Id = "one", T = 1, Src = "Mia will send the report Friday. " + new string('x', 8000) },
            new() { Id = "two", T = 2, Src = "Mia will send the report Friday. " + new string('y', 16000) + " Mia will send the report Friday." },
            new() { Id = "three", T = 3, Src = "Mia will send the report Friday." },
            new() { Id = "four", T = 4, Src = "Update the VPN password." },
        };
        var shared = !variant.StartsWith("disjoint", StringComparison.Ordinal);
        static string Reply(params (int Topic, int[]? Cites)[] parts) => System.Text.Json.JsonSerializer.Serialize(new
        {
            topics = parts.Select(p => new
            {
                id = $"L{p.Topic}", title = $"Topic {p.Topic}", summary = "Delivery status", evidence = new[] { $"L{p.Topic}" },
                points = Array.Empty<string>(), sections = new { todos = p.Cites == null ? [] : new[]
                {
                    new { text = "Send the report", owner = "Mia", due = "Friday", accepted = true,
                        evidence = p.Cites.Select(id => $"L{id}") },
                } },
            }),
        });
        Task<MeetingNotes> Run() => NotesBatch.Generate(lines, "English", null, template, DateTime.UtcNow, prompt =>
        {
            if (prompt.Contains("[L1 ")) return Task.FromResult(Reply((1, shared ? [1, 2] : [1])));
            Assert.Contains("[L2 ", prompt);
            Assert.Contains("[L3 ", prompt);
            return Task.FromResult(Reply((3, shared ? [2, 3] : [3])));
        }, finalChat: prompt =>
        {
            Assert.Contains("Ordered partial notes (JSON)", prompt);
            return Task.FromResult(Reply((1, variant == "unrelated extra citation" ? [1, 2, 3, 4] : shared ? [1, 3] : [1]),
                (3, variant == "disjoint duplicates" ? [3] : null)));
        });
        if (!accepted)
        {
            var error = await Assert.ThrowsAsync<AiException>(Run);
            Assert.Equal("notes:final:items", error.Detail);
            return;
        }
        var notes = await Run();
        Assert.Equal(2, notes.Topics.Count);
        var task = Assert.Single(TodoCenter.Items(notes));
        Assert.Equal([1, 2, 3], task.EvidenceLines);
        Assert.Single(notes.Topics[0].Sections!.Single().Items);
        Assert.Empty(notes.Topics[1].Sections!.SelectMany(section => section.Items));
    }

    [Theory]
    [InlineData("Japanese", "マイクは別室に置く", "申込書は金曜日に公開する")]
    [InlineData("German", "Das Mikrofon bleibt im Nebenraum", "Anmeldungen öffnen am Freitag")]
    public async Task MergeCanSelectOriginalPointsByReferenceWithoutEchoingTheText(string language, string first, string second)
    {
        var template = NoteTemplates.Find("project-delivery", []).CopyAsMine("Source references fixture");
        template.Summary = false;
        template.Terms = false;
        var lines = new TranscriptLine[]
        {
            new() { Id = "one", T = 1, Src = first + " " + new string('x', 14000) },
            new() { Id = "two", T = 2, Src = new string('y', 14000) + " " + second },
        };
        var finalCalls = 0;
        string[] firstIds = [];
        var notes = await NotesBatch.Generate(lines, language, null, template, DateTime.UtcNow, prompt =>
        {
            Assert.DoesNotContain("\"source\"", prompt);
            var id = prompt.Contains("[L1 ") ? "L1" : "L2";
            var text = id == "L1" ? first : second;
            var evidence = new[] { id };
            return Task.FromResult(System.Text.Json.JsonSerializer.Serialize(new
            {
                topics = new[] { new { id, title = text, summary = text, evidence,
                    points = new[] { new { text, evidence } }, sections = new JsonObject() } },
            }));
        }, finalChat: prompt =>
        {
            finalCalls++;
            var topics = new JsonArray();
            foreach (var child in prompt.Split('\n').Where(line => line.StartsWith("{\"title\":")))
                foreach (var topic in JsonNode.Parse(child)!["topics"]!.AsArray()) topics.Add(topic!.DeepClone());
            var ids = topics.Select(topic => topic!["points"]![0]!["source"]!.GetValue<string>()).ToArray();
            Assert.Equal(2, ids.Distinct().Count());
            if (finalCalls == 1) firstIds = ids;
            else Assert.Equal(firstIds, ids); // Retries reference exactly the same supplied points.
            for (var i = 0; i < topics.Count; i++)
            {
                // The first reply swaps valid ids across topics; the retry selects, rather than rewrites, both points.
                topics[i]!["points"] = new JsonArray(new JsonObject { ["source"] = ids[finalCalls == 1 ? 1 - i : i] });
            }
            return Task.FromResult(new JsonObject { ["topics"] = topics }.ToJsonString());
        });
        Assert.Equal(2, finalCalls);
        Assert.Collection(notes.Topics,
            topic => { Assert.Equal(first, Assert.Single(topic.Points)); Assert.Equal([1], Assert.Single(topic.PointEvidenceLines!)); },
            topic => { Assert.Equal(second, Assert.Single(topic.Points)); Assert.Equal([2], Assert.Single(topic.PointEvidenceLines!)); });
        Assert.DoesNotContain("\"source\"", NotesPrompt.Context(notes, template));
    }

    [Theory]
    [InlineData("items", "missing citation")]
    [InlineData("discussion", "missing citation")]
    [InlineData("items", "empty citations")]
    [InlineData("discussion", "empty citations")]
    [InlineData("discussion", "formatting only")]
    [InlineData("discussion", "unproven paraphrase")]
    [InlineData("discussion", "contradiction with source")]
    [InlineData("discussion", "unknown source")]
    [InlineData("items", "missing fact")]
    [InlineData("discussion", "missing fact")]
    [InlineData("discussion", "missing topic")]
    [InlineData("discussion", "unrelated citation")]
    [InlineData("discussion", "unsupported rewrite")]
    [InlineData("items", "wrong owner")]
    [InlineData("items", "wrong deadline")]
    [InlineData("items", "unrelated citation")]
    public async Task ProjectDeliveryMergeOnlyRepairsGroundedMatches(string stage, string variant)
    {
        var template = NoteTemplates.Find("project-delivery", []).CopyAsMine("Delivery fixture");
        template.Summary = false;
        template.Terms = false;
        template.Sections.Add(new() { Key = "actions", Title = "Actions", Style = "todo", Owner = true, Due = true, Placement = NoteSectionPlacement.Meeting });
        if (variant == "missing topic")
            template.Sections.Add(new() { Key = "capacity", Title = "Capacity", Placement = NoteSectionPlacement.Topic });
        var lines = Enumerable.Range(1, 820).Select(i => new TranscriptLine
        {
            Id = $"line{i}", T = i, Src = (i switch
            {
                1 => "Mia: I will send the report by Friday and back up the database on Monday. Capacity is limited. We need a pilot.",
                100 => "Mia: I will send the report by Friday. Capacity is limited.",
                _ => "Scheduling background."
            }) + new string('x', 180)
        }).ToList();
        var intermediateCalls = 0;
        var finalCalls = 0;
        JsonNode Point(string text, int id) => new JsonObject { ["text"] = text, ["evidence"] = new JsonArray($"L{id}") };
        JsonNode Item(string text, string due, int id)
        {
            var item = Point(text, id);
            item["owner"] = "Mia";
            item["due"] = due;
            item["accepted"] = true;
            return item;
        }
        JsonNode Topic(int id, JsonArray points) => new JsonObject
        {
            ["id"] = $"L{id}", ["title"] = "Rollout", ["summary"] = "They reviewed the rollout.",
            ["evidence"] = new JsonArray($"L{id}"), ["points"] = points,
            ["sections"] = variant == "missing topic"
                ? new JsonObject { ["capacity"] = new JsonArray(Point("Capacity is limited", id)) }
                : new JsonObject(),
        };
        string Answer(string prompt, bool final = false)
        {
            var topics = new JsonArray();
            var items = new JsonArray();
            if (!prompt.Contains("Ordered partial notes (JSON)"))
            {
                foreach (var id in Regex.Matches(prompt, @"\[L(1|100) ").Select(m => int.Parse(m.Groups[1].Value)).Distinct())
                {
                    var points = new JsonArray(Point("Capacity is limited", id));
                    if (id == 1) points.Add(Point("We need a pilot", id));
                    topics.Add(Topic(id, points));
                    items.Add(Item("Send the report", "Friday", id));
                    if (id == 1) items.Add(Item("Back up the database", "Monday", id));
                }
            }
            else
            {
                foreach (var child in prompt.Split('\n').Where(line => line.StartsWith("{\"title\":")))
                {
                    var parsed = JsonNode.Parse(child)!;
                    foreach (var topic in parsed["topics"]!.AsArray()) topics.Add(topic!.DeepClone());
                    foreach (var item in parsed["sections"]?["actions"]?.AsArray() ?? []) items.Add(item!.DeepClone());
                }
                if (topics.Count > 1)
                {
                    foreach (var topic in topics) topic!["id"] = "L1";
                }
                if (final) finalCalls++;
                if (!final && stage == "items" && items.Count == 3)
                {
                    intermediateCalls++;
                    items.RemoveAt(items.Count - 1);
                    if (variant == "empty citations") items[0]!["evidence"] = new JsonArray();
                    if (variant == "missing fact") items.RemoveAt(1);
                    if (variant == "wrong owner") items[0]!["owner"] = "Bo";
                    if (variant == "wrong deadline") items[0]!["due"] = "Monday";
                    if (variant == "unrelated citation") items[0]!["evidence"]!.AsArray().Add("L2");
                }
                if (final && stage == "discussion")
                {
                    var points = topics[0]!["points"]!.AsArray();
                    if (variant == "missing fact") points.Remove(points.Single(p => p!["text"]!.GetValue<string>() == "We need a pilot"));
                    else if (variant == "missing topic") topics.Clear();
                    else if (variant is "formatting only" or "unproven paraphrase")
                    {
                        var point = points.Single(p => p!["text"]!.GetValue<string>() == "Capacity is limited")!.AsObject();
                        Assert.True(point.Remove("source"));
                        point["text"] = variant == "formatting only" ? "capacity  IS limited。" : "Capacity is restricted";
                    }
                    else if (variant == "empty citations")
                        points.Single(p => p!["text"]!.GetValue<string>() == "Capacity is limited")!["evidence"] = new JsonArray();
                    else if (variant is "unsupported rewrite" or "contradiction with source")
                    {
                        var point = points.Single(p => p!["text"]!.GetValue<string>() == "We need a pilot")!.AsObject();
                        Assert.NotNull(point["source"]);
                        if (variant == "unsupported rewrite") point.Remove("source");
                        point["text"] = "We should skip the pilot";
                    }
                    else if (variant == "unknown source")
                        points.Single(p => p!["text"]!.GetValue<string>() == "We need a pilot")!["source"] = "P99999";
                    else if (variant == "unrelated citation")
                        points.Single(p => p!["text"]!.GetValue<string>() == "We need a pilot")!["evidence"]!.AsArray().Add("L100");
                    else
                    {
                        topics[0]!["evidence"] = new JsonArray("L1");
                        points.Single(p => p!["text"]!.GetValue<string>() == "Capacity is limited")!["evidence"] = new JsonArray("L1");
                    }
                }
            }
            return new JsonObject { ["topics"] = topics, ["sections"] = new JsonObject { ["actions"] = items } }.ToJsonString();
        }
        Task<MeetingNotes> Run() => NotesBatch.Generate(lines, "English", null, template, DateTime.UtcNow,
            p => Task.FromResult(Answer(p)), p => Task.FromResult(Answer(p, final: true)));
        if (variant is not ("missing citation" or "empty citations" or "formatting only" or "missing topic"))
        {
            var error = await Assert.ThrowsAsync<AiException>(Run);
            Assert.Equal(AiFailure.Parse, error.Failure);
            Assert.Equal(stage == "items" ? "notes:merge:items" : "notes:final:discussion", error.Detail);
            Assert.Equal(stage == "items" ? 3 : 0, intermediateCalls);
            Assert.Equal(stage == "discussion" ? 3 : 0, finalCalls);
            return;
        }
        var notes = await Run();
        Assert.Equal(stage == "items" ? 1 : 0, intermediateCalls);
        Assert.Equal(variant == "missing topic" ? 3 : 1, finalCalls);
        var topic = Assert.Single(notes.Topics);
        if (variant == "missing topic")
        {
            var section = Assert.Single(topic.Sections!, s => s.Key == "capacity");
            var item = Assert.Single(section.Items);
            Assert.Equal("Capacity is limited", item.Text);
            Assert.Equal([1, 100], item.EvidenceLines);
        }
        Assert.Equal([1, 100], topic.EvidenceLines);
        Assert.Equal(["Capacity is limited", "We need a pilot"], topic.Points);
        Assert.Equal([1, 100], topic.PointEvidenceLines![0]);
        Assert.Collection(notes.Todos,
            item => { Assert.Equal("Send the report", item.Text); Assert.Equal("Mia", item.Owner); Assert.Equal("Friday", item.Due); Assert.Equal([1, 100], item.EvidenceLines); },
            item => { Assert.Equal("Back up the database", item.Text); Assert.Equal("Mia", item.Owner); Assert.Equal("Monday", item.Due); Assert.Equal([1], item.EvidenceLines); });
    }
}
