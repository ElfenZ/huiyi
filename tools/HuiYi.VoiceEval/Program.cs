using System.Globalization;
using System.Text.Json;
using HuiYi;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
var root = args.Length > 0 ? args[0] : Paths.Roaming;
var library = JsonSerializer.Deserialize<List<VoiceProfile>>(File.ReadAllText(Path.Combine(root, "voice-library.json")), Json.Options) ?? [];
var meetings = new List<List<Sample>>();
int files = 0, skipped = 0;
foreach (var dir in Directory.EnumerateDirectories(Path.Combine(root, "Sessions")).Order(StringComparer.Ordinal))
{
    var file = Path.Combine(dir, "session.json");
    if (!File.Exists(file)) continue;
    files++;
    try
    {
        var (vectors, names) = VoiceCentering.ReadHistory(file);
        var centered = VoiceCentering.Center(vectors);
        var samples = new List<Sample>();
        foreach (var (key, name) in names)
            if (!string.IsNullOrWhiteSpace(name) && vectors.TryGetValue(key, out var raw) && VoiceLibrary.Normalize(raw) is { } norm)
                samples.Add(new(name.Trim(), norm, centered.GetValueOrDefault(key)));
        if (samples.Count > 0) meetings.Add(samples);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { skipped++; }
}
var comparer = StringComparer.CurrentCultureIgnoreCase;
var identities = meetings.SelectMany(m => m).Select(s => s.Name).ToHashSet(comparer);
Console.WriteLine($"session files={files} skipped={skipped} named meetings={meetings.Count} named voices={meetings.Sum(m => m.Count)} identities={identities.Count} enrolled={library.Count} enrolled with history={library.Count(p => identities.Contains(p.Name.Trim()))}");
var settings = new (float Min, float Margin)[] { (.45f, .10f), (.50f, .15f), (VoiceLibrary.CenteredMinSim, VoiceLibrary.CenteredMargin), (.60f, .20f), (.65f, .20f), (.70f, .25f) }.Distinct().ToArray();
var legacy = new Tally();
var tallies = settings.Select(_ => new Tally()).ToArray();
var rawSame = new List<float>(); var rawOther = new List<float>();
var centeredSame = new List<float>(); var centeredOther = new List<float>();
int known = 0, absent = 0, centeredKnown = 0;
for (int i = 0; i < meetings.Count; i++)
{
    var training = meetings.Where((_, j) => i != j).SelectMany(m => m)
        .GroupBy(s => (Name: s.Name.ToUpperInvariant(), Dim: s.Raw.Length))
        .Select(g => new VoiceProfile { Name = g.First().Name, Embedding = Centroid(g.Select(s => s.Raw), capped: true)!, Centered = Centroid(g.Select(s => s.Centered).OfType<float[]>(), capped: true) }).ToArray();
    for (int j = 0; j < meetings[i].Count; j++)
    {
        var query = meetings[i][j];
        var compatible = training.Where(p => p.Embedding.Length == query.Raw.Length).ToArray();
        if (compatible.Any(p => comparer.Equals(p.Name, query.Name))) known++; else absent++;
        if (query.Centered != null && compatible.Any(p => p.Centered != null && comparer.Equals(p.Name, query.Name))) centeredKnown++;
        foreach (var profile in compatible)
        {
            var same = comparer.Equals(profile.Name, query.Name);
            (same ? rawSame : rawOther).Add(Dot(query.Raw, profile.Embedding));
            if (query.Centered != null && profile.Centered != null)
                (same ? centeredSame : centeredOther).Add(Dot(query.Centered, profile.Centered));
        }
        for (int k = 0; k < settings.Length; k++)
        {
            var (min, margin) = settings[k];
            var decision = VoiceLibrary.Compare(compatible, query.Raw, query.Centered, min, margin);
            if (k == 0) legacy.Add(decision.LegacyName, true, query.Name);
            tallies[k].Add(decision.Name, decision.Automatic, query.Name);
        }
    }
}
Console.WriteLine($"held-out: known={known} unknown={absent} centered known={centeredKnown}");
Console.WriteLine("cosine vs held-out training centroid: n min mean p50 p90 max");
Stats("raw same", rawSame); Stats("raw other", rawOther);
Stats("centered same", centeredSame); Stats("centered other", centeredOther);
Console.WriteLine("decision: auto-hit auto-wrong guess-hit guess-wrong none");
Console.WriteLine($"legacy {legacy}");
for (int i = 0; i < settings.Length; i++)
    Console.WriteLine($"centered {settings[i].Min:F2}/{settings[i].Margin:F2} {tallies[i]}");

static float[]? Centroid(IEnumerable<float[]> vectors, bool capped)
{
    float[]? current = null;
    int count = 0;
    foreach (var vector in vectors)
    {
        if (current == null) current = vector;
        else
        {
            var weight = capped ? Math.Min(count, 10) : count;
            current = VoiceLibrary.Normalize(vector.Select((x, i) => x + weight * current[i]).ToArray()) ?? vector;
        }
        count++;
    }
    return current;
}
static float Dot(float[] left, float[] right) => left.Select((x, i) => x * right[i]).Sum();
static void Stats(string label, List<float> xs)
{
    xs.Sort();
    float Q(double p) => xs[(int)Math.Ceiling((xs.Count - 1) * p)];
    Console.WriteLine(xs.Count == 0 ? $"{label} 0" : $"{label} {xs.Count} {xs[0]:F3} {xs.Average():F3} {Q(.5):F3} {Q(.9):F3} {xs[^1]:F3}");
}

sealed record Sample(string Name, float[] Raw, float[]? Centered);
sealed class Tally
{
    private readonly int[] counts = new int[5];
    public void Add(string? name, bool automatic, string expected)
    {
        var correct = StringComparer.CurrentCultureIgnoreCase.Equals(name, expected);
        counts[name == null ? 4 : automatic ? correct ? 0 : 1 : correct ? 2 : 3]++;
    }
    public override string ToString() => string.Join(' ', counts);
}
