using HuiYi.Localization;
using HuiYi.Speech;
using System.Windows;
using System.Windows.Controls;

namespace HuiYi.App;

public partial class SettingsWindow
{
    private readonly TextBox cloudAsrModel = new() { Width = 290 };
    private readonly TextBox cloudAsrLanguage = new() { Width = 290 };
    private readonly ComboBox cloudAsrAddress = new() { Width = 290, IsEditable = true };
    private readonly ComboBox dashScopeRegion = new() { Width = 290 };
    private readonly TextBox dashScopeWorkspace = new() { Width = 290, MaxLength = 63 };
    private readonly PasswordBox cloudAsrKey = new() { Width = 290 };
    private readonly TextBlock cloudAsrKeyStatus = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock sonioxGlossaryHelp = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock elevenLabsGlossaryHelp = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock providerGlossaryHelp = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock volcKeyHelp = new() { TextWrapping = TextWrapping.Wrap };
    private DockPanel? cloudAsrAddressRow;
    private DockPanel? cloudAsrModelRow;
    private DockPanel? dashScopeRegionRow;
    private DockPanel? dashScopeWorkspaceRow;
    private bool applyingAsr;

    private void InitCloudAsr()
    {
        foreach (var url in new[] { "https://api.openai.com/v1", "https://api.groq.com/openai/v1", "https://api.siliconflow.cn/v1" })
            cloudAsrAddress.Items.Add(url);
        AddAsrHelp(CloudAsrFields, "云识别会把音频发送到所选服务商。会议、导入文件和同声传译均适用。字幕只在一句结束后显示。");
        AddAsrHelp(CloudAsrFields, "使用词库时，Soniox 也会收到适用于当前会议的词条。", sonioxGlossaryHelp);
        AddAsrHelp(CloudAsrFields, "开启词库时，ElevenLabs 会收到当前会议的相关词条，并加收 20% 的识别费用。", elevenLabsGlossaryHelp);
        AddAsrHelp(CloudAsrFields, "开启词库时，服务商也会收到当前会议的相关词条。", providerGlossaryHelp);
        cloudAsrAddressRow = AddAsrField("接口地址", cloudAsrAddress);
        cloudAsrModelRow = AddAsrField("模型", cloudAsrModel);
        dashScopeRegionRow = AddAsrField("地域", dashScopeRegion);
        dashScopeWorkspaceRow = AddAsrField("业务空间 ID", dashScopeWorkspace);
        FillDashScopeRegions(DashScopeSpeechRecognizer.Beijing);
        AddAsrField("识别语言", cloudAsrLanguage);
        AddAsrHelp(CloudAsrFields, "可留空自动检测，或填语言代码，例如 zh、en。");
        AddAsrField("API Key", cloudAsrKey);
        AddAsrHelp(CloudAsrFields, "新版填写 API Key；旧版填写 APP ID:Access Token（英文冒号）。", volcKeyHelp);
        cloudAsrKeyStatus.Style = (Style)FindResource("Helper");
        CloudAsrFields.Children.Add(cloudAsrKeyStatus);
        FillAsrBackends(model.ActiveAsrBackend);
        LoadCloudAsrFields();
    }

    private void FillAsrBackends(string selected)
    {
        if (TagOf(dashScopeRegion) is { Length: > 0 } region) FillDashScopeRegions(region);
        Fill(AsrBackendBox, new[] { AsrBackends.Local, AsrBackends.Soniox, AsrBackends.OpenAi, AsrBackends.ElevenLabs,
            AsrBackends.Volc, AsrBackends.DashScope }.Select(id => (id, AppModel.AsrBackendName(id))).ToArray(), selected);
    }

    private void FillDashScopeRegions(string selected) => Fill(dashScopeRegion,
        [(DashScopeSpeechRecognizer.Beijing, L.T("北京")), (DashScopeSpeechRecognizer.Singapore, L.T("新加坡"))], selected);

    private DockPanel AddAsrField(string key, Control field)
    {
        var row = new DockPanel { Style = (Style)FindResource("Row"), Margin = new Thickness(0, 3, 0, 3) };
        DockPanel.SetDock(field, Dock.Right);
        row.Children.Add(field);
        var label = new Label { Target = field, VerticalAlignment = VerticalAlignment.Center, Padding = new(0, 0, 8, 0) };
        UiText.Set(label, "Content", () => L.T(key));
        row.Children.Add(label);
        CloudAsrFields.Children.Add(row);
        return row;
    }

    private void AddAsrHelp(Panel host, string key, TextBlock? text = null)
    {
        text ??= new TextBlock { TextWrapping = TextWrapping.Wrap };
        text.Style = (Style)FindResource("Helper");
        UiText.Set(text, "Text", () => L.T(key));
        host.Children.Add(text);
    }

    private void CloudAsr_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!loading && !applyingAsr) LoadCloudAsrFields();
    }

    private void LoadCloudAsrFields()
    {
        var backend = TagOf(AsrBackendBox);
        var local = backend == AsrBackends.Local;
        var soniox = backend == AsrBackends.Soniox;
        var elevenLabs = backend == AsrBackends.ElevenLabs;
        var volc = backend == AsrBackends.Volc;
        var dashScope = backend == AsrBackends.DashScope;
        var s = model.Settings;
        cloudAsrKey.Clear();
        CloudAsrFields.Visibility = local ? Visibility.Collapsed : Visibility.Visible;
        LocalAsrFields.Visibility = local ? Visibility.Visible : Visibility.Collapsed;
        CloudAsrApply.Visibility = !local || model.ActiveAsrBackend != backend ? Visibility.Visible : Visibility.Collapsed;
        if (local || cloudAsrAddressRow == null || cloudAsrModelRow == null || dashScopeRegionRow == null || dashScopeWorkspaceRow == null) return;
        cloudAsrModelRow.Visibility = volc || dashScope ? Visibility.Collapsed : Visibility.Visible;
        volcKeyHelp.Visibility = volc ? Visibility.Visible : Visibility.Collapsed;
        providerGlossaryHelp.Visibility = volc || dashScope ? Visibility.Visible : Visibility.Collapsed;
        dashScopeRegionRow.Visibility = dashScopeWorkspaceRow.Visibility = dashScope ? Visibility.Visible : Visibility.Collapsed;
        if (dashScope)
        {
            FillDashScopeRegions(s.DashScopeAsrRegion);
            dashScopeWorkspace.Text = s.DashScopeAsrWorkspace;
        }
        cloudAsrAddressRow.Visibility = backend == AsrBackends.OpenAi ? Visibility.Visible : Visibility.Collapsed;
        sonioxGlossaryHelp.Visibility = soniox ? Visibility.Visible : Visibility.Collapsed;
        elevenLabsGlossaryHelp.Visibility = elevenLabs ? Visibility.Visible : Visibility.Collapsed;
        cloudAsrAddress.Text = s.OpenAiAsrBaseUrl;
        var (name, language) = backend switch
        {
            AsrBackends.Soniox => (s.SonioxAsrModel, s.SonioxAsrLanguage),
            AsrBackends.ElevenLabs => (s.ElevenLabsAsrModel, s.ElevenLabsAsrLanguage),
            AsrBackends.Volc => ("", s.VolcAsrLanguage),
            AsrBackends.DashScope => ("", s.DashScopeAsrLanguage),
            _ => (s.OpenAiAsrModel, s.OpenAiAsrLanguage),
        };
        cloudAsrModel.Text = name;
        cloudAsrLanguage.Text = language == "auto" ? "" : language;
        var saved = AIKey.Read(CloudAsrKeyId(backend)) != null;
        cloudAsrKeyStatus.Visibility = saved ? Visibility.Visible : Visibility.Collapsed;
        UiText.Set(cloudAsrKeyStatus, "Text", () => L.T("API Key 已加密保存，留空则保持不变"));
    }

    private static string CloudAsrKeyId(string backend) => backend switch
    {
        AsrBackends.Soniox => SonioxRecognizer.KeyId,
        AsrBackends.ElevenLabs => ElevenLabsRecognizer.KeyId,
        AsrBackends.Volc => VolcSpeechRecognizer.KeyId,
        AsrBackends.DashScope => DashScopeSpeechRecognizer.KeyId,
        _ => OpenAiSpeechRecognizer.KeyId,
    };

    private void RenderCloudAsrControls()
    {
        var available = !applyingAsr && !model.AsrBusy && downloadingModel == null;
        AsrBackendBox.IsEnabled = CloudAsrApply.IsEnabled = CloudAsrFields.IsEnabled = available;
        LocalAsrFields.IsEnabled = !applyingAsr && model.ActiveAsrBackend == AsrBackends.Local;
    }

    private void RenderAsrAbout() => UiText.Set(AboutText, "Text", () => model.ActiveAsrBackend == AsrBackends.Local
        ? L.T("语音识别与发言人区分都在本机完成。开源组件与许可见安装目录里的 NOTICE。")
        : L.T("云识别已启用，发言人区分仍在本机完成。开源组件与许可见安装目录里的 NOTICE。"));

    private async void ApplyCloudAsr_Click(object sender, RoutedEventArgs e)
    {
        if (applyingAsr || model.AsrBusy) return;
        var backend = TagOf(AsrBackendBox);
        var s = model.Settings;
        var compatible = backend == AsrBackends.OpenAi;
        var volc = backend == AsrBackends.Volc;
        var dashScope = backend == AsrBackends.DashScope;
        if (backend != AsrBackends.Local)
        {
            var name = cloudAsrModel.Text.Trim();
            if (!volc && !dashScope && name.Length == 0) { model.Say(L.T("请填写云识别的模型名称。")); return; }
            var language = cloudAsrLanguage.Text.Trim().ToLowerInvariant();
            if (language.Length > 0 && language != "auto" && (language.Length is < 2 or > 3 || !language.All(char.IsAsciiLetterLower)))
            {
                model.Say(L.T("可留空自动检测，或填语言代码，例如 zh、en。"));
                return;
            }
            if (volc && !VolcSpeechRecognizer.SupportsLanguage(language))
            {
                model.Say(L.T("火山引擎不支持此语言代码。"));
                return;
            }
            var address = "";
            if (compatible && !OpenAiSpeechRecognizer.TryBaseUrl(cloudAsrAddress.Text, out address))
            {
                model.Say(L.T("请输入有效的接口地址。"));
                return;
            }
            var region = TagOf(dashScopeRegion);
            var workspace = dashScopeWorkspace.Text.Trim();
            if (dashScope && !DashScopeSpeechRecognizer.ValidWorkspace(workspace))
            {
                model.Say(L.T("请填写有效的百炼业务空间 ID。"));
                return;
            }
            var destinationChanged = compatible && address != s.OpenAiAsrBaseUrl
                || dashScope && (workspace != s.DashScopeAsrWorkspace || region != s.DashScopeAsrRegion);
            var service = CloudAsrKeyId(backend);
            var key = cloudAsrKey.Password.Trim();
            if (key.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))
                || (key.Length == 0 && (AIKey.Read(service) == null || destinationChanged)))
            {
                model.Say(L.T("请填写此服务商的 API Key。"));
                return;
            }
            if (volc && key.Length > 0 && !VolcSpeechRecognizer.ValidCredential(key))
            {
                model.Say(L.T("新版填写 API Key；旧版填写 APP ID:Access Token（英文冒号）。"));
                return;
            }
            if (key.Length > 0 && !AIKey.Save(service, key))
            {
                model.Say(L.T("密钥保存失败，请重试"));
                return;
            }
            language = language.Length == 0 ? "auto" : language;
            switch (backend)
            {
                case AsrBackends.Soniox:
                    s.SonioxAsrModel = name;
                    s.SonioxAsrLanguage = language;
                    break;
                case AsrBackends.ElevenLabs:
                    s.ElevenLabsAsrModel = name;
                    s.ElevenLabsAsrLanguage = language;
                    break;
                case AsrBackends.Volc:
                    s.VolcAsrLanguage = language;
                    break;
                case AsrBackends.DashScope:
                    s.DashScopeAsrWorkspace = workspace;
                    s.DashScopeAsrRegion = region;
                    s.DashScopeAsrLanguage = language;
                    break;
                default:
                    s.OpenAiAsrBaseUrl = address;
                    s.OpenAiAsrModel = name;
                    s.OpenAiAsrLanguage = language;
                    break;
            }
        }
        s.AsrBackend = backend;
        s.Save();
        applyingAsr = true;
        RenderCloudAsrControls();
        try { await model.ReloadAsr(); }
        finally
        {
            applyingAsr = false;
            LocalAsrFields.IsEnabled = true;
            LoadCloudAsrFields();
            RenderModels();
        }
    }
}
