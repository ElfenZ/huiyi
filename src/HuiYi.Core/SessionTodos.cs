using System.Text.Json;

namespace HuiYi;

public readonly record struct TodoIdentity(string SessionId, string ItemKey)
{
    public static TodoIdentity Of(TodoEntry entry) => new(entry.SessionId, TodoCenter.ItemKey(entry.Text, entry.Owner, entry.Due));
}

public sealed record TodoUpdateResult(int Updated, int Skipped, IReadOnlyList<TodoIdentity> Failed);

/// An explicit completion operation; false survives an older completed copy. UTC ticks preserve subsecond order
/// without changing the whole-second ISO dates in session.json.
public sealed record TodoCompletionEdit(long UtcTicks, bool Done);

public sealed partial class SessionStore
{
    public event Action? TodoCenterChanged;
    private long meetingEditVersion;
    internal long MeetingEditVersion => Interlocked.Read(ref meetingEditVersion);

    private sealed class MeetingEdits
    {
        public long Inclusion;
        public long Title;
        public Dictionary<string, long> Completion { get; } = new(StringComparer.Ordinal);
    }

    private readonly Dictionary<string, MeetingEdits> meetingEdits = new(StringComparer.Ordinal);

    private MeetingEdits EditsFor(string id)
    {
        if (!meetingEdits.TryGetValue(id, out var edits)) meetingEdits[id] = edits = new();
        return edits;
    }

    private static long NextEditTime(long? observed) => Math.Max(DateTime.UtcNow.Ticks, (observed ?? 0) + 1);
    private static string ItemKey(NoteItem t) => TodoCenter.ItemKey(t.Text, t.Owner, t.Due);

    // A local operation committed after the sync snapshot must survive even when the peer's clock is ahead.
    // Rebase only against the competing field, then compare it on subsequent syncs like any other operation.
    private void KeepMeetingEdits(Session copy, Session current, long since)
    {
        var other = current.ShallowCopy();
        if (meetingEdits.TryGetValue(current.Id, out var edits))
        {
            if (edits.Inclusion > since && other.IncludeInTodoCenter != copy.IncludeInTodoCenter)
                other.TodoInclusionUtcTicks = Math.Max(other.TodoInclusionUtcTicks!.Value, NextEditTime(copy.TodoInclusionUtcTicks));
            if (edits.Title > since && other.Title != copy.Title)
                other.TitleEditUtcTicks = Math.Max(other.TitleEditUtcTicks!.Value, NextEditTime(copy.TitleEditUtcTicks));
            if (other.TodoCompletionEdits != null && copy.TodoCompletionEdits != null)
            {
                other.TodoCompletionEdits = new(other.TodoCompletionEdits, StringComparer.Ordinal);
                foreach (var (key, edit) in current.TodoCompletionEdits!)
                    if (edits.Completion.GetValueOrDefault(key) > since && copy.TodoCompletionEdits.TryGetValue(key, out var competing)
                        && competing.Done != edit.Done && competing.UtcTicks >= edit.UtcTicks)
                        other.TodoCompletionEdits[key] = edit with { UtcTicks = NextEditTime(competing.UtcTicks) };
            }
        }
        MergeMeetingEdits(copy, other);
    }

    internal static void MergeMeetingEdits(Session primary, Session other)
    {
        // Exact ties must choose the same value regardless of which device is doing the merge.
        if (other.TitleEditUtcTicks is long title && (primary.TitleEditUtcTicks == null || title > primary.TitleEditUtcTicks
                || title == primary.TitleEditUtcTicks && string.CompareOrdinal(other.Title, primary.Title) > 0)
            || primary.TitleEditUtcTicks == null && primary.Renamed != true && other.Renamed == true)
        {
            primary.Title = other.Title;
            primary.Renamed = other.Renamed;
            primary.TitleEditUtcTicks = other.TitleEditUtcTicks;
        }
        if (other.TodoInclusionUtcTicks is long inclusion && (primary.TodoInclusionUtcTicks == null || inclusion > primary.TodoInclusionUtcTicks
                || inclusion == primary.TodoInclusionUtcTicks && other.IncludeInTodoCenter == false))
        {
            primary.IncludeInTodoCenter = other.IncludeInTodoCenter;
            primary.TodoInclusionUtcTicks = inclusion;
        }
        primary.IncludeInTodoCenter ??= other.IncludeInTodoCenter;

        if (other.TodoCompletionEdits != null)
        {
            var merged = new SortedDictionary<string, TodoCompletionEdit>(primary.TodoCompletionEdits ?? [], StringComparer.Ordinal);
            foreach (var (key, edit) in other.TodoCompletionEdits)
                if (!merged.TryGetValue(key, out var existing) || edit.UtcTicks > existing.UtcTicks
                    || edit.UtcTicks == existing.UtcTicks && !edit.Done)
                    merged[key] = edit;
            primary.TodoCompletionEdits = new(merged, StringComparer.Ordinal);
        }
        primary.Notes = WithCompletionEdits(primary.Notes, primary.TodoCompletionEdits);
    }

    private void CarryTodoChecks(Session session, MeetingNotes next)
    {
        if (session.Notes is not { } previous) return;
        var columns = next.AllParts().Where(s => TodoCenter.IsTodoSection(s) && s.Owner != null).ToList();
        if (columns.Count == 0) return; // Legacy regeneration only replays explicit edits for the same key.
        var old = TodoCenter.Items(previous);
        var fresh = TodoCenter.Items(next);
        var done = old.Where(i => i.Done == true).Select(ItemKey).ToHashSet(StringComparer.Ordinal);
        foreach (var section in columns.Where(s => s.Owner == false || s.Due == false))
        {
            string VisibleKey(NoteItem i) => TodoCenter.ItemKey(i.Text, section.Owner == false ? null : i.Owner, section.Due == false ? null : i.Due);
            foreach (var item in section.Items)
            {
                var visible = VisibleKey(item);
                var candidates = old.Where(i => VisibleKey(i) == visible).Take(2).ToArray();
                if (candidates.Length != 1 || fresh.Count(i => VisibleKey(i) == visible) != 1) continue;
                var sourceKey = ItemKey(candidates[0]);
                var targetKey = ItemKey(item);
                if (sourceKey == targetKey) continue;
                // A disabled display field can change the wire identity; transfer only a unique match.
                if (session.TodoCompletionEdits?.GetValueOrDefault(sourceKey) is { } edit)
                {
                    if (session.TodoCompletionEdits.GetValueOrDefault(targetKey) is not { } existing || edit.UtcTicks > existing.UtcTicks)
                    {
                        session.TodoCompletionEdits[targetKey] = edit;
                        EditsFor(session.Id).Completion[targetKey] = Interlocked.Increment(ref meetingEditVersion);
                    }
                }
                else if (done.Contains(sourceKey)) done.Add(targetKey);
            }
        }
        // Older clients may have written only a checkmark, with no completion operation to replay.
        foreach (var item in TodoCenter.RawItems(next))
            if (done.Contains(ItemKey(item))) item.Done = true;
    }

    private static MeetingNotes? WithCompletionEdits(MeetingNotes? notes, Dictionary<string, TodoCompletionEdit>? edits)
    {
        // Never copy an obsolete note or invent an item just to carry its checkmark.
        if (notes == null || edits == null || !TodoCenter.RawItems(notes).Any(t =>
                edits.TryGetValue(ItemKey(t), out var edit) && t.Done != (edit.Done ? true : null))) return notes;
        var copy = JsonSerializer.Deserialize<MeetingNotes>(JsonSerializer.Serialize(notes, Json.Options), Json.Options)!;
        foreach (var item in TodoCenter.RawItems(copy))
            if (edits.TryGetValue(ItemKey(item), out var edit)) item.Done = edit.Done ? true : null;
        return copy;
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
            if (session.IncludeInTodoCenter == include) return true;
            var next = session.ShallowCopy();
            next.IncludeInTodoCenter = include;
            next.TodoInclusionUtcTicks = NextEditTime(session.TodoInclusionUtcTicks);
            if (!TryWriteTodoSession(next)) return false;
            session.IncludeInTodoCenter = include;
            session.TodoInclusionUtcTicks = next.TodoInclusionUtcTicks;
            EditsFor(id).Inclusion = Interlocked.Increment(ref meetingEditVersion);
        }
        PublishTodoChange();
        return true;
    }

    /// Returns the new checkmark, or false when unchecked or the edit did not save.
    public bool ToggleTodoDone(string id, string text, string? owner, string? due) =>
        SetTodoDone(id, TodoCenter.ItemKey(text, owner, due), null, out var done) && done;

    /// Sets all copies, including legacy Todos and todo sections. False if missing or the write failed.
    public bool SetTodoDone(string id, string text, string? owner, string? due, bool done) =>
        SetTodoDone(id, TodoCenter.ItemKey(text, owner, due), done, out _);

    private bool SetTodoDone(string id, string key, bool? requested, out bool done)
    {
        done = false;
        lock (gate)
        {
            if (Get(id) is not { Notes: not null } session) return false;
            var copies = TodoCenter.RawItems(session.Notes).Where(t => ItemKey(t) == key).ToList();
            if (copies.Count == 0) return false;
            done = requested ?? !copies.Any(t => t.Done == true);
            if (!NeedsCompletion(session, key, copies, done)) return true;
            if (!TrySaveCompletion(session, [key], done)) return false;
        }
        PublishTodoChange();
        return true;
    }

    /// Marks matching, visible items. Each meeting commits independently.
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

                var items = TodoCenter.RawItems(s.Notes).ToLookup(ItemKey, StringComparer.Ordinal);
                var applicable = meeting.Where(item => NeedsCompletion(s, item.ItemKey, items[item.ItemKey], done)).ToArray();
                skipped += meeting.Count() - applicable.Length;
                if (applicable.Length == 0) continue;
                if (TrySaveCompletion(s, applicable.Select(item => item.ItemKey), done)) updated += applicable.Length;
                else failed.AddRange(applicable);
            }
        }
        if (updated > 0) PublishTodoChange();
        return new(updated, skipped, failed);
    }

    private static bool NeedsCompletion(Session session, string key, IEnumerable<NoteItem> copies, bool done)
    {
        // Regenerated notes can look unchecked while a peer still holds an older checkmark.
        var missingUndo = !done && session.TodoCompletionEdits?.GetValueOrDefault(key)?.Done != false;
        return copies.Any(t => missingUndo || (t.Done == true) != done);
    }

    private bool TrySaveCompletion(Session session, IEnumerable<string> itemKeys, bool done)
    {
        var keys = itemKeys.ToArray();
        var next = session.ShallowCopy();
        var edits = new SortedDictionary<string, TodoCompletionEdit>(session.TodoCompletionEdits ?? [], StringComparer.Ordinal);
        foreach (var key in keys)
            edits[key] = new(NextEditTime(edits.GetValueOrDefault(key)?.UtcTicks), done);
        next.TodoCompletionEdits = new(edits, StringComparer.Ordinal);
        next.Notes = WithCompletionEdits(session.Notes, next.TodoCompletionEdits);
        if (!TryWriteTodoSession(next)) return false;
        session.Notes = next.Notes;
        session.TodoCompletionEdits = next.TodoCompletionEdits;
        var version = Interlocked.Increment(ref meetingEditVersion);
        foreach (var key in keys) EditsFor(session.Id).Completion[key] = version;
        return true;
    }

    private void PublishTodoChange()
    {
        TodoCenterChanged?.Invoke();
        Changed?.Invoke();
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
