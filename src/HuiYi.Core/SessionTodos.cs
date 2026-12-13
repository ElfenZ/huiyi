using System.Text.Json;

namespace HuiYi;

public readonly record struct TodoIdentity(string SessionId, string ItemKey)
{
    public static TodoIdentity Of(TodoEntry entry) => new(entry.SessionId, TodoCenter.ItemKey(entry.Text, entry.Owner, entry.Due));
}

public sealed record TodoUpdateResult(int Updated, int Skipped, IReadOnlyList<TodoIdentity> Failed);

public sealed partial class SessionStore
{
    public event Action? TodoCenterChanged;
    private long todoWriteVersion;
    internal long TodoWriteVersion => Interlocked.Read(ref todoWriteVersion);

    private sealed class TodoWrites
    {
        public long Inclusion;
        public Dictionary<string, long> Completion { get; } = new(StringComparer.Ordinal);
    }

    private readonly Dictionary<string, TodoWrites> todoWrites = new(StringComparer.Ordinal);

    private TodoWrites WritesFor(string id)
    {
        if (!todoWrites.TryGetValue(id, out var writes)) todoWrites[id] = writes = new();
        return writes;
    }

    // Apply only edits committed after sync took its snapshot. The remote record still supplies
    // all unrelated fields and even the todo list itself: removed items are not resurrected.
    private void PreserveNewTodoWrites(Session copy, Session current, long since)
    {
        if (!todoWrites.TryGetValue(current.Id, out var writes)) return;
        if (writes.Inclusion > since) copy.IncludeInTodoCenter = current.IncludeInTodoCenter;
        if (copy.Notes == null || current.Notes == null || !writes.Completion.Values.Any(v => v > since)) return;
        static string Key(NoteItem t) => TodoCenter.ItemKey(t.Text, t.Owner, t.Due);
        var local = TodoCenter.RawItems(current.Notes).Where(t => writes.Completion.GetValueOrDefault(Key(t)) > since)
            .GroupBy(Key).ToDictionary(group => group.Key, group => group.Any(t => t.Done == true), StringComparer.Ordinal);
        if (ReferenceEquals(copy.Notes, current.Notes))
            copy.Notes = JsonSerializer.Deserialize<MeetingNotes>(JsonSerializer.Serialize(copy.Notes, Json.Options), Json.Options)!;
        foreach (var item in TodoCenter.RawItems(copy.Notes))
            if (local.TryGetValue(Key(item), out var done)) item.Done = done ? true : null;
    }

    internal T ReadTodoSessions<T>(bool includeArchived, bool includedOnly, Func<IEnumerable<Session>, T> read)
    {
        lock (gate)
            return read(sessions.Where(s => (!includedOnly || s.IncludeInTodoCenter == true)
                && (includeArchived || !IsArchived(s.Id)) && s.Notes != null));
    }

    /// Publishes the new participation state only after the meeting file has been replaced.
    public bool TrySetTodoCenterInclusion(string id, bool include)
    {
        lock (gate)
        {
            var session = sessions.FirstOrDefault(s => s.Id == id);
            if (session == null) return false;
            if ((session.IncludeInTodoCenter == true) == include) return true;
            var next = session.ShallowCopy();
            next.IncludeInTodoCenter = include;
            if (!TryWriteTodoSession(next)) return false;
            session.IncludeInTodoCenter = include;
            WritesFor(id).Inclusion = Interlocked.Increment(ref todoWriteVersion);
        }
        TodoCenterChanged?.Invoke();
        Changed?.Invoke();
        return true;
    }

    /// Marks matching, visible items whose state has not already changed. Each meeting commits independently.
    public TodoUpdateResult UpdateIncludedTodos(IEnumerable<TodoIdentity> selection, bool done)
    {
        var updated = 0;
        var skipped = 0;
        var failed = new List<TodoIdentity>();
        foreach (var meeting in selection.Distinct().GroupBy(item => item.SessionId))
        {
            lock (gate)
            {
                var s = sessions.FirstOrDefault(s => s.Id == meeting.Key);
                if (s is not { IncludeInTodoCenter: true, Notes: not null } || IsArchived(meeting.Key))
                {
                    skipped += meeting.Count();
                    continue;
                }

                var items = TodoCenter.RawItems(s.Notes).ToLookup(
                    t => TodoCenter.ItemKey(t.Text, t.Owner, t.Due), StringComparer.Ordinal);
                var applicable = new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in meeting)
                {
                    var copies = items[item.ItemKey];
                    if (copies.Any() && copies.Any(t => t.Done == true) != done) applicable.Add(item.ItemKey);
                    else skipped++;
                }
                if (applicable.Count == 0) continue;

                // Some readers already hold the notes object. Stage a copy so none can observe uncommitted checkmarks.
                var next = s.ShallowCopy();
                next.Notes = JsonSerializer.Deserialize<MeetingNotes>(JsonSerializer.Serialize(s.Notes, Json.Options), Json.Options)!;
                foreach (var copy in TodoCenter.RawItems(next.Notes))
                    if (applicable.Contains(TodoCenter.ItemKey(copy.Text, copy.Owner, copy.Due))) copy.Done = done ? true : null;

                if (!TryWriteTodoSession(next))
                {
                    failed.AddRange(applicable.Select(key => new TodoIdentity(meeting.Key, key)));
                    continue;
                }
                s.Notes = next.Notes;
                var version = Interlocked.Increment(ref todoWriteVersion);
                var writes = WritesFor(s.Id);
                foreach (var key in applicable) writes.Completion[key] = version;
                updated += applicable.Count;
            }
        }
        if (updated > 0)
        {
            TodoCenterChanged?.Invoke();
            Changed?.Invoke();
        }
        return new(updated, skipped, failed);
    }

    private bool TryWriteTodoSession(Session next)
    {
        try { WriteSessionLocked(next.Id, next); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"store: could not save todo changes ({e.GetType().Name})");
            return false;
        }
    }
}
