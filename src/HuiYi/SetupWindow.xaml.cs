using HuiYi.Localization;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using HuiYi.Speak;
using HuiYi.Speech;

namespace HuiYi.App;

/// First run as a four-page wizard: the on-device models, a try with whatever the PC plays, the
/// Ling key (optional), and speaking into the meeting (optional, needs the virtual mic).
public partial class SetupWindow : Window
{
    private static readonly string[] StepNames = ["识别方式", "试听", "AI 服务", "同声传译"];
    private readonly AppModel model;
    private readonly AsrRouteForm asrForm;
    private readonly StackPanel[] pages;
    private CancellationTokenSource? download;
    private int page;

    public SetupWindow(AppModel model, bool preview = false)
    {
        this.model = model;
        InitializeComponent();
        asrForm = new(model, () => download != null);
        AsrFormHost.Child = asrForm;
        asrForm.Changed += RenderModels;
        pages = [Page0, Page1, Page2, Page3];
        PropertyChangedEventManager.AddHandler(L.Instance, LanguageChanged, "Item[]");
        UiText.Set(this, "Title", () => L.F("{0} · 开始使用", L.T("会译")));
        Heading.Text = Brand.Name;
        Icon = Icons.Mark(64, false);
        Logo.Source = Icons.Mark(80, true);
        SpeakOn.IsChecked = model.Settings.SpeakEnabled;
        model.Subtitle += OnSubtitle;
        model.StateChanged += RefreshTry;
        model.Ai.Changed += () => Dispatcher.BeginInvoke(RenderKey);
        FillPresets();
        Activated += (_, _) => RenderCable();
        Closed += (_, _) =>
        {
            model.Subtitle -= OnSubtitle;
            model.StateChanged -= RefreshTry;
            download?.Cancel();
            asrForm.Cancel();
        };
        RenderModels();
        RenderKey();
        RenderCable();
        Go(0);
        // Let the user choose a mode before starting the large local download.
    }

    private void LanguageChanged(object? sender, PropertyChangedEventArgs e)
    {
        Heading.Text = Brand.Name;
        asrForm.Localize();
        RenderSteps();
        RenderModels();
    }

    /// Developer snapshot: open on a given step.
    public void ShowStep(int step) => Go(step);

    internal void PreviewAsrProvider(string? provider) => asrForm.PreviewProvider(provider);

    private void Go(int to)
    {
        page = Math.Clamp(to, 0, pages.Length - 1);
        for (var i = 0; i < pages.Length; i++) pages[i].Visibility = i == page ? Visibility.Visible : Visibility.Collapsed;
        BackBtn.Visibility = page == 0 ? Visibility.Collapsed : Visibility.Visible;
        UiText.Set(NextBtn, "Content", () => page == pages.Length - 1 ? L.T("完成") : page >= 2 ? L.T("下一步（可跳过）") : L.T("下一步"));
        RenderSteps();
        RenderModels();
    }

    /// The left rail: done steps get a tick, the current one is bright.
    private void RenderSteps()
    {
        Steps.Children.Clear();
        for (var i = 0; i < StepNames.Length; i++)
        {
            var current = i == page;
            var done = i < page || (i == 0 && model.ModelsReady);
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 16) };
            var dot = new Border
            {
                Width = 22, Height = 22, CornerRadius = new CornerRadius(11), Margin = new Thickness(0, 0, 10, 0),
                Background = current ? Theme.Primary : done ? Theme.OnAir : Theme.NightRaised,
                Child = new TextBlock
                {
                    Text = done && !current ? "✓" : (i + 1).ToString(), Foreground = Brushes.White, FontSize = 11,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                },
            };
            row.Children.Add(dot);
            row.Children.Add(new TextBlock
            {
                Text = L.T(StepNames[i]), FontSize = 13, VerticalAlignment = VerticalAlignment.Center,
                Foreground = current ? Brushes.White : Theme.NightMuted, FontWeight = current ? FontWeights.SemiBold : FontWeights.Normal,
            });
            Steps.Children.Add(row);
        }
    }

    private void RenderModels()
    {
        var active = model.ActiveAsrModel;
        var localReady = model.Models.IsReady(active);
        var remote = asrForm.ShowingRemote;
        var ready = TrialReady;
        SetupLocalFields.Visibility = remote ? Visibility.Collapsed : Visibility.Visible;
        var totalMb = model.Models.TotalBytesFor(active) / 1_048_576.0;
        UiText.Set(ModelSummary, "Text", () => L.F("约 {0:0} MB · 可随时在设置中切换或增删模型", totalMb));
        RenderModelChoices(active);
        if (localReady) ModelProgress.Value = 1;
        else if (download == null) ModelProgress.Value = (double)model.Models.VerifiedBytesFor(active) / Math.Max(1, model.Models.TotalBytesFor(active));
        if (localReady) UiText.Set(ModelText, "Text", () => L.T("✓ 模型已就绪"));
        else if (download == null) UiText.Set(ModelText, "Text", () => L.T("尚未下载"));
        ModelBtn.Visibility = localReady || download != null ? Visibility.Collapsed : Visibility.Visible;
        UiText.Set(ModelBtn, "Content", () => L.T("下载"));
        RenderTry(ready);
        // The first step can't be skipped: nothing works without the models.
        NextBtn.IsEnabled = page != 0 || ready;
        UiText.Set(DoneHint, "Text", () => page == 0 && !ready ? L.T(remote ? "保存并启用远程 ASR 后即可继续" : "下载完成后才能继续") : "");
    }

    private void RenderModelChoices(AsrModel active)
    {
        SetupModelList.Children.Clear();
        foreach (var info in AsrModels.All)
        {
            var selected = info.Model == active;
            var installed = model.Models.IsReady(info.Model);
            var card = new Border
            {
                Background = selected ? new SolidColorBrush(Color.FromRgb(0xF3, 0xF5, 0xFF)) : Brushes.White,
                BorderBrush = selected ? Theme.Primary : new SolidColorBrush(Color.FromRgb(0xE2, 0xE5, 0xEF)),
                BorderThickness = new Thickness(selected ? 1.5 : 1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 9, 12, 9),
                Margin = new Thickness(0, 0, 0, 8),
                Cursor = Cursors.Hand,
            };
            var row = new DockPanel();
            var badge = new TextBlock
            {
                Text = installed ? L.T("✓ 模型已就绪") : "",
                Foreground = Theme.OnAir,
                FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0),
            };
            DockPanel.SetDock(badge, Dock.Right);
            row.Children.Add(badge);

            var radio = new Ellipse
            {
                Width = 14, Height = 14,
                Stroke = selected ? Theme.Primary : new SolidColorBrush(Color.FromRgb(0xB8, 0xBE, 0xCE)),
                StrokeThickness = selected ? 4.5 : 1.5,
                Fill = Brushes.White,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 0),
            };
            DockPanel.SetDock(radio, Dock.Left);
            row.Children.Add(radio);

            var text = new StackPanel();
            text.Children.Add(new TextBlock
            {
                Text = L.T(info.NameKey),
                FontSize = 13.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = Theme.Ink,
            });
            text.Children.Add(new TextBlock
            {
                Text = L.T(info.DescKey),
                FontSize = 11.5,
                Foreground = Theme.Grey,
                Margin = new Thickness(0, 2, 0, 0),
                TextWrapping = TextWrapping.Wrap,
            });
            row.Children.Add(text);
            card.Child = row;
            var picked = info.Model;
            card.MouseLeftButtonUp += (_, _) => _ = PickSetupModel(picked);
            SetupModelList.Children.Add(card);
        }
    }

    private async Task PickSetupModel(AsrModel picked)
    {
        if (picked == model.ActiveAsrModel) return;
        download?.Cancel();
        await model.SwitchAsrModel(picked);
        RenderModels();
        RenderSteps();
    }

    private async Task Download()
    {
        var target = model.ActiveAsrModel;
        var cts = new CancellationTokenSource();
        download = cts;
        RenderModels();
        var progress = new Progress<(long Done, long Total)>(p =>
        {
            if (download != cts) return;
            ModelProgress.Value = (double)p.Done / Math.Max(1, p.Total);
            UiText.Set(ModelText, "Text", () => L.F("下载中  {0} / {1} MB", p.Done / 1_048_576, p.Total / 1_048_576));
        });
        try
        {
            await model.Models.Download(target, progress, cts.Token);
            if (download != cts) return;
            UiText.Set(ModelText, "Text", () => L.T("正在加载模型…"));
            await model.EnsureEngines();
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            if (download == cts)
                UiText.Set(ModelText, "Text", () => L.T("下载失败：") + (e.InnerException?.Message ?? e.Message) + L.T("。请检查网络后点「重新下载」。"));
        }
        if (download == cts) download = null;
        RenderModels();
        RenderSteps();
    }

    private void Model_Click(object sender, RoutedEventArgs e) => _ = Download();

    private async void Try_Click(object sender, RoutedEventArgs e)
    {
        var app = (App)Application.Current;
        if (TryBtn.SessionId is { } sessionId) app.RequestEndMeeting(sessionId);
        else await app.StartListening();
    }

    private bool TrialReady => download == null && !asrForm.IsBusy && !model.AsrBusy
        && asrForm.SelectionIsActive && model.ModelsReady;

    private void RefreshTry() => RenderTry(TrialReady);

    private void RenderTry(bool ready)
    {
        var previous = TryBtn.SessionId;
        var sessionId = TryBtn.SessionId = model.LiveSessionId;
        TryBtn.IsEnabled = sessionId != null || ready;
        UiText.Set(TryBtn, "Content", () => sessionId != null ? L.T("停止收听") : L.T("开始收听"));
        TryBtn.Style = (Style)FindResource(sessionId != null ? "OnAirBtn" : "PrimaryBtn");
        if (sessionId != null && previous != sessionId)
            UiText.Set(TryDst, "Text", () => L.T("收听中…现在播放一段视频"));
    }

    private void OnSubtitle(MeetingController.Subtitle s)
    {
        if (s.Source.Length == 0) return;
        UiText.Set(TryDst, "Text", () => s.Translation.Length > 0 ? (s.Translation.Length > 80 ? "…" + s.Translation[^80..] : s.Translation) : L.T("（译文稍后出现）"));
        TrySrc.Text = s.Source.Length > 120 ? "…" + s.Source[^120..] : s.Source;
    }

    /// Platforms offered here: those with a model to start from (the rest are set up in settings).
    private static readonly ProviderPreset[] Quick = ProviderPreset.All.Where(p => p.Models.Length > 0).ToArray();

    private ProviderPreset Chosen => Quick.FirstOrDefault(p => p.Id == (SetupPreset.SelectedItem as ComboBoxItem)?.Tag as string) ?? Quick[0];

    private void FillPresets()
    {
        foreach (var p in Quick) SetupPreset.Items.Add(UiText.Bind(new ComboBoxItem { Content = L.T(p.Name), Tag = p.Id }, ("Content", () => L.T(p.Name))));
        var current = model.Settings.ActiveProvider()?.Preset;
        SetupPreset.SelectedItem = SetupPreset.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == current)
                                   ?? SetupPreset.Items.Cast<ComboBoxItem>().First(i => (string)i.Tag == "ucloud");
    }

    private void SetupPreset_Changed(object sender, SelectionChangedEventArgs e) => RenderKey();

    private void RenderKey()
    {
        var ai = model.Ai;
        UiText.Set(KeyText, "Text", () => ai.Current?.Preset != Chosen.Id ? L.T(Chosen.Hint ?? "") : ai.State switch
        {
            AiClient.KeyState.Ok => L.F("✓ {0} 可用", ai.Describe),
            AiClient.KeyState.Checking => L.T("验证中…"),
            AiClient.KeyState.Invalid => L.T("这个 key 不可用"),
            AiClient.KeyState.Unreachable => ai.CheckError ?? L.T("暂时连不上，请检查网络"),
            AiClient.KeyState.Unchecked => L.T("已保存"),
            _ => L.T(Chosen.Hint ?? ""),
        });
        KeyText.Foreground = ai.Current?.Preset == Chosen.Id && ai.State is AiClient.KeyState.Invalid or AiClient.KeyState.Unreachable
            ? Theme.Warn : Theme.Grey;
    }

    /// Sets up (or updates) the chosen platform as the service in use, with its first model.
    private async void Key_Click(object sender, RoutedEventArgs e)
    {
        var k = KeyBox.Password.Trim();
        if (k.Length == 0 && !Chosen.KeyOptional) return;
        var s = model.Settings;
        var p = s.Providers.FirstOrDefault(x => x.Preset == Chosen.Id);
        if (p == null)
        {
            p = Chosen.Create();
            s.Providers.Add(p);
        }
        if (k.Length > 0) AIKey.Save(p.Id, k);
        s.ActiveProviderId = p.Id;
        model.SaveSettings();
        KeyBox.Clear();
        KeyBtn.IsEnabled = false;
        model.Ai.Refresh();
        await model.Ai.Check();
        KeyBtn.IsEnabled = true;
        RenderKey();
    }

    private void GetKey_Click(object sender, RoutedEventArgs e) => Native.Open(Chosen.KeyUrl);

    private void RenderCable()
    {
        if (installing) return;
        var ok = VirtualCable.Installed;
        UiText.Set(CableText, "Text", () => ok ? L.T("✓ 已安装 VB-CABLE 虚拟麦克风") : L.T("还没有虚拟麦克风"));
        UiText.Set(CableHelp, "Text", () => ok ? "" : L.T("从 VB-Audio 官网下载免费的 VB-CABLE，校验后打开它的安装程序，需要管理员权限。"));
        CableHelp.Visibility = ok ? Visibility.Collapsed : Visibility.Visible;
        CableBtn.Visibility = ok ? Visibility.Collapsed : Visibility.Visible;
        CableBtn.IsEnabled = true;
        UiText.Set(CableBtn, "Content", () => L.T("一键安装"));
    }

    private bool installing;

    private async void Cable_Click(object sender, RoutedEventArgs e)
    {
        installing = true;
        CableBtn.IsEnabled = false;
        UiText.Set(CableBtn, "Content", () => L.T("安装中…"));
        var message = await model.InstallCable(new Progress<string>(m => CableHelp.Text = m));
        installing = false;
        RenderCable();
        if (message != null)
        {
            CableHelp.Visibility = Visibility.Visible;
            CableHelp.Text = message;
        }
    }

    private void Speak_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        model.Settings.SpeakEnabled = SpeakOn.IsChecked == true;
        model.SaveSettings();
    }

    private void Back_Click(object sender, RoutedEventArgs e) => Go(page - 1);

    private void Next_Click(object sender, RoutedEventArgs e)
    {
        if (page < pages.Length - 1)
        {
            Go(page + 1);
            return;
        }
        model.Settings.OnboardingDone = true;
        model.SaveSettings();
        Close();
        if (model.IsListening) ((App)Application.Current).ShowLive();
        else ((App)Application.Current).OpenMain();
    }
}
