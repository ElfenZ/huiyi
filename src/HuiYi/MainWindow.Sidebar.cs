using HuiYi.Localization;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;

namespace HuiYi.App;

public partial class MainWindow
{
    private const double MinSidebarWidth = 252;
    private const double MaxSidebarWidth = 540;
    private const double MinDetailWidth = 420;
    private double preferredSidebarWidth;
    private double? sidebarDragStart;
    private int pendingTodos = -1;

    private void InitializeSidebar()
    {
        var saved = model.Settings.RecordsSidebarWidth;
        preferredSidebarWidth = double.IsFinite(saved) ? Math.Clamp(saved, MinSidebarWidth, MaxSidebarWidth) : 290;
        SetSidebarWidth(preferredSidebarWidth);
        // Leave room for meeting rows even when the controls above them grow at narrow widths.
        // Only the tools scroll; archive scope, group creation and the footer stay beside the list.
        void FitSidebarTools()
        {
            const double listViewport = 72;
            SidebarTools.MaxHeight = Math.Max(0, SidebarDock.ActualHeight - listViewport
                - SidebarListHeader.DesiredSize.Height - SidebarFooter.DesiredSize.Height);
        }
        SidebarDock.SizeChanged += (_, _) => FitSidebarTools();
        SidebarListHeader.SizeChanged += (_, _) => FitSidebarTools();
        SidebarFooter.SizeChanged += (_, _) => FitSidebarTools();
        ZoomContent.SizeChanged += (_, e) =>
        {
            if (!e.WidthChanged) return;
            sidebarDragStart = null;
            // ZoomContent is measured before the existing layout transform. Leave the saved
            // preference alone when zoom or available window space temporarily constrains it.
            SidebarColumn.MaxWidth = Math.Clamp(e.NewSize.Width - ZoomContent.ColumnDefinitions[1].Width.Value - MinDetailWidth,
                MinSidebarWidth, MaxSidebarWidth);
            SidebarColumn.MinWidth = MinSidebarWidth;
            SetSidebarWidth(preferredSidebarWidth);
        };
        SidebarSplitter.DragStarted += (_, _) => sidebarDragStart = SidebarColumn.Width.Value;
        SidebarSplitter.DragCompleted += (_, e) =>
        {
            if (!e.Canceled && sidebarDragStart is { } start) SaveSidebarWidthIfChanged(start);
            sidebarDragStart = null;
            SetSidebarWidth(preferredSidebarWidth);
        };
        SidebarSplitter.PreviewKeyDown += (_, e) =>
        {
            if (e.Key is not (Key.Left or Key.Right) || SidebarSplitter.IsDragging) return;
            var start = SidebarColumn.Width.Value;
            SetSidebarWidth(start + (e.Key == Key.Right ? 1 : -1) * SidebarSplitter.KeyboardIncrement);
            SaveSidebarWidthIfChanged(start);
            e.Handled = true;
        };
    }

    private void SetSidebarWidth(double width) => SidebarColumn.Width =
        new GridLength(Math.Clamp(width, MinSidebarWidth, SidebarColumn.MaxWidth));

    private void SaveSidebarWidthIfChanged(double start)
    {
        var width = Math.Round(SidebarColumn.Width.Value, 1);
        if (Math.Abs(width - start) < 0.1) return;
        preferredSidebarWidth = model.Settings.RecordsSidebarWidth = width;
        model.Settings.Save();
    }

    private void RefreshTodoBadge()
    {
        var count = TodoCenter.Collect(model.Store).Count(t => !t.Done);
        if (pendingTodos != count)
        {
            pendingTodos = count;
            TodoBadgeText.Text = count > 99 ? "99+" : count.ToString();
            UiText.Set(TodoButton, nameof(ToolTip), () =>
                L.T("全局待办中心：聚合所有会议待办并导出日历") + "\n" + L.F("{0} 项待完成", count));
            var name = new UiText(() => L.T("待办中心") + " · " + L.F("{0} 项待完成", count));
            TodoButton.SetBinding(AutomationProperties.NameProperty, new Binding(nameof(UiText.Value)) { Source = name });
        }
        FitTodoBadge();
    }

    private void TodoBadgeRow_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged) FitTodoBadge();
    }

    private void FitTodoBadge()
    {
        if (pendingTodos <= 0)
        {
            TodoBadge.Visibility = Visibility.Collapsed;
            return;
        }
        var dpi = VisualTreeHelper.GetDpi(TodoBadgeRow).PixelsPerDip;
        double TextWidth(System.Windows.Controls.TextBlock block, string text) => new FormattedText(text, CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight, new Typeface(block.FontFamily, block.FontStyle, block.FontWeight, block.FontStretch),
            block.FontSize, Brushes.Black, dpi).WidthIncludingTrailingWhitespace;
        var required = TextWidth(TodoLabel, L.T("待办中心")) + TextWidth(TodoIcon, TodoIcon.Text) + TodoIcon.Margin.Right
            + TextWidth(TodoBadgeText, TodoBadgeText.Text) + TodoBadge.Padding.Left + TodoBadge.Padding.Right + TodoBadge.Margin.Left + 2;
        TodoBadge.Visibility = TodoBadgeRow.ActualWidth >= required ? Visibility.Visible : Visibility.Collapsed;
    }
}
