using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace EchoProbe;

internal sealed class PrivateOutputDirectory : IDisposable
{
    private const string BaseName = "HuiYiEchoProbe";
    private const uint ReadAttributes = 0x80, ShareReadWrite = 3, OpenExisting = 3;
    private const uint OpenDirectoryWithoutFollowing = 0x02200000;
    private const int FileAttributeTagInfo = 9, AlreadyExists = 183;
    private static readonly FileSystemRights DirectoryMutation = FileSystemRights.Write | FileSystemRights.Delete |
        FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
    private readonly List<SafeFileHandle> pins = [];
    public string Path { get; private set; } = "";

    private PrivateOutputDirectory() { }

    public static PrivateOutputDirectory Prepare(bool synthetic = false)
    {
        var target = new PrivateOutputDirectory();
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var owner = identity.User ?? throw new IOException("无法确定当前 Windows 用户。");
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            target.Prepare(profile, local, owner, synthetic);
            return target;
        }
        catch (Exception ex)
        {
            target.Dispose();
            throw new IOException($"采样目录预检失败，未开启采集。请使用本机未重定向的 LocalAppData，不要将采样目录加入同步。{ex.Message}", ex);
        }
    }

    private void Prepare(string profile, string local, SecurityIdentifier owner, bool synthetic)
    {
        var localFull = ValidateLocalPath(profile, local);
        var profileFull = System.IO.Path.GetFullPath(profile);
        var ancestors = new Stack<string>();
        for (var item = new DirectoryInfo(localFull); item is not null; item = item.Parent) ancestors.Push(item.FullName);
        var inProfile = false;
        foreach (var ancestor in ancestors)
        {
            Pin(ancestor);
            inProfile |= string.Equals(ancestor, profileFull, StringComparison.OrdinalIgnoreCase);
            if (inProfile) EnsureTrustedParent(ancestor, owner);
        }
        var basePath = System.IO.Path.Combine(localFull, BaseName);
        var acl = new DirectorySecurity();
        acl.SetOwner(owner);
        acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        acl.AddAccessRule(new FileSystemAccessRule(owner, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        CreatePrivate(basePath, acl, allowExisting: true);
        Pin(basePath);
        EnsureTrustedParent(basePath, owner);

        Path = System.IO.Path.Combine(basePath, $"{(synthetic ? "selftest-" : "")}{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}");
        CreatePrivate(Path, acl, allowExisting: false);
        Pin(Path);
        var effective = new DirectoryInfo(Path).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
        var rules = effective.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
        if (!effective.AreAccessRulesProtected || !owner.Equals(effective.GetOwner(typeof(SecurityIdentifier))) || rules.Length != 1
            || !owner.Equals(rules[0].IdentityReference) || rules[0].AccessControlType != AccessControlType.Allow
            || rules[0].InheritanceFlags != (InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit)
            || rules[0].PropagationFlags != PropagationFlags.None
            || (rules[0].FileSystemRights & FileSystemRights.FullControl) != FileSystemRights.FullControl)
            throw new IOException("新建采样目录的权限未限制为当前用户。");
        using var probe = new FileStream(System.IO.Path.Combine(Path, ".write-test"), FileMode.CreateNew, FileAccess.Write,
            FileShare.None, 4096, FileOptions.DeleteOnClose);
        probe.WriteByte(0);
        probe.Flush(flushToDisk: true);
    }

    internal static string ValidateLocalPath(string profile, string local)
    {
        if (!System.IO.Path.IsPathFullyQualified(profile) || !System.IO.Path.IsPathFullyQualified(local))
            throw new IOException("Windows 未返回完整的本机用户目录。");
        var full = System.IO.Path.GetFullPath(local);
        var expected = System.IO.Path.GetFullPath(System.IO.Path.Combine(profile, "AppData", "Local"));
        var root = System.IO.Path.GetPathRoot(full);
        if (!string.Equals(full, expected, StringComparison.OrdinalIgnoreCase) || root is null || root.Length != 3
            || root[1] != ':' || new DriveInfo(root).DriveType != DriveType.Fixed)
            throw new IOException("拒绝重定向、网络或可移动磁盘上的采样位置。");
        return full;
    }

    private static void EnsureTrustedParent(string path, SecurityIdentifier owner)
    {
        var effective = new DirectoryInfo(path).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
        bool Trusted(IdentityReference? sid) => sid is SecurityIdentifier id && (owner.Equals(id)
            || id.IsWellKnown(WellKnownSidType.LocalSystemSid) || id.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid));
        if (!Trusted(effective.GetOwner(typeof(SecurityIdentifier))) ||
            effective.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Any(rule =>
                rule.AccessControlType == AccessControlType.Allow && !Trusted(rule.IdentityReference)
                && (rule.FileSystemRights & DirectoryMutation) != 0))
            throw new IOException("采样目录的上级允许其他账号修改，已拒绝录制。");
    }

    private void Pin(string path) => pins.Add(OpenVerified(path));

    private static SafeFileHandle OpenVerified(string path)
    {
        // No FILE_SHARE_DELETE: verified components stay pinned through recording and manifest publication.
        var handle = CreateFileW(path, ReadAttributes, ShareReadWrite, IntPtr.Zero, OpenExisting, OpenDirectoryWithoutFollowing, IntPtr.Zero);
        try
        {
            if (handle.IsInvalid || !GetFileInformationByHandleEx(handle, FileAttributeTagInfo, out var info, 8))
                throw NativeError("无法检查本机目录");
            if ((info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Offline)) != FileAttributes.Directory)
                throw new IOException("拒绝重解析点或离线目录。");
            var resolved = new StringBuilder(1024);
            var length = GetFinalPathNameByHandleW(handle, resolved, (uint)resolved.Capacity, 0);
            if (length == 0 || length >= resolved.Capacity || !string.Equals(resolved.ToString(), @"\\?\" + path, StringComparison.OrdinalIgnoreCase))
                throw new IOException("拒绝替代盘符、重定向或无法核实的目录。");
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    private static unsafe void CreatePrivate(string path, DirectorySecurity acl, bool allowExisting)
    {
        var descriptor = acl.GetSecurityDescriptorBinaryForm();
        fixed (byte* address = descriptor)
        {
            var security = new SecurityAttributes { Length = Marshal.SizeOf<SecurityAttributes>(), Descriptor = (IntPtr)address };
            if (CreateDirectoryW(path, ref security)) return;
            var error = Marshal.GetLastWin32Error();
            if (!(allowExisting && error == AlreadyExists)) throw new Win32Exception(error, "不能以当前用户专有权限新建采样目录。");
        }
    }

    private static IOException NativeError(string message) => new(message, new Win32Exception(Marshal.GetLastWin32Error()));

    public void Dispose()
    {
        for (var i = pins.Count - 1; i >= 0; i--) pins[i].Dispose();
        pins.Clear();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes { public int Length; public IntPtr Descriptor; public int InheritHandle; }
    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTag { public FileAttributes Attributes; public uint Tag; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint sharing, IntPtr security,
        uint creationDisposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectoryW(string path, ref SecurityAttributes security);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int type, out AttributeTag info, int size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint capacity, uint flags);
}
