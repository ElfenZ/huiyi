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
    private readonly PasswordBox cloudAsrKey = new() { Width = 290 };
    private readonly TextBlock cloudAsrKeyStatus = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock sonioxGlossaryHelp = new() { TextWrapping = TextWrapping.Wrap };
    private DockPanel? cloudAsrAddressRow;
    private bool applyingAsr;

    private void InitCloudAsr()
    {
        foreach (var url in new[] { "https://api.openai.com/v1", "https://api.groq.com/openai/v1", "https://api.siliconflow.cn/v1" })
            cloudAsrAddress.Items.Add(url);
        AddAsrHelp(CloudAsrFields, "云识别会把音频发送到所选服务商。会议、导入文件和同声传译均适用。字幕只在一句结束后显示。");
        AddAsrHelp(CloudAsrFields, "使用词库时，Soniox 也会收到适用于当前会议的词条。", sonioxGlossaryHelp);
        cloudAsrAddressRow = AddAsrField("接口地址", cloudAsrAddress);
        AddAsrField("模型", cloudAsrModel);
        AddAsrField("识别语言", cloudAsrLanguage);
        AddAsrHelp(CloudAsrFields, "可留空自动检测，或填语言代码，例如 zh、en。");
        AddAsrField("API Key", cloudAsrKey);
        cloudAsrKeyStatus.Style = (Style)FindResource("Helper");
        CloudAsrFields.Children.Add(cloudAsrKeyStatus);
        FillAsrBackends(model.ActiveAsrBackend);
        LoadCloudAsrFields();
    }

    private void FillAsrBackends(string selected) => Fill(AsrBackendBox,
        new[] { AsrBackends.Local, AsrBackends.Soniox, AsrBackends.OpenAi }
            .Select(id => (id, AppModel.AsrBackendName(id))).ToArray(), selected);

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
        var s = model.Settings;
        cloudAsrKey.Clear();
        CloudAsrFields.Visibility = local ? Visibility.Collapsed : Visibility.Visible;
        LocalAsrFields.Visibility = local ? Visibility.Visible : Visibility.Collapsed;
        CloudAsrApply.Visibility = !local || model.ActiveAsrBackend != backend ? Visibility.Visible : Visibility.Collapsed;
        if (local || cloudAsrAddressRow == null) return;
        cloudAsrAddressRow.Visibility = soniox ? Visibility.Collapsed : Visibility.Visible;
        sonioxGlossaryHelp.Visibility = soniox ? Visibility.Visible : Visibility.Collapsed;
        cloudAsrAddress.Text = s.OpenAiAsrBaseUrl;
        cloudAsrModel.Text = soniox ? s.SonioxAsrModel : s.OpenAiAsrModel;
        var language = soniox ? s.SonioxAsrLanguage : s.OpenAiAsrLanguage;
        cloudAsrLanguage.Text = language == "auto" ? "" : language;
        var saved = AIKey.Read(soniox ? SonioxRecognizer.KeyId : OpenAiSpeechRecognizer.KeyId) != null;
        cloudAsrKeyStatus.Visibility = saved ? Visibility.Visible : Visibility.Collapsed;
        UiText.Set(cloudAsrKeyStatus, "Text", () => L.T("API Key 已加密保存，留空则保持不变"));
    }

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
        var soniox = backend == AsrBackends.Soniox;
        if (backend != AsrBackends.Local)
        {
            var name = cloudAsrModel.Text.Trim();
            if (name.Length == 0) { model.Say(L.T("请填写云识别的模型名称。")); return; }
            var language = cloudAsrLanguage.Text.Trim().ToLowerInvariant();
            if (language.Length > 0 && language != "auto" && (language.Length is < 2 or > 3 || !language.All(char.IsAsciiLetterLower)))
            {
                model.Say(L.T("可留空自动检测，或填语言代码，例如 zh、en。"));
                return;
            }
            var address = "";
            if (!soniox && !OpenAiSpeechRecognizer.TryBaseUrl(cloudAsrAddress.Text, out address))
            {
                model.Say(L.T("请输入有效的接口地址。"));
                return;
            }
            var service = soniox ? SonioxRecognizer.KeyId : OpenAiSpeechRecognizer.KeyId;
            var key = cloudAsrKey.Password.Trim();
            if (key.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))
                || (key.Length == 0 && (AIKey.Read(service) == null || !soniox && address != s.OpenAiAsrBaseUrl)))
            {
                model.Say(L.T("请填写此服务商的 API Key。"));
                return;
            }
            if (key.Length > 0 && !AIKey.Save(service, key))
            {
                model.Say(L.T("密钥保存失败，请重试"));
                return;
            }
            if (soniox)
            {
                s.SonioxAsrModel = name;
                s.SonioxAsrLanguage = language.Length == 0 ? "auto" : language;
            }
            else
            {
                s.OpenAiAsrBaseUrl = address;
                s.OpenAiAsrModel = name;
                s.OpenAiAsrLanguage = language.Length == 0 ? "auto" : language;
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
