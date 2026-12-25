using HuiYi.Localization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Data;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace HuiYi.App;

internal sealed class GlossaryCorrectionWindow : Window
{
    private readonly SessionStore.GlossaryCorrectionPreview preview;
    private readonly Func<IReadOnlyCollection<int>, SessionStore.TranscriptChange> apply;
    private readonly HashSet<int> selected = [];
    private readonly TextBlock summary;
    private readonly TextBlock message;
    private bool refreshRequired;
    private bool updatingGroup;
    internal Button ApplyButton { get; }
    internal Button CancelButton { get; }
    internal int AppliedCount { get; private set; }

    internal GlossaryCorrectionWindow(string title, SessionStore.GlossaryCorrectionPreview preview, string? blocker,
        Func<IReadOnlyCollection<int>, SessionStore.TranscriptChange> apply)
    {
        this.preview = preview;
        this.apply = apply;
        UiText.Set(this, "Title", () => L.T("按词库校正"));
        DesktopTheme.Attach(this);
        SetResourceReference(BackgroundProperty, "Ground");
        SetResourceReference(ForegroundProperty, "Ink");
        SetResourceReference(FontFamilyProperty, "UiFont");
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Width = 648; Height = 560;
        var root = new DockPanel { Margin = new Thickness(22, 18, 22, 16) };
        KeyboardNavigation.SetTabNavigation(root, KeyboardNavigationMode.Cycle);
        var viewport = new Border { Child = root };
        Content = viewport;
        ReadingScale.ApplyTo(this, viewport, root, minWidth: 420, minHeight: 400);

        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 14) };
        header.Children.Add(UiText.Bind(new TextBlock { FontSize = DesktopType.MeetingTitle, FontWeight = FontWeights.SemiBold },
            ("Text", () => L.T("按词库校正"))));
        header.Children.Add(Text(title, "Ink", DesktopType.Label, new Thickness(0, 4, 0, 0)));
        header.Children.Add(UiText.Bind(Text("", "Muted", DesktopType.Detail, new Thickness(0, 5, 0, 0)),
            ("Text", () => L.T("只校正词库中列出的误听写法。勾选后只改本场逐字稿，不调用 AI。"))));
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        var footer = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        message = Text("", "PaperWarning", DesktopType.Detail, new Thickness(0, 0, 0, 6));
        AutomationProperties.SetLiveSetting(message, AutomationLiveSetting.Polite);
        footer.Children.Add(message);
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        summary = Text("", "Muted", DesktopType.Detail, new Thickness(0, 4, 4, 0));
        summary.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetLiveSetting(summary, AutomationLiveSetting.Polite);
        buttons.Children.Add(summary);
        CancelButton = ActionButton("取消");
        CancelButton.IsCancel = true;
        CancelButton.Click += (_, _) => Close();
        buttons.Children.Add(CancelButton);
        ApplyButton = ActionButton("应用所选", "PrimaryBtn");
        ApplyButton.Click += (_, _) => Submit();
        buttons.Children.Add(ApplyButton);
        footer.Children.Add(buttons);
        DockPanel.SetDock(footer, Dock.Bottom);
        KeyboardNavigation.SetTabNavigation(footer, KeyboardNavigationMode.Local);
        KeyboardNavigation.SetTabIndex(footer, 1);
        root.Children.Add(footer);

        var list = new StackPanel { Margin = new Thickness(0, 0, 4, 0) };
        var scroll = new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false };
        KeyboardNavigation.SetTabNavigation(scroll, KeyboardNavigationMode.Local);
        KeyboardNavigation.SetTabIndex(scroll, 0);
        root.Children.Add(scroll);
        if (!preview.Enabled || preview.Hits.Count == 0)
        {
            list.Children.Add(UiText.Bind(Text("", "Ink", DesktopType.Label, new Thickness(0, 10, 0, 0)),
                ("Text", () => L.T(preview.Enabled ? "没有可校正的误听写法。" : "词库已关闭，无法校正。"))));
        }
        foreach (var group in preview.Hits.GroupBy(h => (h.Alias, h.Target)))
            list.Children.Add(GroupCard(group.Key.Alias, group.Key.Target, group.ToList()));
        if (preview.Ambiguous > 0)
            list.Children.Add(UiText.Bind(Text("", "PaperWarning", DesktopType.Detail, new Thickness(2, 5, 0, 6)),
                ("Text", () => L.F("有 {0} 处误听对应多个词条，已跳过。", preview.Ambiguous))));
        refreshRequired = blocker != null;
        SetMessage(blocker);
        UpdateFooter();
        // Start on a safe action. Enter never submits implicitly; Space or Enter on the action does.
        Loaded += (_, _) => Keyboard.Focus(CancelButton);
        KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Close();
        };
    }

    private Border GroupCard(string alias, string target, List<SessionStore.GlossaryHit> hits)
    {
        var content = new StackPanel();
        var pick = new GroupCheckBox { Name = "CorrectionGroupPick", MinHeight = 30, Margin = new Thickness(0) };
        pick.SetResourceReference(StyleProperty, typeof(CheckBox));
        pick.SetResourceReference(Control.FocusVisualStyleProperty, "HuiYiFocus");
        var label = Text($"{alias} → {target}", "Ink", DesktopType.Body, new Thickness(0));
        label.FontWeight = FontWeights.SemiBold;
        pick.Content = label;
        var header = new DockPanel();
        KeyboardNavigation.SetTabNavigation(header, KeyboardNavigationMode.Local);
        KeyboardNavigation.SetTabIndex(pick, 0);
        var expand = ActionButton("查看位置", "GhostBtn");
        expand.Margin = new Thickness(10, 0, 0, 0);
        KeyboardNavigation.SetTabIndex(expand, 1);
        expand.SetValue(AutomationProperties.HelpTextProperty, label.Text);
        DockPanel.SetDock(expand, Dock.Right);
        header.Children.Add(expand);
        header.Children.Add(pick);
        content.Children.Add(header);
        var count = Text("", "Muted", DesktopType.Detail, new Thickness(24, 0, 0, 0));
        content.Children.Add(count);
        var places = new StackPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(22, 8, 0, 0) };
        content.Children.Add(places);
        var rowChecks = new List<(SessionStore.GlossaryHit Hit, CheckBox Box)>();

        void SyncGroup()
        {
            var n = hits.Count(h => selected.Contains(h.Id));
            updatingGroup = true;
            pick.IsChecked = n == 0 ? false : n == hits.Count ? true : null;
            updatingGroup = false;
            UiText.Set(count, "Text", () => L.F("已选 {0} / {1} 处", n, hits.Count));
            BindingOperations.SetBinding(pick, AutomationProperties.NameProperty, new Binding(nameof(UiText.Value))
            {
                Source = new UiText(() => $"{label.Text} · {L.F("已选 {0} / {1} 处", n, hits.Count)}"),
            });
            UpdateFooter();
        }

        void ChangeGroup()
        {
            if (updatingGroup) return;
            var choose = pick.IsChecked == true;
            foreach (var hit in hits)
                if (choose) selected.Add(hit.Id); else selected.Remove(hit.Id);
            updatingGroup = true;
            foreach (var (hit, box) in rowChecks) box.IsChecked = selected.Contains(hit.Id);
            updatingGroup = false;
            SyncGroup();
        }
        pick.Checked += (_, _) => ChangeGroup();
        pick.Unchecked += (_, _) => ChangeGroup();
        expand.Click += (_, _) =>
        {
            var opening = places.Visibility != Visibility.Visible;
            if (opening && rowChecks.Count == 0)
                foreach (var hit in hits)
                {
                    var context = Text($"{TranscriptExport.Clock(hit.Time)}  ", "Ink", DesktopType.Detail, new Thickness(0));
                    context.Inlines.Add(new Run(hit.Context[..hit.ContextOffset]));
                    var marked = new Run(hit.Source) { FontWeight = FontWeights.SemiBold };
                    marked.SetResourceReference(TextElement.ForegroundProperty, "Primary");
                    context.Inlines.Add(marked);
                    context.Inlines.Add(new Run(hit.Context[(hit.ContextOffset + hit.Source.Length)..]));
                    var box = new CheckBox { Content = context, Tag = hit.Id, MinHeight = 30, IsChecked = selected.Contains(hit.Id) };
                    box.SetResourceReference(Control.FocusVisualStyleProperty, "HuiYiFocus");
                    AutomationProperties.SetName(box, $"{TranscriptExport.Clock(hit.Time)} · {hit.Context}");
                    rowChecks.Add((hit, box));
                    places.Children.Add(box);
                    box.Checked += (_, _) => ChangePlace(hit.Id, true);
                    box.Unchecked += (_, _) => ChangePlace(hit.Id, false);
                }
            places.Visibility = opening ? Visibility.Visible : Visibility.Collapsed;
            UiText.Set(expand, "Content", () => L.T(opening ? "收起位置" : "查看位置"));
        };

        void ChangePlace(int id, bool choose)
        {
            if (updatingGroup) return;
            if (choose) selected.Add(id); else selected.Remove(id);
            SyncGroup();
        }

        var card = new Border { Child = content, Margin = new Thickness(0, 0, 0, 8), Padding = new Thickness(14, 9, 12, 10) };
        card.SetResourceReference(StyleProperty, "Panel");
        SyncGroup();
        return card;
    }

    private void UpdateFooter()
    {
        var n = selected.Count;
        UiText.Set(summary, "Text", () => L.F("已选 {0} / {1} 处", n, preview.Hits.Count));
        UIElementAutomationPeer.FromElement(summary)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        ApplyButton.IsEnabled = !refreshRequired && n > 0;
    }

    private void SetMessage(string? key)
    {
        UiText.Set(message, "Text", () => key == null ? "" : L.T(key));
        message.Visibility = key == null ? Visibility.Collapsed : Visibility.Visible;
        UIElementAutomationPeer.FromElement(message)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void Submit()
    {
        if (!ApplyButton.IsEnabled || AppliedCount > 0) return;
        var result = apply(selected);
        if (result == SessionStore.TranscriptChange.Success)
        {
            AppliedCount = selected.Count;
            DialogResult = true;
            return;
        }
        refreshRequired = result is SessionStore.TranscriptChange.Conflict or SessionStore.TranscriptChange.SyncEnabled;
        SetMessage(result switch
        {
            SessionStore.TranscriptChange.Conflict => "会议或词库已变化，请关闭后重新预览。",
            SessionStore.TranscriptChange.SyncEnabled => MainWindow.GlossaryCorrectionSyncMessage,
            _ => "校正未保存，逐字稿没有改动。请检查会议数据目录后重试。",
        });
        UpdateFooter();
        if (refreshRequired) Keyboard.Focus(CancelButton);
    }

    private static Button ActionButton(string key, string style = "Btn")
    {
        var button = new Button { Padding = new Thickness(11, 4, 11, 4), MinHeight = 30, Margin = new Thickness(8, 0, 0, 0) };
        button.SetResourceReference(StyleProperty, style);
        UiText.Set(button, "Content", () => L.T(key));
        return button;
    }

    private static TextBlock Text(string text, string brush, double size, Thickness margin)
    {
        var t = new TextBlock { Text = text, FontSize = size, Margin = margin, TextWrapping = TextWrapping.Wrap };
        t.SetResourceReference(TextBlock.ForegroundProperty, brush);
        return t;
    }

    private sealed class GroupCheckBox : CheckBox
    {
        protected override void OnToggle() => SetCurrentValue(IsCheckedProperty, IsChecked != true);
    }
}
