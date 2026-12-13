using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace HuiYi;

/// The real directory behind a path as Windows sees it (junctions, short names, mapped drives), for
/// `RecordingBackup`: a recording copy must never land inside the meeting folder it backs up.
internal static class WindowsFinalPath
{
    /// Throws when the directory can't be opened: the caller treats that as a failed save.
    public static string Directory(string path)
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
