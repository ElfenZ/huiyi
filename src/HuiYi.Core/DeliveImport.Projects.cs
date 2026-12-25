using System.Text.Json;

namespace HuiYi;

public static partial class DeliveImport
{
    private sealed record Project(string Name, string? ParentId);

    private static Dictionary<string, SessionGroup> ResolveProjectGroups(JsonElement topics)
    {
        var groups = new Dictionary<string, SessionGroup>(StringComparer.Ordinal);
        if (topics.ValueKind != JsonValueKind.Array) return groups;

        var projects = new Dictionary<string, Project>(StringComparer.Ordinal);
        foreach (var topic in topics.EnumerateArray())
        {
            if (topic.ValueKind != JsonValueKind.Object ||
                !topic.TryGetProperty("id", out var id) || ReadString(id) is not { } projectId ||
                !topic.TryGetProperty("name", out var name) || ReadString(name) is not { } projectName) continue;
            var parentId = topic.TryGetProperty("parentId", out var parent) ? ReadString(parent) : null;
            projects.TryAdd(projectId, new(projectName.Trim(), parentId));
        }

        foreach (var (id, project) in projects)
        {
            var names = new Stack<string>();
            names.Push(project.Name);
            var visited = new HashSet<string>(StringComparer.Ordinal) { id };
            var ancestorId = project.ParentId;
            while (ancestorId != null && visited.Add(ancestorId) && projects.TryGetValue(ancestorId, out var ancestor))
            {
                names.Push(ancestor.Name);
                ancestorId = ancestor.ParentId;
            }
            // Do not guess the full path of an orphan or a cycle.
            if (ancestorId == null) groups.Add(id, new("delive-project-" + id, string.Join(" / ", names)));
        }
        return groups;
    }

    private static List<string> GetProjectIds(Input input)
    {
        if (input.ProjectIds.ValueKind == JsonValueKind.Array)
            return input.ProjectIds.EnumerateArray().Select(ReadString).OfType<string>().Select(id => id.Trim()).ToList();
        return ReadString(input.TopicId) is { } legacy ? [legacy.Trim()] : [];
    }

    private static SessionGroup? ChooseProject(Input input, List<string> projectIds, Dictionary<string, SessionGroup> groups)
    {
        if (ReadString(input.DefaultSaveProjectId)?.Trim() is { } preferred && projectIds.Contains(preferred, StringComparer.Ordinal) &&
            groups.TryGetValue(preferred, out var group)) return group;
        foreach (var id in projectIds)
            if (groups.TryGetValue(id, out group)) return group;
        return null;
    }

    private static string? ReadString(JsonElement value) =>
        value.ValueKind == JsonValueKind.String ? Nonblank(value.GetString()) : null;
}
