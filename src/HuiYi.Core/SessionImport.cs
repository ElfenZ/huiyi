using System.Text.Json;

namespace HuiYi;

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

    public string Import(Session session)
    {
        if (session.EndedAt == null || session.EndedAt < session.StartedAt || session.Lines.Count == 0)
            throw new ArgumentException("A completed transcript is required", nameof(session));
        // Copy before publishing so the decoder cannot keep changing the saved record.
        var copy = JsonSerializer.Deserialize<Session>(JsonSerializer.Serialize(session, Json.Options), Json.Options)!;
        copy.Id = Guid.NewGuid().ToString("N");
        var folder = Folder(copy.Id);
        Directory.CreateDirectory(folder);
        try
        {
            var file = Path.Combine(folder, "session.json");
            File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(copy, Json.Options));
            File.Move(file + ".tmp", file);
        }
        catch
        {
            try { Directory.Delete(folder, true); } catch { }
            throw;
        }
        lock (gate)
        {
            sessions.Add(copy);
            sessions.Sort((a, b) => b.StartedAt.CompareTo(a.StartedAt));
        }
        if (copy.IncludeInTodoCenter == true && copy.Notes != null) TodoCenterChanged?.Invoke();
        Changed?.Invoke();
        return copy.Id;
    }
}
