using HuiYi.Localization;
using HuiYi.Speech;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace HuiYi.App;

/// How a remote model is used live: what is sent (whole sentences or a continuous stream) and, when
/// continuous, who cuts the sentences. The protocol decides what is offered, never the model's name.
/// Live addresses and keys are kept apart from file transcription.
internal sealed class AsrLiveSettings : StackPanel
{
    private readonly AppModel model;
    private readonly string choice, backend;
    internal ComboBox Protocol { get; } = new();
    internal RadioButton Segmented { get; }
    internal RadioButton Continuous { get; }
    internal RadioButton LocalCut { get; }
    internal RadioButton ModelCut { get; }
    internal TextBox Address { get; } = new();
    internal TextBox ModelName { get; } = new();
    internal PasswordBox Key { get; } = new();
    internal Button Save { get; } = new();
    internal TextBlock Status { get; }
    private readonly TextBlock note, destination;
    private readonly StackPanel details = new(), cutting = new();
    private readonly Grid addressRow, modelRow, keyRow;
    private RealtimeAsrProfile stored;
    private bool loading;

    internal static bool Offers(string id) =>
        id == AsrBackends.Soniox || !AsrBackends.Remote.Contains(id);

    internal static string ChoiceOf(string id) => id == AsrBackends.Soniox
        ? AppSettings.RemoteAsrChoice(AsrBackends.Soniox) : AppSettings.RemoteAsrChoice(AsrBackends.OpenAi, id);

    internal static string ModeName(RealtimeAsrMode mode) => L.T(mode switch
    {
        RealtimeAsrMode.ContinuousLocal => "连续发送 · 本地断句",
        RealtimeAsrMode.ContinuousModel => "连续发送 · 模型断句",
        _ => "按句发送",
    });

    internal AsrLiveSettings(AppModel model, string id)
    {
        this.model = model;
        choice = ChoiceOf(id);
        backend = id == AsrBackends.Soniox ? AsrBackends.Soniox : AsrBackends.OpenAi;
        stored = model.Settings.GetRealtimeAsrProfile(choice);
        Margin = new(0, 12, 0, 0);
        var line = new Border { Height = 1, Margin = new(0, 0, 0, 10) };
        line.SetResourceReference(Border.BackgroundProperty, "Line");
        Children.Add(line);
        var title = new TextBlock { FontSize = DesktopType.Label, FontWeight = FontWeights.SemiBold };
        UiText.Set(title, "Text", () => L.T("实时会议转写"));
        Children.Add(title);

        // Soniox speaks one protocol; an OpenAI-compatible service may offer file upload only.
        var protocolRow = Row("接口协议", Protocol);
        protocolRow.Visibility = backend == AsrBackends.Soniox ? Visibility.Collapsed : Visibility.Visible;
        Children.Add(protocolRow);

        Segmented = Option("按句发送（本地切分后逐句识别）", "send" + choice);
        Continuous = Option("连续发送音频", "send" + choice);
        Children.Add(Caption("音频发送方式"));
        Children.Add(Segmented);
        Children.Add(Continuous);
        LocalCut = Option("本地断句（本机决定一句到哪里结束）", "cut" + choice);
        ModelCut = Option("模型断句（由识别服务判断句末）", "cut" + choice);
        cutting.Margin = new(22, 0, 0, 0);
        cutting.Children.Add(Caption("断句"));
        cutting.Children.Add(LocalCut);
        cutting.Children.Add(ModelCut);
        Children.Add(cutting);
        note = Helper();
        Children.Add(note);

        addressRow = Row("实时接口地址", Address);
        modelRow = Row("实时模型", ModelName);
        keyRow = Row("实时 API Key", Key);
        details.Children.Add(addressRow);
        details.Children.Add(modelRow);
        details.Children.Add(keyRow);
        destination = Helper();
        details.Children.Add(destination);
        Children.Add(details);

        Save.Style = (Style)Application.Current.FindResource("Btn");
        Save.HorizontalAlignment = HorizontalAlignment.Left;
        Save.Margin = new(0, 8, 0, 0);
        UiText.Set(Save, "Content", () => L.T("保存实时设置"));
        Save.Click += (_, _) => Apply();
        Children.Add(Save);
        Status = Helper();
        AutomationProperties.SetLiveSetting(Status, AutomationLiveSetting.Polite);
        Children.Add(Status);
        Localize();
        Load(stored);

        Protocol.SelectionChanged += (_, _) => ProtocolChanged();
        foreach (var option in new[] { Segmented, Continuous, LocalCut, ModelCut }) option.Checked += (_, _) => Render();
        Address.TextChanged += (_, _) => Edited();
        ModelName.TextChanged += (_, _) => Edited();
        Key.PasswordChanged += (_, _) => { if (!loading) Status.Text = ""; };
    }

    internal void Localize()
    {
        var selected = SelectedProtocol;
        loading = true;
        Protocol.ItemsSource = new[]
        {
            new ComboBoxItem { Tag = RealtimeAsrProtocol.FileOrLocal, Content = L.T("文件转写接口（只能按句发送）") },
            new ComboBoxItem { Tag = RealtimeAsrProtocol.OpenAiRealtime, Content = L.T("OpenAI Realtime 兼容（连续发送）") },
        };
        Protocol.SelectedItem = Protocol.Items.Cast<ComboBoxItem>().FirstOrDefault(i => Equals(i.Tag, selected)) ?? Protocol.Items[0];
        loading = false;
    }

    private RealtimeAsrProtocol SelectedProtocol => backend == AsrBackends.Soniox ? RealtimeAsrProtocol.Soniox
        : (Protocol.SelectedItem as ComboBoxItem)?.Tag is RealtimeAsrProtocol p ? p : stored?.Protocol ?? RealtimeAsrProtocol.FileOrLocal;

    private void Load(RealtimeAsrProfile profile)
    {
        loading = true;
        Protocol.SelectedItem = Protocol.Items.Cast<ComboBoxItem>().FirstOrDefault(i => Equals(i.Tag, profile.Protocol)) ?? Protocol.Items[0];
        Address.Text = profile.Address;
        ModelName.Text = profile.Model;
        Key.Clear();
        Select(profile.Mode);
        loading = false;
        Render();
    }

    private void Select(RealtimeAsrMode mode)
    {
        Segmented.IsChecked = mode == RealtimeAsrMode.LocalSegmentation;
        Continuous.IsChecked = mode != RealtimeAsrMode.LocalSegmentation;
        LocalCut.IsChecked = mode != RealtimeAsrMode.ContinuousModel;
        ModelCut.IsChecked = mode == RealtimeAsrMode.ContinuousModel;
    }

    private void ProtocolChanged()
    {
        if (loading) return;
        var protocol = SelectedProtocol;
        loading = true;
        if (protocol == RealtimeAsrProtocol.OpenAiRealtime && Address.Text.Trim().Length == 0)
        {
            // Offer the file route's model name; the live address and key are always entered separately.
            Address.Text = RealtimeAsrProfile.OpenAiDefaultAddress;
            if (ModelName.Text.Length == 0)
                ModelName.Text = AppModel.DescribeCloudAsrRoute(model.Settings, AsrBackends.OpenAi, AppSettings.AsrChoiceOpenAiPreset(choice)).Model;
        }
        loading = false;
        Edited(force: true);
    }

    /// A different address or model keeps its own saved way of sending, not the previous one's.
    private void Edited(bool force = false)
    {
        if (loading) return;
        Status.Text = "";
        var draft = Draft(null);
        var mode = model.Settings.GetRealtimeAsrMode(choice, draft);
        loading = true;
        if (force || !draft.SupportedModes.Contains(CurrentMode)) Select(draft.SupportedModes.Contains(mode) ? mode : draft.SupportedModes[0]);
        else if (draft.Address != stored.Address || draft.Model != stored.Model) Select(mode);
        loading = false;
        Render();
    }

    private RealtimeAsrMode CurrentMode => Segmented.IsChecked == true ? RealtimeAsrMode.LocalSegmentation
        : ModelCut.IsChecked == true ? RealtimeAsrMode.ContinuousModel : RealtimeAsrMode.ContinuousLocal;

    /// Edits the saved profile rather than building a new one, so verified key bindings stay attached.
    private RealtimeAsrProfile Draft(AppSettings.AsrCredentialBinding? credential)
    {
        var protocol = SelectedProtocol;
        var draft = stored with
        {
            Protocol = protocol,
            Address = protocol == RealtimeAsrProtocol.FileOrLocal ? "" : Address.Text.Trim(),
            Model = protocol == RealtimeAsrProtocol.FileOrLocal ? "" : ModelName.Text.Trim(),
            Mode = protocol == RealtimeAsrProtocol.FileOrLocal ? RealtimeAsrMode.LocalSegmentation : CurrentMode,
        };
        // A key saved for one destination is never carried to another.
        if (credential != null) return draft with { Credential = credential };
        return draft.Credential != null && draft.Credential.Destination != draft.Destination ? draft with { Credential = null } : draft;
    }

    private void Render()
    {
        if (loading) return;
        var protocol = SelectedProtocol;
        var live = protocol != RealtimeAsrProtocol.FileOrLocal;
        var draft = Draft(null);
        var modes = draft.SupportedModes;
        Segmented.IsEnabled = modes.Contains(RealtimeAsrMode.LocalSegmentation);
        Continuous.IsEnabled = modes.Any(m => m != RealtimeAsrMode.LocalSegmentation);
        LocalCut.IsEnabled = modes.Contains(RealtimeAsrMode.ContinuousLocal);
        ModelCut.IsEnabled = modes.Contains(RealtimeAsrMode.ContinuousModel);
        if (!Segmented.IsEnabled && Segmented.IsChecked == true) Continuous.IsChecked = true;
        cutting.Visibility = Continuous.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        details.Visibility = live ? Visibility.Visible : Visibility.Collapsed;
        var mode = CurrentMode;
        UiText.Set(note, "Text", () => !live ? L.T("每句说完后整句识别。此接口不能连续发送。")
            : mode != RealtimeAsrMode.LocalSegmentation
                ? L.T("会议期间持续发送所选声源的音频（含静音），服务商可能按连接时长计费。")
                : L.T("本机切好一句再发送；使用云端模型时，音频仍会发送到下面的地址。"));
        var target = draft.Destination;
        var bound = draft.Credential != null;
        UiText.Set(destination, "Text", () => !live ? ""
            : target == null ? L.T("请填写 wss:// 地址（仅本机可用 ws://）。")
            : bound ? L.F("发送到 {0}。密钥已保存，留空保持不变。", target) : L.F("发送到 {0}。这个地址需要单独填写密钥。", target));
        Save.IsEnabled = !live || target != null && ModelName.Text.Trim().Length > 0 && (bound || Key.Password.Trim().Length > 0);
        Key.PasswordChanged -= KeyChanged;
        Key.PasswordChanged += KeyChanged;
    }

    private void KeyChanged(object sender, RoutedEventArgs e) => Save.IsEnabled = SelectedProtocol == RealtimeAsrProtocol.FileOrLocal
        || Draft(null) is { Destination: not null } draft && ModelName.Text.Trim().Length > 0 && (draft.Credential != null || Key.Password.Trim().Length > 0);

    internal bool Apply()
    {
        var typed = Key.Password.Trim();
        AppSettings.AsrCredentialBinding? binding = null;
        if (typed.Length > 0 && SelectedProtocol != RealtimeAsrProtocol.FileOrLocal)
        {
            binding = Draft(null).CreateCredentialBinding();
            if (binding == null || !AIKey.Save(binding.KeyId, typed)) return Failed(null);
        }
        var saved = model.TrySetRealtimeAsrProfile(choice, Draft(binding));
        if (!saved) return Failed(binding);
        stored = model.Settings.GetRealtimeAsrProfile(choice);
        Load(stored);
        var meeting = model.IsListening;
        UiText.Set(Status, "Text", () => L.T(meeting ? "已保存，下一场会议生效。" : "已保存"));
        return true;

        bool Failed(AppSettings.AsrCredentialBinding? orphan)
        {
            if (orphan != null) AIKey.Remove(orphan.KeyId);
            UiText.Set(Status, "Text", () => L.T("设置未保存，请重试"));
            return false;
        }
    }

    private static RadioButton Option(string key, string group)
    {
        var option = new RadioButton { GroupName = group, Margin = new(0, 4, 0, 0), FontSize = DesktopType.Label };
        option.SetResourceReference(Control.ForegroundProperty, "Ink");
        var text = new TextBlock { TextWrapping = TextWrapping.Wrap };
        UiText.Set(text, "Text", () => L.T(key));
        option.Content = text;
        AutomationProperties.SetName(option, L.T(key));
        return option;
    }

    private static TextBlock Caption(string key)
    {
        var text = new TextBlock { FontSize = DesktopType.Detail, Margin = new(0, 8, 0, 0) };
        text.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        UiText.Set(text, "Text", () => L.T(key));
        return text;
    }

    private static TextBlock Helper() => new()
    {
        Style = (Style)Application.Current.FindResource("DesktopHelper"), TextWrapping = TextWrapping.Wrap, Margin = new(0, 6, 0, 0),
    };

    private static Grid Row(string key, Control editor)
    {
        var grid = new Grid { Margin = new(0, 6, 0, 0) };
        grid.ColumnDefinitions.Add(new() { Width = new(2, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new() { Width = new(3, GridUnitType.Star) });
        var text = new TextBlock { TextWrapping = TextWrapping.Wrap };
        UiText.Set(text, "Text", () => L.T(key));
        grid.Children.Add(new Label { FontSize = DesktopType.Label, Target = editor, Content = text,
            VerticalAlignment = VerticalAlignment.Center, Padding = new(0, 0, 6, 0) });
        AutomationProperties.SetName(editor, L.T(key));
        Grid.SetColumn(editor, 1);
        grid.Children.Add(editor);
        return grid;
    }
}
