using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MCPanel.Tests;

public sealed partial class ReliabilityTests
{
    [TestMethod]
    public void ProductsOpenFromTheSitesToolbarUnderTheSitesTab()
    {
        RunWebsiteUiTest(() =>
        {
            var window = CreateUiTestWindow();
            try
            {
                window.Width = 1200; window.Height = 760;
                window.Show();
                WaitOnDispatcher(System.Threading.Tasks.Task.Delay(1500));
                window.UpdateLayout();
                var nav = ((StackPanel)window.FindName("NavItemsPanel")).Children.OfType<RadioButton>().ToList();
                Assert.IsFalse(nav.Any(button => Equals(button.CommandParameter, "Products")), "产品管理不再是顶部导航项。");

                var sitesTab = (RadioButton)window.FindName("SitesNavButton");
                var sites = (FrameworkElement)window.FindName("SitesPage");
                var products = (FrameworkElement)window.FindName("ProductsPage");
                sitesTab.IsChecked = true;
                window.UpdateLayout();
                Assert.IsTrue(sites.IsVisible);

                var open = (Button)window.FindName("OpenProductsButton");
                Assert.IsTrue(open.IsVisible, "网站工具栏应显示产品管理入口。");
                open.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                window.UpdateLayout();
                Assert.AreEqual(Visibility.Visible, products.Visibility);
                Assert.AreEqual(Visibility.Collapsed, sites.Visibility);
                Assert.IsTrue(sitesTab.IsChecked == true, "产品管理显示时，网站标签保持选中。");

                ((Button)window.FindName("ProductsBackButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                window.UpdateLayout();
                Assert.AreEqual(Visibility.Visible, sites.Visibility);
                Assert.AreEqual(Visibility.Collapsed, products.Visibility);

                window.ShowProductsPage();
                sitesTab.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                window.UpdateLayout();
                Assert.AreEqual(Visibility.Visible, sites.Visibility, "再次点击网站标签应返回网站列表。");
            }
            finally { window.Close(); }
        });
    }
}
