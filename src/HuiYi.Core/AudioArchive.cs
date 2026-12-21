namespace HuiYi;

/// Local-only meeting audio archival helpers (mixes dual-channel recordings, resolves audio files,
/// and enforces automatic retention cleanup). Audio files are strictly local and never uploaded by cloud sync.
public static class AudioArchive
{
    private static readonly string[] Extensions = [".m4a", ".opus", ".wav"];
    private static readonly StringComparer FileNames = StringComparer.OrdinalIgnoreCase;

    private static int PlaybackOrder(FileInfo file) => Array.FindIndex(Extensions, ext => FileNames.Equals(ext, file.Extension));

    private static IEnumerable<FileInfo> ArchiveFiles(string sessionFolder)
    {
        if (string.IsNullOrWhiteSpace(sessionFolder) || !Directory.Exists(sessionFolder)) yield break;
        FileInfo[] files;
        try { files = new DirectoryInfo(sessionFolder).GetFiles(); }
        catch (IOException) { yield break; }
        catch (UnauthorizedAccessException) { yield break; }
        foreach (var file in files)
            if (PlaybackOrder(file) >= 0 && (FileNames.Equals(file.Name, "audio" + file.Extension) || MeetingFileName.HasDateSuffix(file.Name)))
                yield return file;
    }

    /// Returns the local archived audio file path inside `sessionFolder`, or null if none exists.
    public static string? FindAudioFile(string sessionFolder) => FindAudioFiles(sessionFolder).FirstOrDefault();

    /// Uses a playable recording if available, but lets a merge reject a damaged file rather than skip it silently.
    internal static string? FindAudioFileForMerge(string sessionFolder) => FindAudioFile(sessionFolder) ??
        ArchiveFiles(sessionFolder).OrderBy(PlaybackOrder).ThenByDescending(file => file.LastWriteTimeUtc)
            .ThenBy(file => file.Name, FileNames).Select(file => file.FullName).FirstOrDefault();

    /// Prefer the same formats as before, and within a format, play the newest saved recording first.
    public static IEnumerable<string> FindAudioFiles(string sessionFolder) => ArchiveFiles(sessionFolder)
        .Where(HasAudioData).OrderBy(PlaybackOrder).ThenByDescending(file => file.LastWriteTimeUtc)
        .ThenBy(file => file.Name, FileNames).Select(file => file.FullName);

    private static bool HasAudioData(FileInfo file)
    {
        try { return file.Exists && file.Length > 44; }
        catch (IOException) { return false; } // The recording may have been removed since the folder was opened.
        catch (UnauthorizedAccessException) { return false; }
    }

    internal static string AvailableTitledFile(string folder, string suggested)
    {
        var occupied = Directory.EnumerateFileSystemEntries(folder).Select(Path.GetFileName).ToHashSet(FileNames);
        var name = suggested;
        for (var n = 2; occupied.Contains(name); n++) name = MeetingFileName.Numbered(suggested, n);
        return Path.Combine(folder, name);
    }

    /// Removes any locally archived audio files from `sessionFolder`.
    public static bool DeleteAudioFiles(string sessionFolder) => DeleteAudioFiles(sessionFolder, f => true);

    private static bool DeleteAudioFiles(string sessionFolder, Func<FileInfo, bool> shouldDelete)
    {
        var deleted = false;
        foreach (var file in ArchiveFiles(sessionFolder).Where(shouldDelete))
        {
            try { File.Delete(file.FullName); deleted = true; }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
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
            if (DeleteAudioFiles(folder, file => file.LastWriteTimeUtc < cutoff))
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
