using System.Windows;
using System.Windows.Input;

namespace MCPanel;

public partial class MainWindow
{
    // Product management is gated by an administrator sign-in, once per process.
    private static bool _adminSignedIn;

    private void InitializeAdminGate(bool enforce)
    {
        ProductsLoginOverlay.Visibility = _adminSignedIn || !enforce ? Visibility.Collapsed : Visibility.Visible;
        ProductsPage.IsVisibleChanged += (_, _) =>
        {
            if (ProductsPage.IsVisible && !_adminSignedIn)
                Dispatcher.BeginInvoke((Action)(() => AdminUserBox.Focus()));
        };
    }

    private void AdminLogin_Click(object sender, RoutedEventArgs e)
    {
        if (AdminAuthService.Verify(AdminUserBox.Text, AdminPasswordBox.Password))
        {
            _adminSignedIn = true;
            AdminLoginStatus.Text = string.Empty;
            AdminPasswordBox.Clear();
            ProductsLoginOverlay.Visibility = Visibility.Collapsed;
            return;
        }

        AdminLoginStatus.Text = "账号或密码错误。";
        AdminPasswordBox.Clear();
        AdminPasswordBox.Focus();
    }

    private void AdminPasswordBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            AdminLogin_Click(sender, e);
            e.Handled = true;
        }
    }
}
