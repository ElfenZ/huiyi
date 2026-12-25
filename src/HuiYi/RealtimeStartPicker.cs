using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using HuiYi.Localization;
using HuiYi.Speech;

namespace HuiYi.App;

/// The next meeting's choices, the same in the records window and the live panel: group, model,
/// Todo Center and, when it applies, this meeting's permission for cloud refinement.
internal sealed class RealtimeStartPicker
{
    private readonly AppModel model;
    private readonly ComboBox group;
    private readonly AsrChoicePicker recognizer;
    private readonly TextBlock hint;
    private readonly DataTemplate? groupText;
    private readonly CheckBox todos, refine;
    private readonly TextBlock refineHint;
    private bool refreshing;

    internal RealtimeStartPicker(AppModel model, ComboBox group, AsrChoicePicker recognizer, TextBlock hint,
        CheckBox todos, CheckBox refine, TextBlock refineHint, DataTemplate? groupText = null)
    {
        this.model = model;
        this.group = group;
        this.recognizer = recognizer;
        this.hint = hint;
        this.todos = todos;
        this.refine = refine;
        this.refineHint = refineHint;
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
        // Checked/Unchecked, not Click: UI Automation and Space toggle without a click.
        void Todos(object sender, RoutedEventArgs e)
        {
            if (!refreshing) model.SelectNextMeetingTodos(todos.IsChecked == true);
        }
        void Refine(object sender, RoutedEventArgs e)
        {
            if (!refreshing) model.GrantRefinement(refine.IsChecked == true);
        }
        todos.Checked += Todos;
        todos.Unchecked += Todos;
        refine.Checked += Refine;
        refine.Unchecked += Refine;
    }

    internal void Refresh()
    {
        var options = new[] { new SessionGroup("", L.T("未分组")) }
            .Concat(SessionGroupOrder.ByName(model.Store.Groups.Where(g => !g.Archived))).ToArray();
        var idle = !model.IsStartingMeeting && !model.IsListening;
        refreshing = true;
        try
        {
            if (group.ItemsSource is not IEnumerable<ComboBoxItem> old ||
                !old.Select(item => ((string)item.Tag, (string)item.Content)).SequenceEqual(options.Select(g => (g.Id, g.Name))))
                group.ItemsSource = options.Select(g => new ComboBoxItem { Content = g.Name, Tag = g.Id, ContentTemplate = groupText }).ToArray();
            var selectedGroup = model.NextMeetingGroup ?? "";
            if (options.Any(g => g.Id == selectedGroup)) group.SelectedValue = selectedGroup;
            else group.SelectedIndex = -1;
            todos.IsChecked = model.NextMeetingTodos;
            var offer = model.OfferRefinement();
            refine.Visibility = refineHint.Visibility = offer == null ? Visibility.Collapsed : Visibility.Visible;
            refine.IsChecked = model.RefinementGranted;
            if (offer != null)
            {
                // Off says so; on shows where the audio goes before the meeting starts.
                var granted = model.RefinementGranted;
                UiText.Set(refineHint, "Text", () => granted
                    ? L.F("音频和热词将发送至 {0}（{1}），仅本场有效。", offer.Destination, offer.Model)
                    : L.T("本场未启用云精修"));
                UiText.Set(refine, "ToolTip", () => AppModel.RefinementMessage(offer));
                refine.SetValue(AutomationProperties.HelpTextProperty, AppModel.RefinementMessage(offer));
            }
        }
        finally { refreshing = false; }
        group.IsEnabled = recognizer.IsEnabled = todos.IsEnabled = refine.IsEnabled = idle;
        var groupName = (group.SelectedItem as ComboBoxItem)?.Content;
        UiText.Set(group, "ToolTip", () => $"{L.T("本次会议的项目")}\n{groupName}");
        recognizer.Refresh(model, model.NextMeetingModel, AsrScene.Realtime,
            explicitChoice: model.NextMeetingModelOverride != null || model.Settings.LastNewMeeting != null
                || model.Settings.AsrRealtimeChoice != null);
        UiText.Set(recognizer, "ToolTip", () =>
            $"{L.T("本次模型")}\n{(recognizer.Choice is { } choice ? AsrChoicePicker.ModelNameOf(model, choice) : AsrChoicePicker.GetEmptySelectionText(recognizer))}");
        var missingGroup = group.SelectedIndex < 0;
        hint.Visibility = idle && (missingGroup || recognizer.Choice == null) ? Visibility.Visible : Visibility.Collapsed;
        UiText.Set(hint, "Text", () => missingGroup ? L.T(AppModel.UnavailableMeetingGroup)
            : model.RetiredAsrHintMessage(model.NextMeetingModel, AsrScene.Realtime) ?? L.T("到设置的模型库添加模型。"));
    }
}
