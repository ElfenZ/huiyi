using System.Text.Json;

namespace HuiYi;

/// One enrolled colleague's voiceprint centroid (normalized embedding vector only — never raw audio).
public sealed class VoiceProfile
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public float[] Embedding { get; set; } = [];
    public int Samples { get; set; } = 1;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public enum VoiceRenameResult { Saved, EmptyName, DuplicateName, NotFound, SaveFailed }

/// Cross-meeting local voiceprint library stored in %APPDATA%/HuiYi/voice-library.json.
/// Allows HuiYi to recognize recurring speakers automatically across meetings without keeping any audio.
public sealed class VoiceLibrary
{
    public const float DefaultMinSim = 0.62f;
    public const float DefaultMargin = 0.05f;

    private readonly string path;
    private readonly object gate = new();
    private List<VoiceProfile> profiles = [];

    public event Action? Changed;

    public VoiceLibrary(string? filePath = null)
    {
        path = filePath ?? Path.Combine(Paths.Roaming, "voice-library.json");
        Load();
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
    public VoiceProfile? Enroll(string name, float[] embedding)
    {
        var clean = (name ?? "").Trim();
        if (clean.Length == 0 || embedding == null || embedding.Length == 0) return null;
        var norm = Normalize(embedding);
        if (norm == null) return null;

        VoiceProfile result;
        lock (gate)
        {
            var existing = profiles.FirstOrDefault(p => string.Equals(p.Name, clean, StringComparison.CurrentCultureIgnoreCase));
            if (existing != null && existing.Embedding.Length == norm.Length)
            {
                var weight = Math.Clamp(existing.Samples, 1, 10);
                var merged = new float[norm.Length];
                for (var i = 0; i < norm.Length; i++)
                    merged[i] = existing.Embedding[i] * weight + norm[i];
                existing.Embedding = Normalize(merged) ?? norm;
                existing.Samples = Math.Min(existing.Samples + 1, 100);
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
                    UpdatedAt = DateTime.UtcNow,
                };
                profiles.Add(created);
                result = Clone(created);
            }
            SaveLocked();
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
        if (sq <= 1e-12) return null;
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
        UpdatedAt = p.UpdatedAt,
    };
}
