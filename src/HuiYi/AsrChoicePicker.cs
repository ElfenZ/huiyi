using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using HuiYi.Localization;
using HuiYi.Speech;

namespace HuiYi.App;

internal sealed class AsrChoicePicker : ComboBox
{
    public static readonly DependencyProperty EmptySelectionTextProperty = DependencyProperty.RegisterAttached(
        "EmptySelectionText", typeof(string), typeof(AsrChoicePicker), new PropertyMetadata(null));
    public static string? GetEmptySelectionText(DependencyObject target) => (string?)target.GetValue(EmptySelectionTextProperty);
    public static readonly DependencyProperty CompactSelectionProperty = DependencyProperty.RegisterAttached(
        nameof(CompactSelection), typeof(bool), typeof(AsrChoicePicker), new PropertyMetadata(false));
    public static bool GetCompactSelection(DependencyObject target) => (bool)target.GetValue(CompactSelectionProperty);
    internal bool CompactSelection
    {
        get => (bool)GetValue(CompactSelectionProperty);
        set => SetValue(CompactSelectionProperty, value);
    }

    internal const string ModelLibraryHint = "请在设置的模型库下载本机模型或配置远程服务。";

    private sealed record Option(string Choice, string Name, string Group);
    private Option[] options = [];
    private bool updating;
    internal string? Choice => SelectedValue as string;
    internal event Action<string>? Picked;

    internal AsrChoicePicker()
    {
        Style = (Style)Application.Current.FindResource("DesktopPhraseComboBox");
        MinWidth = 0;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        MaxDropDownHeight = 360;
        SelectedValuePath = nameof(Option.Choice);
        TextSearch.SetTextPath(this, nameof(Option.Name));
        ItemTemplate = (DataTemplate)Application.Current.FindResource("AsrChoiceText");
        GroupStyle.Add(new GroupStyle { HeaderTemplate = (DataTemplate)Application.Current.FindResource("AsrChoiceGroup") });
        SetBinding(ToolTipProperty, new Binding("SelectedItem.Name") { Source = this });
        SelectionChanged += (_, _) => { if (!updating && Choice is { } choice) Picked?.Invoke(choice); };
    }

    internal void SetAccessibleName(string key) =>
        SetBinding(AutomationProperties.NameProperty, new Binding(nameof(UiText.Value)) { Source = new UiText(() => L.T(key)) });

    internal Label MakeLabel(string key)
    {
        SetAccessibleName(key);
        return UiText.Bind(new Label { Target = this, Padding = new(0, 0, 0, 4), FontSize = DesktopType.Label },
            ("Content", () => L.T(key)));
    }

    /// Refreshes the ready models; the old single-service configuration is only offered for file import.
    /// Realtime hides the retired local 1.7B even when installed; file scenes show it only when installed.
    internal void Refresh(AppModel model, string desired, AsrScene scene, bool explicitChoice = true, bool includeLegacy = false)
    {
        var next = AsrModelPolicy.CandidateChoices(scene, model.Models.IsAsrReady, includeLegacy)
            .Where(choice => model.IsAsrChoiceReady(choice, scene))
            .Select(choice => new Option(choice, ModelNameOf(model, choice, scene),
                L.T(AppSettings.AsrChoiceLocalModel(choice) != null ? "本机" : "远程")))
            .ToArray();
        updating = true;
        try
        {
            if (!next.SequenceEqual(options))
            {
                options = next;
                var view = new ListCollectionView(options);
                view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(Option.Group)));
                ItemsSource = view;
            }
            if (options.Any(item => item.Choice == desired)) SelectedValue = desired;
            else SelectedIndex = -1;

            // This is presentation only: never insert an unavailable choice into the list.
            var knownChoice = desired == AppModel.LegacyImportAsrChoice || AppSettings.AsrChoiceLocalModel(desired) != null ||
                AppSettings.AsrChoiceRemoteBackend(desired) != null;
            var text = new UiText(() => knownChoice && (explicitChoice || options.Length != 0)
                ? L.F("{0}（未就绪）", NameOf(model, desired)) : L.T("尚无可用模型"));
            SetBinding(EmptySelectionTextProperty, new Binding(nameof(UiText.Value)) { Source = text });

        }
        finally { updating = false; }
    }

    /// Returns the localized name of a local model or remote service.
    internal static string NameOf(AppModel model, string choice)
    {
        if (choice == AppModel.LegacyImportAsrChoice) return L.T(RemoteAsrPresets.Find(model.Settings.RemoteAsr.Provider).NameKey);
        if (AppSettings.AsrChoiceLocalModel(choice) is { } local) return L.T(AsrModels.InfoOf(local).NameKey);
        return AppSettings.AsrChoiceRemoteBackend(choice) is { } backend
            ? ProviderName(backend, AppSettings.AsrChoiceOpenAiPreset(choice)) : choice;
    }

    internal static string ModelNameOf(AppModel model, string choice, AsrScene scene = AsrScene.Realtime)
    {
        var backend = AppSettings.AsrChoiceRemoteBackend(choice);
        if (scene == AsrScene.Transcribe && backend == AsrBackends.Soniox)
            return $"{AppModel.AsrBackendName(backend)} · {SonioxAsyncClient.Model}";
        if (scene == AsrScene.Realtime && model.LiveProfile(choice) is { Model.Length: > 0 } live)
        {
            var provider = ProviderName(backend!, AppSettings.AsrChoiceOpenAiPreset(choice));
            return $"{provider} · {live.Model}";
        }
        return backend == null ? NameOf(model, choice)
            : RouteName(AppModel.DescribeCloudAsrRoute(model.Settings, backend, AppSettings.AsrChoiceOpenAiPreset(choice)));
    }

    internal static string RouteName(AppModel.CloudAsrRoute route)
    {
        var provider = ProviderName(route.Backend, route.OpenAiSlot);
        return provider == route.ModelLabel || string.IsNullOrWhiteSpace(route.ModelLabel) ? provider : $"{provider} · {route.ModelLabel}";
    }

    internal static string ProviderName(string backend, string? preset) => backend == AsrBackends.OpenAi
        ? L.T(RemoteAsrPresets.Find(preset ?? RemoteAsrPresets.Custom).NameKey)
        : AppModel.AsrBackendName(backend);
}
