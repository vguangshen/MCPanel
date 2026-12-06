using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MCPanel.Tests;

public sealed partial class ReliabilityTests
{
    [TestMethod]
    public void NarrowPagesReflowWithoutHorizontalOverflowAndRestoreColumns()
    {
        RunWebsiteUiTest(() =>
        {
            var window = CreateUiTestWindow();
            try
            {
                window.Show();
                var model = (MainViewModel)window.DataContext;
                var logs = (LogViewerPage)window.FindName("LogViewerPageControl");
                foreach (var width in new[] { 760d, 600d, 1280d })
                {
                    window.Width = width;
                    window.Height = 500d;
                    window.UpdateLayout();
                    window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    window.UpdateLayout();
                    // The navigation is in the header, so pages get the full width
                    // (minus 32 DIP margins): 600 -> 568, 760 -> 728, 1280 -> 1232.
                    var expectedColumns = width == 600d ? 1 : width == 760d ? 2 : 3;
                    Assert.AreEqual(width == 600d ? 2 : expectedColumns, model.EnvironmentColumnCount);
                    Assert.AreEqual(expectedColumns, model.HomeServiceColumnCount);
                    Assert.IsTrue(model.VisibleProductRows.All(row =>
                        expectedColumns >= 2 || row.SecondColumnWidth.Value == 0d));

                    // Page toolbars have no title to wrap under, so the search
                    // boxes stay on one row and keep a usable width at every size.
                    var siteSearch = (FrameworkElement)window.FindName("WebsiteSearchHost");
                    Assert.AreEqual(0, Grid.GetRow(siteSearch));
                    var productSearch = (FrameworkElement)window.FindName("ProductsSearchHost");
                    Assert.AreEqual(0, Grid.GetRow(productSearch));
                    var storeStatus = (FrameworkElement)window.FindName("ProductStoreStatusText");
                    Assert.AreEqual(width < 1000d ? Visibility.Collapsed : Visibility.Visible, storeStatus.Visibility,
                        "窄窗口的产品工具栏应隐藏状态文字，为搜索框留出空间。");

                    logs.Visibility = Visibility.Visible;
                    window.UpdateLayout();
                    var logScroll = (ScrollViewer)logs.FindName("LogPageScroll");
                    var logActions = (FrameworkElement)logs.FindName("LogActions");
                    Assert.IsTrue(logScroll.ExtentWidth <= logScroll.ViewportWidth + 2d,
                        $"{width} DIP 的日志页面出现横向溢出。");
                    Assert.AreEqual(logScroll.ActualWidth < 760d ? 1 : 0, Grid.GetRow(logActions),
                        "窄屏时日志操作按钮应换到文件列表下方。");
                    logs.Visibility = Visibility.Collapsed;
                }
            }
            finally { window.Close(); }
        });
    }

    [TestMethod]
    public void AccountAndSettingsReflowAndRecoverAcrossRepeatedResize()
    {
        Exception? failure = null;
        using var completed = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            MainWindow? window = null;
            try
            {
                window = CreateUiTestWindow();
                window.Show();
                var account = (AccountApiPage)window.FindName("AccountApiPageControl");
                var settings = (ScrollViewer)window.FindName("SettingsPage");
                var settingsScrollBarStyle = settings.Resources[typeof(ScrollBar)] as Style;
                Assert.IsNotNull(settingsScrollBarStyle,
                    "面板设置外层滚动条必须显式使用软件自带样式。");
                Assert.IsNotNull(settingsScrollBarStyle!.BasedOn,
                    "面板设置外层滚动条必须基于软件自带滚动条样式。");
                var appearance = (Border)window.FindName("AppearanceSettingsCard");
                double? wideGeneralHeight = null, wideStartupHeight = null;
                var startup = (Border)window.FindName("StartupSettingsCard");
                double? wideHeight = null;
                foreach (var width in new[] { 1440d, 1024d, 1280d, 1024d, 1440d })
                {
                    window.Width = width;
                    window.Height = 720d;
                    account.Visibility = Visibility.Visible;
                    settings.Visibility = Visibility.Visible;
                    window.UpdateLayout();
                    window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    window.UpdateLayout();

                    var metrics = (Grid)account.FindName("MetricsGrid");
                    var connection = (Grid)account.FindName("ConnectionGrid");
                    var diagnostics = (Grid)account.FindName("DiagnosticsGrid");
                    var scroll = (ScrollViewer)account.FindName("PageScroll");
                    var narrow = width == 1024d;
                    Assert.IsTrue(metrics.ColumnDefinitions.Count >= 2 && metrics.ColumnDefinitions.Count <= 4);
                    Assert.IsTrue(connection.ColumnDefinitions.Count >= 1 && connection.ColumnDefinitions.Count <= 2);
                    Assert.IsTrue(diagnostics.ColumnDefinitions.Count >= 1 && diagnostics.ColumnDefinitions.Count <= 2);
                    Assert.IsTrue(scroll.ExtentWidth <= scroll.ViewportWidth + 1d,
                        "账号 API 不应产生横向溢出。");
                    scroll.ScrollToBottom();
                    window.UpdateLayout();
                    var bottomCard = (FrameworkElement)diagnostics.Children[1];
                    var bottom = bottomCard.TransformToAncestor(scroll)
                        .Transform(new Point(0d, bottomCard.ActualHeight));
                    Assert.IsTrue(bottom.Y <= scroll.ActualHeight + 1d,
                        "日志卡片底部必须可以通过纵向滚动到达。");
                    var general = (Border)window.FindName("GeneralSettingsCard");
                    if (narrow)
                    {
                        Assert.IsTrue(double.IsNaN(general.Height) && double.IsNaN(startup.Height),
                            "设置卡片高度由网格决定，不能写死。");
                    }
                    if (width == 1440d)
                    {
                        if (wideHeight.HasValue)
                        {
                            Assert.AreEqual(wideHeight.Value, appearance.ActualHeight, 1d,
                                "反复缩放后应恢复原来的卡片高度。");
                            Assert.AreEqual(wideGeneralHeight!.Value, general.ActualHeight, 1d,
                                "反复缩放后常规设置卡片高度不能累积增长。");
                            Assert.AreEqual(wideStartupHeight!.Value, startup.ActualHeight, 1d,
                                "反复缩放后开机自启动卡片高度不能累积增长。");
                        }
                        var columns = (Grid)general.Parent;
                        var appearanceBottom = appearance.TransformToAncestor(columns).Transform(new Point(0d, appearance.ActualHeight)).Y;
                        var startupBottom = startup.TransformToAncestor(columns).Transform(new Point(0d, startup.ActualHeight)).Y;
                        Assert.AreEqual(appearanceBottom, startupBottom, 1.01d, "宽窗口设置页左右两列底边应对齐。");
                        wideHeight = appearance.ActualHeight;
                        wideGeneralHeight = general.ActualHeight;
                        wideStartupHeight = startup.ActualHeight;
                    }
                }
            }
            catch (Exception ex) { failure = ex; }
            finally { window?.Close(); completed.Set(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.IsTrue(completed.Wait(TimeSpan.FromSeconds(30)), "页面重排测试超时。");
        if (failure is not null) Assert.Fail(failure.ToString());
    }

    [TestMethod]
    public void MainWindowResponsiveSurfaceUsesNativeScaleAtEverySupportedSize()
    {
        Exception? failure = null;
        var completed = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            MainWindow? window = null;
            try
            {
                window = CreateUiTestWindow();
                window.Show();

                var timer = typeof(MainWindow)
                    .GetField("_timer", BindingFlags.Instance | BindingFlags.NonPublic)?
                    .GetValue(window) as DispatcherTimer;
                timer?.Stop();

                var sizes = new[]
                {
                    new Size(1088d, 643d),
                    new Size(1024d, 640d),
                    new Size(1440d, 900d),
                    new Size(1600d, 820d),
                    new Size(1280d, 1000d)
                };

                foreach (var size in sizes)
                {
                    window.WindowState = WindowState.Normal;
                    window.Width = size.Width;
                    window.Height = size.Height;
                    window.UpdateLayout();
                    window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    window.UpdateLayout();

                    var viewbox = (Viewbox)window.FindName("MainViewbox");
                    var surface = (Grid)window.FindName("DesignSurface");

                    Assert.AreEqual(Stretch.None, viewbox.Stretch,
                        "主窗口不得再整体缩放视觉树，否则小字号会落在非整数像素上。");
                    Assert.AreEqual(HorizontalAlignment.Stretch, viewbox.HorizontalAlignment);
                    Assert.AreEqual(VerticalAlignment.Stretch, viewbox.VerticalAlignment);
                    Assert.AreEqual(viewbox.ActualWidth, surface.ActualWidth, 1.0d,
                        $"{size.Width}x{size.Height} 下设计面必须按 1:1 填满视口宽度。");
                    Assert.AreEqual(viewbox.ActualHeight, surface.ActualHeight, 1.0d,
                        $"{size.Width}x{size.Height} 下设计面必须按 1:1 填满视口高度。");

                    Assert.AreEqual(TextFormattingMode.Display, TextOptions.GetTextFormattingMode(surface));
                    Assert.AreEqual(TextRenderingMode.ClearType, TextOptions.GetTextRenderingMode(surface));
                    Assert.AreEqual(TextHintingMode.Fixed, TextOptions.GetTextHintingMode(surface));
                    Assert.AreEqual(ClearTypeHint.Enabled, RenderOptions.GetClearTypeHint(surface));
                }

                var contentHost = (Grid)((FrameworkElement)window.FindName("PageFocusSentinel")).Parent;
                var accountPage = (FrameworkElement)window.FindName("AccountApiPageControl");
                var logPage = (FrameworkElement)window.FindName("LogViewerPageControl");
                Assert.AreSame(contentHost, accountPage.Parent,
                    "账号 API 页面必须直接参与主内容区布局，不能再套强制滚动宿主。");
                Assert.AreSame(contentHost, logPage.Parent,
                    "日志页面必须直接参与主内容区布局，不能再套强制滚动宿主。");
                Assert.IsFalse(accountPage.Parent is ScrollViewer);
                Assert.IsFalse(logPage.Parent is ScrollViewer);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                window?.Close();
                completed.Set();
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        Assert.IsTrue(completed.Wait(TimeSpan.FromSeconds(20)), "原生像素响应式主窗口渲染测试超时。");
        if (failure is not null)
        {
            Assert.Fail($"原生像素响应式主窗口布局验证失败：{failure}");
        }
    }

    [TestMethod]
    public void CompactShellKeepsTopNavigationAndPagesInsideViewport()
    {
        Exception? failure = null;
        var completed = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            MainWindow? window = null;
            try
            {
                window = CreateUiTestWindow();
                window.Show();
                window.Width = 1024d;
                window.Height = 640d;
                window.UpdateLayout();
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();

                // Like the original ITMC panel, navigation sits in the header,
                // so pages get the full window width.
                var header = (Border)window.FindName("HeaderBar");
                var navRail = (Grid)window.FindName("NavRail");
                Assert.AreEqual(0, Grid.GetRow(header));
                Assert.IsTrue(navRail.IsDescendantOf(header), "导航应位于顶部标题栏中。");
                var navItems = (StackPanel)window.FindName("NavItemsPanel");
                Assert.AreEqual(Orientation.Horizontal, navItems.Orientation, "顶部导航应横向排列。");
                Assert.IsTrue(navItems.Children.OfType<RadioButton>().All(button =>
                        !string.IsNullOrEmpty(button.Content as string)),
                    "1024 宽度下顶部导航应显示文字标签。");
                var lastNav = navItems.Children.OfType<RadioButton>().Last();
                var lastRight = lastNav.TransformToAncestor(header).Transform(new Point(lastNav.ActualWidth, 0d)).X;
                Assert.IsTrue(lastRight <= header.ActualWidth - 120d, "导航不能压到右上角窗口按钮。");
                var pageSentinelHost = (Grid)((Border)window.FindName("PageFocusSentinel")).Parent;
                Assert.AreEqual(header.ActualWidth - 32d, pageSentinelHost.ActualWidth, 1d,
                    "页面内容应使用整个窗口宽度（仅保留边距）。");

                var pageSentinel = (Border)window.FindName("PageFocusSentinel");
                Assert.AreEqual(new Thickness(16d), ((Grid)pageSentinel.Parent).Margin,
                    "低高度或窄窗口应减少内容边距。");

                var homePage = (ScrollViewer)window.FindName("HomePage");
                Assert.IsNull(window.FindName("HomeSystemSummaryCard"),
                    "顶部导航已标明页面，首页不再显示系统概览标题卡；硬件信息在面板设置中。");
                var homeModel = (MainViewModel)window.DataContext;
                homeModel.Drives.Clear();
                foreach (var name in new[] { @"C:\", @"D:\", @"E:\", @"F:\" })
                {
                    homeModel.Drives.Add(new DriveItem(name, 90L << 30, 100L << 30));
                }
                window.UpdateLayout();
                var resourceCard = (Border)window.FindName("HomeResourceCard");
                Assert.IsTrue(double.IsNaN(resourceCard.Height), "资源卡片高度应随磁盘数量增长，不能写死而裁切磁盘。");
                var driveList = (ItemsControl)window.FindName("HomeDriveList");
                Assert.AreEqual(4, driveList.Items.Count);
                foreach (var item in driveList.Items)
                {
                    var row = (FrameworkElement)driveList.ItemContainerGenerator.ContainerFromItem(item);
                    var bottom = row.TransformToAncestor(resourceCard).Transform(new Point(0d, row.ActualHeight)).Y;
                    Assert.IsTrue(row.ActualHeight > 20d && bottom <= resourceCard.ActualHeight + 0.5d,
                        "每个磁盘行都必须完整显示在资源卡片内。");
                }
                Assert.IsTrue(homePage.ExtentHeight <= homePage.ViewportHeight + 3d,
                    $"1024x640 首页正常状态不应出现整页滚动；Extent={homePage.ExtentHeight}, Viewport={homePage.ViewportHeight}。");

                var environmentNav = navItems.Children
                    .OfType<RadioButton>()
                    .Single(button => string.Equals(button.CommandParameter as string, "Environment", StringComparison.Ordinal));
                environmentNav.IsChecked = true;
                window.UpdateLayout();
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();

                var environmentPage = (Grid)window.FindName("EnvironmentPage");
                var environmentItems = (ItemsControl)window.FindName("EnvironmentItemsControl");
                Assert.IsTrue(environmentPage.ActualWidth >= 880d,
                    $"顶部导航时环境页应获得足够横向空间；实际 {environmentPage.ActualWidth:N1}。");
                Assert.AreEqual(6, environmentItems.Items.Count);

                var logNav = navItems.Children
                    .OfType<RadioButton>()
                    .Single(button => string.Equals(button.CommandParameter as string, "Logs", StringComparison.Ordinal));
                logNav.IsChecked = true;
                window.UpdateLayout();
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();

                var logPage = (FrameworkElement)window.FindName("LogViewerPageControl");
                Assert.AreEqual(((Grid)pageSentinel.Parent).ActualHeight, logPage.ActualHeight, 2d,
                    "日志页应直接填满主内容区高度，而不是使用大于视口的最小高度触发整页滚动。");
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                window?.Close();
                completed.Set();
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        Assert.IsTrue(completed.Wait(TimeSpan.FromSeconds(20)), "紧凑布局一屏适配测试超时。");
        if (failure is not null)
        {
            Assert.Fail($"紧凑布局一屏适配验证失败：{failure}");
        }
    }

    [TestMethod]
    public void CompactShellRestoresFullNavigationAtWideSize()
    {
        Exception? failure = null;
        var completed = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            MainWindow? window = null;
            try
            {
                window = CreateUiTestWindow();
                window.Show();

                var applyResponsiveLayout = typeof(MainWindow).GetMethod(
                    "ApplyResponsiveLayout",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.IsNotNull(applyResponsiveLayout, "必须存在主窗口响应式布局入口。");

                var navItems = (StackPanel)window.FindName("NavItemsPanel");
                var brandText = (TextBlock)window.FindName("HeaderBrandText");
                bool IconOnly() => navItems.Children.OfType<RadioButton>().All(button =>
                    string.IsNullOrEmpty(button.Content as string));

                // The default ITMC-size window (800) keeps labels and the brand text.
                applyResponsiveLayout!.Invoke(window, new object[] { 800d, 632d });
                window.UpdateLayout();
                Assert.IsFalse(IconOnly(), "默认 800 宽度的顶部导航应显示文字标签。");
                Assert.AreEqual(Visibility.Visible, brandText.Visibility);

                applyResponsiveLayout.Invoke(window, new object[] { 660d, 480d });
                window.UpdateLayout();
                Assert.IsTrue(IconOnly(), "很窄的窗口中顶部导航应只显示图标。");
                Assert.AreEqual(Visibility.Collapsed, brandText.Visibility, "很窄的窗口应隐藏品牌文字。");
                Assert.IsTrue(navItems.Children.OfType<RadioButton>().All(button =>
                        !string.IsNullOrEmpty(button.ToolTip as string) &&
                        !string.IsNullOrEmpty(System.Windows.Automation.AutomationProperties.GetName(button))),
                    "仅图标导航必须保留提示文字和无障碍名称。");

                // Sweep the whole width range, growing and shrinking: the tiles stay
                // centred on the header and never touch the brand or window buttons.
                var header = (FrameworkElement)window.FindName("HeaderBar");
                var rail = (FrameworkElement)window.FindName("NavRail");
                var brand = (FrameworkElement)window.FindName("HeaderBrand");
                var windowButtons = (FrameworkElement)window.FindName("HeaderWindowButtons");
                double Left(FrameworkElement element) => element.TransformToAncestor(header).Transform(new Point(0d, 0d)).X;
                var widths = Enumerable.Range(0, 21).Select(step => 600d + step * 50d).ToList();
                widths.AddRange(Enumerable.Reverse(widths));
                foreach (var width in widths)
                {
                    applyResponsiveLayout.Invoke(window, new object[] { width, 632d });
                    window.UpdateLayout();
                    var railLeft = Left(rail);
                    var railRight = railLeft + rail.ActualWidth;
                    Assert.AreEqual(header.ActualWidth / 2d, railLeft + rail.ActualWidth / 2d, 1d,
                        $"{width} 宽度下顶部导航应在窗口居中。");
                    Assert.IsTrue(railLeft >= Left(brand) + brand.ActualWidth - 0.5d,
                        $"{width} 宽度下顶部导航不能压住左侧图标。");
                    Assert.IsTrue(railRight <= Left(windowButtons) + 0.5d,
                        $"{width} 宽度下顶部导航不能压住窗口按钮。");
                    Assert.AreEqual(rail.ActualWidth, navItems.ActualWidth, 0.5d,
                        $"{width} 宽度下导航项不能被裁切。");
                }

                applyResponsiveLayout.Invoke(window, new object[] { 1440d, 900d });
                window.UpdateLayout();
                Assert.IsFalse(IconOnly(), "从紧凑窗口恢复宽窗口后必须恢复导航文字。");
                Assert.AreEqual(Visibility.Visible, brandText.Visibility);

                var general = (FrameworkElement)window.FindName("GeneralSettingsCard");
                var startup = (FrameworkElement)window.FindName("StartupSettingsCard");
                Assert.AreSame(window.FindName("SettingsCardsGrid"), general.Parent);
                Assert.AreSame(general.Parent, startup.Parent);
                Assert.AreEqual(1, Grid.GetColumn(general));
                Assert.AreEqual(2, Grid.GetRowSpan(general), "数据库工具应跨左列系统信息与存储两行。");
                var systemInfo = (FrameworkElement)window.FindName("SystemInfoSettingsCard");
                Assert.AreEqual(0, Grid.GetColumn(systemInfo));
                Assert.AreEqual(0, Grid.GetRow(systemInfo), "系统信息应位于设置页左列顶部。");
                Assert.AreEqual(1, Grid.GetColumn(startup),
                    "宽窗口应保持设置页双列布局。");

                applyResponsiveLayout.Invoke(window, new object[] { 660d, 480d });
                window.UpdateLayout();
                Assert.AreEqual(0, Grid.GetColumn(startup), "很窄的窗口应把设置卡片排成一列。");
                Assert.AreEqual(1, Grid.GetRowSpan(general));
                Assert.AreEqual(4, Grid.GetRow(startup), "单列时开机自启动排在最后。");
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                window?.Close();
                completed.Set();
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        Assert.IsTrue(completed.Wait(TimeSpan.FromSeconds(20)), "宽窄窗口恢复测试超时。");
        if (failure is not null)
        {
            Assert.Fail($"宽窄窗口恢复验证失败：{failure}");
        }
    }

    [TestMethod]
    public void TextScalingAuditKeepsOnlyNonTextVisualScaling()
    {
        var responsiveSource = ReadRepositoryFile("MainWindow.ResponsiveLayout.cs");
        StringAssert.Contains(responsiveSource, "MainViewbox.Stretch = Stretch.None");
        Assert.IsFalse(responsiveSource.Contains("viewportWidth / ResponsiveWindowSizing.MainDesignWidth"),
            "主窗口不应再计算整棵视觉树的缩放比例。");
        Assert.IsFalse(responsiveSource.Contains("WrapEmbeddedPage"),
            "账号 API 与日志页不能再被额外 ScrollViewer 包裹。");

        var densitySource = ReadRepositoryFile("MainWindow.ResponsivePageDensity.cs");
        StringAssert.Contains(densitySource, "ChooseHeaderLayout");
        StringAssert.Contains(densitySource, "ResponsiveDensity.SetIsCompact(this, compactPageDensity)");
        Assert.IsFalse(densitySource.Contains("FindFirstVisualChild"), "页面密度应由 XAML 声明，不能再在视觉树里按尺寸查找控件。");

        var logPageXaml = ReadRepositoryFile("LogViewerPage.xaml");
        Assert.IsFalse(logPageXaml.Contains("MinHeight=\"620\""),
            "日志页不能再通过固定 620 高度强制整页滚动。");

        var templates = ReadRepositoryFile("Resources/MainWindowTemplates.xaml");
        var viewboxCount = templates.Split(new[] { "<Viewbox" }, StringSplitOptions.None).Length - 1;
        Assert.AreEqual(1, viewboxCount,
            "共享模板中只允许保留已安装完成图标的矢量 Viewbox，不应使用 Viewbox 缩放文本。");
        StringAssert.Contains(templates, "<Canvas Width=\"1024\" Height=\"1024\">");

        var marquee = ReadRepositoryFile("MarqueeText.cs");
        StringAssert.Contains(marquee, "SnapToDevicePixel");
        StringAssert.Contains(marquee, "TextRenderingMode.ClearType");

        var modal = ReadRepositoryFile("PanelModalWindow.cs");
        StringAssert.Contains(modal, "TextFormattingMode.Display");
        StringAssert.Contains(modal, "ClearTypeHint.Enabled");
    }
}
