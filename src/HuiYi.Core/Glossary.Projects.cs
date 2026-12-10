using System.Text.Json;

namespace HuiYi;

public readonly record struct GlossaryContext(string? Template, string? Project);

public enum GlossaryWriteResult { Saved, Empty, Conflict, InvalidProject, Failed, ConfirmationRequired, ProjectDisabled, GlobalDisabled, GlobalTemplateLimited, SourceRemovalFailed }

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
        var term = PrepareTerm(draft, project);
        if (term.Text.Length == 0) return GlossaryWriteResult.Empty;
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

    /// Write the target before removing the original. A failed removal leaves both copies for retry.
    public GlossaryWriteResult MoveTerm(string termId, string? fromProject, string? toProject,
        GlossaryTerm? observed = null, GlossaryTerm? draft = null, GlossaryTerm? confirmedTarget = null)
    {
        if ((fromProject != null && ValidProject(fromProject) == null) || (toProject != null && ValidProject(toProject) == null))
            return GlossaryWriteResult.InvalidProject;
        GlossaryWriteResult result;
        lock (gate)
        {
            var source = WorkingList(fromProject);
            var entry = source.FirstOrDefault(t => t.Id == termId);
            if (entry == null || observed != null && !Unchanged(entry, observed)) return GlossaryWriteResult.Conflict;
            if (fromProject == toProject) return GlossaryWriteResult.Saved;
            var moved = PrepareTerm(draft ?? entry, toProject);
            if (moved.Text.Length == 0) return GlossaryWriteResult.Empty;
            moved.Id = entry.Id;
            moved.Group = "";
            var target = WorkingList(toProject);
            var matches = target.Where(t => SameText(t.Text, moved.Text)).ToList();
            if (matches.Count > 1) return GlossaryWriteResult.Conflict;
            var existing = matches.FirstOrDefault();
            if (toProject == null)
            {
                var eligibility = PromotionEligibilityCore(moved, existing);
                if (eligibility != GlossaryWriteResult.Saved) return eligibility;
            }
            if (existing != null && confirmedTarget == null) return GlossaryWriteResult.ConfirmationRequired;
            if (confirmedTarget != null && (existing == null || !Unchanged(existing, confirmedTarget))) return GlossaryWriteResult.Conflict;
            if (target.Any(t => t.Id == moved.Id && t != existing)) return GlossaryWriteResult.Conflict;
            if (existing != null)
            {
                var merged = existing.Clone();
                merged.Misheard = merged.Misheard.Concat(moved.Misheard).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                foreach (var translation in moved.Translations) merged.Translations.TryAdd(translation.Key, translation.Value);
                if (merged.Note.Length == 0) merged.Note = moved.Note;
                target[target.IndexOf(existing)] = merged;
            }
            else target.Add(moved);
            if (!PersistList(toProject, target)) return GlossaryWriteResult.Failed;
            source.Remove(entry);
            result = PersistList(fromProject, source) ? GlossaryWriteResult.Saved : GlossaryWriteResult.SourceRemovalFailed;
        }
        Changed?.Invoke();
        return result;
    }

    public (GlossaryWriteResult Global, GlossaryWriteResult Project) Promote(string project, GlossaryTerm source,
        GlossaryTerm? observedGlobal, bool confirmed)
    {
        if (ValidProject(project) == null) return (GlossaryWriteResult.InvalidProject, GlossaryWriteResult.InvalidProject);
        if (!confirmed) return (GlossaryWriteResult.ConfirmationRequired, GlossaryWriteResult.ConfirmationRequired);
        var result = MoveTerm(source.Id, project, null, source, confirmedTarget: observedGlobal);
        if (result == GlossaryWriteResult.SourceRemovalFailed) return (GlossaryWriteResult.Saved, GlossaryWriteResult.Failed);
        if (result == GlossaryWriteResult.ConfirmationRequired) result = GlossaryWriteResult.Conflict;
        return (result, result);
    }

    private static GlossaryTerm PrepareTerm(GlossaryTerm draft, string? project)
    {
        var term = draft.Clone();
        term.Text = term.Text.Trim();
        term.Note = term.Note.Trim();
        term.Misheard = term.Misheard.Select(m => m.Trim()).Where(m => m.Length > 0 && !SameText(m, term.Text))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (project != null) term.Group = "";
        return term;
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
