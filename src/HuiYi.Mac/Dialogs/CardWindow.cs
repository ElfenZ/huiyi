using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using HuiYi.Localization;

namespace HuiYi.Mac;

/// The app's own dialog look (the Windows app's Dialog, LineEditWindow…): a white card with a soft
/// shadow and no title bar, dragged by its background, Esc to cancel. A subclass builds its body and
/// closes with its answer; `Ask` shows it over `owner` and returns that answer (default when cancelled).
public abstract class CardWindow<T> : Window
{
    protected CardWindow()
    {
        WindowDecorations = Avalonia.Controls.WindowDecorations.None;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        Background = null;
        CanResize = false;
        ShowInTaskbar = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Foreground = Palette.Ink;
        Icon = Icons.Window();
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; Finish(default); }
            // ⌘↩ (the Windows app's Ctrl+Enter) saves where the dialog has a default action.
            else if (e.Key == Key.Enter && e.KeyModifiers.HasFlag(KeyModifiers.Meta) && DefaultAction is { } act) { e.Handled = true; act(); }
        };
        PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && !InsideInteractive(e.Source as Visual)) BeginMoveDrag(e);
        };
    }

    /// What ⌘↩ does: usually the primary button's action.
    protected Action? DefaultAction { get; set; }

    /// The card around `body`.
    protected void SetBody(Control body, double padding = 22) => Content = new Border
    {
        Background = Brushes.White, CornerRadius = new CornerRadius(12), Padding = new Thickness(padding, 20, padding, 18),
        Margin = new Thickness(18), BorderBrush = Palette.Line, BorderThickness = new Thickness(1),
        BoxShadow = new BoxShadows(new BoxShadow { OffsetY = 6, Blur = 26, Color = Color.FromArgb(0x30, 0x1B, 0x14, 0x60) }),
        Child = body,
    };

    public Task<T?> Ask(Window? owner)
    {
        if (owner is { IsVisible: true }) return ShowDialog<T?>(owner);
        // No window to sit over (the menu bar's actions): centred on the screen, in front.
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        var done = new TaskCompletionSource<T?>();
        Closed += (_, _) => done.TrySetResult(answer);
        Show();
        MacWindows.ActivateApp();
        Activate();
        return done.Task;
    }

    private T? answer;

    /// Closes with `value` as the answer.
    protected void Finish(T? value)
    {
        // The first answer counts: closing deactivates the card, which must not undo a save.
        if (finished) return;
        finished = true;
        answer = value;
        Close(value);
    }

    private bool finished;

    private static bool InsideInteractive(Visual? v)
    {
        for (; v != null; v = v.GetVisualParent())
            if (v is TextBox or Button or ToggleButton or ComboBox or Slider or ScrollBar or SelectableTextBlock) return true;
        return false;
    }

    // MARK: Parts every dialog uses

    protected static TextBlock Heading(Func<string> text) =>
        UiText.Bind(new TextBlock { FontSize = 16, FontWeight = FontWeight.SemiBold, Foreground = Palette.Ink, TextWrapping = TextWrapping.Wrap },
            (TextBlock.TextProperty, text));

    protected static TextBlock Note(Func<string> text, double top = 6, double bottom = 0) =>
        UiText.Bind(new TextBlock
        {
            FontSize = 12.5, Foreground = Palette.Solid(0x5A, 0x5F, 0x6B), TextWrapping = TextWrapping.Wrap, LineHeight = 20,
            Margin = new Thickness(0, top, 0, bottom),
        }, (TextBlock.TextProperty, text));

    protected static TextBlock Label(Func<string> text, double top = 0) =>
        UiText.Bind(new TextBlock { FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = Palette.Grey, Margin = new Thickness(0, top, 0, 6) },
            (TextBlock.TextProperty, text));

    protected static Button Btn(Func<string> text, string? cls, Action click)
    {
        var b = UiText.Bind(new Button { Padding = new Thickness(18, 6) }, (ContentControl.ContentProperty, text));
        if (cls != null) b.Classes.Add(cls);
        b.Click += (_, _) => click();
        return b;
    }

    /// Cancel, then the primary button, on the right.
    protected StackPanel Buttons(params Button[] buttons)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8, Margin = new Thickness(0, 20, 0, 0) };
        foreach (var b in buttons) row.Children.Add(b);
        return row;
    }

    protected Button CancelButton() => Btn(() => L.T("取消"), null, () => Finish(default));
}

/// A yes/no question in the app's look: an icon, a title, a line or two, two buttons.
public sealed class Dialog : CardWindow<bool>
{
    /// Asks a yes/no question over `owner`. `danger`: the action can't be undone (red button).
    public static async Task<bool> Confirm(Window? owner, string title, string message, string? confirm = null, bool danger = false) =>
        await new Dialog(title, message, confirm ?? L.T("确定"), danger).Ask(owner);

    /// A message with one button (an export that failed).
    public static async Task Tell(Window? owner, string title, string message) =>
        await new Dialog(title, message, L.T("确定"), false, single: true).Ask(owner);

    internal static Dialog EndMeeting(Action onConfirmed) => new("结束当前会议？",
        "确认后将停止收听并保存本场记录。", "结束会议", danger: false, onConfirmed: onConfirmed);

    private Dialog(string title, string message, string confirm, bool danger, bool single = false, Action? onConfirmed = null)
    {
        var safeDefault = onConfirmed != null;
        if (safeDefault) UiText.Set(this, TitleProperty, () => L.T(title));
        else Title = title;

        var top = safeDefault
            ? Top(() => L.T(title), () => L.T(message), danger, 350)
            : Top(() => title, () => message, danger, 300);

        var confirmed = false;
        void Accept()
        {
            if (confirmed) return;
            confirmed = true;
            Finish(true);
            onConfirmed?.Invoke();
        }

        var ok = Btn(safeDefault ? () => L.T(confirm) : () => confirm,
            safeDefault ? null : danger ? "danger" : "primary",
            Accept);
        ok.IsDefault = !safeDefault;

        Button? cancel = null;
        if (safeDefault)
        {
            cancel = Btn(() => L.T("继续记录"), "primary", () => Finish(false));
            cancel.IsDefault = true;
            var close = UiText.Bind(new Button
            {
                Content = "×", IsTabStop = false, Padding = new Thickness(7, 1), VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(8, 0, 0, 0),
            }, (ToolTip.TipProperty, () => L.T("关闭")), (Avalonia.Automation.AutomationProperties.NameProperty, () => L.T("关闭")));
            close.Click += (_, _) => Finish(false);
            DockPanel.SetDock(close, Dock.Right);
            top.Children.Insert(1, close);
            AddHandler(KeyDownEvent, (_, e) =>
            {
                if (e.Key == Key.Escape)
                {
                    e.Handled = true;
                    Finish(false);
                }
                else if (e.Key == Key.Enter)
                {
                    e.Handled = true;
                    if (ok.IsFocused) Accept();
                    else Finish(false);
                }
            }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        }

        var body = new StackPanel();
        body.Children.Add(top);
        body.Children.Add(single ? Buttons(ok) : Buttons(cancel ?? CancelButton(), ok));
        SetBody(body);
        Opened += (_, _) => (safeDefault ? cancel! : ok).Focus();
    }

    /// Developer snapshot: the box as it would open.
    public static Window ForSnapshot(string title, string message, string confirm, bool danger) => new Dialog(title, message, confirm, danger);

    /// The icon (red ! for `danger`, else blue i) beside the title and message, `width` wide for the text.
    internal static DockPanel Top(string title, string message, bool danger, double width) =>
        Top(() => title, () => message, danger, width);

    internal static DockPanel Top(Func<string> title, Func<string> message, bool danger, double width)
    {
        var accent = danger ? Color.FromRgb(0xE5, 0x48, 0x4D) : Color.FromRgb(0x4F, 0x5B, 0xD5);
        var icon = new Border
        {
            Width = 40, Height = 40, CornerRadius = new CornerRadius(20), VerticalAlignment = VerticalAlignment.Top,
            Background = new SolidColorBrush(Color.FromArgb(0x1F, accent.R, accent.G, accent.B)),
            Child = new TextBlock
            {
                Text = danger ? "!" : "i", FontSize = 19, FontWeight = FontWeight.Bold, Foreground = new SolidColorBrush(accent),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            },
        };
        var text = new StackPanel { Margin = new Thickness(14, 0, 0, 0), Width = width };
        text.Children.Add(Heading(title));
        text.Children.Add(Note(message));
        var top = new DockPanel();
        DockPanel.SetDock(icon, Dock.Left);
        top.Children.Add(icon);
        top.Children.Add(text);
        return top;
    }
}

/// What to do with a meeting that still has local recordings.
public enum MeetingDeletion { Cancel, DeleteWithRecordings, SaveRecordingsFirst }

/// Deleting a meeting with local recordings (the Windows app's Dialog.MeetingDeletion): 取消 is the
/// default, so Return or Esc keeps everything; the two ways to delete are spelled out.
public sealed class MeetingDeletionDialog : CardWindow<MeetingDeletion>
{
    public static Task<MeetingDeletion> Ask(Window owner, string title, string message) => new MeetingDeletionDialog(title, message).Ask(owner);

    public static Window ForSnapshot(string title, string message) => new MeetingDeletionDialog(title, message);

    private MeetingDeletionDialog(string title, string message)
    {
        Title = title;
        var cancel = CancelButton();
        cancel.IsDefault = true;
        var discard = Btn(() => L.T("连录音一起删除"), "danger", () => Finish(MeetingDeletion.DeleteWithRecordings));
        var save = Btn(() => L.T("另存录音并删除会议"), "primary", () => Finish(MeetingDeletion.SaveRecordingsFirst));
        var body = new StackPanel();
        body.Children.Add(Dialog.Top(title, message, danger: true, 420));
        body.Children.Add(Buttons(cancel, discard, save));
        SetBody(body);
        Opened += (_, _) => cancel.Focus();
    }
}
