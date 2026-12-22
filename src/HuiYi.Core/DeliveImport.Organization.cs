namespace HuiYi;

public sealed partial class SessionStore
{
    internal void EnsureDeliveOrganizationAvailable()
    {
        lock (gate)
            if (organizationLoadError != null)
                throw new IOException("Cannot import Delive groups: the existing organization could not be loaded.", organizationLoadError);
    }

    internal (int Created, int Grouped, int Preserved) ApplyDeliveOrganization(IEnumerable<SessionGroup> groups,
        IReadOnlyDictionary<string, string> assignments)
    {
        var created = 0;
        var grouped = 0;
        var preserved = 0;
        lock (gate)
        {
            var next = CopyOrganization();
            var names = next.Groups.Select(g => g.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var ids = next.Groups.Select(g => g.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var group in groups)
            {
                if (!ids.Add(group.Id)) continue; // A reimport never renames an existing group.
                var name = group.Name;
                if (!names.Add(name))
                {
                    name = $"{group.Name} (Delive)";
                    for (var n = 2; !names.Add(name); n++) name = $"{group.Name} (Delive {n})";
                }
                next.Groups.Add(group with { Name = name });
                created++;
            }
            foreach (var session in sessions)
            {
                if (!assignments.TryGetValue(session.Id, out var groupId)) continue;
                var entry = next.Sessions.GetValueOrDefault(session.Id) ?? new();
                if (session.Id == LiveId || entry.GroupId != null || (!entry.Archived && IsGroupArchived(next, groupId)))
                {
                    preserved++;
                    continue;
                }
                next.Sessions[session.Id] = entry with { GroupId = groupId };
                grouped++;
            }
            // Apply group definitions and assignments together to the existing organization file.
            if (created > 0 || grouped > 0) SaveOrganization(next);
        }
        if (created > 0 || grouped > 0) Changed?.Invoke();
        return (created, grouped, preserved);
    }
}
