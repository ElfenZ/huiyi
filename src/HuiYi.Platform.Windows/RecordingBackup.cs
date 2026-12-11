using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace HuiYi;

/// Copies local meeting recordings, including backups made before deleting a meeting.
public static class RecordingBackup
{
    public static string SuggestedFileName(DateTime startedAt, string title, string source)
    {
        var clean = string.Concat(title.Split(Path.GetInvalidFileNameChars())).Trim().TrimEnd('.', ' ');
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

    public static bool DestinationsAreOutside(string sessionFolder, IEnumerable<string> destinations)
    {
        var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sessionFolder));
        var finalSource = FinalDirectory(source);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var destination in destinations)
        {
            var full = Path.GetFullPath(destination);
            var parent = Path.GetDirectoryName(full)!;
            var finalParent = FinalDirectory(parent);
            var name = Path.GetFileName(full).TrimEnd(' ', '.');
            // Compare the displayed paths and the actual directories (junctions, short paths, etc.).
            if (IsInside(parent, source) || IsInside(finalParent, finalSource)
                || !used.Add(Path.Combine(finalParent, name))) return false;
        }
        return true;

        static bool IsInside(string path, string folder) => string.Equals(path, folder, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    public static void SaveCopies(string sessionFolder, IReadOnlyList<(string Source, string Destination)> copies)
    {
        if (!DestinationsAreOutside(sessionFolder, copies.Select(c => c.Destination)))
            throw new IOException("Recording destinations must be distinct and outside the meeting folder.");
        foreach (var (source, destination) in copies)
        {
            // Keep an existing destination intact until the new copy is complete.
            var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                if (!string.Equals(Path.GetExtension(source), Path.GetExtension(destination), StringComparison.OrdinalIgnoreCase))
                    throw new IOException("The recording extension must be preserved.");
                File.Copy(source, temporary);
                File.Move(temporary, destination, overwrite: true);
            }
            finally
            {
                try { File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static string FinalDirectory(string path)
    {
        const uint openExisting = 3, backupSemantics = 0x02000000;
        using var directory = CreateFile(path, 0, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, openExisting, backupSemantics, IntPtr.Zero);
        if (directory.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        var text = new StringBuilder(512);
        var length = GetFinalPathNameByHandle(directory, text, (uint)text.Capacity, 0);
        if (length >= text.Capacity)
        {
            text.EnsureCapacity(checked((int)length + 1));
            length = GetFinalPathNameByHandle(directory, text, (uint)text.Capacity, 0);
        }
        if (length == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        return Path.TrimEndingDirectorySeparator(text.ToString());
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint length, uint flags);
}
