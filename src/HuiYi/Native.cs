using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using Microsoft.Win32;

namespace HuiYi.App;

/// The Windows calls WPF doesn't wrap: windows that never take focus, windows kept out of screen
/// captures, the global push-to-talk key, and launch at login.
internal static class Native
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const uint WDA_NONE = 0x0;
    private const uint WDA_MONITOR = 0x1;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x11;
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1 = 19;

    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint affinity);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    /// Switches the Win10/11 standard window title bar between dark and light.
    public static void SetDarkTitleBar(Window w, bool dark)
    {
        try
        {
            var hwnd = new WindowInteropHelper(w).Handle;
            if (hwnd == IntPtr.Zero) return;
            var value = dark ? 1 : 0;
            if (DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref value, sizeof(int)) != 0)
                DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1, ref value, sizeof(int));
        }
        catch { }
    }

    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hWnd, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(ScreenPoint point, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    private struct ScreenPoint { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public int Left, Top, Right, Bottom;
        public int WorkLeft, WorkTop, WorkRight, WorkBottom;
        public uint Flags;
    }

    /// Screen work area in the given window's WPF coordinate system.
    public static Rect WorkArea(HwndSource source)
    {
        const uint nearest = 2;
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(MonitorFromWindow(source.Handle, nearest), ref info)) return SystemParameters.WorkArea;
        var toDip = source.CompositionTarget.TransformFromDevice;
        return new Rect(toDip.Transform(new Point(info.WorkLeft, info.WorkTop)),
            toDip.Transform(new Point(info.WorkRight, info.WorkBottom)));
    }

    internal static Rect ScreenWorkArea(Point point)
    {
        const uint nearest = 2;
        var pixel = new ScreenPoint { X = (int)point.X, Y = (int)point.Y };
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        return GetMonitorInfo(MonitorFromPoint(pixel, nearest), ref info)
            ? new Rect(new Point(info.WorkLeft, info.WorkTop), new Point(info.WorkRight, info.WorkBottom))
            : new Rect(0, 0, SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight);
    }

    internal static void MoveWithoutActivation(IntPtr hwnd, Point point)
    {
        const uint noSize = 0x0001, noZOrder = 0x0004, noActivate = 0x0010;
        SetWindowPos(hwnd, IntPtr.Zero, (int)Math.Round(point.X), (int)Math.Round(point.Y), 0, 0,
            noSize | noZOrder | noActivate);
    }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);

    public static IntPtr Foreground() => GetForegroundWindow();

    /// Gives focus back to the window that had it before an editor was opened.
    public static void Activate(IntPtr hwnd)
    {
        if (hwnd != IntPtr.Zero) SetForegroundWindow(hwnd);
    }

    /// A panel that never takes focus from the meeting app and stays off the taskbar and Alt-Tab.
    public static void MakeNonActivating(Window w) => MakeNonActivating(HwndSource.FromHwnd(new WindowInteropHelper(w).EnsureHandle()));

    internal static void MakeNonActivating(HwndSource source)
    {
        var hwnd = source.Handle;
        SetWindowLong(hwnd, GWL_EXSTYLE, GetWindowLong(hwnd, GWL_EXSTYLE) | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
        source.AddHook(KeepForeground);
    }

    private static IntPtr KeepForeground(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // This also covers Windows' activate-by-hover setting, which may ignore WS_EX_NOACTIVATE.
        if (message != 0x0021) return IntPtr.Zero; // WM_MOUSEACTIVATE
        handled = true;
        return new IntPtr(3); // MA_NOACTIVATE: still deliver the click.
    }

    /// Kept out of screen shares and recordings (Windows 10 2004+; older systems show it black).
    public static void SetCapturable(Window w, bool capturable) => SetCapturable(new WindowInteropHelper(w).EnsureHandle(), capturable);

    internal static void SetCapturable(IntPtr hwnd, bool capturable)
    {
        if (capturable) { SetWindowDisplayAffinity(hwnd, WDA_NONE); return; }
        if (!SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE)) SetWindowDisplayAffinity(hwnd, WDA_MONITOR);
    }

    /// A dialog opened over a capture-proof surface follows the same setting from its first frame.
    internal static void ProtectDialog(Window dialog, Func<bool> capturable) =>
        dialog.SourceInitialized += (_, _) => SetCapturable(dialog, capturable());

    // MARK: Placing a window in device pixels

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }

    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const uint SWP_NOSIZE = 0x0001, SWP_NOZORDER = 0x0004, SWP_NOACTIVATE = 0x0010;

    [DllImport("user32.dll")] private static extern IntPtr MonitorFromRect(ref RECT rect, uint flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);

    /// The work area (device pixels) of the monitor that holds most of `pixels`.
    public static Rect WorkAreaOf(Rect pixels)
    {
        var r = new RECT { Left = (int)pixels.Left, Top = (int)pixels.Top, Right = (int)Math.Ceiling(pixels.Right), Bottom = (int)Math.Ceiling(pixels.Bottom) };
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(MonitorFromRect(ref r, MONITOR_DEFAULTTONEAREST), ref info)) return Rect.Empty;
        return new Rect(info.rcWork.Left, info.rcWork.Top, info.rcWork.Right - info.rcWork.Left, info.rcWork.Bottom - info.rcWork.Top);
    }

    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);

    /// Whether the primary mouse button is held down right now (the hardware state, not the message queue's).
    public static bool PrimaryButtonDown() => GetAsyncKeyState(GetSystemMetrics(23 /* SM_SWAPBUTTON */) != 0 ? 0x02 : 0x01) < 0;

    /// Moves a window's top-left corner to a point in device pixels, without activating it.
    /// (Window.Left/Top are DIPs of the window's current monitor, which is wrong across monitors.)
    public static void MoveTo(Window w, int x, int y)
    {
        var hwnd = new WindowInteropHelper(w).EnsureHandle();
        SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
    }

    // A WPF Popup has its own HWND and does not inherit the overlay's capture affinity.
    internal static void ProtectOverlayPopup(Popup popup, Window overlay, Func<bool> capturable)
    {
        var child = (FrameworkElement)popup.Child;
        DesktopTheme.Attach(child);
        PresentationSource.AddSourceChangedHandler(child, (_, e) =>
        {
            if (e.NewSource is not HwndSource source || source == PresentationSource.FromVisual(overlay)) return;
            MakeNonActivating(source);
            SetCapturable(source.Handle, capturable());
        });
    }

    internal static void SetPopupCapturable(Popup popup, bool capturable)
    {
        if (popup.IsOpen && PresentationSource.FromVisual(popup.Child) is HwndSource source)
            SetCapturable(source.Handle, capturable);
    }

    // MARK: Push-to-talk key

    public const int VK_RCONTROL = 0xA3, VK_RMENU = 0xA5;

    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);

    /// Watches one push-to-talk key system-wide without installing a global WH_KEYBOARD_LL hook
    /// (which Windows silently drops on UI stalls and antivirus tools often block on unsigned builds).
    /// Polls GetAsyncKeyState every 20 ms on a lightweight background thread.
    public sealed class KeyWatch : IDisposable
    {
        private readonly ManualResetEventSlim stop = new();
        private readonly Thread thread;
        private volatile int key;
        private volatile bool down;
        private int disposed;

        public int Key
        {
            get => key;
            set
            {
                if (key != value)
                {
                    key = value;
                    down = false;
                    Log.Debug($"key: watch vk=0x{value:X2}");
                }
            }
        }

        public event Action? Down;
        public event Action? Up;

        public KeyWatch(int key)
        {
            this.key = key;
            Log.Debug($"key: watch ready vk=0x{key:X2}");
            thread = new Thread(RunLoop) { IsBackground = true, Name = "HuiYi.KeyWatch" };
            thread.Start();
        }

        private void RunLoop()
        {
            while (!stop.Wait(20))
            {
                var vk = key;
                var pressed = (GetAsyncKeyState(vk) & 0x8000) != 0;
                if (pressed && !down)
                {
                    down = true;
                    Log.Debug($"key: down vk=0x{vk:X2}");
                    Down?.Invoke();
                }
                else if (!pressed && down)
                {
                    down = false;
                    Log.Debug($"key: up vk=0x{vk:X2}");
                    Up?.Invoke();
                }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            stop.Set();
            if (thread.IsAlive && Thread.CurrentThread != thread) thread.Join(500);
            stop.Dispose();
        }
    }

    // MARK: Launch at login

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunName = "HuiYi";

    public static void SetLaunchAtLogin(bool on)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, true);
            if (key == null) return;
            if (on) key.SetValue(RunName, $"\"{Environment.ProcessPath}\" --background");
            else key.DeleteValue(RunName, false);
        }
        catch (Exception e)
        {
            Log.Debug($"login item: {e.Message}");
        }
    }

    private const uint ES_CONTINUOUS = 0x80000000;
    private const uint ES_SYSTEM_REQUIRED = 0x00000001;
    private const uint ES_DISPLAY_REQUIRED = 0x00000002;
    private static bool screenAwake;

    [DllImport("kernel32.dll")] private static extern uint SetThreadExecutionState(uint esFlags);

    /// Prevents display sleep while a meeting is active; must be called on the UI thread because
    /// SetThreadExecutionState is per-thread.
    public static void SetKeepScreenOn(bool on)
    {
        if (screenAwake == on) return;
        try
        {
            var flags = on ? ES_CONTINUOUS | ES_DISPLAY_REQUIRED | ES_SYSTEM_REQUIRED : ES_CONTINUOUS;
            if (SetThreadExecutionState(flags) != 0)
            {
                screenAwake = on;
                Log.Debug($"screen: keep-on {(on ? "enabled" : "cleared")}");
            }
        }
        catch (Exception e) { Log.Debug($"screen: keep-on failed ({e.GetType().Name})"); }
    }

    public static void Open(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch (Exception e) { Log.Debug($"open: {e.Message}"); }
    }
}
