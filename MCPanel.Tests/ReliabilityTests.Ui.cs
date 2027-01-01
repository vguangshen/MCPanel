using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml.Linq;
using MarchCenter.AccountApi;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SharpSvn;

namespace MCPanel.Tests;

public sealed partial class ReliabilityTests
{
    [TestMethod]
    public void DownloadQueueFlyoutIsHostedInsideProductsPage()
    {
        var xaml = ReadRepositoryFile("MainWindow.xaml");
        StringAssert.Contains(xaml, "x:Name=\"DownloadQueueFlyoutLayer\"");
        StringAssert.Contains(xaml, "Grid.RowSpan=\"3\"");
        StringAssert.Contains(xaml, "HorizontalAlignment=\"Right\"");
        StringAssert.Contains(xaml, "ClipToBounds=\"True\"");
        Assert.IsFalse(xaml.Contains("<Popup x:Name=\"DownloadQueuePopup\""));
    }

    [TestMethod]
    public void ThemeServiceUpdatesNestedPaletteResourcesWithoutShadowCopies()
    {
        var root = new ResourceDictionary();
        var theme = new ResourceDictionary
        {
            ["SurfaceBrush"] = new SolidColorBrush(Colors.White),
            ["PageBrush"] = new SolidColorBrush(Colors.White),
            ["TonalTextBrush"] = new SolidColorBrush(Colors.Blue),
            ["DialogTonalTextBrush"] = new SolidColorBrush(Colors.Blue)
        };
        root.MergedDictionaries.Add(theme);

        PanelThemeService.Apply(dark: true, root);

        Assert.AreEqual(Color.FromRgb(0x1B, 0x20, 0x27), ((SolidColorBrush)theme["SurfaceBrush"]).Color);
        Assert.AreEqual(Color.FromRgb(0x10, 0x14, 0x19), ((SolidColorBrush)theme["PageBrush"]).Color);
        Assert.AreEqual(Color.FromRgb(0xB8, 0xF2, 0xE6), ((SolidColorBrush)theme["TonalTextBrush"]).Color);
        Assert.AreEqual(Color.FromRgb(0xB8, 0xF2, 0xE6), ((SolidColorBrush)theme["DialogTonalTextBrush"]).Color);
        Assert.IsFalse(
            root.Keys.Cast<object>().Any(key => Equals(key, "TonalTextBrush")),
            "主题键已存在于合并字典时，不应在外层创建副本遮蔽它。");

        PanelThemeService.Apply(dark: false, root);

        Assert.AreEqual(Color.FromRgb(0xFF, 0xFF, 0xFF), ((SolidColorBrush)theme["SurfaceBrush"]).Color);
        Assert.AreEqual(Color.FromRgb(0xFB, 0xF7, 0xF4), ((SolidColorBrush)theme["PageBrush"]).Color);
        Assert.AreEqual(Color.FromRgb(0x9A, 0x34, 0x12), ((SolidColorBrush)theme["TonalTextBrush"]).Color);
    }

    [TestMethod]
    public void DownloadQueueFlyoutTemplateRendersReadOnlyQueueRows()
    {
        Exception? failure = null;
        var completed = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            MainWindow? window = null;
            FrameworkElement? flyout = null;
            try
            {
                window = CreateUiTestWindow();
                var model = (MainViewModel)window.DataContext;
                var initialActiveCount = model.InstallationProgress.ActiveQueueCount;
                var initialCompletedCount = model.InstallationProgress.CompletedQueueCount;
                var activeItems = new List<ProductInstallQueueItemViewModel>();
                var completedItems = new List<ProductInstallQueueItemViewModel>();

                for (var index = 1; index <= 2; index++)
                {
                    var item = new ProductInstallQueueItemViewModel(
                        $"popup-active-test-{index}",
                        100000 + index,
                        new ProductInstallWorkerRequest(
                            $"ACTIVE{index}",
                            $"下载中测试软件 {index}",
                            "在线",
                            "/Assets/Logo/DS0102.png",
                            ProductSource.Local,
                            null,
                            "Tomcat7",
                            "MySQL5.6",
                            "Java",
                            null,
                            null,
                            false,
                            null,
                            null,
                            false),
                        ProductInstallQueueStatus.Pending,
                        0d,
                        "等待处理");
                    activeItems.Add(item);
                    model.InstallationProgress.QueueItems.Add(item);
                }

                for (var index = 1; index <= 2; index++)
                {
                    var item = new ProductInstallQueueItemViewModel(
                        $"popup-completed-test-{index}",
                        200000 + index,
                        new ProductInstallWorkerRequest(
                            $"DONE{index}",
                            $"已完成测试软件 {index}",
                            "在线",
                            "/Assets/Logo/DS0102.png",
                            ProductSource.Local,
                            null,
                            "Tomcat7",
                            "MySQL5.6",
                            "Java",
                            null,
                            null,
                            false,
                            null,
                            null,
                            false),
                        ProductInstallQueueStatus.Completed,
                        100d,
                        "产品文件与运行服务已处理完成。");
                    completedItems.Add(item);
                    model.InstallationProgress.QueueItems.Add(item);
                }

                window.Show();
                var queueTimer = typeof(MainWindow)
                    .GetField("_timer", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?
                    .GetValue(window) as DispatcherTimer;
                queueTimer?.Stop();
                window.UpdateLayout();
                ((FrameworkElement)window.FindName("HomePage")).Visibility = Visibility.Collapsed;
                ((FrameworkElement)window.FindName("ProductsPage")).Visibility = Visibility.Visible;
                window.UpdateLayout();

                var button = (Button)window.FindName("DownloadQueueButton");
                flyout = (FrameworkElement)window.FindName("DownloadQueueFlyoutLayer");
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

                Assert.AreEqual(Visibility.Visible, flyout.Visibility, "下载队列按钮必须打开窗口内浮层。");
                var host = (FrameworkElement)window.FindName("DownloadQueueFlyoutHost");
                host.Measure(new Size(460d, 560d));
                host.Arrange(new Rect(host.DesiredSize));
                host.UpdateLayout();

                var activeTab = (RadioButton)window.FindName("DownloadQueueActiveTab");
                var completedTab = (RadioButton)window.FindName("DownloadQueueCompletedTab");
                Assert.AreEqual(true, activeTab.IsChecked, "队列浮层每次打开必须默认停留在“下载中”。");

                var activeControl = (ItemsControl)window.FindName("DownloadQueueItemsControl");
                activeControl.UpdateLayout();
                Assert.AreEqual(initialActiveCount + activeItems.Count, activeControl.Items.Count,
                    "下载中页面只能呈现等待/运行中的任务。");
                foreach (var item in activeItems)
                {
                    var container = activeControl.ItemContainerGenerator.ContainerFromItem(item);
                    Assert.IsNotNull(container, "下载中任务必须生成可视行。");
                    Assert.AreEqual(1, FindVisualChildren<ProgressBar>(container!).Count(),
                        "下载中任务应保留实时进度条。");
                    var removeButton = FindVisualChildren<Button>(container!)
                        .Single(candidate => candidate.Visibility == Visibility.Visible &&
                            !(AutomationProperties.GetName(candidate) ?? string.Empty).StartsWith("打开 ", StringComparison.Ordinal));
                    var openButton = FindVisualChildren<Button>(container!).Single(candidate => AutomationProperties.GetName(candidate) == "打开 " + item.ProductName);
                    Assert.AreEqual(42d, openButton.ActualWidth, 0.1d, "产品图标可点击打开系统，且保持原有尺寸。");
                    Assert.AreEqual("取消并删除此任务", AutomationProperties.GetName(removeButton));
                }

                completedTab.IsChecked = true;
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                host.UpdateLayout();
                Assert.AreEqual(false, activeTab.IsChecked);
                Assert.AreEqual(true, completedTab.IsChecked);

                var completedControl = (ItemsControl)window.FindName("CompletedDownloadQueueItemsControl");
                completedControl.UpdateLayout();
                Assert.AreEqual(initialCompletedCount + completedItems.Count, completedControl.Items.Count,
                    "已完成页面必须呈现所有终态历史记录。");
                foreach (var item in completedItems)
                {
                    var container = completedControl.ItemContainerGenerator.ContainerFromItem(item);
                    Assert.IsNotNull(container, "已完成任务必须生成历史记录行。");
                    Assert.AreEqual(0, FindVisualChildren<ProgressBar>(container!).Count(),
                        "已完成历史应使用紧凑记录样式，不再显示无意义的进度条。");
                    var removeButton = FindVisualChildren<Button>(container!).Single(candidate => AutomationProperties.GetName(candidate) == "删除此记录");
                    Assert.AreEqual("删除此记录", AutomationProperties.GetName(removeButton));
                    Assert.AreEqual(32d, removeButton.ActualWidth, 0.1d);
                    Assert.AreEqual(32d, removeButton.ActualHeight, 0.1d);
                    Assert.IsTrue(FindVisualChildren<Button>(container!).Any(candidate => AutomationProperties.GetName(candidate) == "打开 " + item.ProductName),
                        "已完成记录的产品图标可点击打开系统。");
                }

                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.AreEqual(Visibility.Collapsed, flyout.Visibility, "再次点击下载队列按钮必须关闭窗口内浮层。");
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                if (flyout is not null)
                {
                    flyout.Visibility = Visibility.Collapsed;
                }
                window?.Close();
                System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown();
                completed.Set();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        Assert.IsTrue(completed.Wait(TimeSpan.FromSeconds(20)), "队列浮层渲染测试超时。");
        if (failure is not null)
        {
            Assert.Fail($"下载队列浮层无法渲染：{failure}");
        }
    }

    [TestMethod]
    public void DownloadQueueFlyoutDeleteActionReachesMainWindowQueueService()
    {
        Exception? failure = null;
        var completed = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            MainWindow? window = null;
            FrameworkElement? flyout = null;
            try
            {
                window = CreateUiTestWindow();
                var model = (MainViewModel)window.DataContext;
                var item = new ProductInstallQueueItemViewModel(
                    "popup-delete-route-test",
                    300000,
                    new ProductInstallWorkerRequest(
                        "POPUP-DELETE",
                        "弹窗删除路由测试软件",
                        "在线",
                        string.Empty,
                        ProductSource.Online,
                        null,
                        null,
                        null,
                        null,
                        null,
                        null,
                        false,
                        null,
                        null,
                        false),
                    ProductInstallQueueStatus.Completed,
                    100d,
                    "已完成");
                model.InstallationProgress.QueueItems.Add(item);

                window.Show();
                window.UpdateLayout();
                ((FrameworkElement)window.FindName("HomePage")).Visibility = Visibility.Collapsed;
                ((FrameworkElement)window.FindName("ProductsPage")).Visibility = Visibility.Visible;
                window.UpdateLayout();

                var button = (Button)window.FindName("DownloadQueueButton");
                flyout = (FrameworkElement)window.FindName("DownloadQueueFlyoutLayer");
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.AreEqual(Visibility.Visible, flyout.Visibility);

                var completedTab = (RadioButton)window.FindName("DownloadQueueCompletedTab");
                completedTab.IsChecked = true;
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

                var itemsControl = (ItemsControl)window.FindName("CompletedDownloadQueueItemsControl");
                itemsControl.UpdateLayout();
                var container = itemsControl.ItemContainerGenerator.ContainerFromItem(item);
                Assert.IsNotNull(container, "已完成页面必须生成删除路由测试项。");
                var removeButton = FindVisualChildren<Button>(container!).Single(candidate => AutomationProperties.GetName(candidate) == "删除此记录");
                Assert.AreEqual("删除此记录", AutomationProperties.GetName(removeButton));

                removeButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

                Assert.IsFalse(
                    model.InstallationProgress.QueueItems.Contains(item),
                    "已完成页面的删除按钮必须通过主窗体队列服务删除历史记录。");
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                if (flyout is not null)
                {
                    flyout.Visibility = Visibility.Collapsed;
                }
                window?.Close();
                System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown();
                completed.Set();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        Assert.IsTrue(completed.Wait(TimeSpan.FromSeconds(20)), "队列浮层删除路由测试超时。");
        if (failure is not null)
        {
            Assert.Fail($"队列浮层删除按钮未能到达队列服务：{failure}");
        }
    }

    [TestMethod]
    public void MainWindowCardTemplatesLoadFromSharedResourceDictionary()
    {
        Exception? failure = null;
        var completed = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            MainWindow? window = null;
            try
            {
                window = CreateUiTestWindow();

                foreach (var resourceKey in new[]
                {
                    "ProductCardTemplate",
                    "CustomWebsiteCardTemplate",
                    "InstalledProductCardTemplate",
                    "ProductGridRowTemplate",
                    "ProductCategoryChipTemplate",
                    "DriveStatTemplate",
                    "ServiceStatusTemplate",
                    "InstallationQueueItemTemplate",
                    "InstallationRecentEventTemplate",
                    "EnvironmentCardTemplate",
                    "DatabaseToolCardTemplate",
                    "PathIconButton"
                })
                {
                    Assert.IsNotNull(window.FindResource(resourceKey), resourceKey);
                }

                var pathIconButton = new Button
                {
                    Style = (Style)window.FindResource("PathIconButton"),
                    Content = "\uE8B7"
                };
                pathIconButton.Measure(new Size(48, 48));
                pathIconButton.Arrange(new Rect(0, 0, pathIconButton.DesiredSize.Width, pathIconButton.DesiredSize.Height));
                pathIconButton.ApplyTemplate();
                var pathIconRoot = pathIconButton.Template.FindName("Root", pathIconButton) as Border;
                Assert.IsNotNull(pathIconRoot, "路径图标按钮模板必须包含可验证的根边框。");
                Assert.AreEqual(Colors.Transparent, ((SolidColorBrush)pathIconRoot!.Background).Color,
                    "已安装网站路径图标不应带额外底色。");
                Assert.AreEqual(24d, pathIconButton.ActualWidth, 0.1d);
                Assert.AreEqual(24d, pathIconButton.ActualHeight, 0.1d);

                window.Show();
                window.UpdateLayout();
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                window?.Close();
                System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown();
                completed.Set();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        Assert.IsTrue(completed.Wait(TimeSpan.FromSeconds(20)), "主窗口卡片模板加载测试超时。");
        if (failure is not null)
        {
            Assert.Fail($"主窗口卡片模板无法从共享资源字典加载：{failure}");
        }
    }

    [TestMethod]
    public void ProductCompletionIndicatorUsesProvidedGreenOutlineSvg()
    {
        Exception? failure = null;
        var completed = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            MainWindow? window = null;
            try
            {
                window = new MainWindow
                {
                    Width = 520,
                    Height = 260
                };

                var productCardTemplate = (DataTemplate)window.FindResource("ProductCardTemplate");
                var productCard = productCardTemplate.LoadContent() as FrameworkElement;
                Assert.IsNotNull(productCard, "产品卡片模板必须生成可渲染的根元素。");

                productCard!.DataContext = new ProductItem(
                    "UI-COMPLETE",
                    "已安装产品",
                    "测试",
                    string.Empty,
                    ProductSource.Online)
                {
                    IsInstalled = true
                };
                window.Content = productCard;
                window.Show();
                window.UpdateLayout();

                var indicator = FindVisualChildren<Viewbox>(productCard)
                    .Single(viewbox => viewbox.ToolTip as string == "已安装");
                Assert.AreEqual(40d, indicator.Width, 0.01d,
                    "已安装完成图标应保持 40 像素点击区域内的视觉尺寸。");
                Assert.AreEqual(40d, indicator.Height, 0.01d,
                    "已安装完成图标应保持正方形比例。");

                var paths = FindVisualChildren<System.Windows.Shapes.Path>(indicator).ToArray();
                Assert.AreEqual(2, paths.Length, "已安装完成图标必须由 SVG 的勾线和圆环两段路径组成。");
                var expectedGreen = Color.FromRgb(0x1A, 0xFA, 0x29);
                foreach (var path in paths)
                {
                    var fill = path.Fill as SolidColorBrush;
                    Assert.IsNotNull(fill, "SVG 路径必须使用填充颜色渲染。");
                    Assert.AreEqual(expectedGreen, fill!.Color, "完成图标必须使用指定的绿色。");
                    Assert.IsNull(path.Stroke, "SVG 图标不应再叠加旧式描边。");
                }

                var circlePath = paths.Single(path => path.Data.Bounds.Width > 900d);
                Assert.AreEqual(1024d, circlePath.Data.Bounds.Width, 0.5d,
                    "完成图标圆环必须使用指定 SVG 的 1024 视图范围。");
                Assert.AreEqual(1024d, circlePath.Data.Bounds.Height, 0.5d,
                    "完成图标圆环必须使用指定 SVG 的 1024 视图范围。");
                var checkPath = paths.Single(path => path.Data.Bounds.Width < 900d);
                Assert.IsTrue(checkPath.Data.Bounds.Width > 400d,
                    "完成图标勾线必须使用指定 SVG 的宽比例。");
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                window?.Close();
                System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown();
                completed.Set();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        Assert.IsTrue(completed.Wait(TimeSpan.FromSeconds(60)), "已安装完成图标的 UI 渲染测试超时。");
        if (failure is not null)
        {
            Assert.Fail($"已安装完成图标未按指定 SVG 渲染：{failure}");
        }
    }

    [TestMethod]
    public void PanelSettingsOpensFromHeaderGearAsCategorizedDialog()
    {
        Exception? failure = null;
        var completed = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            MainWindow? window = null;
            PanelSettingsDialog? dialog = null;
            try
            {
                window = CreateUiTestWindow();
                window.Show();
                window.UpdateLayout();

                // 面板设置 left the page tiles: it is a gear in the header tool
                // strip, just left of the window buttons.
                var navItems = (StackPanel)window.FindName("NavItemsPanel");
                Assert.IsFalse(navItems.Children.OfType<RadioButton>()
                    .Any(button => string.Equals(button.CommandParameter as string, "Settings", StringComparison.Ordinal)),
                    "面板设置不应再占用顶部导航页签。");
                Assert.IsNull(window.FindName("SettingsPage"), "面板设置不再是主窗口中的页面。");
                var gear = (Button)window.FindName("PanelSettingsButton");
                var toolStrip = (Panel)window.FindName("HeaderToolButtons");
                var windowButtons = (FrameworkElement)window.FindName("HeaderWindowButtons");
                Assert.IsTrue(toolStrip.Children.Contains(gear), "设置按钮应位于顶部工具区。");
                var header = (FrameworkElement)window.FindName("HeaderBar");
                var gearRight = gear.TransformToAncestor(header).Transform(new Point(gear.ActualWidth, 0)).X;
                var buttonsLeft = windowButtons.TransformToAncestor(header).Transform(new Point(0, 0)).X;
                Assert.IsTrue(gearRight <= buttonsLeft, "设置按钮应位于最小化按钮左侧。");
                var minimize = ((Panel)windowButtons).Children.OfType<Button>().First();
                Assert.AreEqual(minimize.ActualWidth, gear.ActualWidth, 0.5d, "设置按钮宽度应与窗口按钮一致。");
                Assert.AreEqual(minimize.ActualHeight, gear.ActualHeight, 0.5d, "设置按钮高度应与窗口按钮一致。");
                Assert.AreEqual(minimize.FontSize, gear.FontSize, 0.01d, "设置图标大小应与窗口按钮一致。");
                Assert.AreEqual(minimize.TransformToAncestor(header).Transform(new Point(0, 0)).Y,
                    gear.TransformToAncestor(header).Transform(new Point(0, 0)).Y, 0.5d, "设置按钮应与窗口按钮顶边对齐。");

                dialog = new PanelSettingsDialog(window);
                dialog.Show();
                dialog.UpdateLayout();

                // A compact settings window, about the size of a common desktop
                // app's settings dialog: every category fits without scrolling.
                var dialogCard = (Border)dialog.FindName("DialogCard");
                Assert.IsTrue(dialogCard.ActualWidth <= 680d && dialogCard.ActualHeight <= 460d,
                    $"面板设置弹窗应保持紧凑，实际 {dialogCard.ActualWidth}x{dialogCard.ActualHeight}。");
                var sectionScroller = (ScrollViewer)dialog.FindName("SectionScroller");
                foreach (var section in new[] { PanelSettingsDialog.StorageSection, PanelSettingsDialog.DatabaseSection,
                             PanelSettingsDialog.SystemSection, PanelSettingsDialog.GeneralSection })
                {
                    dialog.SelectSection(section);
                    dialog.UpdateLayout();
                    Assert.IsTrue(sectionScroller.ExtentHeight <= sectionScroller.ViewportHeight + 0.5d,
                        $"{section} 分类内容应在紧凑弹窗内完整显示，无需滚动。");
                }

                var sectionNav = (Panel)dialog.FindName("SectionNav");
                CollectionAssert.AreEqual(
                    new[] { "通用设置", "存储与目录", "数据库工具", "系统信息" },
                    sectionNav.Children.OfType<RadioButton>().Select(button => button.Content as string).ToArray());
                Assert.AreEqual(PanelSettingsDialog.GeneralSection, dialog.CurrentSection);

                var appearanceCard = (Border)dialog.FindName("AppearanceSettingsCard");
                var startupCard = (Border)dialog.FindName("StartupSettingsCard");
                Assert.IsTrue(appearanceCard.IsVisible && startupCard.IsVisible, "通用设置应包含外观主题与登录时显示托盘。");
                Assert.IsFalse(((FrameworkElement)dialog.FindName("StorageSectionPanel")).IsVisible,
                    "一次只显示一个设置分类。");
                var startupToggle = FindVisualChildren<ToggleButton>(startupCard)
                    .Single(toggle => AutomationProperties.GetName(toggle) == "登录时显示托盘");
                Assert.IsFalse(FindVisualChildren<ToggleButton>(appearanceCard)
                    .Any(toggle => AutomationProperties.GetName(toggle) == "登录时显示托盘"),
                    "登录时显示托盘不能嵌套在外观主题分组内。");
                startupToggle.ApplyTemplate();
                var switchRoot = startupToggle.Template.FindName("SwitchRoot", startupToggle) as Border;
                var switchTrack = startupToggle.Template.FindName("SwitchTrack", startupToggle) as Border;
                Assert.IsNotNull(switchRoot, "登录时显示托盘必须使用紧凑滑动开关模板。");
                Assert.IsNotNull(switchTrack, "登录时显示托盘开关必须包含独立滑轨。");
                Assert.AreEqual(52d, startupToggle.Width, 0.01d);
                Assert.AreEqual(32d, startupToggle.Height, 0.01d);
                Assert.AreEqual(42d, switchTrack!.Width, 0.01d);
                Assert.AreEqual(22d, switchTrack.Height, 0.01d);

                dialog.SelectSection(PanelSettingsDialog.StorageSection);
                dialog.UpdateLayout();
                var storage = (FrameworkElement)dialog.FindName("StorageSectionPanel");
                Assert.IsTrue(storage.IsVisible && !appearanceCard.IsVisible);
                Assert.IsTrue(FindVisualChildren<TextBlock>(storage).Any(textBlock => textBlock.Text == "面板运行内存"),
                    "存储与目录应显示面板运行内存。");
                var clearMemoryButton = FindVisualChildren<Button>(storage)
                    .Single(button => string.Equals(button.Tag as string, "ClearPanelMemory", StringComparison.Ordinal));
                Assert.AreEqual("清理内存", clearMemoryButton.Content as string);
                Assert.IsFalse(FindVisualChildren<Button>(dialog)
                    .Any(button => string.Equals(button.Tag as string, "ClearProductCache", StringComparison.Ordinal)),
                    "设置不能暴露会删除产品缓存的按钮。");

                dialog.SelectSection(PanelSettingsDialog.DatabaseSection);
                dialog.UpdateLayout();
                var databaseTools = (FrameworkElement)dialog.FindName("GeneralSettingsCard");
                Assert.IsTrue(databaseTools.IsVisible, "数据库工具分类应显示工具卡片。");
                Assert.AreEqual(2, FindVisualChildren<ContentControl>(databaseTools)
                    .Count(control => control.ContentTemplate is not null && control.Content is not null && control is not Button));
                Assert.IsNull(dialog.FindName("SoftwareUpdateCard"), "软件更新在状态栏，设置中不显示更新卡片。");
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                dialog?.Close();
                window?.Close();
                System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown();
                completed.Set();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        Assert.IsTrue(completed.Wait(TimeSpan.FromSeconds(60)), "面板设置弹窗渲染测试超时。");
        if (failure is not null)
        {
            Assert.Fail($"面板设置入口或弹窗布局不符合设计：{failure}");
        }
    }

    [TestMethod]
    public void SettingsSystemInfoShowsHardwareLinesWithoutOverlap()
    {
        Exception? failure = null;
        var completed = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            MainWindow? window = null;
            PanelSettingsDialog? dialog = null;
            try
            {
                window = CreateUiTestWindow();
                window.Show();
                dialog = new PanelSettingsDialog(window, PanelSettingsDialog.SystemSection);
                dialog.Show();
                dialog.UpdateLayout();

                // The home page no longer has a 系统概览 header: CPU, memory,
                // OS, panel uptime and version are listed in 面板设置 → 系统信息.
                Assert.IsNull(window.FindName("HomeHardwareCpuText"));
                var card = (Border)dialog.FindName("SystemInfoSettingsCard");
                var values = new[]
                {
                    (TextBlock)dialog.FindName("SettingsHardwareCpuText"),
                    (TextBlock)dialog.FindName("SettingsHardwareMemoryText"),
                    (TextBlock)dialog.FindName("SettingsHardwareOsText"),
                    (TextBlock)dialog.FindName("SettingsUptimeText"),
                    (TextBlock)dialog.FindName("SettingsVersionText")
                };
                var contentBottom = card.ActualHeight - card.BorderThickness.Bottom - card.Padding.Bottom;
                var previousBottom = double.MinValue;
                foreach (var line in values)
                {
                    Assert.IsTrue(line.ActualWidth > 0 && line.ActualHeight > 0,
                        "系统信息的每一行都必须实际参与布局。");
                    Assert.IsFalse(line.Text.StartsWith("CPU：", StringComparison.Ordinal) ||
                                   line.Text.StartsWith("内存：", StringComparison.Ordinal) ||
                                   line.Text.StartsWith("系统：", StringComparison.Ordinal),
                        "系统信息已有标签列，数值不应重复前缀。");
                    var top = line.TransformToAncestor(card).Transform(new Point(0, 0)).Y;
                    var bottom = top + line.ActualHeight;
                    Assert.IsTrue(top >= previousBottom - 0.01d, "系统信息行不能互相覆盖。");
                    Assert.IsTrue(bottom <= contentBottom + 1d, "系统信息行必须完整位于卡片内容区域内。");
                    Assert.AreEqual(TextWrapping.NoWrap, line.TextWrapping);
                    previousBottom = bottom;
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                dialog?.Close();
                window?.Close();
                System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown();
                completed.Set();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        Assert.IsTrue(completed.Wait(TimeSpan.FromSeconds(20)), "系统信息渲染测试超时。");
        if (failure is not null)
        {
            Assert.Fail($"系统信息文字布局异常：{failure}");
        }
    }


    [TestMethod]
    public void UpdateConfirmationDialogLoadsItsOwnScrollBarResources()
    {
        Exception? failure = null;
        var completed = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            PanelMessageDialog? dialog = null;
            Exception? dispatcherFailure = null;
            try
            {
                dialog = new PanelMessageDialog(
                    new string('更', 600),
                    "本地更新",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);
                dialog.Dispatcher.UnhandledException += (_, args) =>
                {
                    dispatcherFailure ??= args.Exception;
                    args.Handled = true;
                };
                dialog.ApplyTheme(dark: true);
                dialog.Show();
                dialog.UpdateLayout();

                var scrollViewer = (ScrollViewer)dialog.FindName("MessageScrollViewer");
                scrollViewer.ApplyTemplate();
                scrollViewer.UpdateLayout();
                dialog.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

                if (dispatcherFailure is not null)
                {
                    throw dispatcherFailure;
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                dialog?.Close();
                System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown();
                completed.Set();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        Assert.IsTrue(completed.Wait(TimeSpan.FromSeconds(20)), "本地更新确认窗口的渲染测试超时。");
        if (failure is not null)
        {
            Assert.Fail($"本地更新确认窗口无法渲染：{failure}");
        }
    }

    [TestMethod]
    public void SharedDialogResourceDictionaryLoadsConfigurationDialogs()
    {
        Exception? failure = null;
        var completed = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            Window[]? dialogs = null;
            try
            {
                var custom = new CustomWebsiteDialog();
                var product = new ProductWebsiteDialog(ProductWebsiteSettings.Default);
                var nginx = new NginxProxyDialog(new EnvironmentRuntimeService());
                custom.ApplyTheme(dark: false);
                product.ApplyTheme(dark: false);
                nginx.ApplyTheme(dark: false);
                dialogs = [custom, product, nginx];

                foreach (var dialog in dialogs)
                {
                    Assert.IsNotNull(dialog.FindResource("DialogButton"));
                    Assert.IsNotNull(dialog.FindResource(typeof(TextBox)));
                    dialog.ApplyTemplate();
                    dialog.UpdateLayout();
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                if (dialogs is not null)
                {
                    foreach (var dialog in dialogs)
                    {
                        dialog.Close();
                    }
                }

                System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown();
                completed.Set();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        Assert.IsTrue(completed.Wait(TimeSpan.FromSeconds(20)), "共享弹窗资源加载测试超时。");
        if (failure is not null)
        {
            Assert.Fail($"配置类弹窗无法加载共享资源：{failure}");
        }
    }

    [TestMethod]
    public void SharedScrollBarResourcesLoadStandalonePages()
    {
        Exception? failure = null;
        var completed = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            LogViewerPage? logPage = null;
            AccountApiPage? accountPage = null;
            try
            {
                logPage = new LogViewerPage();
                accountPage = new AccountApiPage();
                Assert.IsNotNull(logPage.FindResource("CompactScrollBar"));
                Assert.IsNotNull(accountPage.FindResource("ModernVerticalScrollBar"));
                logPage.ApplyTemplate();
                accountPage.ApplyTemplate();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                logPage?.Dispose();
                accountPage?.Dispose();
                System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown();
                completed.Set();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        Assert.IsTrue(completed.Wait(TimeSpan.FromSeconds(20)), "独立页面滚动条资源测试超时。");
        if (failure is not null)
        {
            Assert.Fail($"独立页面无法加载共享滚动条资源：{failure}");
        }
    }
}
