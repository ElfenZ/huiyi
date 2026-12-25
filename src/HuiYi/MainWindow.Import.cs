using System.Windows;
using System.Windows.Controls;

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
        var archived = model.Store.IsArchived(id);
        archiveScope = archived ? 2 : 0;
        var scopeButton = archived
            ? ((Panel)ActiveScope.Parent).Children.OfType<RadioButton>().Single(button => Equals(button.Tag, "2"))
            : ActiveScope;
        scopeButton.IsChecked = true;
        RefreshList();
        ShowDetail(id, keepTab: false);
        RevealMeetingRow(id);
    }
}
