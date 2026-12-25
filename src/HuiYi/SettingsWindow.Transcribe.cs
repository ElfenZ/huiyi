using System.Windows;
using System.Windows.Controls;
using HuiYi.Localization;
using HuiYi.Speech;

namespace HuiYi.App;

public partial class SettingsWindow
{
    private AsrModelLibrary asrLibrary = null!;
    private readonly AsrChoicePicker realtimeAsr = new(), transcribeAsr = new();
    private readonly TextBlock realtimeAsrHint = AsrHint(), transcribeAsrHint = AsrHint(), asrError = AsrHint();
    private readonly TextBlock asrMissing = AsrHint();
    private readonly StackPanel refinementPanel = new() { Margin = new(0, 8, 0, 0) };
    private readonly CheckBox refinementOn = new() { FontSize = DesktopType.Label };
    private readonly StackPanel sonioxContinuousPanel = new() { Margin = new(0, 8, 0, 4) };
    private readonly CheckBox sonioxContinuous = new() { FontSize = DesktopType.Label };
    internal AsrChoicePicker RealtimeAsrPicker => realtimeAsr;
    internal AsrChoicePicker TranscribeAsrPicker => transcribeAsr;

    private void InitAsrChoices()
    {
        AsrPreferencesHost.Child = null;
        asrLibrary = new(model, setup: false, AsrLocalPreferences);
        AsrLibraryHost.Child = asrLibrary;
        asrLibrary.Changed += RenderModels;
        AddScene("实时识别", realtimeAsr, realtimeAsrHint, choice => model.TrySetRealtimeChoice(choice));
        UiText.Set(sonioxContinuous, "Content", () => L.T("Soniox 持续识别"));
        sonioxContinuous.Click += (_, _) =>
        {
            model.Settings.SonioxContinuousStream = sonioxContinuous.IsChecked == true;
            model.SaveSettings();
        };
        sonioxContinuousPanel.Children.Add(sonioxContinuous);
        var sonioxHint = AsrHint();
        ShowHint(sonioxHint, () => L.T("实验功能。边说边显示草稿，说完定稿。整场连接，按流时长计费；双声道各开一条连接。下场会议生效。"));
        sonioxContinuousPanel.Children.Add(sonioxHint);
        AsrScenesHost.Children.Add(sonioxContinuousPanel);
        AddScene("转录（导入音视频、会后重转）", transcribeAsr, transcribeAsrHint, model.TrySetTranscribeChoice);
        UiText.Set(refinementOn, "Content", () => L.T("本地识别后用远程 ASR 后台精修"));
        refinementOn.IsChecked = model.Settings.RefineWithRemoteAsr;
        refinementOn.Click += (_, _) =>
        {
            model.Settings.RefineWithRemoteAsr = refinementOn.IsChecked == true;
            model.SaveSettings();
        };
        refinementPanel.Children.Add(refinementOn);
        var refinementHint = AsrHint();
        ShowHint(refinementHint, () => L.T("实时用本机模型时，开会前确认后才会发送语音到上方转录服务进行精修。"));
        refinementPanel.Children.Add(refinementHint);
        AsrScenesHost.Children.Add(refinementPanel);
        AsrScenesHost.Children.Add(asrMissing);
        AsrScenesHost.Children.Add(asrError);

        void AddScene(string title, AsrChoicePicker picker, TextBlock hint, Func<string, bool> save)
        {
            var row = new Grid { Margin = new(0, 4, 0, 0) };
            row.RowDefinitions.Add(new() { Height = GridLength.Auto });
            row.RowDefinitions.Add(new() { Height = GridLength.Auto });
            row.ColumnDefinitions.Add(new());
            row.ColumnDefinitions.Add(new());
            var label = picker.MakeLabel(title);
            var text = new TextBlock { TextWrapping = TextWrapping.Wrap };
            UiText.Set(text, "Text", () => L.T(title));
            label.Content = text;
            label.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(label);
            row.Children.Add(picker);
            void Arrange(double width)
            {
                var narrow = width < 500;
                Grid.SetRow(picker, narrow ? 1 : 0);
                Grid.SetColumn(picker, narrow ? 0 : 1);
                Grid.SetColumnSpan(picker, narrow ? 2 : 1);
                Grid.SetColumnSpan(label, narrow ? 2 : 1);
            }
            Arrange(0);
            row.SizeChanged += (_, e) => Arrange(e.NewSize.Width);
            AsrScenesHost.Children.Add(row);
            AsrScenesHost.Children.Add(hint);
            picker.Picked += choice =>
            {
                var saved = save(choice);
                ShowHint(asrError, saved ? null : () => L.T("设置未保存，请重试"));
                RenderModels();
            };
        }
    }

    internal void PreviewAsrProvider(string? id) => asrLibrary.PreviewProvider(id);

    private void RenderModels()
    {
        realtimeAsr.Refresh(model, model.RealtimeChoice, AsrScene.Realtime, explicitChoice: model.Settings.AsrRealtimeChoice != null);
        transcribeAsr.Refresh(model, model.TranscribeChoice, AsrScene.Transcribe, explicitChoice: model.Settings.AsrTranscribeChoice != null);
        bool ordinaryMissing = realtimeAsr.Choice == null && !AsrModelPolicy.IsRetiredLocalChoice(model.RealtimeChoice)
            || transcribeAsr.Choice == null && !AsrModelPolicy.IsRetiredLocalChoice(model.TranscribeChoice);
        ShowHint(asrMissing, ordinaryMissing ? () => L.T("可在下方模型库下载本机模型或配置远程服务。") : null);
        sonioxContinuousPanel.Visibility = AppSettings.AsrChoiceRemoteBackend(model.RealtimeChoice) == AsrBackends.Soniox
            ? Visibility.Visible : Visibility.Collapsed;
        sonioxContinuous.IsChecked = model.Settings.SonioxContinuousStream;
        refinementPanel.Visibility = AppSettings.AsrChoiceRemoteBackend(model.TranscribeChoice) != null
            ? Visibility.Visible : Visibility.Collapsed;
        RenderScene(realtimeAsrHint, model.RealtimeChoice, AsrScene.Realtime, model.IsListening);
        RenderScene(transcribeAsrHint, model.TranscribeChoice, AsrScene.Transcribe, false);
        AsrLangBox.IsEnabled = AsrThreadsBox.IsEnabled = !model.AsrBusy && !asrLibrary.Busy;
        asrLibrary.Refresh();
        RenderAsrAbout();
    }

    private void RenderScene(TextBlock hint, string choice, AsrScene scene, bool afterMeeting)
    {
        var retired = AsrModelPolicy.IsRetiredLocalChoice(choice) && !model.IsAsrChoiceReady(choice, scene);
        var remote = AppSettings.AsrChoiceRemoteBackend(choice) != null && model.IsAsrChoiceReady(choice, scene);
        ShowHint(hint, retired || remote || afterMeeting ? () => string.Join("\n", new[]
        {
            retired ? model.RetiredAsrHintMessage(choice, scene) : null,
            remote ? L.F("音频会发送到 {0}；导入或重转每次发送前会确认。", AsrChoicePicker.NameOf(model, choice)) : null,
            afterMeeting ? L.T("结束当前会议后生效。") : null,
        }.OfType<string>()) : null);
    }

    private static TextBlock AsrHint() => new() { TextWrapping = TextWrapping.Wrap, FontSize = DesktopType.Detail, Margin = new(0, 4, 0, 0), Visibility = Visibility.Collapsed };

    private static void ShowHint(TextBlock hint, Func<string>? text)
    {
        hint.Visibility = text == null ? Visibility.Collapsed : Visibility.Visible;
        if (text != null) UiText.Set(hint, "Text", text);
    }

    private void RenderAsrAbout() => UiText.Set(AboutText, "Text", () => model.ActiveAsrBackend == AsrBackends.Local
        ? L.T("语音识别与发言人区分都在本机完成。开源组件与许可见安装目录里的 NOTICE。")
        : L.T("云识别已启用，发言人区分仍在本机完成。开源组件与许可见安装目录里的 NOTICE。"));
}
