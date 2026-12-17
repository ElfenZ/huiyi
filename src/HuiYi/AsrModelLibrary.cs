using System.Windows;
using System.Windows.Controls;
using HuiYi.Localization;
using HuiYi.Speech;

namespace HuiYi.App;

internal sealed partial class AsrModelLibrary : StackPanel
{
    private readonly AppModel model;
    private readonly bool setup;
    private readonly StackPanel local = new();
    private readonly StackPanel remote = new();
    internal SegPages? LibraryTabs { get; }
    private readonly Dictionary<string, (Expander Row, TextBlock State, AsrRouteForm Form)> providers = new();
    private CancellationTokenSource? download;
    private AsrModel? downloading;
    private int percent;
    private bool closed;
    private string? downloadError;
    private TextBlock? fallbackHint;
    internal event Action? Changed;
    internal bool Busy => download != null || providers.Values.Any(p => p.Form.IsBusy) || remoteForms.Values.Any(p => p.Form.IsBusy);
    internal AsrRouteForm? ExpandedForm => setup ? providers.Values.FirstOrDefault(p => p.Row.IsExpanded).Form
        : editingProvider is { } id ? remoteForms[id].Form : null;
    internal bool HasOtherDraft(string choice) => providers.Any(p => p.Value.Row.IsExpanded &&
        (p.Value.Form.IsEdited || p.Key != ProviderId(choice)));

    internal AsrModelLibrary(AppModel model, bool setup, FrameworkElement? localPreferences = null)
    {
        this.model = model;
        this.setup = setup;
        if (setup) Children.Add(Text("模型库", DesktopType.Label, strong: true));
        var localPage = new StackPanel();
        localPage.Children.Add(local);
        if (localPreferences != null) localPage.Children.Add(localPreferences);
        if (setup)
        {
            Children.Add(Section("本机"));
            Children.Add(localPage);
            Children.Add(Section("远程"));
            Children.Add(remote);
        }
        else
        {
            LibraryTabs = new SegPages();
            LibraryTabs.Add("本机", localPage);
            LibraryTabs.Add("远程", remote);
            LibraryTabs.SelectedIndex = 0;
            var header = new DockPanel { Margin = new(0, 0, 0, 4) };
            DockPanel.SetDock(LibraryTabs.Rail, Dock.Right);
            header.Children.Add(LibraryTabs.Rail);
            header.Children.Add(Text("模型库", DesktopType.Label, strong: true));
            header.Children[1].SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
            Children.Add(header);
            Children.Add(LibraryTabs);
        }
        string[] providerIds = [ AsrBackends.Soniox, AsrBackends.DeepSeek, AsrBackends.QwenAligner, .. RemoteAsrPresets.All.Where(p => p.Id != RemoteAsrPresets.DeepSeek).Select(p => p.Id), AsrBackends.ElevenLabs, AsrBackends.Volc, AsrBackends.DashScope, AsrBackends.Deepgram, AsrBackends.Mistral];
        if (setup)
            foreach (var id in providerIds) AddSetupProvider(id);
        else
        {
            BuildRemoteSettings(providerIds);
            var fallback = new CheckBox { IsChecked = model.Settings.WindowsAsrFallback, FontSize = DesktopType.Label, Margin = new(0, 6, 0, 0) };
            // Content is a wrapping label; its binding localizes the text itself.
            fallback.Content = Text("远程失败时自动回退本机", DesktopType.Label);
            var error = Text("设置未保存，请重试", DesktopType.Detail);
            error.Visibility = Visibility.Collapsed;
            fallback.Click += (_, _) =>
            {
                var saved = model.TrySetAsrFallback(fallback.IsChecked == true);
                if (!saved) fallback.IsChecked = model.Settings.WindowsAsrFallback;
                error.Visibility = saved ? Visibility.Collapsed : Visibility.Visible;
            };
            remote.Children.Add(fallback);
            remote.Children.Add(error);
            fallbackHint = Text("尚无可用的本机回退模型。", DesktopType.Detail);
            remote.Children.Add(fallbackHint);
        }
        Refresh();
    }

    private string? ProviderId(string choice) => AppSettings.AsrChoiceRemoteBackend(choice) is { } backend
        ? backend == AsrBackends.OpenAi ? model.Settings.SelectedOpenAiPreset() : backend : null;

    private static TextBlock Text(string key, double size, bool strong = false) => UiText.Bind(new TextBlock
    {
        FontSize = size, TextWrapping = TextWrapping.Wrap, FontWeight = strong ? FontWeights.SemiBold : FontWeights.Normal,
    }, ("Text", () => L.T(key)));

    private static TextBlock Section(string key)
    {
        var heading = Text(key, DesktopType.Detail, strong: true);
        heading.Margin = new(0, 10, 0, 5);
        heading.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        return heading;
    }

    private static Border Card(UIElement content)
    {
        var border = new Border { CornerRadius = new(7), BorderThickness = new(1), Margin = new(0, 0, 0, 6), Padding = new(10, 7, 10, 7), Child = content };
        border.SetResourceReference(Border.BorderBrushProperty, "Line");
        border.SetResourceReference(Border.BackgroundProperty, "Surface");
        return border;
    }

    private static Button Action(string key, string style = "Btn") => UiText.Bind(new Button
    {
        Style = (Style)Application.Current.FindResource(style), FontSize = DesktopType.Label, HorizontalAlignment = HorizontalAlignment.Left,
        Padding = new(10, 4, 10, 4), Margin = new(0, 0, 5, 0), MinHeight = 30,
    }, ("Content", () => L.T(key)));

    private void AddSetupProvider(string id)
    {
        var backend = AsrBackends.Remote.Contains(id) ? id : AsrBackends.OpenAi;
        var form = new AsrRouteForm(model, id, setup);
        var body = new StackPanel { Margin = new(4, 7, 2, 0) };
        var labels = new StackPanel();
        labels.Children.Add(UiText.Bind(TextBlockForName(), ("Text", () => AsrChoicePicker.ProviderName(backend, id))));
        var state = new TextBlock { FontSize = DesktopType.Detail, TextWrapping = TextWrapping.Wrap };
        state.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        labels.Children.Add(state);
        body.Children.Add(form);
        var row = new Expander { Header = labels, Content = body, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        providers.Add(id, (row, state, form));
        row.Expanded += (_, _) =>
        {
            foreach (var p in providers.Values.Where(p => p.Row != row)) p.Row.IsExpanded = false;
            Changed?.Invoke();
        };
        row.Collapsed += (_, _) => Changed?.Invoke();
        form.Changed += Update;
        remote.Children.Add(Card(row));
    }

    private static TextBlock TextBlockForName() => new() { FontSize = DesktopType.Label, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };

    internal FrameworkElement ProviderHeader(string id) => setup ? (FrameworkElement)providers[id].Row.Header
        : configuredRows.TryGetValue(id, out var row) ? row : addRemote;

    internal void PreviewProvider(string? id)
    {
        if (id != null && LibraryTabs != null) LibraryTabs.SelectedIndex = 1;
        if (setup)
            foreach (var (key, p) in providers) p.Row.IsExpanded = key == id;
        else
            OpenRemoteEditor(id);
    }

    internal void ReloadImportedParameters()
    {
        foreach (var provider in providers.Values) provider.Form.ReloadImportedParameters();
        foreach (var provider in remoteForms.Values) provider.Form.ReloadImportedParameters();
        Refresh();
    }

    internal void Localize()
    {
        foreach (var p in providers.Values) p.Form.Localize();
        foreach (var p in remoteForms.Values) p.Form.Localize();
        Refresh();
    }

    internal void Refresh()
    {
        if (closed) return;
        foreach (var (id, p) in providers)
        {
            var backend = AsrBackends.Remote.Contains(id) ? id : AsrBackends.OpenAi;
            var configured = model.IsAsrProviderReady(backend, backend == AsrBackends.OpenAi ? id : null);
            UiText.Set(p.State, "Text", () => L.T(configured ? "已配置" : "未配置"));
        }
        if (!setup) RefreshRemoteSettings();
        if (fallbackHint != null)
            fallbackHint.Visibility = model.Settings.WindowsAsrFallback && !model.HasLocalAsrFallback
                ? Visibility.Visible : Visibility.Collapsed;
        RenderLocal();
    }

    private void RenderLocal()
    {
        local.Children.Clear();
        // A fresh setup offers SenseVoice. Keep the recommended 0.6B row through download
        // and after it becomes ready, when the selected model is no longer the retired 1.7B.
        IReadOnlyList<AsrModel> choices = !setup
            ? AsrModelPolicy.LocalChoices(AsrScene.Transcribe, model.Models.IsAsrReady)
            : AsrModelPolicy.IsRetiredLocalChoice(model.RealtimeChoice) || downloading == AsrModel.Qwen3Asr06B
                || model.Models.IsReady(AsrModel.Qwen3Asr06B)
                ? [AsrModel.SenseVoice, AsrModel.Qwen3Asr06B] : [AsrModel.SenseVoice];
        foreach (var target in choices)
        {
            var info = AsrModels.InfoOf(target);
            var deployed = !AsrModelPolicy.IsOffered(target) || model.Models.IsReady(target);
            var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            labels.Children.Add(Text(info.NameKey, DesktopType.Label, strong: true));
            var descriptionKey = AsrModelPolicy.IsOffered(target) ? info.DescKey : "已停止提供，仅用于导入与重新转录";
            var description = Text(descriptionKey, DesktopType.Detail);
            description.LineHeight = Math.Ceiling(DesktopType.Detail * 1.35);
            description.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
            description.MaxHeight = description.LineHeight * 2;
            description.TextTrimming = TextTrimming.CharacterEllipsis;
            UiText.Set(description, "ToolTip", () => L.T(descriptionKey));
            description.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            labels.Children.Add(description);

            var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new(10, 0, 0, 0) };
            var status = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 8, 0) };
            actions.Children.Add(status);
            Button? action = null;
            if (downloading == target)
            {
                action = Action("取消", "GhostBtn");
                action.Click += (_, _) => download?.Cancel();
                var measured = percent;
                status.Children.Add(UiText.Bind(new TextBlock { FontSize = DesktopType.Detail }, ("Text", () => L.F("下载中 {0}%", measured))));
                status.Children.Add(new ProgressBar { Height = 4, Value = measured, Maximum = 100, Margin = new(0, 3, 0, 0) });
            }
            else if (!deployed)
            {
                status.Children.Add(Text("未部署", DesktopType.Detail));
                action = Action("下载", setup ? "PrimaryBtn" : "Btn");
                action.IsEnabled = !Busy;
                action.Click += async (_, _) => await Download(target);
            }
            else
            {
                status.Children.Add(Text("已部署", DesktopType.Detail));
                if (!setup)
                {
                    var canDelete = model.CanDeleteAsrModel(target);
                    action = Action("删除", "GhostBtn");
                    action.IsEnabled = canDelete && download == null;
                    action.Click += (_, _) =>
                    {
                        if (!model.DeleteAsrModel(target)) model.Say(L.T("模型正在使用，先改选或等待当前操作结束。"));
                        Update();
                    };
                    if (!canDelete)
                    {
                        ToolTipService.SetShowOnDisabled(action, true);
                        UiText.Set(action, "ToolTip", () => L.T("模型正在使用，先改选或等待当前操作结束。"));
                    }
                }
            }
            if (action != null)
            {
                action.Margin = new(0);
                action.VerticalAlignment = VerticalAlignment.Center;
                actions.Children.Add(action);
            }
            var row = new DockPanel();
            DockPanel.SetDock(actions, Dock.Right);
            row.Children.Add(actions);
            row.Children.Add(labels);
            local.Children.Add(Card(row));
        }
        if (downloadError != null) local.Children.Add(Text(downloadError, DesktopType.Detail));
    }

    private void Update()
    {
        Refresh();
        if (!closed) Changed?.Invoke();
    }

    private async Task Download(AsrModel target)
    {
        if (Busy) return;
        using var cts = new CancellationTokenSource();
        download = cts;
        downloading = target;
        downloadError = null;
        percent = 0;
        Update();
        var progress = new Progress<(long Done, long Total)>(p =>
        {
            if (download != cts || closed) return;
            var next = (int)Math.Clamp(p.Done * 100L / Math.Max(1, p.Total), 0, 100);
            if (next == percent) return;
            percent = next;
            RenderLocal();
        });
        try
        {
            await model.Models.Download(target, progress, cts.Token);
            if (!cts.IsCancellationRequested)
            {
                if (setup && !model.TrySetRealtimeChoice(AppSettings.LocalAsrChoice(target), initializeTranscription: true))
                    downloadError = "设置未保存，请重试";
                else if (model.RealtimeChoice == AppSettings.LocalAsrChoice(target)) await model.EnsureEngines();
                else model.RefreshCloudFallbackAfterDownload();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            Log.Debug($"asr: model download failed ({error.GetType().Name})");
            downloadError = "模型下载失败，请检查网络后重试。";
        }
        finally
        {
            download = null;
            downloading = null;
            Update();
        }
    }

    internal void Cancel()
    {
        closed = true;
        download?.Cancel();
        foreach (var p in providers.Values) p.Form.Cancel();
        foreach (var p in remoteForms.Values) p.Form.Cancel();
    }
}
