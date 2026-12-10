using System.Windows;

namespace MCPanel;

public partial class MainWindow
{
    private void GlobalWebsiteBinding_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new GlobalWebsiteDialog(_runtimeService) { Owner = this };
        dialog.ApplyTheme(_isDarkThemeActive);
        dialog.ShowDialog();
    }
}
