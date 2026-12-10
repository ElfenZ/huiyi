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

    public ReadingScaleEditor()
    {
        var title = new TextBlock { FontSize = DesktopType.Label, TextWrapping = TextWrapping.Wrap };
        title.SetBinding(TextBlock.TextProperty, new Binding(nameof(Label)) { Source = this });
        slider.SetBinding(AutomationProperties.NameProperty, new Binding(nameof(Label)) { Source = this });
        Children.Add(title);
        var controls = new DockPanel { Margin = new(0, 5, 0, 0) };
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
