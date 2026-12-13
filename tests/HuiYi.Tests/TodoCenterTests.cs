using HuiYi.Sync;
using Xunit;

namespace HuiYi.Tests;

public sealed class TodoCenterTests
{
    [Fact]
    public void Collect_DeduplicatesTodos_TogglePersists_AndExportsValidIcs()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"huiyi-todos-{Guid.NewGuid():N}");
        try
        {
            var store = new SessionStore(dir);
            var s = store.Begin();
            store.Mutate(s.Id, x =>
            {
                x.Title = "支付项目周会";
                x.StartedAt = new DateTime(2026, 12, 1, 6, 0, 0, DateTimeKind.Utc);
                x.Lines.Add(new TranscriptLine { Id = "l1", T = 10, Speaker = "them", Src = "周五前修复网关超时" });
                x.Notes = new MeetingNotes
                {
                    Summary = "讨论网关超时",
                    Todos =
                    [
                        new NoteItem { Text = "修复网关超时配置", Owner = "Daniel", Due = "12月4日（周五）" },
                        new NoteItem { Text = "同步发布说明", Owner = "Priya" },
                    ],
                    Sections =
                    [
                        new NoteSection
                        {
                            Key = "todos",
                            Title = "待办事项",
                            Style = "todo",
                            Items = [new NoteItem { Text = "修复网关超时配置", Owner = "Daniel", Due = "12月4日（周五）" }],
                        },
                    ],
                };
            });
            store.End();

            // Collect deduplicates the same item appearing in both Todos and Sections.
            var items = TodoCenter.Collect(store);
            Assert.Equal(2, items.Count);
            Assert.Equal("修复网关超时配置", items[0].Text);
            Assert.Equal(new DateTime(2026, 12, 4), items[0].DueDate);
            Assert.False(items[0].Done);

            // Toggle completion persists across disk reload.
            Assert.True(store.ToggleTodoDone(s.Id, "修复网关超时配置", "Daniel", "12月4日（周五）"));
            var reloaded = new SessionStore(dir);
            var after = TodoCenter.Collect(reloaded);
            Assert.Equal(2, after.Count);
            // Unfinished items sort before completed items.
            Assert.Equal("同步发布说明", after[0].Text);
            Assert.False(after[0].Done);
            Assert.Equal("修复网关超时配置", after[1].Text);
            Assert.True(after[1].Done);

            // Export RFC 5545 .ics calendar.
            var ics = TodoCenter.ExportIcs(after);
            Assert.Contains("BEGIN:VCALENDAR\r\n", ics);
            Assert.Contains("DTSTART;VALUE=DATE:20261204\r\n", ics);
            Assert.Contains("SUMMARY:[Daniel] 修复网关超时配置\r\n", ics);
            Assert.Contains("STATUS:COMPLETED\r\n", ics);
            Assert.Contains("END:VCALENDAR\r\n", ics);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void Participation_DoesNotMigrateHistoryOrChangeNotes_AndSurvivesResumeAndSync()
    {
        using var folder = new TodoFixture();
        var store = folder.Store;
        var id = folder.Add("Historic", include: null);
        var json = folder.JsonFile(id);
        var before = File.ReadAllText(json);
        Assert.DoesNotContain("includeInTodoCenter", before);
        Assert.Single(TodoCenter.Collect(store)); // CLI/other platforms keep their default scope.
        Assert.Empty(TodoCenter.Collect(store, false, true));
        Assert.Equal(0, TodoCenter.CountIncludedPending(store));
        Assert.Equal(before, File.ReadAllText(json));
        Assert.True(store.TrySetTodoCenterInclusion(id, true));
        var originalNotes = store.Get(id)!.Notes;
        Assert.Equal(1, TodoCenter.CountIncludedPending(store));
        Assert.True(store.Resume(id).IncludeInTodoCenter);
        store.End();
        store.SetNotes(id, originalNotes!); // Regenerating notes does not set participation.
        store.Flush();
        var reloaded = new SessionStore(folder.Path).Snapshot(id)!;
        Assert.True(reloaded.IncludeInTodoCenter);
        Assert.NotNull(reloaded.Notes);
        var remoteOlderClient = System.Text.Json.JsonSerializer.Deserialize<Session>(before, Json.Options)!;
        Assert.True(SyncEngine.MergeSessions(reloaded, remoteOlderClient, preferLocal: false).IncludeInTodoCenter);
        Assert.True(store.UpsertSynced(remoteOlderClient));
        Assert.True(new SessionStore(folder.Path).Snapshot(id)!.IncludeInTodoCenter);
        Assert.True(store.TrySetTodoCenterInclusion(id, false));
        var optedOut = new SessionStore(folder.Path).Snapshot(id)!;
        Assert.False(SyncEngine.MergeSessions(optedOut, reloaded, preferLocal: true).IncludeInTodoCenter);
        Assert.Null(optedOut.Notes!.Todos.Single().Done);
        Assert.Empty(TodoCenter.Collect(store, false, true));
    }

    [Fact]
    public void BulkCompletion_CommitsPerMeeting_RollsBackAndRetriesFailedWrites()
    {
        using var folder = new TodoFixture();
        var store = folder.Store;
        var success = folder.Add("First", include: true);
        var fail = folder.Add("Second", include: true);
        var hidden = folder.Add("Hidden", include: false);
        var selections = TodoCenter.Collect(store).Select(TodoIdentity.Of).ToArray();
        var failFile = folder.JsonFile(fail);
        var original = File.ReadAllText(failFile);
        Directory.CreateDirectory(failFile + ".tmp");
        var changes = 0;
        store.Changed += () => changes++;
        Assert.False(store.TrySetTodoCenterInclusion(fail, false));
        Assert.True(store.Get(fail)!.IncludeInTodoCenter);
        var result = store.UpdateIncludedTodos(selections.Concat(selections), done: true);
        Assert.Equal(1, result.Updated);
        Assert.Equal(1, result.Skipped);
        Assert.Equal(fail, Assert.Single(result.Failed).SessionId);
        Assert.Equal(1, changes);
        Assert.Equal(original, File.ReadAllText(failFile));
        Assert.All(TodoCenter.RawItems(store.Get(fail)!.Notes!), t => Assert.Null(t.Done));
        var saved = new SessionStore(folder.Path).Get(success)!;
        Assert.All(TodoCenter.RawItems(saved.Notes!), t => Assert.True(t.Done));
        Assert.Null(store.Get(hidden)!.Notes!.Todos.Single().Done);
        Assert.Equal(1, TodoCenter.CountIncludedPending(store));
        Directory.Delete(failFile + ".tmp");
        var retried = store.UpdateIncludedTodos(selections.Append(new(success, "missing")), done: true);
        Assert.Equal(1, retried.Updated);
        Assert.Equal(3, retried.Skipped);
        Assert.Empty(retried.Failed);
        Assert.Equal(2, changes);
        Assert.Equal(0, TodoCenter.CountIncludedPending(store));
    }

    [Fact]
    public void ExplicitRemovalPersistsFalseOnHistoricMeeting()
    {
        using var folder = new TodoFixture();
        var id = folder.Add("Historic", include: null);
        Assert.True(folder.Store.TrySetTodoCenterInclusion(id, false));
        Assert.False(new SessionStore(folder.Path).Get(id)!.IncludeInTodoCenter);
        Assert.Empty(TodoCenter.Collect(folder.Store, false, true));
    }

    [Fact]
    public void SingleCompletionPublishesOnlySavedCopiesAndRollsBackOnFailure()
    {
        using var folder = new TodoFixture();
        var store = folder.Store;
        var id = folder.Add("Single", include: true);
        var previous = store.Get(id)!.Notes!;
        var file = folder.JsonFile(id);
        var changes = 0;
        store.Changed += () =>
        {
            changes++;
            Assert.All(TodoCenter.RawItems(new SessionStore(folder.Path).Get(id)!.Notes!),
                t => Assert.Equal(changes == 1, t.Done == true));
        };
        Directory.CreateDirectory(file + ".tmp");
        Assert.False(store.SetTodoDone(id, "Send notes", "Tester", null, true));
        Assert.Equal(0, changes);
        Assert.All(TodoCenter.RawItems(previous), t => Assert.Null(t.Done));
        Directory.Delete(file + ".tmp");
        Assert.True(store.SetTodoDone(id, "Send notes", "Tester", null, true));
        Assert.True(store.SetTodoDone(id, "Send notes", "Tester", null, false));
        Assert.Equal(2, changes);
        Assert.All(TodoCenter.RawItems(previous), t => Assert.Null(t.Done));
    }

    [Fact]
    public void StampedEditsBreakExactTiesBothWaysAndSurviveAnOldFormatRoundTrip()
    {
        using var folder = new TodoFixture();
        var id = folder.Add("Same second", include: true);
        var store = folder.Store;
        var stamp = DateTime.UtcNow.AddDays(1).Ticks;
        var key = TodoCenter.ItemKey("Send notes", "Tester", null);
        var a = store.Snapshot(id)!;
        var b = store.Snapshot(id)!;
        a.TodoInclusionUtcTicks = b.TodoInclusionUtcTicks = stamp;
        b.IncludeInTodoCenter = false;
        a.TodoCompletionEdits = new() { [key] = new(stamp, true) };
        b.TodoCompletionEdits = new() { [key] = new(stamp, false) };
        foreach (var merged in new[] { SyncEngine.MergeSessions(a, b, true), SyncEngine.MergeSessions(b, a, true) })
        {
            Assert.False(merged.IncludeInTodoCenter);
            Assert.False(merged.TodoCompletionEdits![key].Done);
            Assert.All(TodoCenter.RawItems(merged.Notes!), t => Assert.Null(t.Done));
        }
        Assert.True(store.UpsertSynced(b));
        var legacy = System.Text.Json.JsonSerializer.Deserialize<Session>(File.ReadAllText(folder.JsonFile(id)), Json.Options)!;
        legacy.TodoInclusionUtcTicks = null;
        legacy.TodoCompletionEdits = null;
        legacy.IncludeInTodoCenter = true;
        foreach (var item in TodoCenter.RawItems(legacy.Notes!)) item.Done = true;
        Assert.True(store.UpsertSynced(legacy));
        var reopened = new SessionStore(folder.Path);
        Assert.False(reopened.Get(id)!.IncludeInTodoCenter);
        Assert.All(TodoCenter.RawItems(reopened.Get(id)!.Notes!), t => Assert.Null(t.Done));
        Assert.True(reopened.TrySetTodoCenterInclusion(id, true));
        Assert.True(reopened.SetTodoDone(id, "Send notes", "Tester", null, true));
        Assert.True(reopened.Get(id)!.TodoInclusionUtcTicks > stamp);
        Assert.True(reopened.Get(id)!.TodoCompletionEdits![key].UtcTicks > stamp);
    }

    [Fact]
    public void CenterNotificationsIgnoreTranscriptEditsAndTrackTodoInputs()
    {
        using var folder = new TodoFixture();
        var store = folder.Store;
        var id = folder.Add("Meeting", include: true);
        var center = 0;
        var storeChanges = 0;
        store.TodoCenterChanged += () => center++;
        store.Changed += () => storeChanges++;
        store.Mutate(id, s => s.Lines.Add(new() { Id = "second", Src = "Synthetic line" }));
        Assert.True(store.UpdateLineText(id, "second", "Correction"));
        Assert.True(store.DeleteLine(id, "second"));
        Assert.Equal(3, storeChanges);
        Assert.Equal(0, center);
        Assert.True(store.TrySetGeneratedNotes(store.Snapshot(id)!, new() { Todos = [new() { Text = "Updated" }] }));
        store.Rename(id, "Revised title");
        var group = store.CreateGroup("Project");
        store.MoveToGroup(id, group.Id);
        store.SetArchived(id, true);
        Assert.True(store.TrySetTodoCenterInclusion(id, false));
        Assert.Equal(6, center);
        store.Flush();
    }

    private sealed class TodoFixture : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"huiyi-todo-center-{Guid.NewGuid():N}");
        public SessionStore Store { get; }
        public TodoFixture() => Store = new(Path);
        public string JsonFile(string id) => System.IO.Path.Combine(Store.Folder(id), "session.json");
        public string Add(string title, bool? include)
        {
            var now = DateTime.UtcNow;
            return Store.Import(new()
            {
                Title = title, StartedAt = now.AddMinutes(-1), EndedAt = now, IncludeInTodoCenter = include,
                Lines = [new() { Id = "synthetic-line", Src = "Synthetic test line" }],
                Notes = new()
                {
                    Todos = [new() { Text = "Send notes", Owner = "Tester" }],
                    Sections = [new() { Key = "todos", Items = [new() { Text = "Send notes", Owner = "Tester" }] }],
                },
            });
        }
        public void Dispose() => Directory.Delete(Path, true);
    }

    [Fact]
    public void ParseDueDate_HandlesYearRollover_AndIsoDates()
    {
        var decMeeting = new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Local);
        Assert.Equal(new DateTime(2027, 1, 5), TodoCenter.ParseDueDate("1月5日（周二）", decMeeting));
        Assert.Equal(new DateTime(2026, 12, 28), TodoCenter.ParseDueDate("2026-12-28", decMeeting));
        Assert.Null(TodoCenter.ParseDueDate("下周尽快", decMeeting));
    }
}
