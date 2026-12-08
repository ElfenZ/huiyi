using System.Windows;

namespace HuiYi.App;

public partial class MainWindow
{
    private void RefreshTranscriptActions(Session session)
    {
        if (RecordingTranscriptButton == null || StaleNotesHint == null) return;
        var notes = TabNotes.IsChecked == true;
        RecordingTranscriptButton.Visibility = !notes && session.EndedAt != null && model.Store.LiveId != session.Id
            ? Visibility.Visible : Visibility.Collapsed;
        StaleNotesHint.Visibility = notes && model.Store.NotesUseOldTranscript(session.Id) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RecordingTranscript_Click(object sender, RoutedEventArgs e)
    {
        if (selected != null) OpenRecordingTranscript(selected, show: true);
    }

    internal RecordingTranscriptWindow? OpenRecordingTranscript(string id, bool show)
    {
        if (OwnedWindows.OfType<RecordingTranscriptWindow>().FirstOrDefault(w => w.SessionId == id) is { } existing)
        {
            if (show) existing.Activate();
            return existing;
        }
        if (model.Store.PreviewTranscript(id) is not { } original) return null;
        var window = new RecordingTranscriptWindow(model, original);
        if (show)
        {
            window.Owner = this;
            window.Show();
        }
        return window;
    }
}
