using System.Text.Json;
using HuiYi.Cli;
using HuiYi.Speech;

namespace HuiYi.Tests;

/// The app-side commands run directly against a fake app, without a pipe.
public sealed class CliCommandsTests : IDisposable
{
    private const string A = "20261201-100000-aaaa";
    private const string B = "20261201-110000-aabb";
    private const string C = "20261202-090000-cccc";
    private const string D = "20261130-090000-dddd";
    private readonly FakeCliApp app = new();
    private readonly string media = Path.Combine(Path.GetTempPath(), "HuiYi-cli-media-" + Guid.NewGuid().ToString("N")[..8] + ".mp3");

    public CliCommandsTests()
    {
        app.Add(A, "周会", null, "第一句");
        app.Add(B, "复盘", null, "第二句");
        var notes = new MeetingNotes
        {
            Summary = "s",
            Todos = [new() { Text = "发邮件", Owner = "小王" }, new() { Text = "写报告", Done = true }],
        };
        app.Add(C, "评审", notes, "预算批了");
        // The way notes look after a reload: the todos section and Todos hold separate copies of the same items.
        NoteItem[] Copies() => [new() { Text = "订会议室", Owner = "小李" }, new() { Text = "发纪要 ", Due = "周五" }];
        var twice = new MeetingNotes
        {
            Summary = "s",
            Sections = [new() { Key = "todos", Title = "待办", Style = "todo", Items = [.. Copies()] }],
            Todos = [.. Copies()],
        };
        app.Add(D, "复制的待办", twice, "一句");
        File.WriteAllBytes(media, [1, 2, 3]);
    }

    public void Dispose()
    {
        try { File.Delete(media); } catch (IOException) { }
        app.Dispose();
    }

    private async Task<List<CliMessage>> Run(string command, object args)
    {
        var sent = new List<CliMessage>();
        var json = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(args))!;
        await new CliCommands(app).Run(new CliRequest(command, json), m => { sent.Add(m); return Task.CompletedTask; },
            CancellationToken.None);
        return sent;
    }

    private async Task<CliMessage> Last(string command, object args) => (await Run(command, args))[^1];

    [Fact]
    public async Task EndsWithExactlyOneResultOrError()
    {
        var sent = await Run("status", new { });
        Assert.Single(sent, m => m.Kind is "result" or "error");
        Assert.Equal("result", sent[^1].Kind);
        Assert.Equal("9.9.9", sent[^1].Data!.Value.GetProperty("version").GetString());
    }

    [Fact]
    public async Task WritesAreOnDiskBeforeTheAnswer()
    {
        Assert.Equal("result", (await Last("rename", new { id = A, title = "新标题" })).Kind);
        Assert.Equal("新标题", new CliQuery(app.Roaming).Meeting(A).Value?.DisplayTitle);
    }

    [Fact]
    public async Task DeletingTheLiveMeetingSaysWhy()
    {
        await app.StartListening(null);
        var m = await Last("delete", new { ids = new[] { "live" }, yes = true });
        Assert.Equal("error", m.Kind);
        Assert.Equal(1, m.Code);
        Assert.Equal("the live meeting cannot be deleted", m.Text);
    }

    [Fact]
    public async Task AmbiguousIdListsCandidates()
    {
        var m = await Last("rename", new { id = "20261201", title = "x" });
        Assert.Equal("error", m.Kind);
        Assert.Equal(4, m.Code);
        Assert.Equal(2, m.Data!.Value.GetProperty("candidates").GetArrayLength());
    }

    [Fact]
    public async Task UnknownIdIsNotFound() => Assert.Equal(4, (await Last("rename", new { id = "nope", title = "x" })).Code);

    [Fact]
    public async Task MissingArgIsUsageError() => Assert.Equal(2, (await Last("rename", new { id = A })).Code);

    [Fact]
    public async Task LatestUsesTheInMemoryStore()
    {
        Assert.Equal("result", (await Last("rename", new { id = "latest", title = "最新" })).Kind);
        Assert.Equal("最新", app.Store.Get(C)!.Title);
    }

    [Fact]
    public async Task TodoDoneAndUndone()
    {
        var m = await Last("todo", new { id = C, index = 1, done = true });
        Assert.Equal("result", m.Kind);
        Assert.True(app.Store.Get(C)!.Notes!.Todos[0].Done);
        await Last("todo", new { id = C, index = 2, done = false });
        Assert.Null(app.Store.Get(C)!.Notes!.Todos[1].Done);
    }

    [Fact]
    public async Task TodoMarksEveryCopyAndIsHarmlessTwice()
    {
        Assert.Equal(2, new CliQuery(app.Roaming).Todos(D, true).Count);
        for (var i = 0; i < 2; i++)
        {
            var m = await Last("todo", new { id = D, index = 2, done = true });
            Assert.Equal("result", m.Kind);
            Assert.Equal("发纪要", m.Data!.Value.GetProperty("text").GetString());
            var n = app.Store.Get(D)!.Notes!;
            Assert.True(n.Todos[1].Done);
            Assert.True(n.Sections![0].Items[1].Done);
            Assert.Null(n.Todos[0].Done);
        }
        var todos = new CliQuery(app.Roaming).Todos(D, true);
        Assert.Equal(2, todos.Count);
        Assert.True(todos[1].Done);
        await Last("todo", new { id = D, index = 2, done = false });
        var after = app.Store.Get(D)!.Notes!;
        Assert.Null(after.Todos[1].Done);
        Assert.Null(after.Sections![0].Items[1].Done);
    }

    [Fact]
    public async Task TodoReportsFailureWhenTheMeetingCannotBeSaved()
    {
        var blocked = Path.Combine(app.Store.Folder(C), "session.json.tmp");
        Directory.CreateDirectory(blocked);
        var message = await Last("todo", new { id = C, index = 1, done = true });
        Assert.Equal("error", message.Kind);
        Assert.Equal(CliExit.Failed, message.Code);
        Assert.Null(app.Store.Get(C)!.Notes!.Todos[0].Done);
    }

    [Fact]
    public async Task TodoIndexOutOfRangeIsNotFound()
    {
        Assert.Equal(4, (await Last("todo", new { id = C, index = 3, done = true })).Code);
        Assert.Equal(4, (await Last("todo", new { id = A, index = 1, done = true })).Code);
    }

    [Fact]
    public async Task NotesWithoutAiServiceFail()
    {
        var m = await Last("notes.generate", new { id = A });
        Assert.Equal("error", m.Kind);
        Assert.Equal(1, m.Code);
        Assert.Equal("no AI service configured", m.Text);
    }

    [Fact]
    public async Task AskWithoutAiServiceFails() =>
        Assert.Equal("no AI service configured", (await Last("ask", new { id = A, question = "说了什么" })).Text);

    [Fact]
    public async Task GroupsMoveArchiveRestore()
    {
        Assert.Equal("result", (await Last("group.create", new { name = "项目" })).Kind);
        Assert.Equal("result", (await Last("move", new { ids = new[] { A, B }, group = "项目" })).Kind);
        var g = app.Store.Groups.Single();
        Assert.Equal(g.Id, app.Store.GroupOf(A));
        Assert.Equal(1, (await Last("group.delete", new { group = "项目" })).Code);
        Assert.Equal("result", (await Last("group.rename", new { group = "项", name = "新项目" })).Kind);
        Assert.Equal("新项目", app.Store.Groups.Single().Name);
        await Last("archive", new { ids = new[] { A } });
        Assert.True(app.Store.IsArchived(A));
        await Last("restore", new { ids = new[] { A } });
        Assert.False(app.Store.IsArchived(A));
        await Last("move", new { ids = new[] { A, B }, group = "" });
        Assert.Null(app.Store.GroupOf(A));
        Assert.Equal("result", (await Last("group.delete", new { group = "新项目" })).Kind);
        Assert.Empty(app.Store.Groups);
    }

    [Theory]
    [InlineData("  访谈  ", "访谈", true)]
    [InlineData(null, "导入的会", false)]
    [InlineData("   ", "导入的会", false)]
    public async Task ImportPublishesTheGroupedMeetingAndExportsItsTranscriptOnce(string? title, string expectedTitle, bool renamed)
    {
        var group = app.Store.CreateGroup("导入");
        var folder = Directory.CreateDirectory(Path.Combine(app.Roaming, "exports"));
        app.Store.SetGroupExportBinding(group.Id, new(folder.FullName, MeetingDraft.Transcript));
        var before = app.Store.All.Count;

        var sent = await Run("import", new { file = media, title, group = group.Name });
        Assert.Contains(sent, m => m.Kind == "progress");
        Assert.Equal("result", sent[^1].Kind);
        var result = sent[^1].Data!.Value;
        var id = result.GetProperty("id").GetString()!;
        Assert.Equal(expectedTitle, result.GetProperty("title").GetString());

        var reloaded = new SessionStore(Path.Combine(app.Roaming, "Sessions"));
        Assert.Equal(before + 1, reloaded.All.Count);
        Assert.Equal(group.Id, reloaded.GroupOf(id));
        var saved = reloaded.Get(id)!;
        Assert.Equal(expectedTitle, saved.Title);
        Assert.Equal(renamed, saved.Renamed);

        await app.Store.WaitGroupExportsAsync();
        var path = Assert.Single(Directory.GetFiles(folder.FullName, "*.md", SearchOption.AllDirectories));
        Assert.Equal(saved.SuggestedFileName(".md"), Path.GetFileName(path));
        var markdown = File.ReadAllText(path);
        Assert.Contains($"# {expectedTitle}", markdown);
        Assert.Contains("导入的内容", markdown);
    }

    [Theory]
    [InlineData(false, CliExit.NotFound, "group not found: 导入")]
    [InlineData(true, CliExit.Failed, "The group is archived.")]
    public async Task ImportRejectsUnavailableGroupBeforeRecognition(bool archived, int code, string error)
    {
        if (archived)
        {
            var group = app.Store.CreateGroup("导入");
            app.Store.SetGroupArchived(group.Id, true);
        }
        var before = app.Store.All.Count;
        var response = Assert.Single(await Run("import", new { file = media, group = "导入" }));
        Assert.Equal("error", response.Kind);
        Assert.Equal(code, response.Code);
        Assert.Equal(error, response.Text);
        Assert.Empty(app.Imported);
        Assert.Equal(before, app.Store.All.Count);
    }

    [Fact]
    public async Task ImportNeedsAnAbsoluteExistingFile()
    {
        Assert.Equal(2, (await Last("import", new { file = "relative.mp3" })).Code);
        Assert.Equal(4, (await Last("import", new { file = media + ".missing" })).Code);
        Assert.Empty(app.Imported);
    }

    [Fact]
    public async Task TranscribeReturnsTheSessionWithoutSaving()
    {
        var before = app.Store.All.Count;
        var m = await Last("transcribe", new { file = media });
        Assert.Equal("result", m.Kind);
        var s = m.Data!.Value.Deserialize<Session>(Json.Options)!;
        Assert.Equal("你好", s.Lines.Single().Src);
        Assert.Equal(before, app.Store.All.Count);
    }

    [Fact]
    public async Task FollowLinesAreFinalWhenTranslationIsOff()
    {
        app.Settings.TranslationOn = false;
        await app.StartListening(null);
        app.Say("你好", "zh-CN", "en");
        var sent = await Follow();
        var line = Assert.Single(sent, m => m.Kind == "line");
        Assert.True(line.Data!.Value.GetProperty("final").GetBoolean());
        Assert.Equal("result", sent[^1].Kind);
    }

    [Fact]
    public async Task FollowSendsWaitingLinesAsFinalWhenRecordingStops()
    {
        app.Settings.TranslationOn = true;
        await app.StartListening(null);
        app.Say("你好", "zh-CN", "en");
        var lines = (await Follow()).Where(m => m.Kind == "line").Select(m => m.Data!.Value).ToList();
        Assert.Equal(2, lines.Count);
        Assert.Equal(lines[0].GetProperty("id").GetString(), lines[1].GetProperty("id").GetString());
        Assert.False(lines[0].GetProperty("final").GetBoolean());
        Assert.True(lines[1].GetProperty("final").GetBoolean());
    }

    /// Follows from the start and stops recording when the first line arrives.
    private async Task<List<CliMessage>> Follow()
    {
        var sent = new List<CliMessage>();
        var json = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("{\"fromStart\":true}")!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await new CliCommands(app).Run(new CliRequest("follow", json), async m =>
        {
            sent.Add(m);
            if (m.Kind == "line" && app.IsListening) await app.StopListening();
        }, timeout.Token);
        return sent;
    }

    [Fact]
    public async Task MediaFailuresAreEnglishAndNeverQuoteTheSystem()
    {
        app.MediaFailure = () => new MediaImportException(MediaFailure.NoSpeech);
        Assert.Equal("import failed: no speech was recognized in the file", (await Last("import", new { file = media })).Text);
        Assert.Equal("transcription failed: no speech was recognized in the file",
            (await Last("transcribe", new { file = media })).Text);
        app.MediaFailure = () => new IOException("拒绝访问 /Users/x/secret.mp3");
        Assert.Equal("import failed (IOException)", (await Last("import", new { file = media })).Text);
        app.MediaFailure = () => new TaskCanceledException();
        var m = await Last("import", new { file = media });
        Assert.Equal(1, m.Code);
        Assert.Equal("timed out", m.Text);
    }

    [Fact]
    public async Task StoreRuleMessagesLeaveOutTheParameterName()
    {
        await Last("group.create", new { name = "项目" });
        var m = await Last("group.create", new { name = "项目" });
        Assert.Equal(1, m.Code);
        Assert.Equal("Group names must be nonempty and unique.", m.Text);
    }

    [Fact]
    public async Task StartAndStop()
    {
        Assert.Equal("result", (await Last("start", new { })).Kind);
        Assert.True(app.IsListening);
        Assert.Equal(1, (await Last("start", new { })).Code);
        Assert.Equal("result", (await Last("stop", new { })).Kind);
        Assert.False(app.IsListening);
    }
}
