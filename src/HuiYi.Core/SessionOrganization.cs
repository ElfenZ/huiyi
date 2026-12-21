using System.Text.Json;
using System.Text.Json.Serialization;

namespace HuiYi;

public record SessionGroup(string Id, string Name)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Archived { get; init; }
}

public sealed class GroupArchivedException() : InvalidOperationException("The group is archived.");
public sealed class LiveGroupArchiveException() : InvalidOperationException("The group contains the live meeting.");

public sealed partial class SessionStore
{
    private sealed record OrganizationEntry(string? GroupId = null, bool Archived = false);
    private sealed class Organization
    {
        public required List<SessionGroup> Groups { get; init; }
        public required Dictionary<string, OrganizationEntry> Sessions { get; init; }
        public Dictionary<string, string>? ExportFolders { get; set; }
        public Dictionary<string, GroupExportBinding>? ExportBindings { get; set; }
    }

    private Organization organization = new() { Groups = [], Sessions = [] };
    private Exception? organizationLoadError;
    private long organizationRevision;
    internal long OrganizationRevision { get { lock (gate) return organizationRevision; } }
    private string OrganizationPath => Path.Combine(root, "organization.json");

    public IReadOnlyList<SessionGroup> Groups
    {
        get { lock (gate) return organization.Groups.ToArray(); }
    }

    public sealed record LibraryMeeting(Session Session, string? GroupId, bool Archived, int LineCount);

    public sealed record LibrarySnapshot(string? LiveId, IReadOnlyList<LibraryMeeting> Meetings,
        IReadOnlyList<SessionGroup> Groups, IReadOnlyDictionary<string, string> ExportFolders)
    {
        public IReadOnlyList<(SessionGroup? Group, IReadOnlyList<LibraryMeeting> Meetings)> OrderGroups(IEnumerable<LibraryMeeting> visible) =>
            OrderGroups(visible, includeArchivedGroups: true);

        /// Keep 未分组 first, then rank groups by their newest visible meeting's start time.
        /// Empty groups have no start time and sort after groups with visible meetings.
        public IReadOnlyList<(SessionGroup? Group, IReadOnlyList<LibraryMeeting> Meetings)> OrderGroups(
            IEnumerable<LibraryMeeting> visible, bool includeArchivedGroups)
        {
            var byGroup = visible.OrderByDescending(m => m.Session.StartedAt)
                .GroupBy(m => m.GroupId ?? "")
                .ToDictionary(g => g.Key, g => (IReadOnlyList<LibraryMeeting>)g.ToArray());
            return Groups.Where(group => includeArchivedGroups || !group.Archived).Prepend<SessionGroup?>(null)
                .Select(group => (Group: group, Meetings: byGroup.GetValueOrDefault(group?.Id ?? "") ?? []))
                .OrderBy(group => group.Group == null ? 0 : 1)
                .ThenByDescending(group => group.Meetings.FirstOrDefault()?.Session.StartedAt)
                .ToArray();
        }
    }

    public LibrarySnapshot CaptureLibrary(bool includeSearchText, string? onlyMeetingId = null)
    {
        lock (gate)
        {
            var meetings = new List<LibraryMeeting>();
            foreach (var session in sessions)
            {
                if (onlyMeetingId != null && session.Id != onlyMeetingId) continue;
                var copy = new Session
                {
                    Id = session.Id, Title = session.Title, Renamed = session.Renamed,
                    StartedAt = session.StartedAt, EndedAt = session.EndedAt, Notes = session.Notes, Cleaned = session.Cleaned,
                };
                if (includeSearchText)
                {
                    // A completed meeting may resume while the UI is filtering. Copy the fields
                    // used by text matching and by speaker-name substitution in the notes.
                    copy.Lines = session.Lines.Select(l => new TranscriptLine
                    {
                        Src = l.Src, Dst = l.Dst, Speaker = l.Speaker, Voice = l.Voice,
                    }).ToList();
                    copy.VoiceNames = session.VoiceNames == null ? null : new(session.VoiceNames);
                    copy.VoiceGuesses = session.VoiceGuesses == null ? null : new(session.VoiceGuesses);
                    copy.LocalTranscript = session.LocalTranscript;
                }
                var entry = organization.Sessions.GetValueOrDefault(session.Id);
                meetings.Add(new(copy, entry?.GroupId, entry?.Archived ?? false, session.Lines.Count));
            }
            var folders = organization.Groups.Select(g => (g.Id, Folder: GroupExportFolder(g.Id)))
                .Where(g => g.Folder != null).ToDictionary(g => g.Id, g => g.Folder!);
            return new(LiveId, meetings, organization.Groups.ToArray(), folders);
        }
    }

    public bool HasGroup(string groupId)
    {
        lock (gate) return organization.Groups.Any(g => g.Id == groupId);
    }

    public bool HasActiveGroup(string groupId)
    {
        lock (gate) return organization.Groups.Any(g => g.Id == groupId && !g.Archived);
    }

    public bool IsMeetingGroupArchived(string sessionId)
    {
        lock (gate) return IsGroupArchived(organization, organization.Sessions.GetValueOrDefault(sessionId)?.GroupId);
    }

    private void BindNewMeeting(string sessionId, string? groupId)
    {
        if (groupId == null) return;
        var group = RequireGroup(organization, groupId);
        if (group.Archived) throw new GroupArchivedException();
        BindMeetingToGroup(sessionId, group);
    }

    private void BindMeetingToGroup(string sessionId, SessionGroup group)
    {
        var next = CopyOrganization();
        next.Sessions[sessionId] = new(group.Id, group.Archived);
        SaveOrganization(next);
    }

    public string? GroupOf(string sessionId) => TryGroupOf(sessionId, out var groupId) ? groupId : null;

    public bool TryGroupOf(string sessionId, out string? groupId)
    {
        lock (gate)
        {
            groupId = null;
            if (!sessions.Any(s => s.Id == sessionId)) return false;
            groupId = organization.Sessions.GetValueOrDefault(sessionId)?.GroupId;
            return true;
        }
    }

    public bool IsArchived(string sessionId)
    {
        lock (gate)
        {
            if (!sessions.Any(s => s.Id == sessionId)) return false;
            return organization.Sessions.GetValueOrDefault(sessionId)?.Archived ?? false;
        }
    }

    public SessionGroup CreateGroup(string name, string? moveMeetingId = null)
    {
        SessionGroup? group = null;
        ChangeOrganization(next =>
        {
            if (moveMeetingId != null)
            {
                RequireSession(moveMeetingId);
                RequireNotLive(moveMeetingId);
            }
            group = new(Guid.NewGuid().ToString("N"), ValidateGroupName(next, name));
            next.Groups.Add(group);
            if (moveMeetingId != null)
            {
                var entry = next.Sessions.GetValueOrDefault(moveMeetingId) ?? new();
                next.Sessions[moveMeetingId] = entry with { GroupId = group.Id };
            }
        });
        return group!;
    }

    public void RenameGroup(string groupId, string name) => ChangeOrganization(next =>
    {
        var group = RequireGroup(next, groupId);
        next.Groups[next.Groups.IndexOf(group)] = group with { Name = ValidateGroupName(next, name, groupId) };
    });

    public bool GroupHasMeetings(string groupId)
    {
        lock (gate)
            return organization.Groups.Any(g => g.Id == groupId) &&
                organization.Sessions.Values.Any(entry => entry.GroupId == groupId);
    }

    public int GroupArchiveMeetingCount(string groupId)
    {
        lock (gate)
        {
            RequireGroup(organization, groupId);
            RequireGroupNotLive(groupId);
            return organization.Sessions.Values.Count(entry => entry.GroupId == groupId);
        }
    }

    /// Archive the group and every existing member in one write. Restoring a group only reopens it.
    public void SetGroupArchived(string groupId, bool archived, int? expectedMeetingCount = null) => ChangeOrganization(next =>
    {
        var group = RequireGroup(next, groupId);
        if (archived)
        {
            RequireGroupNotLive(groupId);
            var members = next.Sessions.Where(kv => kv.Value.GroupId == groupId).ToArray();
            if (expectedMeetingCount is { } count && count != members.Length)
                throw new InvalidOperationException("The group's meeting count changed.");
            foreach (var (id, entry) in members)
                next.Sessions[id] = entry with { Archived = true };
        }
        next.Groups[next.Groups.IndexOf(group)] = group with { Archived = archived };
    });

    private void RequireGroupNotLive(string groupId)
    {
        if (LiveId is { } live && organization.Sessions.GetValueOrDefault(live)?.GroupId == groupId)
            throw new LiveGroupArchiveException();
    }

    public void DeleteGroup(string groupId) => ChangeOrganization(next =>
    {
        var group = RequireGroup(next, groupId);
        if (next.Sessions.Values.Any(entry => entry.GroupId == groupId))
            throw new InvalidOperationException("A group containing meetings cannot be deleted.");
        next.Groups.Remove(group);
        next.ExportFolders?.Remove(groupId);
        next.ExportBindings?.Remove(groupId);
    });

    public void MoveToGroup(string sessionId, string? groupId) => MoveToGroup([sessionId], groupId);

    public void SetArchived(string sessionId, bool archived) =>
        ChangeOrganization(next => ChangeMeetingArchive(next, sessionId, archived));

    public void MoveToGroup(IEnumerable<string> sessionIds, string? groupId) => ChangeOrganization(next =>
    {
        groupId = string.IsNullOrEmpty(groupId) ? null : groupId;
        var groupArchived = groupId != null && RequireGroup(next, groupId).Archived;
        foreach (var id in sessionIds)
        {
            RequireSession(id);
            RequireNotLive(id);
            var entry = next.Sessions.GetValueOrDefault(id) ?? new();
            if (groupArchived && !entry.Archived) throw new GroupArchivedException();
            next.Sessions[id] = entry with { GroupId = groupId };
        }
    });

    public void SetArchived(IEnumerable<string> sessionIds, bool archived) => ChangeOrganization(next =>
    {
        foreach (var id in sessionIds)
        {
            RequireNotLive(id);
            ChangeMeetingArchive(next, id, archived);
        }
    });

    private void ChangeMeetingArchive(Organization next, string sessionId, bool archived)
    {
        RequireSession(sessionId);
        if (archived && LiveId == sessionId)
            throw new InvalidOperationException("The live meeting cannot be archived.");
        var entry = next.Sessions.GetValueOrDefault(sessionId) ?? new();
        if (!archived && IsGroupArchived(next, entry.GroupId)) throw new GroupArchivedException();
        next.Sessions[sessionId] = entry with { Archived = archived };
    }

    private static bool IsGroupArchived(Organization state, string? groupId) =>
        groupId != null && state.Groups.Any(g => g.Id == groupId && g.Archived);

    private void RequireNotLive(string sessionId)
    {
        if (sessionId == LiveId) throw new InvalidOperationException("The live meeting cannot change groups.");
    }

    private void RequireSession(string sessionId)
    {
        if (string.IsNullOrEmpty(sessionId) || !sessions.Any(s => s.Id == sessionId))
            throw new ArgumentException("Unknown meeting.", nameof(sessionId));
    }

    private static SessionGroup RequireGroup(Organization state, string groupId) =>
        state.Groups.FirstOrDefault(g => g.Id == groupId)
        ?? throw new ArgumentException("Unknown group.", nameof(groupId));

    private static string ValidateGroupName(Organization state, string name, string? exceptId = null)
    {
        var trimmed = name?.Trim();
        if (string.IsNullOrEmpty(trimmed) || state.Groups.Any(g => g.Id != exceptId &&
            string.Equals(g.Name, trimmed, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Group names must be nonempty and unique.", nameof(name));
        return trimmed;
    }

    private void LoadOrganization()
    {
        lock (gate)
        {
            try
            {
                if (!File.Exists(OrganizationPath)) return;
                var loaded = JsonSerializer.Deserialize<Organization>(File.ReadAllText(OrganizationPath), Json.Options)
                    ?? throw new JsonException("Missing organization.");
                if (loaded.Groups == null || loaded.Sessions == null) throw new JsonException("Missing collections.");
                var ids = new HashSet<string>(StringComparer.Ordinal);
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var group in loaded.Groups)
                    if (group == null || string.IsNullOrWhiteSpace(group.Id) || !ids.Add(group.Id) ||
                        string.IsNullOrWhiteSpace(group.Name) || group.Name != group.Name.Trim() || !names.Add(group.Name))
                        throw new JsonException("Invalid group.");
                var archivedGroups = loaded.Groups.Where(g => g.Archived).Select(g => g.Id).ToHashSet(StringComparer.Ordinal);
                foreach (var (id, entry) in loaded.Sessions.ToArray())
                {
                    if (entry == null || (entry.GroupId != null && !ids.Contains(entry.GroupId)))
                        throw new JsonException("Invalid meeting organization.");
                    if (!entry.Archived && entry.GroupId is { } groupId && archivedGroups.Contains(groupId))
                        loaded.Sessions[id] = entry with { Archived = true };
                }
                // Unreadable session files still own their metadata while their directory exists.
                var folders = Directory.EnumerateDirectories(root).Select(Path.GetFileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var id in loaded.Sessions.Keys.ToArray())
                    if (!folders.Contains(id)) loaded.Sessions.Remove(id);
                organization = loaded;
            }
            catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
            {
                organizationLoadError = error;
                Log.Debug($"store: organization unavailable {error.GetType().Name}");
            }
        }
    }

    private void ChangeOrganization(Action<Organization> change)
    {
        var total = System.Diagnostics.Stopwatch.StartNew();
        long waited, saved;
        lock (gate)
        {
            waited = total.ElapsedMilliseconds;
            var next = CopyOrganization();
            change(next);
            var save = System.Diagnostics.Stopwatch.StartNew();
            SaveOrganization(next);
            saved = save.ElapsedMilliseconds;
        }
        var notify = System.Diagnostics.Stopwatch.StartNew();
        TodoCenterChanged?.Invoke();
        Changed?.Invoke();
        if (total.ElapsedMilliseconds >= 50)
            Log.Debug($"store: organization change {total.ElapsedMilliseconds} ms (lock wait {waited}, save {saved}, Changed handlers {notify.ElapsedMilliseconds})");
    }

    private Organization CopyOrganization() => new()
    {
        Groups = organization.Groups.ToList(),
        Sessions = new(organization.Sessions),
        ExportFolders = organization.ExportFolders == null ? null : new(organization.ExportFolders),
        ExportBindings = organization.ExportBindings == null ? null : new(organization.ExportBindings),
    };

    // Caller holds gate through copying, serialization, replacement and publication.
    private void SaveOrganization(Organization next)
    {
        if (organizationLoadError != null)
            throw new InvalidOperationException("Organization could not be loaded. Preserve and repair organization.json before reopening the store.", organizationLoadError);
        var folders = Directory.EnumerateDirectories(root).Select(Path.GetFileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, entry) in next.Sessions.ToArray())
            if (!folders.Contains(id) || (entry.GroupId == null && !entry.Archived)) next.Sessions.Remove(id);
        if (next.ExportFolders is { Count: 0 }) next.ExportFolders = null;
        if (next.ExportBindings is { Count: 0 }) next.ExportBindings = null;
        var temporary = OrganizationPath + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(next, Json.Options));
            if (File.Exists(OrganizationPath)) File.Replace(temporary, OrganizationPath, null);
            else File.Move(temporary, OrganizationPath);
            organization = next;
            organizationRevision++;
        }
        finally
        {
            try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private void RemoveOrganization(string sessionId)
    {
        if (!organization.Sessions.ContainsKey(sessionId)) return;
        var next = CopyOrganization();
        next.Sessions.Remove(sessionId);
        SaveOrganization(next);
    }

    /// Thread-safe snapshot of groups and per-session organization metadata for cloud sync.
    public (List<SessionGroup> Groups, Dictionary<string, (string? GroupId, bool Archived)> Sessions) ExportOrganizationSnapshot() =>
        ExportOrganizationSnapshot(out _);

    internal (List<SessionGroup> Groups, Dictionary<string, (string? GroupId, bool Archived)> Sessions) ExportOrganizationSnapshot(out long revision)
    {
        lock (gate)
        {
            revision = organizationRevision;
            return (
                organization.Groups.ToList(),
                organization.Sessions.ToDictionary(kv => kv.Key, kv => (kv.Value.GroupId, kv.Value.Archived))
            );
        }
    }

    /// Replaces groups and per-session organization metadata with a merged cloud sync result.
    public void ApplyOrganizationSnapshot(
        IEnumerable<SessionGroup> groups,
        IReadOnlyDictionary<string, (string? GroupId, bool Archived)> entries) =>
        TryApplyOrganizationSnapshot(groups, entries, expectedRevision: null);

    internal bool TryApplyOrganizationSnapshot(IEnumerable<SessionGroup> groups,
        IReadOnlyDictionary<string, (string? GroupId, bool Archived)> entries, long? expectedRevision)
    {
        lock (gate)
        {
            if (expectedRevision is { } expected && expected != organizationRevision) return false;
            var validGroups = new List<SessionGroup>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var g in groups)
            {
                if (g == null || string.IsNullOrWhiteSpace(g.Id)) continue;
                var name = g.Name?.Trim() ?? "";
                if (name.Length == 0 || ids.Contains(g.Id) || !names.Add(name)) continue;
                ids.Add(g.Id);
                validGroups.Add(g with { Name = name });
            }
            var archivedGroups = validGroups.Where(g => g.Archived).Select(g => g.Id).ToHashSet(StringComparer.Ordinal);
            var nextSessions = new Dictionary<string, OrganizationEntry>();
            foreach (var (sid, val) in entries)
            {
                var gid = val.GroupId != null && ids.Contains(val.GroupId) ? val.GroupId : null;
                var archived = val.Archived || (gid != null && archivedGroups.Contains(gid));
                if (gid == null && !archived) continue;
                nextSessions[sid] = new OrganizationEntry(gid, archived);
            }
            // The sync pass may have captured organization before this meeting started.
            if (LiveId is { } live)
            {
                if (organization.Sessions.TryGetValue(live, out var local))
                {
                    if (local.GroupId is { } current)
                    {
                        if (!ids.Contains(current))
                            throw new InvalidOperationException("Cannot remove the live meeting's group during synchronization.");
                        if (archivedGroups.Contains(current)) throw new LiveGroupArchiveException();
                    }
                    nextSessions[live] = local;
                }
                else nextSessions.Remove(live);
            }
            var next = new Organization
            {
                Groups = validGroups, Sessions = nextSessions,
                ExportFolders = organization.ExportFolders?.Where(kv => ids.Contains(kv.Key)).ToDictionary(),
                ExportBindings = organization.ExportBindings?.Where(kv => ids.Contains(kv.Key)).ToDictionary(),
            };
            SaveOrganization(next);
        }
        TodoCenterChanged?.Invoke();
        Changed?.Invoke();
        return true;
    }
}
