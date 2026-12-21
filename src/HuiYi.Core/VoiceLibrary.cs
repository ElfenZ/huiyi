using System.Text.Json;

namespace HuiYi;

/// One enrolled colleague's voiceprint centroid (normalized embedding vector only — never raw audio).
public sealed class VoiceProfile
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public float[] Embedding { get; set; } = [];
    public int Samples { get; set; } = 1;
    public float[]? Centered { get; set; }
    public int? CenteredSamples { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public sealed record VoiceMatchDecision(string? LegacyName, string? Name, bool Automatic, float? RawScore, float? CenteredScore);

public enum VoiceRenameResult { Saved, EmptyName, DuplicateName, NotFound, SaveFailed }

/// Cross-meeting local voiceprint library stored in %APPDATA%/HuiYi/voice-library.json.
/// Allows HuiYi to recognize recurring speakers automatically across meetings without keeping any audio.
public sealed class VoiceLibrary
{
    public const float DefaultMinSim = 0.62f;
    public const float DefaultMargin = 0.05f;
    public const float CenteredMinSim = 0.60f;
    public const float CenteredMargin = 0.20f;
    public const string LegacyEvidence = "声纹库自动识别";
    public const string GuessEvidence = "声纹库疑似匹配";
    public const float RawMinSim = 0.85f;
    public const float RawMargin = 0.10f;
    public const float RawGuessMinSim = 0.60f;
    public const float CenteredGuessMinSim = 0.40f;

    private readonly string path;
    private readonly object gate = new();
    private List<VoiceProfile> profiles = [];

    public event Action? Changed;

    public VoiceLibrary(string? filePath = null)
    {
        path = filePath ?? Path.Combine(Paths.Roaming, "voice-library.json");
        Load();
        if (filePath == null) MigrateCentered(Paths.Sessions);
    }

    public IReadOnlyList<VoiceProfile> Profiles
    {
        get { lock (gate) return profiles.Select(Clone).ToList(); }
    }

    public int Count
    {
        get { lock (gate) return profiles.Count; }
    }

    public bool HasName(string? name)
    {
        var clean = (name ?? "").Trim();
        if (clean.Length == 0) return false;
        lock (gate) return profiles.Any(p => string.Equals(p.Name, clean, StringComparison.CurrentCultureIgnoreCase));
    }

    /// Enrolls a normalized voiceprint embedding under `name`. If `name` already exists, merges by running average.
    public VoiceProfile? Enroll(string name, float[] embedding, float[]? centered = null) => EnrollCore(name, embedding, centered, null);

    internal HashSet<VoiceHistoryKey> LearnedHistory()
    {
        lock (gate) return VoiceHistoryLedger.Read(path).Learned.ToHashSet();
    }

    internal bool EnrollHistory(VoiceHistoryKey key, string name, float[] embedding, float[]? centered) =>
        EnrollCore(name, embedding, centered, key) != null;

    private VoiceProfile? EnrollCore(string name, float[] embedding, float[]? centered, VoiceHistoryKey? history)
    {
        var clean = (name ?? "").Trim();
        if (clean.Length == 0 || embedding == null || embedding.Length == 0) return null;
        var norm = Normalize(embedding);
        if (norm == null) return null;

        var centeredNorm = centered?.Length == norm.Length ? Normalize(centered) : null;
        VoiceProfile result;
        lock (gate)
        {
            var ledger = history != null ? VoiceHistoryLedger.Read(path) : null;
            if (history != null && ledger!.Learned.Contains(history)) return null;
            var original = profiles;
            profiles = new(profiles);
            var existing = profiles.FirstOrDefault(p => string.Equals(p.Name, clean, StringComparison.CurrentCultureIgnoreCase));
            if (existing != null && existing.Embedding.Length == norm.Length)
            {
                var index = profiles.IndexOf(existing);
                profiles[index] = existing = Clone(existing);
                existing.Embedding = WeightedCentroid(existing.Embedding, existing.Samples, norm, 1);
                existing.Samples = Math.Min(existing.Samples + 1, 100);
                if (centeredNorm != null)
                {
                    if (existing.Centered is { } previous && previous.Length == centeredNorm.Length)
                    {
                        existing.Centered = WeightedCentroid(previous, existing.CenteredSamples ?? 1, centeredNorm, 1);
                        existing.CenteredSamples = Math.Min((existing.CenteredSamples ?? 1) + 1, 100);
                    }
                    else
                    {
                        existing.Centered = centeredNorm;
                        existing.CenteredSamples = 1;
                    }
                }
                existing.Name = clean;
                existing.UpdatedAt = DateTime.UtcNow;
                result = Clone(existing);
            }
            else
            {
                if (existing != null) profiles.Remove(existing);
                var created = new VoiceProfile
                {
                    Id = Guid.NewGuid().ToString("N")[..12],
                    Name = clean,
                    Embedding = norm,
                    Samples = 1,
                    Centered = centeredNorm,
                    CenteredSamples = centeredNorm == null ? null : 1,
                    UpdatedAt = DateTime.UtcNow,
                };
                profiles.Add(created);
                result = Clone(created);
            }
            try
            {
                if (history != null) ledger!.SaveEnrollment(path, history, profiles);
                else if (!SaveLocked())
                {
                    profiles = original;
                    return null;
                }
            }
            catch
            {
                profiles = original;
                throw;
            }
        }
        Changed?.Invoke();
        return result;
    }

    public bool Rename(string id, string newName) => RenameWithResult(id, newName) == VoiceRenameResult.Saved;

    public VoiceRenameResult RenameWithResult(string id, string newName) => RenameWithResult(id, newName, out _);

    public VoiceRenameResult RenameWithResult(string id, string newName, out string? duplicateId)
    {
        duplicateId = null;
        var clean = (newName ?? "").Trim();
        if (clean.Length == 0) return VoiceRenameResult.EmptyName;
        lock (gate)
        {
            var hit = profiles.FirstOrDefault(p => p.Id == id);
            if (hit == null) return VoiceRenameResult.NotFound;
            var duplicate = profiles.FirstOrDefault(p => p.Id != id && string.Equals(p.Name.Trim(), clean, StringComparison.CurrentCultureIgnoreCase));
            if (duplicate != null)
            {
                duplicateId = duplicate.Id;
                return VoiceRenameResult.DuplicateName;
            }

            if (hit.Name == clean) return VoiceRenameResult.Saved;

            var previousName = hit.Name;
            var previousUpdate = hit.UpdatedAt;
            hit.Name = clean;
            hit.UpdatedAt = DateTime.UtcNow;
            if (!SaveLocked())
            {
                hit.Name = previousName;
                hit.UpdatedAt = previousUpdate;
                return VoiceRenameResult.SaveFailed;
            }
        }
        Changed?.Invoke();
        return VoiceRenameResult.Saved;
    }

    /// Combines two library entries, retaining the target's ID and name.
    public bool Merge(string fromId, string intoId)
    {
        if (fromId == intoId) return false;
        lock (gate)
        {
            var source = profiles.Find(p => p.Id == fromId);
            var target = profiles.Find(p => p.Id == intoId);
            if (source == null || target == null || source.Embedding.Length != target.Embedding.Length) return false;

            var merged = Clone(target);
            merged.Embedding = WeightedCentroid(target.Embedding, target.Samples, source.Embedding, source.Samples);
            merged.Samples = AddSamples(source.Samples, target.Samples);
            if (source.Centered is { } centered && centered.Length == merged.Embedding.Length)
            {
                if (target.Centered is { } previous && previous.Length == centered.Length)
                {
                    merged.Centered = WeightedCentroid(previous, target.CenteredSamples ?? 1, centered, source.CenteredSamples ?? 1);
                    merged.CenteredSamples = AddSamples(source.CenteredSamples ?? 1, target.CenteredSamples ?? 1);
                }
                else
                {
                    merged.Centered = centered.ToArray();
                    merged.CenteredSamples = source.CenteredSamples;
                }
            }
            merged.UpdatedAt = DateTime.UtcNow;
            var original = profiles;
            profiles = original.Where(p => p != source).Select(p => p == target ? merged : p).ToList();
            if (!SaveLocked())
            {
                profiles = original;
                return false;
            }
        }
        Changed?.Invoke();
        return true;
    }

    private static int AddSamples(int a, int b) => (int)Math.Min((long)a + b, 100);

    private static float[] WeightedCentroid(float[] previous, int previousSamples, float[] incoming, int incomingSamples)
    {
        var a = Math.Clamp(previousSamples, 1, 10);
        var b = Math.Clamp(incomingSamples, 1, 10);
        var sum = new float[previous.Length];
        for (var i = 0; i < sum.Length; i++) sum[i] = previous[i] * a + incoming[i] * b;
        return Normalize(sum) ?? incoming;
    }

    public bool Remove(string id)
    {
        var removed = false;
        lock (gate)
        {
            removed = profiles.RemoveAll(p => p.Id == id) > 0;
            if (removed) SaveLocked();
        }
        if (removed) Changed?.Invoke();
        return removed;
    }

    public List<VoiceProfile> ExportSnapshot()
    {
        lock (gate) return profiles.Select(Clone).ToList();
    }

    public void ApplySynced(IReadOnlyList<VoiceProfile> synced)
    {
        lock (gate)
        {
            profiles = synced
                .Where(p => !string.IsNullOrWhiteSpace(p.Id) && !string.IsNullOrWhiteSpace(p.Name) && p.Embedding is { Length: > 0 })
                .Select(Clone)
                .ToList();
            SaveLocked();
        }
        Changed?.Invoke();
    }

    /// Finds the best matching enrolled profile when clearly above `minSim` and ahead of the runner-up by `margin`.
    public VoiceProfile? Match(float[] embedding, float minSim = DefaultMinSim, float margin = DefaultMargin)
    {
        if (embedding == null || embedding.Length == 0) return null;
        var norm = Normalize(embedding);
        if (norm == null) return null;

        lock (gate)
        {
            if (profiles.Count == 0) return null;
            VoiceProfile? best = null;
            float bestSim = -1f, secondSim = -1f;
            foreach (var p in profiles)
            {
                if (p.Embedding.Length != norm.Length) continue;
                var sim = Dot(norm, p.Embedding);
                if (sim > bestSim)
                {
                    secondSim = bestSim;
                    bestSim = sim;
                    best = p;
                }
                else if (sim > secondSim)
                {
                    secondSim = sim;
                }
            }
            if (best == null || bestSim < minSim) return null;
            if (profiles.Count > 1 && secondSim >= 0 && bestSim - secondSim < margin) return null;
            return Clone(best);
        }
    }

    public static VoiceMatchDecision Compare(IReadOnlyList<VoiceProfile> profiles, float[] raw, float[]? centered,
        float centeredMin = CenteredMinSim, float centeredMargin = CenteredMargin)
    {
        var norm = Normalize(raw);
        if (norm == null) return new(null, null, false, null, null);
        var rawScores = profiles.Where(p => p.Embedding.Length == norm.Length)
            .Select(p => (Profile: p, Score: Dot(norm, p.Embedding))).OrderByDescending(x => x.Score).ToArray();
        if (rawScores.Length == 0) return new(null, null, false, null, null);
        var (rawBest, rawScore) = rawScores[0];
        var rawSecond = rawScores.Length > 1 ? rawScores[1].Score : -1f;
        var legacy = rawScore >= DefaultMinSim && (rawSecond < 0 || rawScore - rawSecond >= DefaultMargin) ? rawBest.Name : null;
        var centeredScores = centered == null ? [] : rawScores.Where(x => x.Profile.Centered?.Length == centered.Length)
            .Select(x => (x.Profile, Score: Dot(centered, x.Profile.Centered!))).OrderByDescending(x => x.Score).ToArray();
        if (centeredScores.Length > 0)
        {
            var (best, score) = centeredScores[0];
            var gap = centeredScores.Length > 1 ? score - centeredScores[1].Score : float.PositiveInfinity;
            // Scores from the two spaces are not comparable. An independently credible raw-only
            // candidate may veto an automatic assignment, but cannot outrank one by numeric score.
            var rawConflict = rawScores.Any(x => x.Profile.Centered?.Length != centered!.Length && x.Score >= RawMinSim);
            var auto = score >= centeredMin && gap >= centeredMargin && !rawConflict;
            if (auto || score >= CenteredGuessMinSim)
                return new(legacy, best.Name, auto, rawScore, score);
        }
        var centeredTop = centeredScores.Length > 0 ? centeredScores[0].Score : (float?)null;
        // In a centered meeting only a profile with no centered data may fall back to raw.
        if (centered == null || rawBest.Centered?.Length != centered.Length)
        {
            var auto = rawScore >= RawMinSim && rawScore - rawSecond >= RawMargin;
            if (auto || rawScore >= RawGuessMinSim) return new(legacy, rawBest.Name, auto, rawScore, centeredTop);
        }
        return new(legacy, null, false, rawScore, centeredTop);
    }

    internal bool MigrateCentered(string sessionsDir)
    {
        lock (gate)
        {
            if (!profiles.Any(p => p.Centered == null) || !Directory.Exists(sessionsDir)) return false;
            try
            {
                var pending = profiles.Where(p => p.Centered == null).ToList();
                var samples = new Dictionary<string, List<float[]>>(StringComparer.CurrentCultureIgnoreCase);
                foreach (var dir in Directory.EnumerateDirectories(sessionsDir))
                {
                    var file = Path.Combine(dir, "session.json");
                    if (!File.Exists(file)) continue;
                    try
                    {
                        var (vectors, names) = VoiceCentering.ReadHistory(file);
                        foreach (var (key, centered) in VoiceCentering.Center(vectors))
                        {
                            if (!names.TryGetValue(key, out var name) || string.IsNullOrWhiteSpace(name)
                                || !pending.Any(p => p.Embedding.Length == centered.Length && string.Equals(p.Name.Trim(), name.Trim(), StringComparison.CurrentCultureIgnoreCase))) continue;
                            if (!samples.TryGetValue(name.Trim(), out var list)) samples[name.Trim()] = list = [];
                            list.Add(centered);
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                    {
                        Log.Debug($"voices: migration skipped session ({ex.GetType().Name})");
                    }
                }
                var changes = new List<(VoiceProfile Profile, float[] Centered, int Count)>();
                foreach (var p in pending)
                {
                    if (!samples.TryGetValue(p.Name.Trim(), out var list)) continue;
                    var sum = new float[p.Embedding.Length];
                    var count = 0;
                    foreach (var centered in list.Where(v => v.Length == sum.Length))
                    {
                        for (var i = 0; i < sum.Length; i++) sum[i] += centered[i];
                        count++;
                    }
                    if (Normalize(sum) is { } norm) changes.Add((p, norm, count));
                }
                if (changes.Count == 0) return false;
                File.Copy(path, path + $".bak-{DateTime.UtcNow:yyyyMMdd-HHmmss-fffffff}");
                var original = profiles;
                profiles = profiles.Select(Clone).ToList();
                var now = DateTime.UtcNow;
                foreach (var (p, centered, count) in changes)
                {
                    var copy = profiles[original.IndexOf(p)];
                    copy.Centered = centered;
                    copy.CenteredSamples = count;
                    copy.UpdatedAt = now;
                }
                if (SaveLocked()) return true;
                profiles = original;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Debug($"voices: migration failed ({ex.GetType().Name})");
            }
            return false;
        }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(path)) return;
            var loaded = JsonSerializer.Deserialize<List<VoiceProfile>>(File.ReadAllText(path), Json.Options);
            if (loaded == null) return;
            profiles = loaded.Where(p => !string.IsNullOrWhiteSpace(p.Name) && p.Embedding.Length > 0).ToList();
        }
        catch (Exception ex)
        {
            Log.Debug($"voices: load failed ({ex.GetType().Name})");
        }
    }

    private bool SaveLocked()
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var json = JsonSerializer.Serialize(profiles, Json.Options);
            File.WriteAllText(path + ".tmp", json);
            File.Move(path + ".tmp", path, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            Log.Debug($"voices: save failed ({ex.GetType().Name})");
            return false;
        }
    }

    public static float[]? Normalize(float[] v)
    {
        double sq = 0;
        for (var i = 0; i < v.Length; i++) sq += (double)v[i] * v[i];
        if (!double.IsFinite(sq) || sq <= 1e-12) return null;
        var inv = (float)(1.0 / Math.Sqrt(sq));
        var res = new float[v.Length];
        for (var i = 0; i < v.Length; i++) res[i] = v[i] * inv;
        return res;
    }

    private static float Dot(float[] a, float[] b)
    {
        float d = 0;
        for (var i = 0; i < a.Length; i++) d += a[i] * b[i];
        return d;
    }

    private static VoiceProfile Clone(VoiceProfile p) => new()
    {
        Id = p.Id,
        Name = p.Name,
        Embedding = (float[])p.Embedding.Clone(),
        Samples = p.Samples,
        Centered = p.Centered?.ToArray(),
        CenteredSamples = p.CenteredSamples,
        UpdatedAt = p.UpdatedAt,
    };
}
