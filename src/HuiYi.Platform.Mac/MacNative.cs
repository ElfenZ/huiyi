using System.Runtime.InteropServices;

namespace HuiYi;

/// libhuiyi_macaudio.dylib (Native/*.swift): Core Audio capture and the Keychain behind a C ABI.
internal static unsafe partial class MacNative
{
    private const string Lib = "huiyi_macaudio";

    // Callbacks: samples(mono float frames at the device's rate, frames, rate, ctx) and
    // event(code, utf-8 message, ctx); `ctx` is the GCHandle of the receiving source.
    [LibraryImport(Lib)]
    internal static partial int hy_tap_start(
        delegate* unmanaged[Cdecl]<float*, int, int, IntPtr, void> samples,
        delegate* unmanaged[Cdecl]<int, byte*, IntPtr, void> evt,
        IntPtr ctx, out IntPtr handle);

    [LibraryImport(Lib)]
    internal static partial void hy_tap_stop(IntPtr handle);

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int hy_mic_start(
        string? uid,
        delegate* unmanaged[Cdecl]<float*, int, int, IntPtr, void> samples,
        delegate* unmanaged[Cdecl]<int, byte*, IntPtr, void> evt,
        IntPtr ctx, out IntPtr handle);

    [LibraryImport(Lib)]
    internal static partial void hy_mic_stop(IntPtr handle);

    [LibraryImport(Lib)]
    internal static partial IntPtr hy_input_devices_json();

    [LibraryImport(Lib)]
    internal static partial int hy_mic_permission();

    [LibraryImport(Lib)]
    internal static partial int hy_mic_request();

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int hy_input_device_stuck(string? uid);

    /// hy_mic_start: the user has not allowed the microphone ('perm').
    internal const int PermissionDenied = 0x7065726d;
    /// hy_mic_start: the device is stuck in coreaudiod ('ghst'), see MacCaptureFailure.DeviceStuck.
    internal const int DeviceStuck = 0x67687374;

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int hy_key_save(string service, string account, string value);

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial IntPtr hy_key_read(string service, string account);

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int hy_key_remove(string service, string account);

    [LibraryImport(Lib)]
    internal static partial void hy_free(IntPtr p);

    [LibraryImport(Lib)]
    internal static partial int hy_audio_capture_permission();

    [LibraryImport(Lib)]
    internal static partial int hy_audio_capture_request();

    // Windows (HuiYiMacWindow.swift): `window` is the NSWindow handle Avalonia gives.
    [LibraryImport(Lib)]
    internal static partial int hy_window_make_panel(IntPtr window);

    [LibraryImport(Lib)]
    internal static partial void hy_window_allow_key(IntPtr window, int on);

    [LibraryImport(Lib)]
    internal static partial void hy_window_set_capturable(IntPtr window, int on);

    [LibraryImport(Lib)]
    internal static partial void hy_window_show_inactive(IntPtr window);

    [LibraryImport(Lib)]
    internal static partial void hy_app_activate();

    [LibraryImport(Lib)]
    internal static partial void hy_app_set_dock(int on);

    [LibraryImport(Lib)]
    internal static partial IntPtr hy_preferred_languages();

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial IntPtr hy_player_open(string path);

    [LibraryImport(Lib)]
    internal static partial void hy_player_close(IntPtr player);

    [LibraryImport(Lib)]
    internal static partial int hy_player_play(IntPtr player);

    [LibraryImport(Lib)]
    internal static partial void hy_player_pause(IntPtr player);

    [LibraryImport(Lib)]
    internal static partial int hy_player_is_playing(IntPtr player);

    [LibraryImport(Lib)]
    internal static partial double hy_player_position(IntPtr player);

    [LibraryImport(Lib)]
    internal static partial double hy_player_duration(IntPtr player);

    [LibraryImport(Lib)]
    internal static partial void hy_player_seek(IntPtr player, double seconds);

    /// A string the native side allocated, read and freed.
    internal static string? TakeString(IntPtr p)
    {
        if (p == IntPtr.Zero) return null;
        try { return Marshal.PtrToStringUTF8(p); }
        finally { hy_free(p); }
    }

    /// An OSStatus as macOS prints it: four characters when it is a code like 'nope', else the number.
    internal static string Status(int status)
    {
        var b = BitConverter.GetBytes(status);
        if (BitConverter.IsLittleEndian) Array.Reverse(b);
        return b.All(x => x is >= 32 and < 127) ? $"'{System.Text.Encoding.ASCII.GetString(b)}' ({status})" : status.ToString();
    }
}
