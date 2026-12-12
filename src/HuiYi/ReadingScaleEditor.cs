using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Threading;
using HuiYi.Localization;

namespace HuiYi.App;

public sealed class ReadingScaleEditor : StackPanel
{
    private readonly Slider slider = new()
    {
        Minimum = AppSettings.MinimumReadingScale * 100, Maximum = AppSettings.MaximumReadingScale * 100,
        TickFrequency = 5, SmallChange = 5, LargeChange = 10, IsSnapToTickEnabled = true,
        VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly TextBlock percent = new() { FontSize = DesktopType.Label, VerticalAlignment = VerticalAlignment.Center };
    private readonly DispatcherTimer commitTimer = new() { Interval = TimeSpan.FromMilliseconds(160) };
    private ReadingScale? scale;
    private Action<double>? apply;
    private bool dragging, syncing;

    internal Slider Slider => slider;
    internal Button ResetButton { get; }
    private readonly TextBlock title = new() { FontSize = DesktopType.Label, TextWrapping = TextWrapping.Wrap };
    private readonly DockPanel controls = new() { Margin = new(0, 5, 0, 0) };

    public ReadingScaleEditor()
    {
        title.SetBinding(TextBlock.TextProperty, new Binding(nameof(Label)) { Source = this });
        slider.SetBinding(AutomationProperties.NameProperty, new Binding(nameof(Label)) { Source = this });
        Children.Add(title);
        var reset = ResetButton = UiText.Bind(new Button
        {
            Style = (Style)Application.Current.FindResource("Btn"), FontSize = DesktopType.Label,
            Margin = new(8, 0, 0, 0), Padding = new(8, 4, 8, 4),
        }, ("Content", () => L.T("重置为 100%")));
        DockPanel.SetDock(reset, Dock.Right);
        controls.Children.Add(reset);
        DockPanel.SetDock(percent, Dock.Right);
        percent.Margin = new(8, 0, 0, 0);
        controls.Children.Add(percent);
        controls.Children.Add(slider);
        Children.Add(controls);
        slider.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler((_, _) =>
        {
            dragging = true;
            commitTimer.Stop();
        }));
        slider.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) =>
        {
            dragging = false;
            Commit();
        }));
        slider.ValueChanged += (_, _) =>
        {
            percent.Text = slider.Value.ToString("0'%'", System.Globalization.CultureInfo.CurrentUICulture);
            if (syncing || dragging) return;
            commitTimer.Stop();
            commitTimer.Start();
        };
        commitTimer.Tick += (_, _) => Commit();
        reset.Click += (_, _) => { slider.Value = 100; Commit(); };
        Unloaded += (_, _) => { if (commitTimer.IsEnabled || dragging) Commit(); };
    }

    public static readonly DependencyProperty LabelProperty = DependencyProperty.Register(nameof(Label), typeof(string), typeof(ReadingScaleEditor));

    // Compact: 标签 | 滑块 | 数值 on one row, no reset; value column is shared across rows (Grid.IsSharedSizeScope).
    public static readonly DependencyProperty CompactProperty = DependencyProperty.Register(nameof(Compact), typeof(bool), typeof(ReadingScaleEditor),
        new PropertyMetadata(false, (d, _) => ((ReadingScaleEditor)d).Relayout()));

    public bool Compact
    {
        get => (bool)GetValue(CompactProperty);
        set => SetValue(CompactProperty, value);
    }

    private void Relayout()
    {
        Children.Clear();
        controls.Children.Clear();
        if (!Compact)
        {
            Children.Add(title);
            DockPanel.SetDock(ResetButton, Dock.Right);
            DockPanel.SetDock(percent, Dock.Right);
            controls.Children.Add(ResetButton);
            controls.Children.Add(percent);
            controls.Children.Add(slider);
            Children.Add(controls);
            return;
        }
        var row = new Grid { Margin = new(0, 6, 0, 6) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, SharedSizeGroup = "SliderValue" });
        title.VerticalAlignment = VerticalAlignment.Center;
        slider.Width = 190;
        percent.MinWidth = 48;
        percent.TextAlignment = TextAlignment.Right;
        percent.Margin = new(12, 0, 0, 0);
        percent.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        Grid.SetColumn(slider, 1);
        Grid.SetColumn(percent, 2);
        row.Children.Add(title);
        row.Children.Add(slider);
        row.Children.Add(percent);
        Children.Add(row);
    }

    public string Label
    {
        get => (string)GetValue(LabelProperty);
        set => SetValue(LabelProperty, value);
    }

    internal void Use(ReadingScale source, Action<double> save)
    {
        scale = source;
        apply = save;
        PropertyChangedEventManager.AddHandler(source, (_, _) => SyncValue(), nameof(ReadingScale.Factor));
        SyncValue();
    }

    private void SyncValue()
    {
        commitTimer.Stop();
        syncing = true;
        slider.Value = scale!.Factor * 100;
        syncing = false;
    }

    // Moving the thumb changes the number immediately; resizing the window under the thumb waits for release.
    private void Commit()
    {
        commitTimer.Stop();
        var factor = slider.Value / 100;
        if (scale != null && Math.Abs(factor - scale.Factor) > 0.00001) apply!(factor);
    }
}
