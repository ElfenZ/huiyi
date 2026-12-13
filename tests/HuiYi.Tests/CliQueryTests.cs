using System.Text.Json;

namespace HuiYi.Tests;

public sealed class CliQueryTests : IDisposable
{
    private const string A = "20261201-100000-aaaa";
    private const string B = "20261201-110000-aabb";
    private const string C = "20261202-090000-cccc";
    private readonly string roaming = Path.Combine(Path.GetTempPath(), "HuiYi-cli-" + Guid.NewGuid().ToString("N"));

    public CliQueryTests()
    {
        var sessions = Path.Combine(roaming, "Sessions");
        Write(sessions, A, "周会纪要", [("预算讨论", 3.0)], notes: null);
        Write(sessions, B, "归档的会", [("旧事", 1.0)], notes: null);
        var notes = new MeetingNotes
        {
            Summary = "s",
            Todos =
            [
                new() { Text = "发邮件", Owner = "小王", Done = true },
                new() { Text = "写报告", Due = "周五" },
            ],
        };
        Write(sessions, C, "最新的会", [("预算已经批了", 5.5)], notes);
        File.WriteAllText(Path.Combine(sessions, "organization.json"), JsonSerializer.Serialize(new
        {
            groups = new[] { new { id = "g1", name = "周会" } },
            sessions = new Dictionary<string, object>
            {
                [A] = new { groupId = "g1", archived = false },
                [B] = new { archived = true },
            },
        }, Json.Options));
    }

    private static void Write(string sessions, string id, string title, (string Text, double T)[] lines, MeetingNotes? notes)
    {
        var date = DateTime.ParseExact(id[..15], "yyyyMMdd-HHmmss", null, System.Globalization.DateTimeStyles.AssumeUniversal |
            System.Globalization.DateTimeStyles.AdjustToUniversal);
        var s = new Session
        {
            Id = id, Title = title, StartedAt = date, EndedAt = date.AddMinutes(30), Notes = notes,
            Lines = lines.Select((l, i) => new TranscriptLine { Id = "l" + i, Src = l.Text, T = l.T }).ToList(),
        };
        Directory.CreateDirectory(Path.Combine(sessions, id));
        File.WriteAllText(Path.Combine(sessions, id, "session.json"), JsonSerializer.Serialize(s, Json.Options));
    }

    public void Dispose()
    {
        try { Directory.Delete(roaming, true); } catch (IOException) { }
    }

    private Cli.CliQuery Query() => new(roaming);

    [Fact]
    public void ListsNewestFirstWithoutArchived()
    {
        var rows = Query().Meetings(new());
        Assert.Equal([C, A], rows.Select(s => s.Id));
    }

    [Fact]
    public void AllIncludesArchived() => Assert.Equal(3, Query().Meetings(new(All: true)).Count);

    [Fact]
    public void GroupFilterByName() => Assert.Equal([A], Query().Meetings(new(Group: "周会")).Select(s => s.Id));

    [Fact]
    public void ResolvesUniquePrefix() => Assert.Equal(C, Query().Meeting("20261202").Value?.Id);

    [Fact]
    public void AmbiguousPrefixListsCandidates()
    {
        var r = Query().Meeting("20261201");
        Assert.Null(r.Value);
        Assert.Equal(2, r.Candidates.Count);
    }

    [Fact]
    public void LatestIsNewest() => Assert.Equal(C, Query().Meeting("latest").Value?.Id);

    [Fact]
    public void LiveUsesCallerIdWhenGiven()
    {
        Assert.Equal(A, Query().Meeting("live", A).Value?.Id);
        Assert.Null(Query().Meeting("live").Value);
    }

    [Fact]
    public void SearchFindsLineAcrossMeetings()
    {
        var hits = Query().Search("预算", 10);
        Assert.Equal(2, hits.Count);
        var hit = hits.First(h => h.MeetingId == C);
        Assert.Equal(5.5, hit.T);
        Assert.Equal("预算已经批了", hit.Text);
    }

    [Fact]
    public void TodoItemsCountEachItemOnce()
    {
        NoteItem[] Copies() => [new() { Text = "a", Owner = "x" }, new() { Text = "b " }];
        var notes = new MeetingNotes
        {
            Sections = [new() { Key = "todos", Style = "todo", Items = [.. Copies()] }],
            Todos = [.. Copies()],
        };
        notes.Todos[1].Done = true;
        var items = TodoCenter.Items(notes);
        Assert.Equal(["a", "b"], items.Select(i => i.Text));
        Assert.Null(items[0].Done);
        Assert.True(items[1].Done);
    }

    [Fact]
    public void TodosOpenOnlyByDefault()
    {
        Assert.Single(Query().Todos(null, false));
        Assert.Equal(2, Query().Todos(null, true).Count);
    }

    [Fact]
    public void TodosForOneMeetingOpenOnlyUnlessAll()
    {
        Assert.Single(Query().Todos(C, false));
        Assert.Equal(2, Query().Todos(C, true).Count);
    }

    [Fact]
    public void LiveGuessesMeetingWithoutEndOnDisk()
    {
        const string Live = "20261203-080000-dddd";
        var sessions = Path.Combine(roaming, "Sessions");
        Write(sessions, Live, "进行中", [("hi", 1.0)], notes: null);
        var file = Path.Combine(sessions, Live, "session.json");
        File.WriteAllText(file, File.ReadAllText(file).Replace("\"endedAt\":", "\"x\":"));
        Assert.Equal(Live, Query().Meeting("live").Value?.Id);
    }

    [Fact]
    public void MissingFolderIsEmptyAndNotCreated()
    {
        var missing = Path.Combine(roaming, "nowhere");
        Assert.Empty(new Cli.CliQuery(missing).Meetings(new()));
        Assert.False(Directory.Exists(missing));
    }

    [Fact]
    public void ListsBuiltInTemplates() => Assert.Contains(Query().Templates(), t => t.Id == NoteTemplates.DefaultId);
}
