using System.Windows;

namespace MCPanel;

public partial class MainWindow
{
    private void GlobalWebsiteBinding_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new GlobalWebsiteDialog(_runtimeService, _frpManager) { Owner = this };
        dialog.ApplyTheme(_isDarkThemeActive);
        dialog.ShowDialog();
        if (dialog.Applied)
        {
            foreach (var item in _model.InstalledProducts) item.RefreshRuntime();
            _model.RefreshWebsiteFilterForRuntimeChange();
        }
    }

    private void WebsiteCertificates_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new CertificateManagerDialog { Owner = this };
        dialog.ApplyTheme(_isDarkThemeActive);
        dialog.ShowDialog();
    }
}
