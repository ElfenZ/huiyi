using HuiYi.Localization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;

namespace HuiYi.App;

public partial class MainWindow
{
    internal const string GlossaryCorrectionSyncMessage = "同步已开启或正在运行。为保护本场版本，现在只能预览。";
    private const string GlossaryCorrectionBusyMessage = "录制、转录或整理尚未结束，请稍后重试。";
    private string? correctionMessageId;
    private string? correctionMessage;
    private int correctionAppliedCount;

    // The demo drives the same modal actions off-screen rather than duplicating the submit flow.
    internal Action<GlossaryCorrectionWindow>? PrepareCorrectionPreview { get; set; }

    private void RefreshGlossaryCorrection(Session s)
    {
        if (GlossaryCorrectionButton == null) return;
        var ended = s.EndedAt != null && model.Store.LiveId != s.Id;
        GlossaryCorrectionButton.Visibility = ended && s.Lines.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        var canUndo = ended && model.Store.HasGlossaryCorrectionUndo(s.Id);
        var canRegenerate = TabLines.IsChecked == true && canUndo && model.Store.NotesUseOldTranscript(s.Id);
        NotesBtn.Visibility = canRegenerate ? Visibility.Collapsed : Visibility.Visible;
        var syncing = model.Sync.BlocksGlossaryCorrection;
        UndoGlossaryCorrectionButton.Visibility = canUndo ? Visibility.Visible : Visibility.Collapsed;
        UndoGlossaryCorrectionButton.IsEnabled = !syncing;
        UiText.Set(UndoGlossaryCorrectionButton, "ToolTip", () => L.T(syncing ? GlossaryCorrectionSyncMessage : "撤销本次校正"));
        RegenerateAfterCorrectionButton.Visibility = canRegenerate ? Visibility.Visible : Visibility.Collapsed;
        RegenerateAfterCorrectionButton.IsEnabled = !model.GlossaryCorrectionBusy(s.Id);
        var key = ended && correctionMessageId == s.Id ? correctionMessage : null;
        if (key == null && canUndo && syncing) key = GlossaryCorrectionSyncMessage;
        var count = correctionAppliedCount;
        UiText.Set(GlossaryCorrectionFeedback, "Text", () => key == null ? "" : count > 0 && key == "已校正 {0} 处。"
            ? L.F(key, count) : L.T(key));
        GlossaryCorrectionFeedback.Visibility = key == null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void GlossaryCorrection_Click(object sender, RoutedEventArgs e)
    {
        if (selected is not { } id || model.Store.Get(id) is not { } s || model.PreviewGlossaryCorrection(id) is not { } preview) return;
        var blocker = model.Sync.BlocksGlossaryCorrection ? GlossaryCorrectionSyncMessage
            : model.GlossaryCorrectionBusy(id) ? GlossaryCorrectionBusyMessage : null;
        var window = new GlossaryCorrectionWindow(s.DisplayTitle, preview, blocker, picked => model.ApplyGlossaryCorrection(id, preview, picked));
        if (IsLoaded) window.Owner = this;
        PrepareCorrectionPreview?.Invoke(window);
        if (window.ShowDialog() == true) ShowCorrectionFeedback(id, "已校正 {0} 处。", window.AppliedCount);
    }

    private void UndoGlossaryCorrection_Click(object sender, RoutedEventArgs e)
    {
        if (selected is not { } id) return;
        if (model.GlossaryCorrectionBusy(id)) { ShowCorrectionFeedback(id, GlossaryCorrectionBusyMessage); return; }
        var result = model.UndoGlossaryCorrection(id);
        ShowCorrectionFeedback(id, result switch
        {
            SessionStore.TranscriptChange.Success => "已撤销本次校正。",
            SessionStore.TranscriptChange.SyncEnabled => GlossaryCorrectionSyncMessage,
            SessionStore.TranscriptChange.SaveFailed => "撤销未保存，逐字稿没有改动。请检查会议数据目录后重试。",
            _ => "逐字稿已有其他改动，无法撤销这批校正。",
        });
        if (result == SessionStore.TranscriptChange.Success) GlossaryCorrectionButton.Focus();
    }

    private void ShowCorrectionFeedback(string id, string key, int count = 0)
    {
        correctionMessageId = id;
        correctionMessage = key;
        correctionAppliedCount = count;
        if (selected == id && model.Store.Get(id) is { } updated)
        {
            ShowDetail(id, keepTab: true);
            UIElementAutomationPeer.FromElement(GlossaryCorrectionFeedback)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }
    }
}
