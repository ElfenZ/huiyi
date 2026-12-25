using System.Windows;
using System.Windows.Controls;
using HuiYi.Localization;

namespace HuiYi.App;

/// A segmented switch (the same pill as 实时面板 / 悬浮字幕) over pages that share one slot.
/// `Rail` is the switch, placed by the caller; the control itself holds the pages.
internal sealed class SegPages : Grid
{
    private readonly string group = Guid.NewGuid().ToString("N");
    private readonly List<(RadioButton Button, FrameworkElement Page)> items = new();
    private readonly StackPanel strip = new() { Orientation = Orientation.Horizontal };
    private int selected = -1;

    internal Border Rail { get; }

    internal SegPages()
    {
        Rail = new Border { CornerRadius = new(5), Padding = new(2), Child = strip, VerticalAlignment = VerticalAlignment.Center };
        Rail.SetResourceReference(Border.BackgroundProperty, "NightRaised");
    }

    internal int SelectedIndex
    {
        get => selected;
        set
        {
            if (value < 0 || value >= items.Count) return;
            selected = value;
            for (var i = 0; i < items.Count; i++)
            {
                items[i].Page.Visibility = i == value ? Visibility.Visible : Visibility.Collapsed;
                if (items[i].Button.IsChecked != (i == value)) items[i].Button.IsChecked = i == value;
            }
        }
    }

    internal void Add(string key, FrameworkElement page)
    {
        var index = items.Count;
        var button = UiText.Bind(new RadioButton
        {
            GroupName = group, Style = (Style)Application.Current.FindResource("Seg"),
        }, ("Content", () => L.T(key)));
        button.Checked += (_, _) => SelectedIndex = index;
        page.Margin = new(0, 5, 0, 0);
        page.Visibility = Visibility.Collapsed;
        strip.Children.Add(button);
        Children.Add(page);
        items.Add((button, page));
    }
}
