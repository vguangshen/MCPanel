using System.Windows;

namespace MCPanel;

public partial class AccountApiDetailsDialog : PanelModalWindow
{
    internal AccountApiDetailsDialog(AccountApiPage page)
    {
        InitializeComponent();
        Title = "账号 API 服务详情";
        DataContext = page;
    }

    private void Import_Click(object sender, RoutedEventArgs e) => DialogResult = true;

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void OpenRuntime_Click(object sender, RoutedEventArgs e) =>
        ((AccountApiPage)DataContext).OpenRuntimeDirectory();
}
