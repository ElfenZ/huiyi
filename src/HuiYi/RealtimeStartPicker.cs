using System.Windows;
using System.Windows.Controls;
using HuiYi.Localization;
using HuiYi.Speech;

namespace HuiYi.App;

/// Shows the same unsaved group and recognizer in either meeting entry point.
internal sealed class RealtimeStartPicker
{
    private readonly AppModel model;
    private readonly ComboBox group;
    private readonly AsrChoicePicker recognizer;
    private readonly TextBlock hint;
    private readonly DataTemplate? groupText;
    private bool refreshing;

    internal RealtimeStartPicker(AppModel model, ComboBox group, AsrChoicePicker recognizer, TextBlock hint,
        DataTemplate? groupText = null)
    {
        this.model = model;
        this.group = group;
        this.recognizer = recognizer;
        this.hint = hint;
        this.groupText = groupText;
        group.SelectionChanged += (_, _) =>
        {
            if (!refreshing && group.SelectedValue is string id)
                model.SelectNextMeetingGroup(id.Length == 0 ? null : id);
        };
        recognizer.CompactSelection = true;
        recognizer.SetAccessibleName("本次模型");
        recognizer.Picked += model.SelectNextMeetingModel;
        ToolTipService.SetShowsToolTipOnKeyboardFocus(recognizer, true);
    }

    internal void Refresh()
    {
        var options = new[] { new SessionGroup("", L.T("未分组")) }
            .Concat(SessionGroupOrder.ByName(model.Store.Groups.Where(g => !g.Archived))).ToArray();
        refreshing = true;
        try
        {
            if (group.ItemsSource is not IEnumerable<ComboBoxItem> old ||
                !old.Select(item => ((string)item.Tag, (string)item.Content)).SequenceEqual(options.Select(g => (g.Id, g.Name))))
                group.ItemsSource = options.Select(g => new ComboBoxItem { Content = g.Name, Tag = g.Id, ContentTemplate = groupText }).ToArray();
            var selectedGroup = model.NextMeetingGroup ?? "";
            if (options.Any(g => g.Id == selectedGroup)) group.SelectedValue = selectedGroup;
            else group.SelectedIndex = -1;
        }
        finally { refreshing = false; }
        group.IsEnabled = recognizer.IsEnabled = !model.IsStartingMeeting && !model.IsListening;
        var groupName = (group.SelectedItem as ComboBoxItem)?.Content;
        UiText.Set(group, "ToolTip", () => $"{L.T("本次会议的项目")}\n{groupName}");
        recognizer.Refresh(model, model.NextMeetingModel, AsrScene.Realtime,
            explicitChoice: model.NextMeetingModelOverride != null || model.Settings.AsrRealtimeChoice != null);
        UiText.Set(recognizer, "ToolTip", () =>
            $"{L.T("本次模型")}\n{(recognizer.Choice is { } choice ? AsrChoicePicker.ModelNameOf(model, choice) : AsrChoicePicker.GetEmptySelectionText(recognizer))}");
        var missingGroup = group.SelectedIndex < 0;
        hint.Visibility = missingGroup || recognizer.Choice == null ? Visibility.Visible : Visibility.Collapsed;
        UiText.Set(hint, "Text", () => missingGroup ? L.T(AppModel.UnavailableMeetingGroup)
            : model.RetiredAsrHintMessage(model.NextMeetingModel, AsrScene.Realtime) ?? L.T("到设置的模型库添加模型。"));
    }
}
