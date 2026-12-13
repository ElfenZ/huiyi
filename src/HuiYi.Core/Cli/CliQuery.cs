using System.Text.Json;

namespace HuiYi.Cli;

/// Which meetings a listing keeps. `All` also shows archived ones; `Group` is a group name or id.
public sealed record CliFilter(string? Group = null, bool Archived = false, bool All = false, string? Search = null,
    DateTime? Since = null, int? Limit = null);

/// The outcome of looking something up by name or id prefix. `Value` null with two or more candidates means ambiguous.
public sealed record CliResolve<T>(T? Value, IReadOnlyList<T> Candidates);

/// One transcript line matching a search.
public sealed record CliSearchHit(string MeetingId, string Title, double T, string Speaker, string Text);

/// One action item of a meeting's notes.
public sealed record CliTodo(string MeetingId, string Title, int Index, string Text, string? Owner, string? Due, bool Done);

/// The command-line tool's read-only view of the data folder: it loads meetings the way the app does but never writes.
public sealed class CliQuery
{
    private static readonly TimeSpan LiveGrace = TimeSpan.FromSeconds(10);

    private readonly string roaming;
    private readonly SessionStore? store;

    /// Opens the data folder for reading. A folder without Sessions yields an empty view and is not created,
    /// because SessionStore's constructor would create it.
    public CliQuery(string roamingFolder)
    {
        roaming = roamingFolder;
        var sessions = Path.Combine(roamingFolder, "Sessions");
        if (Directory.Exists(sessions)) store = new SessionStore(sessions);
    }

    private IReadOnlyList<Session> Everything => store?.All ?? [];

    private bool Archived(Session s) => store?.IsArchived(s.Id) == true;

    private SessionGroup? GroupOf(Session s)
    {
        var id = store?.GroupOf(s.Id);
        return id == null ? null : store!.Groups.FirstOrDefault(g => g.Id == id);
    }

    /// The group a meeting belongs to, if any.
    public SessionGroup? GroupFor(Session s) => GroupOf(s);

    /// Meetings newest first. Archived ones show only with `All` or `Archived` (the latter shows only archived).
    public IReadOnlyList<Session> Meetings(CliFilter f)
    {
        IEnumerable<Session> list = Everything;
        if (f.Archived) list = list.Where(Archived);
        else if (!f.All) list = list.Where(s => !Archived(s));
        if (!string.IsNullOrWhiteSpace(f.Group))
        {
            var g = Group(f.Group).Value;
            if (g == null) return [];
            list = list.Where(s => store!.GroupOf(s.Id) == g.Id);
        }
        if (!string.IsNullOrWhiteSpace(f.Search)) list = list.Where(s => SessionSearch.Matches(s, f.Search));
        if (f.Since is { } since) list = list.Where(s => s.StartedAt.ToUniversalTime() >= since.ToUniversalTime());
        list = list.OrderByDescending(s => s.StartedAt);
        if (f.Limit is { } n && n >= 0) list = list.Take(n);
        return list.ToList();
    }

    /// Finds a meeting by full id, unique id prefix, `latest`, or `live`. `liveId` is the app's real live meeting
    /// when the caller knows it; otherwise `live` falls back to a guess from the files on disk.
    public CliResolve<Session> Meeting(string idOrPrefix, string? liveId = null)
    {
        if (idOrPrefix.Trim() == "live" && liveId == null)
            return One(GuessLive(Everything.OrderByDescending(s => s.StartedAt).FirstOrDefault()));
        return Resolve(Everything, idOrPrefix, liveId);
    }

    /// The meeting-id rule over any list of meetings: full id, unique id prefix (case-insensitive), `latest` (newest),
    /// or `live` (the meeting whose id is `liveId`; none when that is null). The app runs it over its in-memory store,
    /// whose edits may not be on disk yet.
    public static CliResolve<Session> Resolve(IReadOnlyList<Session> meetings, string idOrPrefix, string? liveId)
    {
        var all = meetings.OrderByDescending(s => s.StartedAt).ToList();
        var key = idOrPrefix.Trim();
        if (key == "latest") return One(all.FirstOrDefault());
        if (key == "live") return One(liveId == null ? null : all.FirstOrDefault(s => s.Id == liveId));
        var exact = all.FirstOrDefault(s => s.Id == key);
        if (exact != null) return One(exact);
        if (key.Length == 0) return new(default, []);
        var hits = all.Where(s => s.Id.StartsWith(key, StringComparison.OrdinalIgnoreCase)).ToList();
        return hits.Count == 1 ? One(hits[0]) : new(default, hits);
    }

    private static CliResolve<Session> One(Session? s) => s == null ? new(default, []) : new(s, [s]);

    /// Without the app's word, the newest meeting counts as live when it has no end time on disk or ended moments ago.
    /// SessionStore fills a missing end time on load, so the raw file is checked as well.
    private Session? GuessLive(Session? newest)
    {
        if (newest == null) return null;
        if (!HasEndOnDisk(newest.Id)) return newest;
        var ended = newest.EndedAt?.ToUniversalTime();
        return ended != null && DateTime.UtcNow - ended.Value < LiveGrace ? newest : null;
    }

    private bool HasEndOnDisk(string id)
    {
        try
        {
            var file = Path.Combine(roaming, "Sessions", id, "session.json");
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            return doc.RootElement.TryGetProperty("endedAt", out var e) && e.ValueKind != JsonValueKind.Null;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// Finds a group by id, exact name, or unique name prefix (case-insensitive).
    public CliResolve<SessionGroup> Group(string nameOrId) => ResolveGroup(store?.Groups ?? [], nameOrId);

    /// The group rule over any list of groups: id, exact name, or unique name prefix (case-insensitive).
    public static CliResolve<SessionGroup> ResolveGroup(IReadOnlyList<SessionGroup> groups, string nameOrId)
    {
        var key = nameOrId.Trim();
        var exact = groups.Where(g => g.Id == key || string.Equals(g.Name, key, StringComparison.OrdinalIgnoreCase)).ToList();
        if (exact.Count == 1) return new(exact[0], exact);
        if (exact.Count > 1 || key.Length == 0) return new(default, exact);
        var hits = groups.Where(g => g.Name.StartsWith(key, StringComparison.OrdinalIgnoreCase)).ToList();
        return hits.Count == 1 ? new(hits[0], hits) : new(default, hits);
    }

    /// Every group with the number of meetings in it, archived ones included.
    public IReadOnlyList<(SessionGroup Group, int Count)> Groups()
    {
        if (store == null) return [];
        return store.Groups.Select(g => (g, Everything.Count(s => store.GroupOf(s.Id) == g.Id))).ToList();
    }

    /// Transcript lines (source or translation) containing the text, newest meeting first; archived meetings are skipped.
    public IReadOnlyList<CliSearchHit> Search(string text, int limit)
    {
        var hits = new List<CliSearchHit>();
        if (string.IsNullOrWhiteSpace(text) || limit <= 0) return hits;
        foreach (var s in Everything.Where(s => !Archived(s)).OrderByDescending(s => s.StartedAt))
        {
            var numbers = SpeakerLabels.Numbers(s);
            var names = SpeakerLabels.Names(s);
            foreach (var l in s.Lines)
            {
                var line = Matching(l, text);
                if (line == null) continue;
                var who = SpeakerLabels.Who(l, numbers, names, SpeakerLabels.DisplayModeOf(s, SpeakerDisplayMode.Name));
                hits.Add(new(s.Id, s.DisplayTitle, l.T, who, line));
                if (hits.Count >= limit) return hits;
            }
        }
        return hits;
    }

    private static string? Matching(TranscriptLine l, string text)
    {
        if (l.Src.Contains(text, StringComparison.OrdinalIgnoreCase)) return l.Src;
        if (l.Dst?.Contains(text, StringComparison.OrdinalIgnoreCase) == true) return l.Dst;
        return null;
    }

    /// Action items, newest meeting first. Only open items unless `all`, for one meeting (`meetingId`) as well as across meetings.
    /// `Index` counts the items within the meeting from 1, finished or not, each item once (TodoCenter.Items).
    public IReadOnlyList<CliTodo> Todos(string? meetingId, bool all)
    {
        var list = new List<CliTodo>();
        IEnumerable<Session> source = Everything.OrderByDescending(s => s.StartedAt);
        source = meetingId != null ? source.Where(s => s.Id == meetingId) : source.Where(s => !Archived(s));
        foreach (var s in source)
        {
            if (s.Notes == null) continue;
            var items = TodoCenter.Items(s.Notes);
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                var done = item.Done == true;
                if (!all && done) continue;
                list.Add(new(s.Id, s.DisplayTitle, i + 1, item.Text, item.Owner, item.Due, done));
            }
        }
        return list;
    }

    /// The built-in note templates followed by the user's own, read from this data folder.
    public IReadOnlyList<(string Id, string Name)> Templates()
    {
        var mine = new List<NoteTemplate>();
        try
        {
            var file = Path.Combine(roaming, "templates.json");
            if (File.Exists(file))
                mine = JsonSerializer.Deserialize<List<NoteTemplate>>(File.ReadAllText(file), Json.Options) ?? [];
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            mine = [];
        }
        return NoteTemplates.All(mine).Select(t => (t.Id, t.Name)).ToList();
    }

    /// The recordings kept for a meeting, in playback preference order.
    public IReadOnlyList<string> AudioFiles(string id) =>
        store == null ? [] : AudioArchive.FindAudioFiles(store.Folder(id)).ToList();
}
