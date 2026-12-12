using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MCPanel.Tests;

public partial class ReliabilityTests
{
    [TestMethod]
    public void DialogUi_WebsiteAndExpressFormsFitBrowseLabelsAndShareScrollbars()
    {
        RunWebsiteUiTest(() =>
        {
            using var frp = new FrpManager();
            Check(new GlobalWebsiteDialog(new EnvironmentRuntimeService(), frp), "从 SSL 证书库选择", 3);
            Check(new CustomWebsiteDialog(), "浏览", 2);
            Check(new ExpressSettingsDialog(new ExpressConfiguration(), ExpressEditor.Site), "浏览", 1);

            static void Check(Window dialog, string requiredLabel, int minimum)
            {
                try
                {
                    PanelThemeService.ApplyLocal(true, dialog.Resources);
                    dialog.Show();
                    dialog.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    dialog.UpdateLayout();
                    var buttons = FindVisualChildren<Button>(dialog)
                        .Where(b => b.Content is "浏览" or "从 SSL 证书库选择").ToArray();
                    Assert.IsTrue(buttons.Length >= minimum && buttons.Any(b => Equals(b.Content, requiredLabel)), dialog.Title);
                    foreach (var button in buttons)
                    {
                        Assert.AreSame(dialog.FindResource("BrowseDialogButton"), button.Style);
                        var text = new TextBlock
                        {
                            Text = (string)button.Content, FontFamily = button.FontFamily,
                            FontSize = button.FontSize, FontWeight = button.FontWeight
                        };
                        text.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                        var area = button.ActualWidth - button.Padding.Left - button.Padding.Right
                            - button.BorderThickness.Left - button.BorderThickness.Right;
                        Assert.IsTrue(area + 1 >= text.DesiredSize.Width, $"{dialog.Title} / {text.Text} 可用宽度 {area}，需要 {text.DesiredSize.Width}。");
                    }
                    var viewer = FindVisualChildren<ScrollViewer>(dialog).First();
                    var bar = (ScrollBar)viewer.Template.FindName("PART_VerticalScrollBar", viewer);
                    Assert.AreSame(((Style)dialog.FindResource("ModernVerticalScrollBar")).Setters.OfType<Setter>()
                        .Single(s => s.Property == Control.TemplateProperty).Value, bar.Template);
                    SaveVectorIconPreview(dialog, (int)dialog.ActualWidth, (int)dialog.ActualHeight, dialog.GetType().Name);
                }
                finally { dialog.Close(); }
            }
        });
    }

    [TestMethod]
    public void DialogUi_NestedWarningKeepsMainWindowThemeOwner()
    {
        RunWebsiteUiTest(() =>
        {
            var main = CreateUiTestWindow();
            try
            {
                main.Show();
                var binding = new PlatformBindingDialog(false) { Owner = main };
                binding.Show();
                var warning = new PanelMessageDialog("权限不足", "安装", MessageBoxButton.OK, MessageBoxImage.Warning)
                    { Owner = binding };
                warning.Show();
                Assert.AreSame(main, PanelDialogService.FindThemeOwner(warning));
                PanelThemeService.ApplyLocal(true, main.Resources);
                var before = ((SolidColorBrush)main.FindResource("PageBrush")).Color;
                warning.ApplyTheme(false);
                Assert.AreEqual(before, ((SolidColorBrush)main.FindResource("PageBrush")).Color);
                warning.ApplyTheme(true);
                Assert.AreEqual(((SolidColorBrush)warning.FindResource("DialogDangerBrush")).Color,
                    ((SolidColorBrush)warning.IconText.Foreground).Color);
            }
            finally { main.Close(); }
        });
    }

    [TestMethod]
    public void DialogUi_AllOwnedBusinessDialogsUseOneModalChromeAndScrim()
    {
        var modal = ReadRepositoryFile("PanelModalWindow.cs");
        var chrome = ReadRepositoryFile(Path.Combine("Resources", "PanelModalChrome.xaml"));
        var controls = ReadRepositoryFile(Path.Combine("Resources", "PanelDialogControls.xaml"));
        var productWebsite = ReadRepositoryFile("ProductWebsiteDialog.xaml");
        var main = ReadRepositoryFile("MainWindow.xaml");
        var environment = ReadRepositoryFile("MainWindow.Environment.cs");

        StringAssert.Contains(modal, "StandardCardWidth = 780d");
        StringAssert.Contains(modal, "StandardCardHeight = 482d");
        StringAssert.Contains(modal, "Color.FromArgb(0x78, 0x00, 0x00, 0x00)");
        StringAssert.Contains(chrome, "x:Key=\"PanelModalSurface\"");
        StringAssert.Contains(chrome, "<Setter Property=\"Width\" Value=\"780\" />");
        StringAssert.Contains(chrome, "<Setter Property=\"Height\" Value=\"482\" />");
        StringAssert.Contains(controls, "x:Key=\"BrowseDialogButton\"");
        StringAssert.Contains(controls, "CornerRadius=\"5\"");
        StringAssert.Contains(productWebsite, "Style=\"{StaticResource BrowseDialogButton}\"");

        // Message boxes and one-field prompts use the compact card that sizes to its text.
        StringAssert.Contains(chrome, "x:Key=\"PanelModalCompactSurface\"");
        var dialogs = RepositorySource.ApplicationFiles("*Dialog.xaml").ToArray();
        CollectionAssert.IsSubsetOf(new[] { "CustomWebsiteDialog.xaml", "ProductWebsiteDialog.xaml", "NginxProxyDialog.xaml",
            "PanelMessageDialog.xaml", "PanelInputDialog.xaml", "ExpressSettingsDialog.xaml" },
            dialogs.Select(path => Path.GetFileName(path)).ToArray());
        foreach (var path in dialogs)
        {
            var dialog = XDocument.Load(path).Root!;
            Assert.AreEqual(XName.Get("PanelModalWindow", "clr-namespace:MCPanel"), dialog.Name, path);
            var compact = Path.GetFileName(path) is "PanelMessageDialog.xaml" or "PanelInputDialog.xaml";
            var surface = dialog.Elements().Single(element => element.Name.LocalName == "Border");
            Assert.AreEqual(compact ? "{StaticResource PanelModalCompactSurface}" : "{StaticResource PanelModalSurface}",
                (string?)surface.Attribute("Style"), path);
        }

        StringAssert.Contains(main, "x:Name=\"DownloadQueueFlyoutLayer\"");
        Assert.IsFalse(main.Contains("<Popup x:Name=\"DownloadQueuePopup\"", StringComparison.Ordinal),
            "下载队列已改为主窗口内浮层，不应再创建独立 Popup HWND。");
        StringAssert.Contains(main, "Background=\"#78000000\"");
        StringAssert.Contains(main, "Visibility=\"{Binding InstallationProgress.IsVisible, Converter={StaticResource BooleanToVisibility}}\"");
        StringAssert.Contains(main, "Style=\"{StaticResource PanelModalSurface}\"");

        StringAssert.Contains(environment, "PanelInputDialog.CreatePortEditor(currentPort)");
        StringAssert.Contains(environment, "PanelInputDialog.CreatePasswordEditor()");
        Assert.IsFalse(environment.Contains("new Window", StringComparison.Ordinal),
            "Legacy ad-hoc MySQL windows must not bypass the unified modal system.");
    }

    [TestMethod]
    public void DialogUi_NoLegacyXamlWindowShellsRemainOutsideMainWindow()
    {
        var windows = RepositorySource.ApplicationFiles("*.xaml")
            .Where(path => XDocument.Load(path).Root?.Name.LocalName == "Window").ToArray();
        CollectionAssert.AreEqual(new[] { Path.Combine(RepositorySource.Root, "MainWindow.xaml") }, windows,
            "All application-owned XAML dialogs must derive from PanelModalWindow.");
    }
}
