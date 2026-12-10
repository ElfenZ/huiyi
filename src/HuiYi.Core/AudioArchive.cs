namespace HuiYi;

/// Local-only meeting audio archival helpers (mixes dual-channel recordings, resolves audio files,
/// and enforces automatic retention cleanup). Audio files are strictly local and never uploaded by cloud sync.
public static class AudioArchive
{
    public const string DefaultM4aName = "audio.m4a";
    private static readonly string[] Candidates = [DefaultM4aName, "audio.opus", "audio.wav"];
    private static readonly string[] Extensions = [".m4a", ".opus", ".wav"];
    private static readonly StringComparer FileNames = StringComparer.OrdinalIgnoreCase;

    internal static bool IsFixedName(string name) => Candidates.Contains(name, FileNames);

    internal static bool IsArchiveName(string name)
    {
        if (!Extensions.Contains(Path.GetExtension(name), FileNames)) return false;
        var stem = Path.GetFileNameWithoutExtension(name);
        return !stem.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
            && !stem.EndsWith("-tmp", StringComparison.OrdinalIgnoreCase)
            && !stem.StartsWith("source-audio", StringComparison.OrdinalIgnoreCase)
            && !stem.StartsWith("transcript-backup", StringComparison.OrdinalIgnoreCase);
    }

    public static string AvailableTitledFile(string folder, DateTime startedAt, string? title, string extension)
    {
        if (!Extensions.Contains(extension, FileNames)) throw new ArgumentException("Unsupported archive extension.", nameof(extension));
        var invalid = "<>:\"/\\|?*";
        var clean = new string((title ?? "").Where(c => !char.IsControl(c) && !invalid.Contains(c)).ToArray()).Trim().TrimEnd('.', ' ');
        if (clean.Length > 80)
        {
            var length = char.IsHighSurrogate(clean[79]) ? 79 : 80;
            clean = clean[..length].TrimEnd('.', ' ');
        }
        if (clean.Length == 0) clean = "audio";
        var date = startedAt.ToLocalTime().ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var stem = date + " " + clean;
        var occupied = Directory.Exists(folder)
            ? Directory.EnumerateFileSystemEntries(folder).Select(Path.GetFileName).ToHashSet(FileNames) : [];
        for (var n = 1; ; n++)
        {
            var file = stem + (n == 1 ? "" : $" ({n})") + extension.ToLowerInvariant();
            if (IsArchiveName(file) && !occupied.Contains(file)) return Path.Combine(folder, file);
        }
    }

    /// Returns the local archived audio file path inside `sessionFolder`, or null if none exists.
    public static string? FindAudioFile(string sessionFolder) => FindAudioFiles(sessionFolder).FirstOrDefault();

    public sealed record Identity(string Path, long Length, DateTime Written, DateTime Created);

    public static Identity? Identify(string sessionFolder)
    {
        var path = FindReadableAudioFile(sessionFolder);
        if (path == null) return null;
        try
        {
            var file = new FileInfo(path);
            return new(path, file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// Keep the checked archive open for a decode or commit; Windows disallows writes and replacement while held.
    public static FileStream? OpenMatching(string sessionFolder, Identity expected)
    {
        try
        {
            var lease = File.Open(expected.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (Identify(sessionFolder) == expected) return lease;
            lease.Dispose();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return null;
    }

    /// Check open access, not just metadata. The decoder still validates the audio format.
    private static string? FindReadableAudioFile(string sessionFolder)
    {
        foreach (var path in FindAudioFiles(sessionFolder))
        {
            try
            {
                using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                if (stream.Length > 44 && stream.ReadByte() >= 0) return path;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return null;
    }

    /// All existing archives, in playback preference order. Deleting a meeting removes every one.
    public static IEnumerable<string> FindAudioFiles(string sessionFolder) => FindAudioFiles(sessionFolder, includeEmpty: false);

    private static IEnumerable<string> FindAudioFiles(string sessionFolder, bool includeEmpty)
    {
        if (string.IsNullOrWhiteSpace(sessionFolder) || !Directory.Exists(sessionFolder)) yield break;
        foreach (var name in Candidates)
        {
            var file = new FileInfo(Path.Combine(sessionFolder, name));
            if (Available(file, includeEmpty)) yield return file.FullName;
        }
        if (UniqueNamedArchive(sessionFolder) is { } named && Available(named, includeEmpty))
            yield return named.FullName;
    }

    internal static FileInfo? UniqueNamedArchive(string folder)
    {
        try
        {
            var found = new DirectoryInfo(folder).EnumerateFiles().Where(f => !IsFixedName(f.Name) && IsArchiveName(f.Name)).Take(2).ToArray();
            return found.Length == 1 ? found[0] : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static bool HasNamedArchive(string folder) => new DirectoryInfo(folder).EnumerateFiles()
        .Any(f => !IsFixedName(f.Name) && IsArchiveName(f.Name));

    private static bool Available(FileInfo file, bool includeEmpty)
    {
        try { return file.Exists && (includeEmpty || file.Length > 44); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// Removes any locally archived audio files from `sessionFolder`.
    public static bool DeleteAudioFiles(string sessionFolder)
    {
        var deleted = false;
        foreach (var full in FindAudioFiles(sessionFolder, includeEmpty: true))
        {
            try { File.Delete(full); deleted = true; } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        return deleted;
    }

    /// Mixes up to two mono 16-bit PCM WAV files (e.g. PC loopback + microphone) into one normalized PCM16 WAV.
    /// Returns true if a non-empty mixed file was written.
    public static bool MixWavsToMonoPcm16(string?[] wavPaths, string outputWavPath, int sampleRate = 16000)
    {
        var existing = wavPaths.Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p) && new FileInfo(p!).Length > 44).ToArray();
        if (existing.Length == 0) return false;

        var dir = Path.GetDirectoryName(outputWavPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        if (existing.Length == 1)
        {
            File.Copy(existing[0]!, outputWavPath, overwrite: true);
            return true;
        }

        // Stream-mix two 16-bit PCM WAV streams (44-byte RIFF header written by Pcm16WavWriter) with soft clipping guard.
        using var s0 = new FileStream(existing[0]!, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var s1 = new FileStream(existing[1]!, FileMode.Open, FileAccess.Read, FileShare.Read);
        const int HeaderBytes = 44;
        if (s0.Length <= HeaderBytes && s1.Length <= HeaderBytes) return false;
        s0.Position = Math.Min(HeaderBytes, s0.Length);
        s1.Position = Math.Min(HeaderBytes, s1.Length);

        var maxDataBytes = Math.Max(s0.Length - s0.Position, s1.Length - s1.Position);
        if (maxDataBytes <= 0) return false;

        using var writer = new HuiYi.Audio.Pcm16WavWriter(outputWavPath, sampleRate);
        const int chunkSamples = 4096;
        var b0 = new byte[chunkSamples * 2];
        var b1 = new byte[chunkSamples * 2];
        var mixed = new float[chunkSamples];

        while (true)
        {
            var r0 = ReadFull(s0, b0);
            var r1 = ReadFull(s1, b1);
            var bytes = Math.Max(r0, r1);
            if (bytes < 2) break;
            var count = bytes / 2;
            for (var i = 0; i < count; i++)
            {
                float v0 = i * 2 + 1 < r0 ? BitConverter.ToInt16(b0, i * 2) / 32768f : 0f;
                float v1 = i * 2 + 1 < r1 ? BitConverter.ToInt16(b1, i * 2) / 32768f : 0f;
                mixed[i] = Math.Clamp(v0 + v1, -0.98f, 0.98f);
            }
            writer.Write(mixed.AsSpan(0, count));
        }
        return writer.DataBytes > 0;
    }

    /// Deletes locally kept audio files older than `retentionDays` (0 = never auto-delete). Returns count pruned.
    public static int PruneExpired(SessionStore store, int retentionDays)
    {
        if (retentionDays <= 0) return 0;
        var cutoff = DateTime.UtcNow.AddDays(-retentionDays);
        var pruned = 0;
        foreach (var s in store.All)
        {
            if (s.Id == store.LiveId) continue;
            var folder = store.SessionFolder(s.Id);
            var audio = FindAudioFile(folder);
            if (audio == null) continue;
            var fileDate = File.GetLastWriteTimeUtc(audio);
            if (fileDate < cutoff)
            {
                if (DeleteAudioFiles(folder))
                {
                    store.SetHasAudio(s.Id, false);
                    pruned++;
                }
            }
        }
        if (pruned > 0) Log.Debug($"audio: pruned {pruned} expired local recording(s) (> {retentionDays}d)");
        return pruned;
    }

    private static int ReadFull(Stream s, byte[] buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = s.Read(buffer, total, buffer.Length - total);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }
}
