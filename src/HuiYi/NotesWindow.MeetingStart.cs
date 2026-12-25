using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using HuiYi.Localization;

namespace HuiYi.App;

public partial class NotesWindow
{
    private const double DropdownHeight = 260, DropdownReadableWidth = 260, DropdownGap = 4;
    private readonly RealtimeStartPicker startPicker;
    private readonly (ComboBox Box, Popup Popup)[] startDropdowns;
    private (string? Group, string Choice) meetingSelection;
    private CancellationTokenSource? startRequest;
    private bool showMeetingStart;
    private bool offscreenPanel;

    internal AsrChoicePicker ModelPicker { get; } = new();

    private void WireMeetingStart()
    {
        model.RealtimeSelectionChanged += RefreshMeetingStart;
        model.StateChanged += RefreshMeetingStart;
        Closed += (_, _) =>
        {
            model.RealtimeSelectionChanged -= RefreshMeetingStart;
            model.StateChanged -= RefreshMeetingStart;
        };
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is not false) return;
            CloseStartDropdowns();
            CancelMeetingStart();
        };
        PreviewMouseDown += (_, e) =>
        {
            // A list is a separate HWND. Let its rows receive clicks, but consume the first
            // press in the panel so closing a list doesn't also start a meeting underneath it.
            if (e.OriginalSource is Visual visual && PresentationSource.FromVisual(visual) == PresentationSource.FromVisual(this)
                && CloseStartDropdowns()) e.Handled = true;
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && (CloseStartDropdowns() || CancelMeetingStart())) e.Handled = true;
        };
        LocationChanged += (_, _) =>
        {
            if (offscreenPanel) return;
            foreach (var (box, popup) in startDropdowns)
                if (box.IsDropDownOpen) FitDropdownToMonitor(box, popup);
        };
    }

    private void RefreshMeetingStart()
    {
        var show = showMeetingStart && !model.IsListening;
        StartOptions.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        var ownRequest = startRequest != null;
        StartBtn.Visibility = !show ? Visibility.Collapsed : ownRequest ? Visibility.Hidden : Visibility.Visible;
        CancelStartBtn.Visibility = show && ownRequest ? Visibility.Visible : Visibility.Collapsed;
        if (!show)
        {
            CloseStartDropdowns();
            StartError.Visibility = Visibility.Collapsed;
            return;
        }

        var selection = (model.NextMeetingGroup, model.NextMeetingModel);
        if (selection != meetingSelection) StartError.Visibility = Visibility.Collapsed;
        meetingSelection = selection;
        var busy = startRequest != null || model.IsStartingMeeting;
        startPicker.Refresh();
        if (busy) ProjectBox.IsEnabled = ModelPicker.IsEnabled = TodosSwitch.IsEnabled = RefineSwitch.IsEnabled = false;
        var hasError = StartError.Visibility == Visibility.Visible;
        if (busy || hasError) SelectionHint.Visibility = Visibility.Collapsed;
        // Keep the source line's height when status replaces it, so the previous meeting's
        // viewport doesn't jump as a short waiting message comes and goes.
        AudioSources.Visibility = busy || hasError || SelectionHint.Visibility == Visibility.Visible ? Visibility.Hidden : Visibility.Visible;
        UiText.Set(AudioSources, "Text", () => L.T(model.Settings.ListenMic ? "收听电脑声音和麦克风。" : "仅收听电脑声音。"));
        StartBtn.IsEnabled = !busy;
        CancelStartBtn.IsEnabled = startRequest is { IsCancellationRequested: false };
        BusyStartText.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        UiText.Set(BusyStartText, "Text", () => L.T(startRequest?.IsCancellationRequested == true ? "正在取消…" : "正在开始会议…"));
    }

    internal bool CancelMeetingStart()
    {
        if (model.IsListening || startRequest is not { IsCancellationRequested: false } request) return false;
        request.Cancel();
        RefreshMeetingStart();
        return true;
    }

    private void CancelStart_Click(object sender, RoutedEventArgs e) => CancelMeetingStart();
    private async void NewMeeting_Click(object sender, RoutedEventArgs e) => await StartMeetingFromPanel();

    internal async Task StartMeetingFromPanel()
    {
        if (CloseStartDropdowns() || !IsVisible || !showMeetingStart || model.IsListening || model.IsStartingMeeting || startRequest != null) return;
        using var request = new CancellationTokenSource();
        startRequest = request;
        StartError.Visibility = Visibility.Collapsed;
        RefreshMeetingStart();
        try
        {
            await ((App)Application.Current).StartSelectedMeeting(cancellation: request.Token, showPanel: true,
                onFailure: ShowStartError);
        }
        finally
        {
            startRequest = null;
            RefreshMeetingStart();
        }
    }

    /// Why the last start was refused, beside the choices that fix it (tray and prompt starts too).
    internal void ShowStartError(string message)
    {
        if (!IsVisible) return;
        StartErrorText.Text = message;
        StartError.Visibility = Visibility.Visible;
        meetingSelection = (model.NextMeetingGroup, model.NextMeetingModel);
        RefreshMeetingStart();
    }

    private bool CloseStartDropdowns()
    {
        var closed = false;
        foreach (var (box, _) in startDropdowns)
        {
            if (!box.IsDropDownOpen) continue;
            box.IsDropDownOpen = false;
            closed = true;
        }
        return closed;
    }

    private (ComboBox Box, Popup Popup) ProtectStartDropdown(ComboBox box)
    {
        box.ApplyTemplate();
        var popup = (Popup)box.Template.FindName("PART_Popup", box);
        popup.PlacementTarget = box;
        box.MaxDropDownHeight = DropdownHeight;
        var list = (Border)popup.Child;
        // Pixel scrolling also works when the models are grouped and a single group won't fit.
        ((ScrollViewer)list.Child).CanContentScroll = false;
        Native.ProtectOverlayPopup(popup, this, () => !model.Settings.HideFromCaptures);
        box.PreviewMouseDown += (_, _) => PositionStartDropdown(box, popup);
        box.DropDownOpened += (_, _) => PositionStartDropdown(box, popup);
        popup.Opened += (_, _) =>
        {
            // WPF clamps the popup to a real monitor even when an acceptance window is offscreen.
            if (offscreenPanel && PresentationSource.FromVisual(popup.Child) is HwndSource source)
                Native.MoveWithoutActivation(source.Handle, new Point(-29500, -30000));
        };
        return (box, popup);
    }

    private void PositionStartDropdown(ComboBox box, Popup popup)
    {
        var list = (FrameworkElement)popup.Child;
        list.Width = Math.Max(box.ActualWidth, Math.Min(StartOptions.ActualWidth, DropdownReadableWidth));
        // Expand toward the other selector while keeping the list within the board's inner width.
        var alignRight = box == ModelPicker ? box.ActualWidth - list.Width : 0;
        popup.HorizontalOffset = alignRight - list.Margin.Left;
        if (!offscreenPanel) FitDropdownToMonitor(box, popup);
    }

    private static void FitDropdownToMonitor(ComboBox box, Popup popup)
    {
        var area = Native.ScreenWorkArea(box.PointToScreen(new Point(box.ActualWidth / 2, box.ActualHeight / 2)));
        FitStartDropdown(box, popup, new Rect(box.PointFromScreen(area.TopLeft), box.PointFromScreen(area.BottomRight)));
    }

    // The work area is measured relative to the selector, in DIPs rather than screen pixels.
    internal static void FitStartDropdown(ComboBox box, Popup popup, Rect workArea)
    {
        var list = (FrameworkElement)popup.Child;
        var margins = list.Margin.Top + list.Margin.Bottom;
        var above = -workArea.Top - DropdownGap - margins;
        var below = workArea.Bottom - box.ActualHeight - DropdownGap - margins;
        var openAbove = below < DropdownHeight && above > below;
        box.MaxDropDownHeight = Math.Clamp(openAbove ? above : below, 0, DropdownHeight);
        popup.VerticalOffset = openAbove ? -DropdownGap : DropdownGap;
        popup.Placement = openAbove ? PlacementMode.Top : PlacementMode.Bottom;
    }
}
