using HuiYi.Localization;
using Microsoft.Win32;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace HuiYi.App;

internal abstract class ExportOptionsDialog : Window
{
    protected static readonly MeetingDraft[] Drafts = [MeetingDraft.Notes, MeetingDraft.Cleaned, MeetingDraft.Transcript];
    protected StackPanel Body { get; } = new();
    protected Button Accept { get; }

    protected ExportOptionsDialog(Func<string> titleText, double width)
    {
        Width = Math.Min(width, SystemParameters.WorkArea.Width - 24);
        MaxHeight = SystemParameters.WorkArea.Height - 24;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Brushes.Transparent;
        FontFamily = new("Microsoft YaHei UI, Segoe UI");
        UiText.Set(this, nameof(Title), titleText);
        var frame = new DockPanel { Margin = new Thickness(22, 18, 22, 20) };
        KeyboardNavigation.SetTabNavigation(frame, KeyboardNavigationMode.Cycle);
        var title = Label(titleText);
        title.FontSize = DesktopType.Heading;
        title.FontWeight = FontWeights.SemiBold;
        title.Margin = new Thickness(0, 0, 0, 16);
        DockPanel.SetDock(title, Dock.Top);
        frame.Children.Add(title);
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        var cancel = UiText.Bind(new Button { IsCancel = true, Style = (Style)FindResource("Btn"), Margin = new Thickness(0, 0, 8, 0) },
            (nameof(ContentControl.Content), () => L.T("取消")));
        cancel.Click += (_, _) => Close();
        Accept = new Button { IsDefault = true, Style = (Style)FindResource("PrimaryBtn") };
        actions.Children.Add(cancel);
        actions.Children.Add(Accept);
        KeyboardNavigation.SetTabNavigation(actions, KeyboardNavigationMode.Local);
        KeyboardNavigation.SetTabIndex(actions, 1);
        DockPanel.SetDock(actions, Dock.Bottom);
        frame.Children.Add(actions);
        var scroll = new ScrollViewer { Content = Body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false };
        KeyboardNavigation.SetTabNavigation(scroll, KeyboardNavigationMode.Local);
        KeyboardNavigation.SetTabIndex(scroll, 0);
        frame.Children.Add(scroll);
        Content = new Border { Background = Theme.Surface, BorderBrush = Theme.Line, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12), Margin = new Thickness(8), Child = frame };
    }

    protected static TextBlock Label(Func<string> text, bool secondary = false) => UiText.Bind(new TextBlock
    {
        Foreground = secondary ? Theme.Grey : Theme.Ink,
        FontSize = secondary ? DesktopType.Detail : DesktopType.Label,
        TextWrapping = TextWrapping.Wrap,
    }, (nameof(TextBlock.Text), text));
}

internal sealed class ManualDraftExportDialog : ExportOptionsDialog
{
    private readonly Dictionary<MeetingDraft, CheckBox> choices = [];
    private readonly CheckBox merge = new() { IsChecked = false, FontSize = DesktopType.Label };
    private readonly TextBlock fileCount = Label(() => "", secondary: true);
    internal MeetingDraft Selection { get; private set; }
    internal MeetingDraft DraftToView { get; private set; }
    internal bool Merge => merge.IsChecked == true;

    internal static string FormatLabel(ManualDraftExport.Format format) => format switch
    {
        ManualDraftExport.Format.Word => L.T("Word 文档 (.docx)"),
        ManualDraftExport.Format.Markdown => "Markdown (.md)",
        ManualDraftExport.Format.Text => L.T("文本 (.txt)"),
        _ => throw new ArgumentOutOfRangeException(nameof(format)),
    };

    internal ManualDraftExportDialog(Session meeting, MeetingDraft current, ManualDraftExport.Format format)
        : base(() => L.F("导出 {0}", FormatLabel(format)), 450)
    {
        var instruction = Label(() => L.T("选择要导出的稿件"), secondary: true);
        instruction.Margin = new Thickness(0, 0, 0, 8);
        Body.Children.Add(instruction);
        var focusStyle = (Style)FindResource("HuiYiFocus");
        Button? firstView = null;
        foreach (var draft in Drafts)
        {
            var available = TranscriptExport.IsAvailable(meeting, draft);
            var choice = UiText.Bind(new CheckBox
            {
                IsChecked = available && current == draft, IsEnabled = available, FontSize = DesktopType.Label,
                FocusVisualStyle = focusStyle,
            }, (nameof(ContentControl.Content), () => AppModel.DraftLabel(draft)));
            choices[draft] = choice;
            choice.Checked += (_, _) => RefreshSelection();
            choice.Unchecked += (_, _) => RefreshSelection();
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
            var text = new StackPanel();
            text.Children.Add(choice);
            if (!available)
            {
                var stale = draft == MeetingDraft.Notes ? TranscriptExport.HasNotesBody(meeting.Notes)
                    : draft == MeetingDraft.Cleaned && meeting.Cleaned is { Paragraphs.Count: > 0 };
                var noNotesBody = draft == MeetingDraft.Notes && !stale && meeting.Notes is { IsEmpty: false };
                var reason = Label(() => L.T(draft == MeetingDraft.Transcript ? "这场会议还没有对话内容"
                    : stale ? "这份稿件已过期，请先更新。" : noNotesBody ? "纪要没有可导出的正文。" : "这份稿件尚未生成。"), secondary: true);
                reason.Margin = new Thickness(22, 0, 0, 6);
                text.Children.Add(reason);
                if (draft != MeetingDraft.Transcript)
                {
                    var view = UiText.Bind(new Button
                    {
                        Style = (Style)FindResource("Btn"), VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(12, 0, 0, 0), Padding = new Thickness(10, 4, 10, 4),
                    }, (nameof(ContentControl.Content), () => L.T(stale ? "前往更新" : "前往查看")));
                    view.SetBinding(AutomationProperties.NameProperty, new System.Windows.Data.Binding(nameof(UiText.Value))
                    {
                        Source = new UiText(() => $"{AppModel.DraftLabel(draft)}: {L.T(stale ? "前往更新" : "前往查看")}"),
                    });
                    view.Click += (_, _) => { DraftToView = draft; Close(); };
                    firstView ??= view;
                    DockPanel.SetDock(view, Dock.Right);
                    row.Children.Add(view);
                }
            }
            row.Children.Add(text);
            Body.Children.Add(row);
        }
        Body.Children.Add(new Border { Height = 1, Background = Theme.Line, Margin = new Thickness(0, 8, 0, 10) });
        merge.FocusVisualStyle = focusStyle;
        UiText.Set(merge, nameof(ContentControl.Content), () => L.T("合并为一个文件"));
        merge.Checked += (_, _) => RefreshSelection();
        merge.Unchecked += (_, _) => RefreshSelection();
        Body.Children.Add(merge);
        fileCount.Margin = new Thickness(22, 2, 0, 0);
        AutomationProperties.SetLiveSetting(fileCount, AutomationLiveSetting.Polite);
        Body.Children.Add(fileCount);
        UiText.Set(Accept, nameof(ContentControl.Content), () => L.T("导出"));
        Accept.Click += (_, _) => DialogResult = true;
        RefreshSelection();
        Loaded += (_, _) =>
        {
            var first = choices.Values.FirstOrDefault(choice => choice.IsChecked == true)
                ?? choices.Values.FirstOrDefault(choice => choice.IsEnabled);
            if (first != null) first.Focus();
            else firstView?.Focus();
        };
    }

    private void RefreshSelection()
    {
        var selection = MeetingDraft.None;
        var count = 0;
        foreach (var (draft, choice) in choices)
        {
            if (!choice.IsEnabled || choice.IsChecked != true) continue;
            selection |= draft;
            count++;
        }
        Selection = selection;
        merge.IsEnabled = count >= 2;
        if (!merge.IsEnabled && Merge)
        {
            merge.IsChecked = false; // Unchecked refreshes the count with the new selection.
            return;
        }
        Accept.IsEnabled = count > 0;
        UiText.Set(fileCount, nameof(TextBlock.Text), () => L.F("导出文件数：{0}", Merge ? 1 : count));
        UIElementAutomationPeer.FromElement(fileCount)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
}

internal sealed class GroupExportDialog : ExportOptionsDialog
{
    private readonly Dictionary<MeetingDraft, CheckBox> choices = [];
    private readonly TextBlock paths = Label(() => "", secondary: true);
    private readonly TextBlock warning = Label(() => L.T("逐字稿包含当前完整对话和已有译文，请确认文件夹的共享范围。"), secondary: true);
    private readonly TextBlock folderText = Label(() => "");
    private string? folder;
    internal GroupExportBinding? Selection { get; private set; }

    internal GroupExportDialog(GroupExportBinding? current, bool legacy) : base(() => L.T("分组自动导出…"), 550)
    {
        folder = current?.Folder;
        var directoryHeader = new DockPanel { LastChildFill = true };
        var choose = UiText.Bind(new Button { Style = (Style)FindResource("Btn"), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(10, 0, 0, 0) },
            (nameof(ContentControl.Content), () => L.T("选择文件夹…")));
        DockPanel.SetDock(choose, Dock.Right);
        directoryHeader.Children.Add(choose);
        folderText.VerticalAlignment = VerticalAlignment.Center;
        directoryHeader.Children.Add(folderText);
        Body.Children.Add(directoryHeader);
        choose.Click += (_, _) =>
        {
            var picker = new OpenFolderDialog { Title = L.T("选择文件夹…") };
            if (Directory.Exists(folder)) picker.InitialDirectory = folder;
            if (picker.ShowDialog(this) != true) return;
            folder = picker.FolderName;
            RefreshSelection();
        };

        var heading = Label(() => L.T("自动导出稿件"));
        heading.FontWeight = FontWeights.SemiBold;
        heading.Margin = new Thickness(0, 16, 0, 4);
        Body.Children.Add(heading);
        var options = new WrapPanel();
        foreach (var draft in Drafts)
        {
            var check = UiText.Bind(new CheckBox
            {
                IsChecked = (current?.Drafts ?? MeetingDraft.Notes).HasFlag(draft), FontSize = DesktopType.Label,
                Margin = new Thickness(0, 0, 18, 6),
            }, (nameof(ContentControl.Content), () => AppModel.DraftLabel(draft)));
            choices[draft] = check;
            check.Checked += (_, _) => RefreshSelection();
            check.Unchecked += (_, _) => RefreshSelection();
            options.Children.Add(check);
        }
        Body.Children.Add(options);
        if (legacy)
        {
            var migration = Label(() => L.T("原有绑定现在默认只导出纪要；旧文件会保留。"), secondary: true);
            migration.Margin = new Thickness(0, 6, 0, 0);
            Body.Children.Add(migration);
        }
        paths.Margin = new Thickness(0, 6, 0, 0);
        AutomationProperties.SetLiveSetting(paths, AutomationLiveSetting.Polite);
        Body.Children.Add(paths);
        warning.Margin = new Thickness(0, 8, 0, 0);
        warning.Foreground = Theme.Warn;
        Body.Children.Add(warning);
        RefreshSelection();
        Accept.Click += (_, _) => DialogResult = true;
        Loaded += (_, _) => { if (folder == null) choose.Focus(); else choices[MeetingDraft.Notes].Focus(); };
    }

    private void RefreshSelection()
    {
        var drafts = MeetingDraft.None;
        foreach (var (draft, check) in choices)
            if (check.IsChecked == true) drafts |= draft;
        var none = drafts == MeetingDraft.None;
        Selection = !none && folder != null ? new(folder, drafts) : null;
        UiText.Set(folderText, nameof(TextBlock.Text), () => folder ?? L.T("尚未选择导出文件夹"));
        UiText.Set(paths, nameof(TextBlock.Text), () =>
        {
            if (none) return L.T("保存后关闭自动导出，已导出的文件会保留。");
            if (Selection is not { } binding) return "";
            var subfolders = Drafts.Where(binding.Includes).Select(binding.Subfolder).Where(path => path.Length != 0).ToArray();
            return subfolders.Length == 0 ? L.T("选中的稿件将保存到上方文件夹。")
                : L.T("选中的稿件将分别保存到上方文件夹的子目录：") + "\n"
                    + string.Join("\n", Drafts.Where(binding.Includes).Select(draft =>
                        $"{AppModel.DraftLabel(draft)}：{binding.Subfolder(draft)}{Path.DirectorySeparatorChar}"));
        });
        paths.Visibility = !none && Selection == null ? Visibility.Collapsed : Visibility.Visible;
        warning.Visibility = drafts.HasFlag(MeetingDraft.Transcript) ? Visibility.Visible : Visibility.Collapsed;
        UiText.Set(Accept, nameof(ContentControl.Content), () => L.T(none ? "关闭自动导出" : "保存"));
        Accept.IsEnabled = none || Selection != null;
    }
}
