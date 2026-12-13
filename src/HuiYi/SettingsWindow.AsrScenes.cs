using System.Windows;
using System.Windows.Controls;
using HuiYi.Localization;
using HuiYi.Speech;

namespace HuiYi.App;

public partial class SettingsWindow
{
    private AsrChoicePicker? realtimeAsr;
    private AsrChoicePicker? transcribeAsr;

    private void InitAsrScenes()
    {
        var realtime = realtimeAsr = new AsrChoicePicker();
        var transcribe = transcribeAsr = new AsrChoicePicker();
        AsrScenesHost.Children.Add(realtime.MakeLabel("实时识别模型"));
        AsrScenesHost.Children.Add(realtime);
        AsrScenesHost.Children.Add(transcribe.MakeLabel("转录模型"));
        AsrScenesHost.Children.Add(transcribe);
        realtime.Picked += choice =>
        {
            if (!model.TrySetRealtimeChoice(choice)) model.Say(L.T("设置未保存，请重试"));
            RefreshAsrScenes();
        };
        transcribe.Picked += choice =>
        {
            if (!model.TrySetTranscribeChoice(choice)) model.Say(L.T("设置未保存，请重试"));
            RefreshAsrScenes();
        };

        var library = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
        var provider = new ComboBox { Margin = new Thickness(0, 4, 0, 4) };
        library.Children.Add(provider);
        var routeHost = new ContentControl();
        library.Children.Add(routeHost);
        var delete = UiText.Bind(new Button { Style = (Style)FindResource("GhostBtn"), HorizontalAlignment = HorizontalAlignment.Left },
            ("Content", () => L.T("删除")));
        library.Children.Add(delete);
        var expand = UiText.Bind(new Expander { Content = library, Margin = new Thickness(0, 8, 0, 0) },
            ("Header", () => L.T("配置远程识别服务")));
        AsrScenesHost.Children.Add(expand);
        foreach (var (backend, preset) in AsrBackends.Remote.Where(id => id != AsrBackends.OpenAi).Select(id => (id, (string?)null))
            .Concat(RemoteAsrPresets.All.Where(p => p.Id != RemoteAsrPresets.DeepSeek).Select(p => (AsrBackends.OpenAi, (string?)p.Id))))
            provider.Items.Add(UiText.Bind(new ComboBoxItem { Tag = (backend, preset) },
                ("Content", () => AsrChoicePicker.ProviderName(backend, preset))));
        AsrRouteForm? form = null;
        void OpenProvider()
        {
            if (provider.SelectedItem is not ComboBoxItem { Tag: ValueTuple<string, string?> choice }) return;
            form?.Cancel();
            form = new AsrRouteForm(model, choice.Item2 ?? choice.Item1, false);
            form.Changed += RefreshAsrScenes;
            routeHost.Content = form;
        }
        provider.SelectionChanged += (_, _) => OpenProvider();
        provider.SelectedIndex = 0;
        delete.Click += (_, _) =>
        {
            if (provider.SelectedItem is not ComboBoxItem { Tag: ValueTuple<string, string?> choice } ||
                !model.HasAsrProviderConfiguration(choice.Item1, choice.Item2)) return;
            if (!Dialog.Confirm(this, L.F("删除「{0}」？", AsrChoicePicker.ProviderName(choice.Item1, choice.Item2)),
                L.T("这个远程服务和它的 API key 会一起删除。"), L.T("删除"), danger: true)) return;
            if (form?.IsBusy == true || !model.TryDeleteAsrProvider(choice.Item1, choice.Item2))
                model.Say(L.T("设置未保存，请重试"));
            else OpenProvider();
        };
        Closed += (_, _) => form?.Cancel();
        RefreshAsrScenes();
    }

    private void RefreshAsrScenes()
    {
        if (realtimeAsr == null || transcribeAsr == null) return;
        realtimeAsr.Refresh(model, model.RealtimeChoice, includeExistingRemote: true);
        transcribeAsr.Refresh(model, model.TranscribeChoice, includeExistingRemote: true);
        realtimeAsr.IsEnabled = !model.AsrBusy;
        UpdateLocalRemoteRefineHint();
    }
}
