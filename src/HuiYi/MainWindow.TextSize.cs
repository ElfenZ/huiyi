using System.Windows;

namespace HuiYi.App;

public partial class MainWindow
{
    private void RecordsScale_Click(object sender, RoutedEventArgs e) => RecordsScalePopup.IsOpen = !RecordsScalePopup.IsOpen;
}
