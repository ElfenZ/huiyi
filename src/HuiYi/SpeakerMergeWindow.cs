using HuiYi.Localization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace HuiYi.App;

internal sealed class SpeakerMergeWindow : Window
{
    internal sealed record Choice(int Voice, int Number, string? Name, int Lines, double Seconds)
    {
        internal string Label => SpeakerLabels.Format(Number, Name, SpeakerDisplayMode.NameWithNumber,
            number => L.F("发言人 {0}", number));
        internal string Detail => L.F("{0} 行 · {1}", Lines, TranscriptExport.Clock(Seconds));
    }

    // Established numbers stay the same. A detected voice with only one substantive line can
    // still be merged even if it hasn't acquired a normal display number in the transcript.
    internal static Choice[] Choices(Session session, SpeakerDisplayMode displayMode)
    {
        var numbers = SpeakerLabels.VoiceNumbers(session);
        var names = SpeakerLabels.Names(session);
        var next = numbers.Count;
        return session.Lines.Where(l => l.Speaker == "them" && l.Voice.HasValue).GroupBy(l => l.Voice!.Value)
            .Select(group =>
            {
                var number = numbers.TryGetValue(group.Key, out var shown) ? shown : ++next;
                var name = displayMode == SpeakerDisplayMode.NumberOnly ? null : names.GetValueOrDefault(number);
                return new Choice(group.Key, number, name, group.Count(), group.Sum(l => Math.Max(0, (l.End ?? l.T) - l.T)));
            }).OrderByDescending(c => c.Lines).ThenBy(c => c.Number).ToArray();
    }

    internal int? SelectedVoice { get; private set; }

    internal SpeakerMergeWindow(Choice from, IEnumerable<Choice> targets, bool live)
    {
        Width = 440;
        MaxHeight = Math.Min(620, SystemParameters.WorkArea.Height * .8);
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Theme.Surface;
        UiText.Set(this, nameof(Title), () => L.T("并入其他发言人"));

        var root = new DockPanel { Margin = new Thickness(22) };
        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 14) };
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        header.Children.Add(UiText.Bind(new TextBlock
        {
            FontSize = 16, FontWeight = FontWeights.SemiBold, Foreground = Theme.Ink,
            TextWrapping = TextWrapping.Wrap,
        }, (nameof(TextBlock.Text), () => L.F("将「{0}」并入", from.Label))));
        header.Children.Add(UiText.Bind(new TextBlock
        {
            FontSize = 13, Foreground = Theme.Grey, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0),
        }, (nameof(TextBlock.Text), () => L.T(live
            ? "将移动该发言人的全部逐字稿。会议中做的合并无法撤销。"
            : "将移动该发言人的全部逐字稿。可在发言人菜单撤销一次；后续改动可能使撤销失效。"))));

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0),
        };
        DockPanel.SetDock(actions, Dock.Bottom);
        root.Children.Add(actions);
        var cancel = UiText.Bind(new Button
        {
            Style = (Style)FindResource("Btn"), IsCancel = true, Margin = new Thickness(0, 0, 8, 0),
        }, (nameof(ContentControl.Content), () => L.T("取消")));
        var merge = UiText.Bind(new Button
        {
            Style = (Style)FindResource("PrimaryBtn"), IsEnabled = false,
        }, (nameof(ContentControl.Content), () => L.T("合并")));
        actions.Children.Add(cancel);
        actions.Children.Add(merge);

        var list = new ListBox { Background = Theme.Surface, BorderBrush = Theme.Line, MaxHeight = 320 };
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        AutomationProperties.SetName(list, L.T("并入其他发言人"));
        foreach (var target in targets)
        {
            var row = new StackPanel { Margin = new Thickness(8, 5, 8, 5) };
            row.Children.Add(UiText.Bind(new TextBlock
            {
                Foreground = Theme.Ink, FontSize = 14, FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
            }, (nameof(TextBlock.Text), () => target.Label)));
            row.Children.Add(UiText.Bind(new TextBlock
            {
                Foreground = Theme.Grey, FontSize = 13, Margin = new Thickness(0, 3, 0, 0),
            }, (nameof(TextBlock.Text), () => target.Detail)));
            var item = new ListBoxItem { Content = row, Tag = target.Voice, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetName(item, $"{target.Label} · {target.Detail}");
            list.Items.Add(item);
        }
        list.SelectionChanged += (_, _) => merge.IsEnabled = list.SelectedItem != null;
        merge.Click += (_, _) =>
        {
            if (list.SelectedItem is not ListBoxItem { Tag: int voice }) return;
            SelectedVoice = voice;
            DialogResult = true;
        };
        root.Children.Add(list);
        Content = root;
        Loaded += (_, _) => list.Focus();
    }
}
