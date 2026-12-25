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

    public string Import(Session session, string? groupId) => ImportCompleted(session, groupId, inFlight: false).Id;

    /// Capture the chosen group immediately before recognition starts. A group that closes while
    /// recognition runs can still receive this already-started import, as an archived record.
    public MediaImportTarget BeginMediaImport(string? groupId)
    {
        lock (gate)
        {
            if (groupId != null && ImportGroup(groupId).Archived) throw new GroupArchivedException();
            return new MediaImportTarget(this, groupId);
        }
    }

    public sealed class MediaImportTarget
    {
        private readonly SessionStore store;
        private readonly string? groupId;

        internal MediaImportTarget(SessionStore store, string? groupId) => (this.store, this.groupId) = (store, groupId);

        public (string Id, bool Archived) Save(Session session) => store.ImportCompleted(session, groupId, inFlight: true);
    }

    private SessionGroup ImportGroup(string groupId) => organization.Groups.FirstOrDefault(g => g.Id == groupId)
        ?? throw new ImportGroupMissingException();

    // Stage before binding the group, then publish session.json so the library never sees a meeting without its group.
    private (string Id, bool Archived) ImportCompleted(Session session, string? groupId, bool inFlight)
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
        var archived = false;
        lock (gate)
        {
            try
            {
                if (groupId != null)
                {
                    var group = ImportGroup(groupId);
                    archived = group.Archived;
                    if (archived && !inFlight) throw new GroupArchivedException();
                    BindMeetingToGroup(copy.Id, group);
                    bound = true;
                }
                File.Move(staged, file, overwrite: true);
            }
            catch
            {
                DiscardImport(folder, staged, copy.Id, bound);
                throw;
            }
            // The meeting is committed. An export failure is retried separately, not rolled back.
            sessions.Add(copy);
            sessions.Sort((a, b) => b.StartedAt.CompareTo(a.StartedAt));
            QueueGroupExport(copy, MeetingDraft.Transcript, ExportDestination(copy.Id));
        }
        if (copy.IncludeInTodoCenter == true && copy.Notes != null) TodoCenterChanged?.Invoke();
        Changed?.Invoke();
        return (copy.Id, archived);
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
