using System.Text.Json;

namespace HuiYi;

/// A term the AI's notes picked out of past meetings that the glossary does not have yet: the
/// spelling, what the transcript wrote instead, and in how many meetings it came up.
public sealed record GlossaryCandidate(string Name, string Note, IReadOnlyList<string> Heard, int Meetings);

/// Gathers glossary candidates after the fact, so the user confirms a whole batch in one go instead
/// of adding words one by one from each meeting. Reads only what the notes already hold (their
/// 名词 cards); nothing is sent anywhere.
public static class GlossaryCandidates
{
    /// New terms across `sessions`, corrected spellings first, then the most often met. Terms the
    /// glossary already knows (with all their misheard spellings) and those the user dismissed are left out.
    public static List<GlossaryCandidate> Collect(IEnumerable<Session> sessions, Glossary glossary, IReadOnlySet<string> dismissed)
    {
        var known = glossary.Terms.Select(t => t.Text).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var terms = from session in sessions
                    from term in session.Notes?.Terms ?? []
                    let name = term.Name.Trim()
                    where name.Length > 0 && !dismissed.Contains(name)
                    select (GlossaryReview.Source(session.Id, null, name), term, (CandidateTermLink?)null);
        return Aggregate(terms)
            .Where(c => c.Heard.Count > 0 ? !glossary.Knows(c.Name, c.Heard) : !known.Contains(c.Name))
            .Select(c => new GlossaryCandidate(c.Name, c.Note, c.Heard, c.Sources.Count))
            .ToList();
    }

    internal static IEnumerable<TermReviewCandidate> Aggregate(
        IEnumerable<(CandidateSource Source, NoteTerm Term, CandidateTermLink? Link)> terms) => terms
        .GroupBy(c => (c.Source.Project, c.Source.Name, c.Link))
        .Select(group => new TermReviewCandidate(
            group.First().Term.Name.Trim(),
            group.Select(c => c.Term.Note.Trim()).FirstOrDefault(note => note.Length > 0) ?? "",
            group.SelectMany(c => c.Term.Heard).Select(heard => heard.Trim())
                .Where(heard => heard.Length > 0 && !Glossary.SameText(heard, group.Key.Name))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            group.Key.Project,
            group.Select(c => c.Source).Distinct().ToList()))
        .OrderByDescending(c => c.Heard.Count > 0)
        .ThenByDescending(c => c.Sources.Count)
        .ThenBy(c => c.Name, StringComparer.CurrentCulture);
}

/// Candidates the user said no to, kept beside the glossary so they are not offered again.
public sealed class GlossaryDismissed
{
    private readonly object gate = new();
    private readonly string path;
    private readonly HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);

    public GlossaryDismissed(string? path = null)
    {
        this.path = path ?? Path.Combine(Paths.Roaming, "glossary-dismissed.json");
        try
        {
            if (File.Exists(this.path))
                foreach (var n in JsonSerializer.Deserialize<List<string>>(File.ReadAllText(this.path), Json.Options) ?? [])
                    names.Add(n);
        }
        catch (Exception e) { Log.Debug($"glossary: dismissed list unreadable ({e.GetType().Name})"); }
    }

    public IReadOnlySet<string> Names { get { lock (gate) return names.ToHashSet(StringComparer.OrdinalIgnoreCase); } }

    public void Add(IEnumerable<string> dismissed)
    {
        lock (gate)
        {
            foreach (var n in dismissed) names.Add(n);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var tmp = path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(names.Order().ToList(), Json.Options));
                File.Move(tmp, path, true);
            }
            catch (Exception e) { Log.Debug($"glossary: can't save dismissed list ({e.GetType().Name})"); }
        }
    }
}

public sealed record CandidateSource(string Session, string? Project, string Name);
public sealed record CandidateTermLink(string? Project, string TermId);
public sealed record TermReviewCandidate(string Name, string Note, IReadOnlyList<string> Heard, string? Project,
    IReadOnlyList<CandidateSource> Sources);

/// Local review history, separate from both the notes and the synchronized glossary.
public sealed class GlossaryReview
{
    private readonly string path;
    private ReviewState state = new([], []);
    private bool unreadable;
    private sealed record Association(CandidateSource Source, CandidateTermLink Target);
    private sealed record ReviewState(List<Association> Links, List<CandidateSource> Dismissed);

    public GlossaryReview(string? path = null)
    {
        this.path = path ?? Path.Combine(Paths.Roaming, "glossary-review.json");
        try
        {
            if (File.Exists(this.path) && JsonSerializer.Deserialize<ReviewState>(File.ReadAllText(this.path), Json.Options) is { } saved)
                state = saved;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            unreadable = true;
            Log.Debug($"glossary: review unreadable ({e.GetType().Name})");
        }
    }

    public (CandidateTermLink Link, GlossaryTerm Term)? Linked(CandidateSource source, Glossary glossary)
    {
        var link = state.Links.Find(a => a.Source == source)?.Target;
        return link != null && glossary.TermsIn(link.Project).FirstOrDefault(t => t.Id == link.TermId) is { } term
            ? (link, term) : null;
    }

    public bool Record(IEnumerable<CandidateSource> sources, CandidateTermLink link)
    {
        var keys = sources.ToHashSet();
        return Write(state with { Links = [.. state.Links.Where(a => !keys.Contains(a.Source)), .. keys.Select(key => new Association(key, link))] });
    }

    public bool Retarget(CandidateTermLink from, CandidateTermLink to) => !state.Links.Any(a => a.Target == from)
        || Write(state with { Links = state.Links.Select(a => a.Target == from ? a with { Target = to } : a).ToList() });

    public bool Dismiss(IEnumerable<TermReviewCandidate> candidates) => Write(state with
    {
        Dismissed = [.. state.Dismissed.Concat(candidates.Select(c => Source("", c.Project, c.Name))).Distinct()]
    });

    public List<TermReviewCandidate> Collect(IEnumerable<Session> sessions, Func<Session, GlossaryContext> contextFor,
        Glossary glossary, IReadOnlySet<string> legacyDismissed, bool includeKnown = false)
    {
        var candidates = new List<(CandidateSource Source, NoteTerm Term, CandidateTermLink? Link)>();
        foreach (var session in sessions)
        {
            var context = contextFor(session);
            foreach (var term in session.Notes?.Terms ?? [])
            {
                if (string.IsNullOrWhiteSpace(term.Name)) continue;
                var key = Source(session.Id, context.Project, term.Name);
                if (!includeKnown && ((context.Project == null && legacyDismissed.Contains(term.Name.Trim())) ||
                    state.Dismissed.Contains(key with { Session = "" }) || Linked(key, glossary) != null ||
                    Known(term, context, glossary) != null)) continue;
                candidates.Add((key, term, includeKnown ? Linked(key, glossary)?.Link : null));
            }
        }
        return GlossaryCandidates.Aggregate(candidates).ToList();
    }

    public static GlossaryTerm? Known(NoteTerm term, GlossaryContext context, Glossary glossary) => glossary.TermsIn(context.Project)
        .FirstOrDefault(t => (context.Project != null ? t.Enabled : glossary.LegacyTermApplies(t, context.Template)) &&
            Glossary.SameText(t.Text, term.Name.Trim()) && term.Heard.All(h => string.IsNullOrWhiteSpace(h) ||
                Glossary.SameText(h.Trim(), t.Text) || t.Misheard.Contains(h.Trim(), StringComparer.OrdinalIgnoreCase)));

    public static CandidateSource Source(string session, string? project, string name) => new(session, project, name.Trim().ToUpperInvariant());

    private bool Write(ReviewState next)
    {
        if (unreadable) return false;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(next, Json.Options));
            File.Move(tmp, path, true);
            state = next;
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"glossary: review write failed ({e.GetType().Name})");
            return false;
        }
    }
}
