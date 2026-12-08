using HuiYi.Localization;
using HuiYi.Speech;
using System.Windows.Controls;

namespace HuiYi.App;

public partial class SettingsWindow
{
    private bool renderingTranscribe;

    private void RenderTranscribeModel()
    {
        AsrTranscribeBox.IsEnabled = !model.AsrBusy && downloadingModel == null;
        if (AsrTranscribeBox.IsDropDownOpen) return;
        renderingTranscribe = true;
        try
        {
            AsrTranscribeBox.Items.Clear();
            var selected = AppSettings.AsrChoiceLocalModel(model.TranscribeChoice);
            Add(AppSettings.FollowLiveAsr, "跟随实时模型", model.TranscribeChoice == model.RealtimeChoice);
            foreach (var info in AsrModels.All.Where(info => model.Models.IsAsrReady(info.Model) && model.Models.IsVadReady))
                Add(info.Id, info.NameKey, selected == info.Model);
            if (AsrTranscribeBox.SelectedItem == null)
                AsrTranscribeBox.SelectedIndex = 0;
        }
        finally { renderingTranscribe = false; }

        void Add(string id, string label, bool selected)
        {
            var item = new ComboBoxItem { Tag = id };
            UiText.Set(item, "Content", () => L.T(label));
            AsrTranscribeBox.Items.Add(item);
            if (selected) AsrTranscribeBox.SelectedItem = item;
        }
    }

    private void AsrTranscribe_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (loading || renderingTranscribe || model.AsrBusy || TagOf(AsrTranscribeBox) is not { Length: > 0 } selected) return;
        var choice = selected == AppSettings.FollowLiveAsr ? model.RealtimeChoice : AppSettings.LocalAsrChoice(AsrModels.Parse(selected));
        model.TrySetTranscribeChoice(choice);
        RenderModels();
    }
}
