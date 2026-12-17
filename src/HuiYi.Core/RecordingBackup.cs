using System.Globalization;

namespace HuiYi;

/// Copies local meeting recordings, including backups made before deleting a meeting. Shared by the
/// Windows and Mac apps: only how a folder's real location is found differs (see `ResolveDirectory`).
public static class RecordingBackup
{
    /// What Windows refuses in a file name, refused on every platform: a copy saved on a Mac may end up
    /// on a Windows disk or share, and the suggested name should read the same in both apps.
    private static readonly char[] InvalidNameChars =
        Path.GetInvalidFileNameChars().Concat("<>:\"/\\|?*").Concat(Enumerable.Range(0, 32).Select(c => (char)c)).Distinct().ToArray();

    /// The real location of a folder, for telling whether a destination is inside the meeting folder
    /// whatever path it was given by. The default follows symbolic links; the Windows platform puts its
    /// own in (junctions, short names, mapped drives) when it loads.
    public static Func<string, string> ResolveDirectory { get; set; } = FollowLinks;

    /// "2026-01-02_03-04_{title}.m4a": the meeting's local start, its title made safe for a file name
    /// (trimmed to 100 characters without splitting one), and the recording's own extension.
    public static string SuggestedFileName(DateTime startedAt, string title, string source)
    {
        var clean = string.Concat(title.Split(InvalidNameChars)).Trim().TrimEnd('.', ' ');
        const int maxTitleLength = 100;
        if (clean.Length > maxTitleLength)
        {
            // Leave room for the date, extension and temporary copy without splitting a character.
            var elements = StringInfo.GetTextElementEnumerator(clean);
            var end = 0;
            while (elements.MoveNext())
            {
                var next = elements.ElementIndex + elements.GetTextElement().Length;
                if (next > maxTitleLength) break;
                end = next;
            }
            clean = clean[..end].TrimEnd('.', ' ');
        }
        var stamp = startedAt.ToLocalTime().ToString("yyyy-MM-dd_HH-mm", CultureInfo.InvariantCulture);
        return $"{stamp}_{(clean.Length > 0 ? clean : "audio")}{Path.GetExtension(source)}";
    }

    /// True when every destination is outside `sessionFolder` (deleting the meeting would take a copy
    /// inside it along) and no two destinations are the same file.
    public static bool DestinationsAreOutside(string sessionFolder, IEnumerable<string> destinations)
    {
        var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sessionFolder));
        var finalSource = ResolveDirectory(source);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var destination in destinations)
        {
            var full = Path.GetFullPath(destination);
            var parent = Path.GetDirectoryName(full)!;
            var finalParent = ResolveDirectory(parent);
            var name = Path.GetFileName(full).TrimEnd(' ', '.');
            // Compare the displayed paths and the actual directories (links, junctions, short paths, etc.).
            if (IsInside(parent, source) || IsInside(finalParent, finalSource)
                || !used.Add(Path.Combine(finalParent, name))) return false;
        }
        return true;

        static bool IsInside(string path, string folder) => string.Equals(path, folder, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// Copies each recording to its destination: a temporary file first, moved over the destination
    /// only once complete, so a failed copy never leaves half a file or loses the one already there.
    public static void SaveCopies(string sessionFolder, IReadOnlyList<(string Source, string Destination)> copies)
    {
        if (!DestinationsAreOutside(sessionFolder, copies.Select(c => c.Destination)))
            throw new IOException("Recording destinations must be distinct and outside the meeting folder.");
        foreach (var (source, destination) in copies)
            SaveCopy(source, destination, temporary => File.Copy(source, temporary));
    }

    /// Copies an already checked archive, even if its name changes while the open stream is read.
    public static void SaveOpenCopy(string sessionFolder, FileStream source, string destination)
    {
        if (!DestinationsAreOutside(sessionFolder, [destination]))
            throw new IOException("Recording destinations must be distinct and outside the meeting folder.");
        SaveCopy(source.Name, destination, temporary =>
        {
            var written = File.GetLastWriteTimeUtc(source.SafeFileHandle);
            using (var output = File.Open(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                source.CopyTo(output);
            File.SetLastWriteTimeUtc(temporary, written);
        });
    }

    private static void SaveCopy(string source, string destination, Action<string> copy)
    {
        if (!string.Equals(Path.GetExtension(source), Path.GetExtension(destination), StringComparison.OrdinalIgnoreCase))
            throw new IOException("The recording extension must be preserved.");
        // Keep an existing destination intact until the new copy is complete.
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            copy(temporary);
            File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    /// The full path with every symbolic link along it followed (macOS's /var is /private/var). Parts
    /// that don't exist or can't be read are kept as written.
    internal static string FollowLinks(string path) => FollowLinks(path, 0);

    private static string FollowLinks(string path, int depth)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var root = Path.GetPathRoot(full) ?? "";
        var current = root;
        foreach (var part in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            try
            {
                // A link's target may itself sit under a link (/var/folders/… is /private/var/folders/…).
                if (depth < 8 && new DirectoryInfo(current).ResolveLinkTarget(returnFinalTarget: true) is { } target)
                    current = FollowLinks(target.FullName, depth + 1);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return Path.TrimEndingDirectorySeparator(current);
    }
}
