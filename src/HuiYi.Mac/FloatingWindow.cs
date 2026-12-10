using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;

namespace HuiYi.Mac;

/// The live panel and the floating subtitles: borderless, over every app and Space, never taking
/// focus from the meeting app (an AppKit non-activating panel, see MacWindows.MakePanel), and kept
/// out of screen sharing unless the user lets them show.
public abstract class FloatingWindow : Window
{
    protected readonly MacAppModel Model;
    private bool made;

    protected FloatingWindow(MacAppModel model)
    {
        Model = model;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        CanResize = false;
        WindowDecorations = Avalonia.Controls.WindowDecorations.None;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        Background = null;
        Icon = Icons.Window();
        Opened += (_, _) => MakePanel();
    }

    /// The NSWindow behind this window (off a real desktop, e.g. snapshots: none).
    protected IntPtr NativeHandle => TryGetPlatformHandle() is { HandleDescriptor: "NSWindow" } h ? h.Handle : IntPtr.Zero;

    private void MakePanel()
    {
        if (made || NativeHandle == IntPtr.Zero) return;
        made = true;
        if (!MacWindows.MakePanel(NativeHandle)) Log.Debug($"{GetType().Name}: not a panel, floats as a window");
        ApplyCapturable();
    }

    /// Closing (the user, or a quit closing every window): the NSWindow gets its own class back first,
    /// or AppKit crashes releasing it.
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || !made) return;
        made = false;
        MacWindows.UnmakePanel(NativeHandle);
    }

    /// Shows (or keeps showing) the window without taking focus.
    public void ShowNoFocusWindow()
    {
        if (!IsVisible) Show();
        MakePanel();
        MacWindows.ShowInactive(NativeHandle);
    }

    /// Kept out of captures unless 共享中可见 is chosen in settings.
    public virtual void ApplyCapturable() => MacWindows.SetCapturable(NativeHandle, !Model.Settings.HideFromCaptures);

    public void ApplyOpacity() => Opacity = AppSettings.ClampOpacity(Model.Settings.OverlayOpacity);

    /// Lets the window take the keyboard while a text box in it is used.
    protected void AllowKey(bool on) => MacWindows.AllowKey(NativeHandle, on);

    /// Drag the window by `handle` (its header).
    protected void DragBy(Control handle) => handle.PointerPressed += (_, e) =>
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && e.Source is not Button) BeginMoveDrag(e);
    };

    /// The work area of the screen the window is on (else the main one).
    protected PixelRect WorkArea => (Screens.ScreenFromWindow(this) ?? Screens.Primary)?.WorkingArea ?? new PixelRect(0, 0, 1440, 900);

    protected double Scale => (Screens.ScreenFromWindow(this) ?? Screens.Primary)?.Scaling ?? 1;
}
