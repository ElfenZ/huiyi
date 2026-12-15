using System.Text.Json;

namespace HuiYi;

/// The group chosen for an import no longer exists: another window (or a sync) deleted it while
/// the media was being transcribed. Nothing was saved, so the user can pick another group.
public sealed class ImportGroupMissingException() : InvalidOperationException("The chosen group no longer exists.");

public sealed partial class SessionStore
{
    internal bool TryImportDelive(Session session)
    {
        lock (gate)
        {
            if (sessions.Any(x => string.Equals(x.Id, session.Id, StringComparison.OrdinalIgnoreCase))) return false;
            var folder = Folder(session.Id);
            Directory.CreateDirectory(folder);
            var file = Path.Combine(folder, "session.json");
            var temporary = file + ".delive-tmp";
            try
            {
                File.WriteAllText(temporary, JsonSerializer.Serialize(session, Json.Options));
                File.Move(temporary, file);
            }
            finally { File.Delete(temporary); }
            sessions.Add(session);
            sessions.Sort((a, b) => b.StartedAt.CompareTo(a.StartedAt));
        }
        if (session.IncludeInTodoCenter == true && session.Notes != null) TodoCenterChanged?.Invoke();
        Changed?.Invoke();
        return true;
    }

    public string Import(Session session) => Import(session, null);

    /// Imports a finished transcript as a new meeting. `groupId` is the import window's 分组, written
    /// in the same save as the meeting and its 待办 choice.
    /// The order is: stage the record beside its final name (the loader only ever reads
    /// `session.json`), bind the group, then publish — so a meeting is never listed before its group
    /// is known. A failure rolls the group back and removes the folder, and a group deleted meanwhile
    /// leaves nothing behind and asks the user for another one.
    public string Import(Session session, string? groupId)
    {
        if (session.EndedAt == null || session.EndedAt < session.StartedAt || session.Lines.Count == 0)
            throw new ArgumentException("A completed transcript is required", nameof(session));
        // Copy before publishing so the decoder cannot keep changing the saved record.
        var copy = JsonSerializer.Deserialize<Session>(JsonSerializer.Serialize(session, Json.Options), Json.Options)!;
        copy.Id = Guid.NewGuid().ToString("N");
        var folder = Folder(copy.Id);
        var file = Path.Combine(folder, "session.json");
        var staged = file + ".tmp";
        Directory.CreateDirectory(folder);
        try
        {
            File.WriteAllText(staged, JsonSerializer.Serialize(copy, Json.Options));
        }
        catch
        {
            DiscardImport(folder, staged, copy.Id);
            throw;
        }
        var bound = false;
        try
        {
            lock (gate)
            {
                if (groupId != null)
                {
                    if (!HasGroup(groupId)) throw new ImportGroupMissingException();
                    BindNewMeeting(copy.Id, groupId);
                    bound = true;
                }
                // Publishing is the point of no return: from here the meeting is on disk and listed.
                File.Move(staged, file, overwrite: true);
                sessions.Add(copy);
                sessions.Sort((a, b) => b.StartedAt.CompareTo(a.StartedAt));
            }
        }
        catch
        {
            DiscardImport(folder, staged, copy.Id, bound);
            throw;
        }
        if (copy.IncludeInTodoCenter == true && copy.Notes != null) TodoCenterChanged?.Invoke();
        Changed?.Invoke();
        return copy.Id;
    }

    /// Undoes an import that never published: its group entry (when one was written), the staged
    /// file and the folder. A failure here is logged and skipped — the caller's own error matters more.
    private void DiscardImport(string folder, string staged, string id, bool bound = false)
    {
        lock (gate)
        {
            if (bound)
            {
                try { RemoveOrganization(id); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    Log.Debug($"import: group rollback failed ({e.GetType().Name})");
                }
            }
        }
        try { if (File.Exists(staged)) File.Delete(staged); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        try { if (Directory.Exists(folder)) Directory.Delete(folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
