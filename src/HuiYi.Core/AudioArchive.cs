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

    internal static string ContinuationWavName(int number) => FormattableString.Invariant($"audio ({number}).wav");

    private static int ContinuationWavNumber(string name) =>
        name.StartsWith("audio (", StringComparison.OrdinalIgnoreCase) && name.EndsWith(").wav", StringComparison.OrdinalIgnoreCase)
        && int.TryParse(name.AsSpan(7, name.Length - 12), System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var number) && number >= 2 ? number : 0;

    internal static bool IsArchiveName(string name)
    {
        if (!Extensions.Contains(Path.GetExtension(name), FileNames)) return false;
        // Decoder inputs, backups and temporary exports can sit alongside recordings.
        var stem = Path.GetFileNameWithoutExtension(name);
        return !stem.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
            && !stem.EndsWith("-tmp", StringComparison.OrdinalIgnoreCase)
            && !stem.StartsWith("source-audio", StringComparison.OrdinalIgnoreCase)
            && !stem.StartsWith("transcript-backup", StringComparison.OrdinalIgnoreCase);
    }

    public static string AvailableTitledFile(string folder, DateTime startedAt, string? title, string extension)
    {
        if (!Extensions.Contains(extension, FileNames)) throw new ArgumentException("Unsupported archive extension.", nameof(extension));
        var suggested = MeetingFileName.Create(startedAt, title, extension.ToLowerInvariant());
        if (!IsArchiveName(suggested)) suggested = "_" + suggested;
        var occupied = Directory.Exists(folder)
            ? Directory.EnumerateFileSystemEntries(folder).Select(Path.GetFileName).ToHashSet(FileNames) : [];
        var file = suggested;
        for (var n = 2; occupied.Contains(file); n++) file = MeetingFileName.Numbered(suggested, n);
        return Path.Combine(folder, file);
    }

    /// Returns the local archived audio file path inside `sessionFolder`, or null if none exists.
    public static string? FindAudioFile(string sessionFolder) => FindAudioFiles(sessionFolder).FirstOrDefault();

    /// Use a readable archive if available, but do not mistake a damaged recording for a missing one.
    internal static string? FindAudioFileForMerge(string sessionFolder) => FindReadableAudioFile(sessionFolder)
        ?? FindAudioFiles(sessionFolder, includeEmpty: true).FirstOrDefault();

    public sealed record Identity(string Path, long Length, DateTime Written, DateTime Created);

    /// Allows a title rename for a preview without weakening exact identity checks elsewhere.
    public static bool Matches(Identity expected, Identity? actual) => expected == actual
        || (actual != null && expected.Length == actual.Length && expected.Written == actual.Written
            && expected.Created == actual.Created
            && IsFixedName(Path.GetFileName(expected.Path)) && !IsFixedName(Path.GetFileName(actual.Path))
            && Path.GetDirectoryName(expected.Path) == Path.GetDirectoryName(actual.Path)
            && FileNames.Equals(Path.GetExtension(expected.Path), Path.GetExtension(actual.Path)));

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
    /// Resolve the current path first: the archive may have acquired its title since the preview was opened.
    public static FileStream? OpenMatching(string sessionFolder, Identity expected)
    {
        try
        {
            if (Identify(sessionFolder) is not { } current || !Matches(expected, current)) return null;
            var lease = File.Open(current.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
            try
            {
                if (Identify(sessionFolder) == current) return lease;
            }
            catch
            {
                lease.Dispose();
                throw;
            }
            lease.Dispose();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return null;
    }

    internal enum TitleMove { Finished, NoArchive, Busy }

    internal static TitleMove TryApplyTitle(string folder, DateTime startedAt, string title)
    {
        try
        {
            if (!Directory.Exists(folder)) return TitleMove.NoArchive;
            var archives = new DirectoryInfo(folder).EnumerateFiles().Where(f => IsArchiveName(f.Name)).Take(2).ToArray();
            if (archives.Length == 0) return TitleMove.NoArchive;
            if (archives is [var source] && IsFixedName(source.Name) && source.Length > 44)
                File.Move(source.FullName, AvailableTitledFile(folder, startedAt, title, source.Extension));
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            LogTitleMoveFailure(e);
            if (OperatingSystem.IsWindows() && e is IOException && (e.HResult & 0xffff) is 32 or 33)
                return TitleMove.Busy;
        }
        return TitleMove.Finished;
    }

    internal static void LogTitleMoveFailure(Exception e) =>
        Log.Debug($"audio: automatic rename skipped ({e.GetType().Name})");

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
        var named = ReadNamedArchives(sessionFolder);
        var titled = named.Where(file => MeetingFileName.HasDateSuffix(file.Name)).ToArray();
        if (titled.Length == 0)
        {
            var legacy = named.Where(file => ContinuationWavNumber(file.Name) == 0).Take(2).ToArray();
            if (legacy is [var single]) titled = [single];
        }
        foreach (var file in titled.Where(file => Available(file, includeEmpty))
            .OrderBy(f => Array.FindIndex(Extensions, ext => FileNames.Equals(ext, f.Extension)))
            .ThenByDescending(f => f.LastWriteTimeUtc).ThenBy(f => f.Name, FileNames)) yield return file.FullName;
        foreach (var clip in named.Where(file => ContinuationWavNumber(file.Name) != 0)
            .OrderBy(file => ContinuationWavNumber(file.Name)))
        {
            if (Available(clip, includeEmpty)) yield return clip.FullName;
        }
    }

    private static FileInfo[] ReadNamedArchives(string folder)
    {
        try { return new DirectoryInfo(folder).EnumerateFiles().Where(f => !IsFixedName(f.Name) && IsArchiveName(f.Name)).ToArray(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    internal static bool HasNamedArchive(string folder) => new DirectoryInfo(folder).EnumerateFiles()
        .Any(f => !IsFixedName(f.Name) && IsArchiveName(f.Name));

    internal static bool HasRecordingArchive(string folder) => FindAudioFiles(folder).Any() || ReadNamedArchives(folder).Length != 0;

    private static bool Available(FileInfo file, bool includeEmpty)
    {
        try { return file.Exists && (includeEmpty || file.Length > 44); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    internal static string AvailableTitledFile(string folder, string suggested)
    {
        var occupied = Directory.EnumerateFileSystemEntries(folder).Select(Path.GetFileName).ToHashSet(FileNames);
        var name = suggested;
        for (var n = 2; occupied.Contains(name); n++) name = MeetingFileName.Numbered(suggested, n);
        return Path.Combine(folder, name);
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
            var deleted = false;
            foreach (var path in FindAudioFiles(folder, includeEmpty: true))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(path) >= cutoff) continue;
                    File.Delete(path);
                    deleted = true;
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            if (deleted)
            {
                store.SetHasAudio(s.Id, FindAudioFile(folder) != null);
                pruned++;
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
