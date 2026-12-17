using System.Windows;

namespace HuiYi.App;

public partial class MainWindow
{
    private void ImportMedia_Click(object sender, RoutedEventArgs e)
    {
        var window = new MediaImportWindow(model) { Owner = this };
        window.ShowDialog();
        if (window.ImportedId is not { } id) return;
        if (selected != id) LeaveRecordingDetail();
        selected = id;
        SearchBox.Clear();
        archiveScope = 0;
        ActiveScope.IsChecked = true;
        RefreshList();
        ShowDetail(id, keepTab: false);
        RevealMeetingRow(id);
    }
}
