using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using HuiYi.Localization;
using HuiYi.Speech;

namespace HuiYi.App;

internal sealed partial class AsrModelLibrary
{
    private readonly ComboBox addRemote = new() { SelectedValuePath = "Tag", MinWidth = 0 };
    private readonly Decorator newRemoteEditor = new();
    private readonly StackPanel remoteList = new();
    private readonly Dictionary<string, Border> configuredRows = new();
    private readonly Dictionary<string, (AsrRouteForm Form, Border Editor)> remoteForms = new();
    private readonly Dictionary<string, AsrLiveSettings> liveForms = new();
    internal AsrLiveSettings? LiveSettingsFor(string id) => liveForms.GetValueOrDefault(id);
    private readonly Dictionary<string, ComboBoxItem> addOptions = new();
    private string? editingProvider;
    private Decorator? editorHost;
    private (string Id, string Summary, bool Ready)[] shownProviders = [];
    private TextBlock remoteEmpty = null!;
    private bool updatingRemote;
    internal ComboBox AddRemotePicker => addRemote;

    private void BuildRemoteSettings(string[] ids)
    {
        addRemote.Style = (Style)Application.Current.FindResource("DesktopPhraseComboBox");
        addRemote.Margin = new(0, 0, 0, 6);
        addRemote.SetBinding(AutomationProperties.NameProperty,
            new Binding(nameof(UiText.Value)) { Source = new UiText(() => L.T("添加远程服务")) });
        addOptions.Add("", UiText.Bind(new ComboBoxItem { Tag = "" }, ("Content", () => L.T("添加远程服务"))));
        foreach (var id in ids)
        {
            var provider = id;
            addOptions.Add(provider, UiText.Bind(new ComboBoxItem { Tag = provider }, ("Content", () => RemoteName(provider))));
        }
        addRemote.SelectionChanged += (_, _) =>
        {
            if (!updatingRemote && addRemote.SelectedValue is string { Length: > 0 } id) OpenRemoteEditor(id);
        };
        remote.Children.Add(addRemote);
        remote.Children.Add(newRemoteEditor);
        remote.Children.Add(Section("已配置"));
        remoteEmpty = Text("尚未配置远程服务。", DesktopType.Detail);
        remoteEmpty.Margin = new(0, 0, 0, 6);
        remote.Children.Add(remoteEmpty);
        remote.Children.Add(remoteList);
    }

    private static string BackendFor(string id) => AsrBackends.Remote.Contains(id) ? id : AsrBackends.OpenAi;
    private static string RemoteName(string id) => AsrChoicePicker.ProviderName(BackendFor(id), id);

    private void OpenRemoteEditor(string? id)
    {
        if (editingProvider != id)
        {
            if (ExpandedForm?.IsBusy == true || (ExpandedForm?.IsEdited == true && !Confirm(L.T("放弃未保存的远程服务修改？"))))
            {
                RefreshRemoteSettings();
                return;
            }
            if (editorHost != null) editorHost.Child = null;
            editorHost = null;
            var previous = editingProvider;
            editingProvider = null;
            if (previous != null) remoteForms[previous].Form.ResetDraft();
            editingProvider = id;
            if (id != null && !remoteForms.ContainsKey(id))
            {
                var form = new AsrRouteForm(model, id, setup: false);
                var header = new DockPanel { Margin = new(0, 0, 0, 5) };
                var close = Action("关闭", "GhostBtn");
                close.Click += (_, _) => OpenRemoteEditor(null);
                DockPanel.SetDock(close, Dock.Right);
                header.Children.Add(close);
                header.Children.Add(UiText.Bind(TextBlockForName(), ("Text", () => RemoteName(id))));
                var panel = new StackPanel();
                panel.Children.Add(header);
                panel.Children.Add(form);
                if (AsrLiveSettings.Offers(id))
                {
                    var live = new AsrLiveSettings(model, id);
                    panel.Children.Add(live);
                    liveForms[id] = live;
                }
                if (BackendFor(id) == AsrBackends.OpenAi)
                {
                    var select = Action("设为兼容接口预设", "GhostBtn");
                    select.Margin = new(0, 6, 0, 0);
                    void RefreshPresetAction() => select.Visibility = model.IsAsrProviderReady(AsrBackends.OpenAi, id)
                        && id != model.Settings.SelectedOpenAiPreset() ? Visibility.Visible : Visibility.Collapsed;
                    RefreshPresetAction();
                    select.Click += (_, _) =>
                    {
                        if (!model.TrySelectOpenAiPreset(id)) model.Say(L.T("设置未保存，请重试"));
                        RefreshPresetAction();
                    };
                    form.Changed += RefreshPresetAction;
                    panel.Children.Add(select);
                }
                remoteForms.Add(id, (form, Card(panel)));
                form.Changed += Update;
            }
        }
        Update();
    }

    private bool Confirm(string message) => MessageBox.Show(Window.GetWindow(this), message, Brand.Name,
        MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) == MessageBoxResult.OK;

    private void RefreshRemoteSettings()
    {
        var configured = addOptions.Keys.Where(id => id.Length != 0 && (model.HasAsrProviderConfiguration(BackendFor(id), id)
                || model.HasLiveOnlyConfiguration(id)))
            .Select(id =>
            {
                var backend = BackendFor(id);
                var route = AppModel.DescribeCloudAsrRoute(model.Settings, backend, id);
                var authority = Uri.TryCreate(route.CredentialDestination, UriKind.Absolute, out var uri) ? uri.Authority : route.Address;
                var summary = string.Join(" · ", new[] { route.ModelLabel, authority }.Where(part => !string.IsNullOrWhiteSpace(part)));
                var ready = model.IsAsrProviderReady(backend, id);
                if (!model.HasAsrProviderConfiguration(backend, id) && AsrLiveSettings.Offers(id)
                    && model.Settings.GetRealtimeAsrProfile(AsrLiveSettings.ChoiceOf(id)) is { Destination: { } live } profile)
                    (summary, ready) = ($"{profile.Model} · {new Uri(live).Authority}", profile.IsReady());
                return (Id: id, Summary: summary, Ready: ready);
            }).ToArray();
        var candidates = addOptions.Where(option => !configured.Any(row => row.Id == option.Key)).Select(option => option.Value).ToArray();
        updatingRemote = true;
        if (!addRemote.Items.Cast<ComboBoxItem>().SequenceEqual(candidates)) addRemote.ItemsSource = candidates;
        addRemote.SelectedValue = editingProvider != null && !configured.Any(row => row.Id == editingProvider) ? editingProvider : "";
        addRemote.IsEnabled = ExpandedForm?.IsBusy != true && candidates.Length > 1;
        updatingRemote = false;

        var rebuild = !shownProviders.SequenceEqual(configured);
        if (rebuild)
        {
            if (editorHost != null) editorHost.Child = null;
            editorHost = null;
            remoteList.Children.Clear();
            configuredRows.Clear();
            foreach (var (id, summary, ready) in configured)
            {
                var edit = Action("编辑");
                edit.Click += (_, _) => OpenRemoteEditor(id);
                var delete = Action("删除", "GhostBtn");
                delete.Click += (_, _) => DeleteRemoteProvider(id);
                var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                actions.Children.Add(edit);
                actions.Children.Add(delete);
                var label = new TextBlock { FontSize = DesktopType.Label, TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 6, 0) };
                string NameAndSummary() => string.Join(" · ", new[] { RemoteName(id), summary, ready ? "" : L.T("未就绪") }.Where(part => part.Length > 0));
                UiText.Set(label, "Text", NameAndSummary);
                UiText.Set(label, "ToolTip", NameAndSummary);
                var row = new DockPanel();
                DockPanel.SetDock(actions, Dock.Right);
                row.Children.Add(actions);
                row.Children.Add(label);
                var card = Card(row);
                configuredRows.Add(id, card);
                remoteList.Children.Add(card);
                remoteList.Children.Add(new Decorator());
            }
            shownProviders = configured;
        }
        remoteEmpty.Visibility = configured.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var card in configuredRows.Values)
        {
            var actions = (StackPanel)((DockPanel)card.Child).Children[0];
            actions.IsEnabled = ExpandedForm?.IsBusy != true;
        }
        if (editingProvider == null) return;
        var index = Array.FindIndex(configured, row => row.Id == editingProvider);
        var host = index < 0 ? newRemoteEditor : (Decorator)remoteList.Children[index * 2 + 1];
        if (editorHost == host) return;
        if (editorHost != null) editorHost.Child = null;
        editorHost = host;
        host.Child = remoteForms[editingProvider].Editor;
    }

    private void DeleteRemoteProvider(string id)
    {
        var backend = BackendFor(id);
        var question = L.F("删除 {0} 的远程服务配置和 API Key？", RemoteName(id));
        if (model.IsAsrProviderSelected(backend, id)) question += "\n" + L.T("使用此服务的识别选项将改用本机 SenseVoice。");
        if (!Confirm(question)) return;
        if (model.TryDeleteAsrProvider(backend, id))
        {
            if (editingProvider == id)
            {
                editingProvider = null;
                if (editorHost != null) editorHost.Child = null;
                editorHost = null;
            }
            // The next edit builds fresh forms: nothing of the deleted address or key stays on screen.
            if (remoteForms.Remove(id, out var entry)) entry.Form.Changed -= Update;
            liveForms.Remove(id);
            Update();
        }
        else model.Say(L.T("设置未保存，请重试"));
    }
}
