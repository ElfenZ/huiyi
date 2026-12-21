using HuiYi.Localization;
using HuiYi.Speech;
using System.Windows;
using System.Windows.Controls;

namespace HuiYi.App;

/// A single provider slot. Saves configuration independently of the scene choices.
internal sealed class AsrRouteForm : StackPanel
{
    private readonly AppModel model;
    private readonly string id, backend;
    private readonly bool setup;
    private readonly TextBox appId = new();
    private readonly ComboBox modelBox = new() { IsEditable = true };
    private readonly TextBox address = new();
    private readonly ComboBox region = new();
    private readonly TextBox workspace = new() { MaxLength = 63 };
    private readonly TextBox language = new();
    private readonly PasswordBox password = new();
    private readonly ComboBox timeout = new();
    private readonly Button test = new();
    private readonly Button apply = new();
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, FontSize = DesktopType.Detail, Margin = new(0, 5, 0, 0) };
    private readonly StackPanel fields = new();
    private readonly Grid addressRow, regionRow, workspaceRow, modelRow;
    private readonly TextBlock termsHelp;
    private CancellationTokenSource? pending;
    private bool testing;
    private string LanguageHelp => backend switch
    {
        AsrBackends.Deepgram => "可留空自动检测，或填语言代码；多语言模式填 multi。",
        AsrBackends.Soniox => "可留空自动检测，或用逗号分隔多个语言代码，例如 zh,en。",
        AsrBackends.QwenAligner => "可留空（按服务默认发送 Chinese），或填 zh、yue、en、ja、ko、fr、es、de、ru、it、pt。",
        _ => "可留空自动检测，或填语言代码，例如 zh、en。",
    };
    private bool HasModel => backend is AsrBackends.OpenAi or AsrBackends.Soniox or AsrBackends.ElevenLabs or AsrBackends.Deepgram
        or AsrBackends.Mistral or AsrBackends.QwenAligner;
    /// The self-hosted service takes its own address and is allowed to run without a key.
    private bool HasAddress => backend is AsrBackends.OpenAi or AsrBackends.QwenAligner;
    private bool AllowsAnonymous => backend == AsrBackends.QwenAligner;
    private bool loading;
    internal bool IsBusy => pending != null;
    private (string, string, string, string, string, string) loadedFields;
    private (string, string, string, string, string, string) CurrentFields =>
        (modelBox.Text, address.Text, SelectedTag(region), workspace.Text, language.Text, SelectedTag(timeout));
    internal bool IsEdited => CurrentFields != loadedFields || password.Password.Length > 0 || appId.Text.Length > 0;
    internal ComboBox ModelEditor => modelBox;
    internal TextBox AddressEditor => address;
    internal PasswordBox KeyEditor => password;
    internal Button SaveButton => apply;
    internal event Action? Changed;

    internal AsrRouteForm(AppModel model, string id, bool setup)
    {
        this.model = model;
        this.id = id;
        this.setup = setup;
        backend = AsrBackends.Remote.Contains(id) ? id : AsrBackends.OpenAi;
        Children.Add(fields);
        modelRow = Row("模型名称", modelBox);
        addressRow = Row("接口地址", address);
        regionRow = Row("地域", region);
        workspaceRow = Row("业务空间 ID", workspace);
        Row("识别语言", language);
        Help(fields, LanguageHelp);
        if (backend == AsrBackends.Volc) Row("APP ID", appId);
        Row(backend == AsrBackends.Volc ? "Access Token / API Key" : "API Key", password);
        Help(fields, "API Key 已加密保存，留空则保持不变", () =>
            TryReadRoute(out _, out _, out var saved, out _) && saved != null && password.Password.Length == 0);
        termsHelp = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = DesktopType.Detail };
        fields.Children.Add(termsHelp);
        Row("超时时间", timeout);
        Help(fields, "超时按单次请求计算，超时后不会重发同一片段。");
        test.Style = (Style)Application.Current.FindResource("Btn");
        apply.Style = (Style)Application.Current.FindResource("PrimaryBtn");
        UiText.Set(test, "Content", () => L.T(testing ? "取消" : "测试连接"));
        UiText.Set(apply, "Content", () => L.T("保存"));
        var actions = new WrapPanel { Margin = new(0, 8, 0, 0) };
        apply.Margin = new(8, 0, 0, 0);
        actions.Children.Add(test);
        actions.Children.Add(apply);
        Children.Add(actions);
        Children.Add(status);
        Localize();
        LoadProvider();
        appId.TextChanged += (_, _) => DraftEdited();
        address.TextChanged += (_, _) => OnDestinationEdited();
        workspace.TextChanged += (_, _) => OnDestinationEdited();
        region.SelectionChanged += (_, _) => OnDestinationEdited();
        modelBox.AddHandler(TextBox.TextChangedEvent, new TextChangedEventHandler((_, _) => DraftEdited()));
        modelBox.SelectionChanged += (_, _) => DraftEdited();
        language.TextChanged += (_, _) => DraftEdited();
        timeout.SelectionChanged += (_, _) => DraftEdited();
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
        var label = new Label { FontSize = DesktopType.Label, Target = editor, VerticalAlignment = VerticalAlignment.Center, Padding = new(0, 0, 6, 0) };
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

    /// Refreshes translated labels without losing the current region or timeout selection.
    internal void Localize()
    {
        var chosenRegion = SelectedTag(region);
        var seconds = SelectedTag(timeout);
        loading = true;
        Fill(region, [(DashScopeSpeechRecognizer.Beijing, L.T("北京")), (DashScopeSpeechRecognizer.Singapore, L.T("新加坡"))], chosenRegion);
        int[] choices = [CloudSpeechRecognizer.MinimumTimeoutSeconds, 20, CloudSpeechRecognizer.DefaultTimeoutSeconds,
            45, CloudSpeechRecognizer.MaximumTimeoutSeconds];
        Fill(timeout, [("0", L.T("默认")), .. choices.Select(i => (i.ToString(), L.F("{0} 秒", i)))], seconds);
        loading = false;
    }

    internal void ResetDraft() => LoadProvider();

    internal void ReloadImportedParameters()
    {
        if (!IsEdited && !IsBusy) LoadProvider();
    }

    private void LoadProvider()
    {
        loading = true;
        var stored = AppModel.DescribeCloudAsrRoute(model.Settings, backend, id);
        var preset = RemoteAsrPresets.All.FirstOrDefault(p => p.Id == id);
        address.Text = backend switch
        {
            AsrBackends.QwenAligner => stored.Address,
            AsrBackends.OpenAi => !string.IsNullOrWhiteSpace(stored.Address) ? stored.Address : preset!.DefaultBaseUrl,
            _ => "",
        };
        address.IsReadOnly = id != RemoteAsrPresets.Custom && backend != AsrBackends.QwenAligner;
        workspace.Text = stored.Address;
        region.SelectedItem = region.Items.OfType<ComboBoxItem>().FirstOrDefault(i => Equals(i.Tag, stored.Region)) ?? region.Items[0];
        modelBox.ItemsSource = preset?.Models.Select(m => m.Id).ToArray() ?? [stored.ModelLabel];
        modelBox.Text = !string.IsNullOrWhiteSpace(stored.Model) ? stored.Model : preset?.DefaultModel ?? stored.ModelLabel;
        language.Text = stored.Language is null or "auto" ? "" : stored.Language;
        var configuredTimeout = model.Settings.AsrTimeout(backend);
        var sec = configuredTimeout == 0 ? "0" : Math.Clamp(configuredTimeout,
            CloudSpeechRecognizer.MinimumTimeoutSeconds, CloudSpeechRecognizer.MaximumTimeoutSeconds).ToString();
        timeout.SelectedItem = timeout.Items.OfType<ComboBoxItem>().FirstOrDefault(i => Equals(i.Tag, sec)) ?? timeout.Items[0];
        modelRow.Visibility = HasModel ? Visibility.Visible : Visibility.Collapsed;
        addressRow.Visibility = HasAddress ? Visibility.Visible : Visibility.Collapsed;
        regionRow.Visibility = workspaceRow.Visibility = backend == AsrBackends.DashScope ? Visibility.Visible : Visibility.Collapsed;
        UiText.Set(termsHelp, "Text", () => backend switch
        {
            AsrBackends.Soniox => L.T("使用词库时，Soniox 也会收到适用于当前会议的词条。"),
            AsrBackends.ElevenLabs => L.T("开启词库时，ElevenLabs 会收到当前会议的相关词条，并加收 20% 的识别费用。"),
            AsrBackends.Volc => L.T("开启词库时，服务商也会收到当前会议的相关词条。") + " " + L.T("新版只填 API Key；旧版分别填 APP ID 和 Access Token。"),
            AsrBackends.Deepgram => L.T("开启词库时，服务商也会收到当前会议的相关词条。"),
            AsrBackends.Mistral => L.T("支持词库的 Voxtral 模型会收到相关词条；其他模型只发送音频。"),
            AsrBackends.DashScope => L.T("开启词库时，服务商也会收到当前会议的相关词条。"),
            AsrBackends.QwenAligner => L.T("自建服务由你运维，会译只发送音频、模型和语言；识别结果按时间戳分行，不显示逐字草稿。"),
            _ => "",
        });
        password.Clear();
        appId.Clear();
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
        var allowed = pending == null;
        fields.IsEnabled = allowed;
        test.IsEnabled = allowed || testing;
        apply.IsEnabled = allowed;
        if (keyHelp != null) keyHelp.Visibility = keyHelpVisibility?.Invoke() == true ? Visibility.Visible : Visibility.Collapsed;
        Changed?.Invoke();
    }

    internal void Cancel() => pending?.Cancel();

    private bool TryReadRoute(out AppModel.CloudAsrRoute route, out string typed, out string? saved, out string error)
    {
        var canonical = "";
        var lang = language.Text.Trim().ToLowerInvariant();
        var name = modelBox.Text.Trim();
        if (backend == AsrBackends.Soniox) lang = string.Join(',', lang.Split(',', StringSplitOptions.TrimEntries));
        var dash = backend == AsrBackends.DashScope;
        var isOpenAi = backend == AsrBackends.OpenAi;
        var aligner = backend == AsrBackends.QwenAligner;
        var volc = backend == AsrBackends.Volc;
        // The self-hosted service accepts its root, its /v1 or the whole endpoint; the others take a base URL.
        var validUrl = aligner ? QwenAlignerRecognizer.TryResolve(address.Text, out canonical)
            : !isOpenAi || OpenAiSpeechRecognizer.TryBaseUrl(address.Text, out canonical);
        // The self-hosted service keeps the address as typed (its key is bound to the endpoint that
        // address resolves to), so reopening the form shows the user's own text.
        var place = dash ? workspace.Text.Trim().ToLowerInvariant() : aligner ? address.Text.Trim() : canonical;
        var area = dash ? SelectedTag(region) : "";
        typed = password.Password.Trim();
        var application = appId.Text.Trim();
        var incompleteVolc = volc && application.Length > 0 && (typed.Length == 0 || application.Contains(':') || typed.Contains(':'));
        if (volc && application.Length > 0) typed = $"{application}:{typed}";
        route = new(backend, lang.Length == 0 ? "auto" : lang, name, place, area) { PresetId = isOpenAi ? id : null };
        saved = validUrl ? AppModel.ReadBoundKey(model.Settings, route) : null;
        var key = typed.Length == 0 ? saved : typed;
        route = route with
        {
            ConfirmedKey = () => key,
            AutoFallback = model.Settings.WindowsAsrFallback,
            Timeout = int.TryParse(SelectedTag(timeout), out var seconds) && seconds > 0 ? TimeSpan.FromSeconds(seconds) : null,
        };
        error = !validUrl ? "请输入有效的接口地址。"
            : dash && !DashScopeSpeechRecognizer.ValidWorkspace(place) ? "请填写有效的百炼业务空间 ID。"
            : backend == AsrBackends.Soniox && name.StartsWith("stt-async-", StringComparison.Ordinal) ? "会译按片段使用 Soniox 实时接口，请填写实时模型。"
            : name.Length == 0 && HasModel ? "请填写云识别的模型名称。"
            : aligner && lang.Length > 0 && lang != "auto" && QwenAlignerRecognizer.PromptName(lang) == null ? LanguageHelp
            : lang.Length > 0 && lang != "auto" && !ValidLanguage(lang) ? LanguageHelp
            : volc && !VolcSpeechRecognizer.SupportsLanguage(lang) ? "火山引擎不支持此语言代码。"
            : incompleteVolc || (key == null && !route.AllowsAnonymous && !AllowsAnonymous) || key?.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) == true ? "请填写此服务商的 API Key。"
            : volc && key != null && !VolcSpeechRecognizer.ValidCredential(key) ? "新版只填 API Key；旧版分别填 APP ID 和 Access Token。"
            : "";
        return error.Length == 0;
    }

    private bool ValidLanguage(string code) => backend switch
    {
        AsrBackends.Deepgram => code == "multi" || System.Text.RegularExpressions.Regex.IsMatch(code, "^[a-z]{2,3}(?:-[a-z0-9]{2,8})*$"),
        AsrBackends.Soniox => code.Split(',', StringSplitOptions.TrimEntries).All(IsIsoCode),
        AsrBackends.QwenAligner => QwenAlignerRecognizer.PromptName(code) != null,
        _ => IsIsoCode(code),
    };
    private static bool IsIsoCode(string code) => code.Length is 2 or 3 && code.All(char.IsAsciiLetterLower);

    private async Task Execute(bool probe)
    {
        if (pending != null) return;
        if (!TryReadRoute(out var route, out var key, out _, out var error))
        {
            UiText.Set(status, "Text", () => L.T(error));
            return;
        }
        using var cts = new CancellationTokenSource();
        pending = cts;
        testing = probe;
        UiText.Set(test, "Content", () => L.T(testing ? "取消" : "测试连接"));
        UiText.Set(status, "Text", () => L.T(probe ? "正在测试连接…" : "正在保存…"));
        RefreshAvailability();
        try
        {
            if (probe)
            {
                using var recognizer = model.LoadCloudRecognizer(route);
                var result = await recognizer.TestConnectionAsync(cts.Token);
                status.Text = result.Message;
            }
            else
            {
                if (setup && !model.Models.IsVadReady)
                {
                    UiText.Set(status, "Text", () => L.T("正在下载轻量语音检测模型（约 1.8 MB）…"));
                    await model.Models.EnsureVadAsync(ct: cts.Token);
                }
                var selectPreset = route.Backend == AsrBackends.OpenAi && setup;
                var saved = model.TrySaveAsrProvider(route, key, selectOpenAiPreset: selectPreset);
                if (saved)
                {
                    loadedFields = CurrentFields;
                    password.Clear();
                    appId.Clear();
                }
                if (saved && setup) saved = model.TrySetRealtimeChoice(AppSettings.RemoteAsrChoice(backend, backend == AsrBackends.OpenAi ? route.OpenAiSlot : null), initializeTranscription: true);
                UiText.Set(status, "Text", () => L.T(saved ? "已保存" : "设置未保存，请重试"));
            }
        }
        catch (OperationCanceledException) { status.Text = L.T("已取消"); }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            Log.Debug($"asr: provider form failed ({failure.GetType().Name})");
            UiText.Set(status, "Text", () => L.T(probe ? "暂时连不上，请检查网络" : "设置未保存，请重试"));
        }
        finally
        {
            testing = false;
            pending = null;
            UiText.Set(test, "Content", () => L.T("测试连接"));
            RefreshAvailability();
        }
    }

    private static string SelectedTag(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
    private static void Fill(ComboBox box, (string Tag, string Label)[] items, string selected)
    {
        box.ItemsSource = items.Select(item => new ComboBoxItem { Tag = item.Tag, Content = item.Label }).ToArray();
        box.SelectedItem = box.Items.OfType<ComboBoxItem>().FirstOrDefault(i => Equals(i.Tag, selected)) ?? box.Items[0];
    }
}
