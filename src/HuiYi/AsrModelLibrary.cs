using System.Windows;
using System.Windows.Controls;
using HuiYi.Localization;
using HuiYi.Speech;

namespace HuiYi.App;

internal sealed class AsrModelLibrary : StackPanel
{
    private readonly AppModel model;
    private readonly bool setup;
    private readonly StackPanel local = new();
    private readonly Dictionary<string, (Expander Row, TextBlock State, AsrRouteForm Form, Button? Select)> providers = new();
    private CancellationTokenSource? download;
    private AsrModel? downloading;
    private int percent;
    private bool closed;
    private string? downloadError;
    private TextBlock? fallbackHint;
    internal event Action? Changed;
    internal bool Busy => download != null || providers.Values.Any(p => p.Form.IsBusy);
    internal AsrRouteForm? ExpandedForm => providers.Values.FirstOrDefault(p => p.Row.IsExpanded).Form;
    internal bool HasOtherDraft(string choice) => providers.Any(p => p.Value.Row.IsExpanded &&
        (p.Value.Form.IsEdited || p.Key != ProviderId(choice)));

    internal AsrModelLibrary(AppModel model, bool setup, FrameworkElement? localPreferences = null)
    {
        this.model = model;
        this.setup = setup;
        Children.Add(Text("模型库", DesktopType.Label, strong: true));
        Children.Add(Section("本机"));
        Children.Add(local);
        if (localPreferences != null) Children.Add(localPreferences);
        Children.Add(Section("远程"));
        string[] providerIds = [ AsrBackends.Soniox, AsrBackends.DeepSeek, .. RemoteAsrPresets.All.Where(p => p.Id != RemoteAsrPresets.DeepSeek).Select(p => p.Id), AsrBackends.ElevenLabs, AsrBackends.Volc, AsrBackends.DashScope, AsrBackends.Deepgram, AsrBackends.Mistral];
        foreach (var id in providerIds) AddProvider(id);
        if (!setup)
        {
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
            Children.Add(fallback);
            Children.Add(error);
            fallbackHint = Text("尚无可用的本机回退模型。", DesktopType.Detail);
            Children.Add(fallbackHint);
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

    private void AddProvider(string id)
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
        Button? select = null;
        if (!setup && backend == AsrBackends.OpenAi)
        {
            select = Action("设为兼容接口预设", "GhostBtn");
            select.Margin = new(0, 7, 0, 0);
            var result = Text("设置未保存，请重试", DesktopType.Detail);
            result.Visibility = Visibility.Collapsed;
            select.Click += (_, _) =>
            {
                var saved = model.TrySelectOpenAiPreset(id);
                result.Visibility = saved ? Visibility.Collapsed : Visibility.Visible;
                Update();
            };
            body.Children.Add(select);
            body.Children.Add(result);
        }
        var row = new Expander { Header = labels, Content = body, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        providers.Add(id, (row, state, form, select));
        row.Expanded += (_, _) =>
        {
            foreach (var p in providers.Values.Where(p => p.Row != row)) p.Row.IsExpanded = false;
            Changed?.Invoke();
        };
        row.Collapsed += (_, _) => Changed?.Invoke();
        form.Changed += Update;
        Children.Add(Card(row));
    }

    private static TextBlock TextBlockForName() => new() { FontSize = DesktopType.Label, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };

    internal FrameworkElement ProviderHeader(string id) => (FrameworkElement)providers[id].Row.Header;

    internal void PreviewProvider(string? id)
    {
        foreach (var (key, p) in providers) p.Row.IsExpanded = key == id;
    }

    internal void ReloadImportedParameters()
    {
        foreach (var provider in providers.Values) provider.Form.ReloadImportedParameters();
        Refresh();
    }

    internal void Localize()
    {
        foreach (var p in providers.Values) p.Form.Localize();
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
            if (p.Select != null) p.Select.Visibility = configured && id != model.Settings.SelectedOpenAiPreset() ? Visibility.Visible : Visibility.Collapsed;
        }
        if (fallbackHint != null)
            fallbackHint.Visibility = model.Settings.WindowsAsrFallback && !AsrModels.All.Any(m => model.Models.IsAsrReady(m.Model))
                ? Visibility.Visible : Visibility.Collapsed;
        RenderLocal();
    }

    private void RenderLocal()
    {
        local.Children.Clear();
        foreach (var info in AsrModels.All.Where(m => !setup || m.Model == AsrModel.SenseVoice))
        {
            var target = info.Model;
            var deployed = model.Models.IsReady(target);
            var content = new StackPanel();
            content.Children.Add(Text(info.NameKey, DesktopType.Label, strong: true));
            content.Children.Add(Text(info.DescKey, DesktopType.Detail));
            var actions = new WrapPanel { Margin = new(0, 5, 0, 0) };
            if (downloading == target)
            {
                var cancel = Action("取消", "GhostBtn");
                cancel.Click += (_, _) => download?.Cancel();
                actions.Children.Add(cancel);
                var measured = percent;
                content.Children.Add(UiText.Bind(new TextBlock { FontSize = DesktopType.Detail }, ("Text", () => L.F("下载中 {0}%", measured))));
                content.Children.Add(new ProgressBar { Height = 5, Value = measured, Maximum = 100, Margin = new(0, 5, 0, 0) });
            }
            else if (!deployed)
            {
                content.Children.Add(Text("未部署", DesktopType.Detail));
                var get = Action("下载", setup ? "PrimaryBtn" : "Btn");
                get.IsEnabled = !Busy;
                get.Click += async (_, _) => await Download(target);
                actions.Children.Add(get);
            }
            else
            {
                content.Children.Add(Text("已部署", DesktopType.Detail));
                if (!setup)
                {
                    var canDelete = model.CanDeleteAsrModel(target);
                    var delete = Action("删除", "GhostBtn");
                    delete.IsEnabled = canDelete && download == null;
                    delete.Click += (_, _) =>
                    {
                        if (!model.DeleteAsrModel(target)) model.Say(L.T("模型正在使用，先改选或等待当前操作结束。"));
                        Update();
                    };
                    actions.Children.Add(delete);
                    if (!canDelete) content.Children.Add(Text("模型正在使用，先改选或等待当前操作结束。", DesktopType.Detail));
                }
            }
            if (actions.Children.Count != 0) content.Children.Add(actions);
            local.Children.Add(Card(content));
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
    }
}
