using System.Text.Json;

namespace HuiYi;

public static class AudioRename
{
    public sealed record Entry(string SessionId, string From, string To, long Length, long LastWriteUtcTicks);
    public sealed record Plan(string DataDirectory, IReadOnlyList<Entry> Entries);

    public static Plan Scan(string dataDirectory)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDirectory));
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException("Data directory does not exist.");
        var entries = new List<Entry>();
        var sessions = Path.Combine(root, "Sessions");
        if (!Directory.Exists(sessions)) return new(root, entries);
        RejectLink(sessions);
        foreach (var folder in new DirectoryInfo(sessions).EnumerateDirectories().OrderBy(d => d.Name, StringComparer.Ordinal))
        {
            if (folder.Attributes.HasFlag(FileAttributes.ReparsePoint) || !SimpleName(folder.Name)) continue;
            var metadata = Path.Combine(folder.FullName, "session.json");
            if (!File.Exists(metadata) || AudioArchive.HasNamedArchive(folder.FullName)) continue;
            RejectLink(metadata);
            var existing = AudioArchive.FindAudioFiles(folder.FullName).Take(2).ToArray();
            if (existing.Length != 1) continue;
            using var stream = File.OpenRead(metadata);
            var session = JsonSerializer.Deserialize<Session>(stream, Json.Options);
            if (session?.Id != folder.Name || session.StartedAt == default) continue;
            var original = new FileInfo(existing[0]);
            RejectLink(original.FullName);
            var target = AudioArchive.AvailableTitledFile(folder.FullName, session.StartedAt, session.DisplayTitle, original.Extension);
            entries.Add(new(folder.Name, original.Name, Path.GetFileName(target), original.Length, original.LastWriteTimeUtc.Ticks));
        }
        return new(root, entries);
    }

    // Persist the complete plan before moving any archive, so even a partial apply can be rolled back.
    public static string WritePlan(Plan plan)
    {
        var data = new DirectoryInfo(plan.DataDirectory);
        var parent = data.Parent ?? throw new IOException("Cannot place a recovery map beside a filesystem root.");
        var path = Path.Combine(parent.FullName, $"{data.Name}-rename-audio-{Guid.NewGuid():N}.json");
        using var map = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        JsonSerializer.Serialize(map, plan, Json.Options);
        map.Flush(flushToDisk: true);
        return path;
    }

    public static int Move(Plan plan, string dataDirectory, bool rollback = false)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDirectory));
        if (!StringComparer.OrdinalIgnoreCase.Equals(plan.DataDirectory, root))
            throw new InvalidDataException("Recovery map is for a different data directory.");
        var sessions = Path.Combine(root, "Sessions");
        if (plan.Entries.Count == 0) return 0;
        RejectLink(sessions);
        var moves = new List<(string From, string To)>();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in plan.Entries)
        {
            if (!SimpleName(item.SessionId) || !ids.Add(item.SessionId) || !SimpleName(item.From) || !SimpleName(item.To)
                || !AudioArchive.IsFixedName(item.From) || AudioArchive.IsFixedName(item.To) || !AudioArchive.IsArchiveName(item.To)
                || !StringComparer.OrdinalIgnoreCase.Equals(Path.GetExtension(item.From), Path.GetExtension(item.To)))
                throw new InvalidDataException("Invalid recovery map entry.");
            var folder = Path.Combine(sessions, item.SessionId);
            RejectLink(folder);
            var source = Path.Combine(folder, rollback ? item.To : item.From);
            var destination = Path.Combine(folder, rollback ? item.From : item.To);
            var archive = new FileInfo(source);
            if (rollback && !archive.Exists && File.Exists(destination))
            {
                // An interrupted apply (or a previous rollback) left this file under its legacy name.
                Verify(new FileInfo(destination), item);
                continue;
            }
            Verify(archive, item);
            if (File.Exists(destination) || Directory.Exists(destination))
                throw new IOException("An archive destination is already occupied; no file was overwritten.");
            moves.Add((source, destination));
        }
        foreach (var (source, destination) in moves) File.Move(source, destination);
        return moves.Count;
    }

    public static Plan ReadPlan(string path)
    {
        using var map = File.OpenRead(path);
        return JsonSerializer.Deserialize<Plan>(map, Json.Options) ?? throw new InvalidDataException("Missing recovery plan.");
    }

    private static bool SimpleName(string name) => !string.IsNullOrWhiteSpace(name) && name is not ("." or "..")
        && !name.Any(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c));

    private static void RejectLink(string path)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("A recording or its containing directory is a link.");
    }

    private static void Verify(FileInfo file, Entry item)
    {
        if (!file.Exists || file.Length != item.Length || file.LastWriteTimeUtc.Ticks != item.LastWriteUtcTicks)
            throw new IOException("A recording is missing or changed since the plan was saved.");
        RejectLink(file.FullName);
    }
}
