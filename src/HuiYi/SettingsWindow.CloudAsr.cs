using HuiYi.Localization;
using HuiYi.Speech;
using System.Windows;
using System.Windows.Controls;

namespace HuiYi.App;

public partial class SettingsWindow
{
    private AsrRouteForm? asrForm;

    private void InitCloudAsr()
    {
        asrForm = new(model, () => downloadingModel != null, AsrModeHost);
        AsrFormHost.Child = asrForm;
        asrForm.Changed += () => LocalAsrFields.IsEnabled = !asrForm.IsBusy;
        Closed += (_, _) => asrForm.Cancel();
    }

    internal void PreviewAsrProvider(string? provider) => asrForm?.PreviewProvider(provider);

    private void RenderCloudAsrControls()
    {
        asrForm?.RefreshAvailability();
        LocalAsrFields.IsEnabled = asrForm is not { IsBusy: true };
    }

    private void RenderAsrAbout() => UiText.Set(AboutText, "Text", () => model.ActiveAsrBackend == AsrBackends.Local
        ? L.T("语音识别与发言人区分都在本机完成。开源组件与许可见安装目录里的 NOTICE。")
        : L.T("云识别已启用，发言人区分仍在本机完成。开源组件与许可见安装目录里的 NOTICE。"));
}

/// Settings and setup use the same editor and apply the same Windows route.
internal sealed class AsrRouteForm : StackPanel
{
    private readonly AppModel model;
    private readonly Func<bool> otherBusy;
    private readonly RadioButton local = new();
    private readonly RadioButton remote = new();
    private readonly ComboBox provider = new();
    private readonly ComboBox modelBox = new() { IsEditable = true };
    private readonly TextBox address = new();
    private readonly ComboBox region = new();
    private readonly TextBox workspace = new() { MaxLength = 63 };
    private readonly TextBox language = new();
    private readonly PasswordBox password = new();
    private readonly ComboBox timeout = new();
    private readonly CheckBox fallback = new();
    private readonly Button test = new();
    private readonly Button apply = new();
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel fields = new();
    private readonly Grid addressRow, regionRow, workspaceRow, modelRow;
    private readonly TextBlock termsHelp;
    private readonly TextBlock fallbackStatus = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock activeStatus = new() { TextWrapping = TextWrapping.Wrap };
    private CancellationTokenSource? pending;
    private bool testing;
    private bool loading;
    internal bool ShowingRemote => remote.IsChecked == true;
    internal bool IsBusy => pending != null;
    private (string Model, string Address, string Region, string Workspace, string Language, string Timeout, bool Fallback) loadedFields;
    private (string, string, string, string, string, string, bool) CurrentFields =>
        (modelBox.Text, address.Text, SelectedTag(region), workspace.Text, language.Text, SelectedTag(timeout), fallback.IsChecked == true);
    internal bool SelectionIsActive => !ShowingRemote ? model.ActiveAsrBackend == AsrBackends.Local
        : model.ActiveAsrBackend != AsrBackends.Local && SelectedTag(provider) == ProviderOf(model.ActiveAsrBackend)
            && CurrentFields == loadedFields && password.Password.Length == 0;
    internal event Action? Changed;

    internal AsrRouteForm(AppModel model, Func<bool> otherBusy, Decorator? modeHost = null)
    {
        this.model = model;
        this.otherBusy = otherBusy;
        var modes = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var button in new[] { local, remote })
        {
            button.GroupName = "WindowsAsr";
            button.Style = (Style)Application.Current.FindResource("Seg");
            modes.Children.Add(button);
        }
        UiText.Set(local, "Content", () => L.T("本机识别"));
        UiText.Set(remote, "Content", () => L.T("远程 ASR"));
        var rail = new Border { Child = modes, Padding = new(2), CornerRadius = new(5), HorizontalAlignment = HorizontalAlignment.Left };
        rail.SetResourceReference(Border.BackgroundProperty, "InputBack");
        if (modeHost == null) Children.Add(rail);
        else modeHost.Child = rail;
        Children.Add(activeStatus);
        Children.Add(fields);
        Help(fields, "云识别会发送会议和同声传译音频。导入选择跟随实时模型时，也会发送音频。字幕只在一句结束后显示。");
        Row("远程服务商", provider);
        modelRow = Row("模型名称", modelBox);
        addressRow = Row("接口地址", address);
        regionRow = Row("地域", region);
        workspaceRow = Row("业务空间 ID", workspace);
        Row("识别语言", language);
        Help(fields, "可留空自动检测，或填语言代码，例如 zh、en。");
        Row("API Key", password);
        Help(fields, "API Key 已加密保存，留空则保持不变", () =>
            TryReadRoute(out _, out _, out var saved, out _) && saved != null && password.Password.Length == 0);
        termsHelp = new TextBlock { TextWrapping = TextWrapping.Wrap };
        fields.Children.Add(termsHelp);
        Row("超时时间", timeout);
        Help(fields, "超时按单次请求计算，失败时最多再试一次。");
        UiText.Set(fallback, "Content", () => L.T("远程失败时自动回退本地模型"));
        fallback.Margin = new(0, 6, 0, 0);
        fields.Children.Add(fallback);
        fields.Children.Add(fallbackStatus);
        UiText.Set(fallbackStatus, "Text", () => L.T("尚无可用的本机回退模型。"));
        test.Style = (Style)Application.Current.FindResource("Btn");
        apply.Style = (Style)Application.Current.FindResource("PrimaryBtn");
        UiText.Set(test, "Content", () => L.T(testing ? "取消" : "测试连接"));
        UiText.Set(apply, "Content", () => L.T("保存并应用"));
        var actions = new WrapPanel { Margin = new(0, 8, 0, 0) };
        apply.Margin = new(8, 0, 0, 0);
        actions.Children.Add(test);
        actions.Children.Add(apply);
        Children.Add(actions);
        Children.Add(status);
        Localize();
        var backend = model.ActiveAsrBackend;
        Pick(backend == AsrBackends.Local ? AsrBackends.DeepSeek : ProviderOf(backend));
        remote.IsChecked = backend != AsrBackends.Local;
        local.IsChecked = backend == AsrBackends.Local;
        local.Checked += (_, _) => RefreshAvailability();
        remote.Checked += (_, _) => RefreshAvailability();
        provider.SelectionChanged += (_, _) => { if (!loading) LoadProvider(); };
        address.TextChanged += (_, _) => OnDestinationEdited();
        workspace.TextChanged += (_, _) => OnDestinationEdited();
        region.SelectionChanged += (_, _) => OnDestinationEdited();
        modelBox.AddHandler(TextBox.TextChangedEvent, new TextChangedEventHandler((_, _) => DraftEdited()));
        modelBox.SelectionChanged += (_, _) => DraftEdited();
        language.TextChanged += (_, _) => DraftEdited();
        timeout.SelectionChanged += (_, _) => DraftEdited();
        fallback.Checked += (_, _) => DraftEdited();
        fallback.Unchecked += (_, _) => DraftEdited();
        password.PasswordChanged += (_, _) => DraftEdited();
        test.Click += async (_, _) => { if (testing) Cancel(); else await Execute(true); };
        apply.Click += async (_, _) => await Execute(false);
        RefreshAvailability();
    }

    private Grid Row(string key, Control editor)
    {
        var grid = new Grid { Margin = new(0, 4, 0, 0) };
        grid.ColumnDefinitions.Add(new() { Width = new(2, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new() { Width = new(3, GridUnitType.Star) });
        var label = new Label { Target = editor, VerticalAlignment = VerticalAlignment.Center, Padding = new(0, 0, 6, 0) };
        var text = new TextBlock { TextWrapping = TextWrapping.Wrap };
        UiText.Set(text, "Text", () => L.T(key));
        label.Content = text;
        grid.Children.Add(label);
        Grid.SetColumn(editor, 1);
        grid.Children.Add(editor);
        fields.Children.Add(grid);
        return grid;
    }

    private TextBlock? keyHelp;
    private void Help(Panel panel, string key, Func<bool>? visible = null)
    {
        var text = new TextBlock
        {
            Style = (Style)Application.Current.FindResource("DesktopHelper"),
            TextWrapping = TextWrapping.Wrap, Margin = new(0, 4, 0, 3),
        };
        UiText.Set(text, "Text", () => L.T(key));
        if (visible != null) { keyHelp = text; keyHelpVisibility = visible; }
        panel.Children.Add(text);
    }
    private Func<bool>? keyHelpVisibility;

    internal void Localize()
    {
        var selected = SelectedTag(provider);
        var chosenRegion = SelectedTag(region);
        var seconds = SelectedTag(timeout);
        loading = true;
        Fill(provider, [.. RemoteAsrPresets.All.Select(p => (p.Id, L.T(p.NameKey))),
            .. new[] { AsrBackends.Soniox, AsrBackends.ElevenLabs, AsrBackends.Volc, AsrBackends.DashScope }.Select(p => (p, AppModel.AsrBackendName(p)))], selected);
        Fill(region, [(DashScopeSpeechRecognizer.Beijing, L.T("北京")), (DashScopeSpeechRecognizer.Singapore, L.T("新加坡"))], chosenRegion);
        Fill(timeout, [("0", L.T("默认")), .. new[] { 5, 10, 15, 20, 30, 45, 60 }.Select(i => (i.ToString(), L.F("{0} 秒", i)))], seconds);
        loading = false;
    }

    internal void PreviewProvider(string? id)
    {
        local.IsChecked = id == null;
        remote.IsChecked = id != null;
        if (id != null) Pick(id);
    }

    private string ProviderOf(string backend) => backend == AsrBackends.OpenAi
        ? model.Settings.SelectedOpenAiPreset() : backend;

    private void Pick(string id)
    {
        loading = true;
        provider.SelectedItem = provider.Items.OfType<ComboBoxItem>().FirstOrDefault(p => Equals(p.Tag, id));
        loading = false;
        LoadProvider();
    }

    private void LoadProvider()
    {
        loading = true;
        var id = SelectedTag(provider);
        var backend = Backend(id);
        var stored = AppModel.DescribeCloudAsrRoute(model.Settings, backend, id);
        var preset = RemoteAsrPresets.All.FirstOrDefault(p => p.Id == id);
        var same = ProviderOf(backend) == id;
        address.Text = backend != AsrBackends.OpenAi ? "" : !string.IsNullOrWhiteSpace(stored.Address) ? stored.Address : preset!.DefaultBaseUrl;
        address.IsReadOnly = id != RemoteAsrPresets.Custom;
        workspace.Text = stored.Address;
        region.SelectedItem = region.Items.OfType<ComboBoxItem>().FirstOrDefault(i => Equals(i.Tag, stored.Region)) ?? region.Items[0];
        modelBox.ItemsSource = preset?.Models.Select(m => m.Id).ToArray() ?? [stored.ModelLabel];
        modelBox.Text = !string.IsNullOrWhiteSpace(stored.Model) ? stored.Model : preset?.DefaultModel ?? stored.ModelLabel;
        language.Text = stored.Language is null or "auto" ? "" : stored.Language;
        fallback.IsChecked = model.Settings.WindowsAsrFallback;
        var configuredTimeout = model.Settings.AsrTimeout(backend);
        var sec = configuredTimeout == 0 && (model.ActiveAsrBackend == AsrBackends.Local || !same) ? "15" : configuredTimeout.ToString();
        timeout.SelectedItem = timeout.Items.OfType<ComboBoxItem>().FirstOrDefault(i => Equals(i.Tag, sec)) ?? timeout.Items[0];
        modelRow.Visibility = backend is AsrBackends.OpenAi or AsrBackends.Soniox or AsrBackends.ElevenLabs ? Visibility.Visible : Visibility.Collapsed;
        addressRow.Visibility = backend == AsrBackends.OpenAi ? Visibility.Visible : Visibility.Collapsed;
        regionRow.Visibility = workspaceRow.Visibility = backend == AsrBackends.DashScope ? Visibility.Visible : Visibility.Collapsed;
        UiText.Set(termsHelp, "Text", () => backend switch
        {
            AsrBackends.Soniox => L.T("使用词库时，Soniox 也会收到适用于当前会议的词条。"),
            AsrBackends.ElevenLabs => L.T("开启词库时，ElevenLabs 会收到当前会议的相关词条，并加收 20% 的识别费用。"),
            AsrBackends.Volc => L.T("开启词库时，服务商也会收到当前会议的相关词条。") + " " + L.T("新版填写 API Key；旧版填写 APP ID:Access Token（英文冒号）。"),
            AsrBackends.DashScope => L.T("开启词库时，服务商也会收到当前会议的相关词条。"),
            _ => "",
        });
        password.Clear();
        loadedFields = CurrentFields;
        status.Text = "";
        loading = false;
        RefreshAvailability();
    }

    private void DraftEdited()
    {
        if (!loading) RefreshAvailability();
    }

    private void OnDestinationEdited()
    {
        if (loading) return;
        password.Clear();
        status.Text = "";
        RefreshAvailability();
    }

    internal void RefreshAvailability()
    {
        var allowed = pending == null && !otherBusy() && !model.AsrBusy;
        local.IsEnabled = remote.IsEnabled = fields.IsEnabled = allowed;
        fields.Visibility = ShowingRemote ? Visibility.Visible : Visibility.Collapsed;
        test.Visibility = fields.Visibility;
        test.IsEnabled = allowed || testing;
        apply.Visibility = ShowingRemote || model.ActiveAsrBackend != AsrBackends.Local ? Visibility.Visible : Visibility.Collapsed;
        apply.IsEnabled = allowed;
        if (keyHelp != null) keyHelp.Visibility = ShowingRemote && keyHelpVisibility?.Invoke() == true ? Visibility.Visible : Visibility.Collapsed;
        UiText.Set(activeStatus, "Text", () => L.F("当前模型：{0}", model.ActiveAsrBackend == AsrBackends.Local
            ? L.T(AsrModels.InfoOf(model.ActiveAsrModel).NameKey) : AppModel.AsrBackendName(model.ActiveAsrBackend)));
        fallbackStatus.Visibility = ShowingRemote && !AsrModels.All.Any(m => model.Models.IsAsrReady(m.Model))
            ? Visibility.Visible : Visibility.Collapsed;
        Changed?.Invoke();
    }

    internal void Cancel() => pending?.Cancel();

    private bool TryReadRoute(out AppModel.CloudAsrRoute route, out string typed, out string? saved, out string error)
    {
        var backend = Backend(SelectedTag(provider));
        var canonical = "";
        var lang = language.Text.Trim().ToLowerInvariant();
        var name = modelBox.Text.Trim();
        var dash = backend == AsrBackends.DashScope;
        var isOpenAi = backend == AsrBackends.OpenAi;
        var volc = backend == AsrBackends.Volc;
        var validUrl = !isOpenAi || OpenAiSpeechRecognizer.TryBaseUrl(address.Text, out canonical);
        var place = dash ? workspace.Text.Trim().ToLowerInvariant() : canonical;
        var area = dash ? SelectedTag(region) : "";
        typed = password.Password.Trim();
        route = new(backend, lang.Length == 0 ? "auto" : lang, name, place, area) { PresetId = isOpenAi ? SelectedTag(provider) : null };
        saved = validUrl ? AppModel.ReadBoundKey(model.Settings, route) : null;
        var key = typed.Length == 0 ? saved : typed;
        route = route with
        {
            ConfirmedKey = () => key,
            AutoFallback = fallback.IsChecked == true,
            Timeout = int.TryParse(SelectedTag(timeout), out var seconds) && seconds > 0 ? TimeSpan.FromSeconds(seconds) : null,
        };
        error = !validUrl ? "请输入有效的接口地址。"
            : dash && !DashScopeSpeechRecognizer.ValidWorkspace(place) ? "请填写有效的百炼业务空间 ID。"
            : name.Length == 0 && backend is AsrBackends.OpenAi or AsrBackends.Soniox or AsrBackends.ElevenLabs ? "请填写云识别的模型名称。"
            : lang.Length > 0 && lang != "auto" && (lang.Length is < 2 or > 3 || !lang.All(char.IsAsciiLetterLower)) ? "可留空自动检测，或填语言代码，例如 zh、en。"
            : volc && !VolcSpeechRecognizer.SupportsLanguage(lang) ? "火山引擎不支持此语言代码。"
            : (key == null && !route.AllowsAnonymous) || key?.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) == true ? "请填写此服务商的 API Key。"
            : volc && key != null && !VolcSpeechRecognizer.ValidCredential(key) ? "新版填写 API Key；旧版填写 APP ID:Access Token（英文冒号）。"
            : "";
        return error.Length == 0;
    }

    private async Task Execute(bool probe)
    {
        if (pending != null || otherBusy() || model.AsrBusy) return;
        AppModel.CloudAsrRoute? route = null;
        var key = "";
        if (ShowingRemote && !TryReadRoute(out route, out key, out _, out var error))
        {
            status.Text = L.T(error);
            return;
        }
        using var cts = new CancellationTokenSource();
        pending = cts;
        testing = probe;
        UiText.Set(test, "Content", () => L.T(testing ? "取消" : "测试连接"));
        status.Text = L.T(probe ? "正在测试连接…" : route != null && !model.Models.IsVadReady
            ? "正在下载轻量语音检测模型（约 1.8 MB）…" : "正在保存并应用…");
        RefreshAvailability();
        try
        {
            if (probe && route != null)
            {
                using var recognizer = model.LoadCloudRecognizer(route);
                status.Text = (await recognizer.TestConnectionAsync(cts.Token)).Message;
            }
            else if (await model.ApplyWindowsAsr(route, key, cts.Token))
            {
                loadedFields = CurrentFields;
                password.Clear();
                status.Text = L.T(route == null ? "本机识别" : "已启用远程 ASR");
            }
            else status.Text = L.T("设置未保存，请重试");
        }
        catch (OperationCanceledException) { status.Text = L.T("已取消"); }
        finally
        {
            testing = false;
            pending = null;
            UiText.Set(test, "Content", () => L.T("测试连接"));
            RefreshAvailability();
        }
    }

    private static string Backend(string id) => id is AsrBackends.DeepSeek or AsrBackends.Soniox or AsrBackends.ElevenLabs or AsrBackends.DashScope or AsrBackends.Volc
        ? id : AsrBackends.OpenAi;
    private static string SelectedTag(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
    private static void Fill(ComboBox box, (string Tag, string Label)[] items, string selected)
    {
        box.ItemsSource = items.Select(item => new ComboBoxItem { Tag = item.Tag, Content = item.Label }).ToArray();
        box.SelectedItem = box.Items.OfType<ComboBoxItem>().FirstOrDefault(i => Equals(i.Tag, selected)) ?? box.Items[0];
    }
}
