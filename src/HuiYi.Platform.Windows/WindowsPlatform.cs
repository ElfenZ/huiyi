using System.Runtime.CompilerServices;

namespace HuiYi;

/// Registers Windows platform implementations (DPAPI key storage and active meeting app detection)
/// into <see cref="HuiYi"/> core hooks when loaded.
public static class WindowsPlatform
{
    private static int registered;

#pragma warning disable CA2255 // Intentional platform auto-registration hook when HuiYi.Platform.Windows loads.
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Register()
    {
        if (Interlocked.Exchange(ref registered, 1) != 0) return;
        AIKey.Backend ??= new DpapiKeyStore();
        MeetingController.DefaultMeetingApps = MicUsers.InCall;
        // A recording copy must land outside the meeting folder, whichever way the path reaches it.
        RecordingBackup.ResolveDirectory = WindowsFinalPath.Directory;
    }

    /// Forces loading the Windows platform assembly and registering its providers at process startup.
    public static void EnsureRegistered() => Register();
}
