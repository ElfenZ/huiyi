using System.Text.Json;

namespace HuiYi;

public readonly record struct GlossaryContext(string? Template, string? Project);

public enum GlossaryWriteResult { Saved, Empty, Conflict, InvalidProject, Failed, ConfirmationRequired, ProjectDisabled, GlobalDisabled, GlobalTemplateLimited }

public sealed partial class Glossary
{
    private readonly Func<string, bool>? projectExists;
    private Dictionary<string, List<GlossaryTerm>> projects = [];
    private bool projectsUnreadable;
    private string ProjectsPath => Path.ChangeExtension(path, ".projects.json");

    private string? ValidProject(string? id) => id != null && projectExists?.Invoke(id) == true ? id : null;

    private void LoadProjects()
    {
        try
        {
            if (File.Exists(ProjectsPath))
                projects = JsonSerializer.Deserialize<Dictionary<string, List<GlossaryTerm>>>(File.ReadAllText(ProjectsPath), Json.Options) ?? [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            projectsUnreadable = true;
            Log.Debug($"glossary: projects unreadable ({e.GetType().Name})");
        }
    }

    public IReadOnlyList<GlossaryTerm> TermsIn(string? project)
    {
        if (project == null) return Terms;
        if (ValidProject(project) == null) return [];
        lock (gate) return projects.TryGetValue(project, out var list) ? list.Select(t => t.Clone()).ToList() : [];
    }

    // Keep an unrelated global term even when one of its aliases is taken by the project.
    private List<GlossaryTerm> Effective(string? template, string? project) => MergeScopes(
        terms.Where(t => Active(t, template)),
        project != null && projects.TryGetValue(project, out var list) ? list : []);

    public static List<GlossaryTerm> MergeScopes(IEnumerable<GlossaryTerm> global, IEnumerable<GlossaryTerm> project)
    {
        var scoped = project.Where(t => t.Enabled).Select(t => t.Clone()).ToList();
        var names = scoped.Select(t => t.Text).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var reserved = scoped.SelectMany(t => t.Misheard.Append(t.Text)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var t in global.Where(t => t.Enabled && !names.Contains(t.Text)))
        {
            var clone = t.Clone();
            clone.Misheard.RemoveAll(reserved.Contains);
            scoped.Add(clone);
        }
        return scoped;
    }

    public bool LegacyTermApplies(GlossaryTerm term, string? template)
    {
        lock (gate) return Active(term, template);
    }

    public static bool SameText(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// A Windows editor writes an explicit scope. A new entry never replaces another by spelling.
    /// When editing, the observed entry guards against a concurrent save or sync.
    public GlossaryWriteResult SaveIn(string? project, GlossaryTerm draft, GlossaryTerm? observed = null)
    {
        if (project != null && ValidProject(project) == null) return GlossaryWriteResult.InvalidProject;
        var term = draft.Clone();
        term.Text = term.Text.Trim();
        term.Note = term.Note.Trim();
        term.Misheard = term.Misheard.Select(m => m.Trim()).Where(m => m.Length > 0 && !SameText(m, term.Text))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (term.Text.Length == 0) return GlossaryWriteResult.Empty;
        if (project != null) term.Group = "";
        lock (gate)
        {
            var list = WorkingList(project);
            var at = list.FindIndex(t => t.Id == term.Id);
            if ((observed == null ? at >= 0 : at < 0 || !Unchanged(list[at], observed)) ||
                list.Any(t => t.Id != term.Id && SameText(t.Text, term.Text))) return GlossaryWriteResult.Conflict;
            if (at >= 0) list[at] = term; else list.Add(term);
            if (!PersistList(project, list)) return GlossaryWriteResult.Failed;
        }
        Changed?.Invoke();
        return GlossaryWriteResult.Saved;
    }

    public GlossaryWriteResult DeleteIn(string? project, GlossaryTerm observed)
    {
        if (project != null && ValidProject(project) == null) return GlossaryWriteResult.InvalidProject;
        lock (gate)
        {
            var list = WorkingList(project);
            if (list.RemoveAll(t => t.Id == observed.Id && Unchanged(t, observed)) == 0) return GlossaryWriteResult.Conflict;
            if (!PersistList(project, list)) return GlossaryWriteResult.Failed;
        }
        Changed?.Invoke();
        return GlossaryWriteResult.Saved;
    }

    public GlossaryWriteResult PromotionEligibility(GlossaryTerm source, GlossaryTerm? global)
    {
        lock (gate) return PromotionEligibilityCore(source, global);
    }

    private GlossaryWriteResult PromotionEligibilityCore(GlossaryTerm source, GlossaryTerm? global)
    {
        if (!source.Enabled) return GlossaryWriteResult.ProjectDisabled;
        if (global is { Enabled: false }) return GlossaryWriteResult.GlobalDisabled;
        if (global is { Group.Length: > 0 } && scopes.TryGetValue(global.Group, out var templates) && templates.Count > 0)
            return GlossaryWriteResult.GlobalTemplateLimited;
        return GlossaryWriteResult.Saved;
    }

    /// Publish globally before removing the project copy. If the second file fails, both copies remain.
    public (GlossaryWriteResult Global, GlossaryWriteResult Project) Promote(string project, GlossaryTerm source,
        GlossaryTerm? observedGlobal, bool confirmed)
    {
        if (ValidProject(project) == null) return (GlossaryWriteResult.InvalidProject, GlossaryWriteResult.InvalidProject);
        if (!confirmed) return (GlossaryWriteResult.ConfirmationRequired, GlossaryWriteResult.ConfirmationRequired);
        GlossaryWriteResult removal;
        lock (gate)
        {
            var scoped = WorkingList(project);
            if (scoped.RemoveAll(t => t.Id == source.Id && Unchanged(t, source)) == 0)
                return (GlossaryWriteResult.Conflict, GlossaryWriteResult.Conflict);
            var globals = WorkingList(null);
            var matching = globals.Where(t => SameText(t.Text, source.Text)).ToList();
            if (observedGlobal == null ? matching.Count != 0 : matching.Count != 1 || !Unchanged(matching[0], observedGlobal))
                return (GlossaryWriteResult.Conflict, GlossaryWriteResult.Conflict);
            var eligibility = PromotionEligibilityCore(source, observedGlobal);
            if (eligibility != GlossaryWriteResult.Saved) return (eligibility, eligibility);
            var draft = observedGlobal?.Clone() ?? source.Clone();
            draft.Group = observedGlobal?.Group ?? "";
            if (observedGlobal != null)
            {
                draft.Misheard.AddRange(source.Misheard);
                draft.Misheard = draft.Misheard.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                foreach (var translation in source.Translations) draft.Translations.TryAdd(translation.Key, translation.Value);
                if (draft.Note.Length == 0) draft.Note = source.Note;
                globals[globals.IndexOf(matching[0])] = draft;
            }
            else globals.Add(draft);
            if (!PersistList(null, globals)) return (GlossaryWriteResult.Failed, GlossaryWriteResult.Failed);
            removal = PersistList(project, scoped) ? GlossaryWriteResult.Saved : GlossaryWriteResult.Failed;
        }
        Changed?.Invoke();
        return (GlossaryWriteResult.Saved, removal);
    }

    private static bool Unchanged(GlossaryTerm current, GlossaryTerm observed) =>
        JsonSerializer.Serialize(current, Json.Options) == JsonSerializer.Serialize(observed, Json.Options);

    private List<GlossaryTerm> WorkingList(string? project) => project == null ? [.. terms]
        : projects.TryGetValue(project, out var list) ? [.. list] : [];

    private bool PersistList(string? project, List<GlossaryTerm> list)
    {
        if (project != null && projectsUnreadable) return false;
        try
        {
            var file = project == null ? path : ProjectsPath;
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            if (project == null)
            {
                Write(file, JsonSerializer.Serialize(list, Json.Options));
                terms = list;
            }
            else
            {
                var next = new Dictionary<string, List<GlossaryTerm>>(projects);
                if (list.Count == 0) next.Remove(project); else next[project] = list;
                Write(file, JsonSerializer.Serialize(next, Json.Options));
                projects = next;
            }
            fixers.Clear();
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"glossary: scoped write failed ({e.GetType().Name})");
            return false;
        }
    }
}
