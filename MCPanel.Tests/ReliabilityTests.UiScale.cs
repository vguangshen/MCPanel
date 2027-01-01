using System;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MCPanel.Tests;

public sealed partial class ReliabilityTests
{
    [DataTestMethod]
    [DataRow(1920d, 1040d)]
    [DataRow(3840d, 2100d)]
    [DataRow(5120d, 2800d)]
    [DataRow(1280d, 720d)]
    [DataRow(640d, 380d)]
    public void MonitorChangesNeverEnlargeOrDistortTheDefaultPanel(double width, double height)
    {
        var area = new Rect(0, 0, width, height);
        var bounds = ResponsiveWindowSizing.DefaultBounds(area);
        Assert.IsTrue(area.Contains(bounds));
        Assert.IsTrue(bounds.Width <= 800 && bounds.Height <= 632);
        Assert.AreEqual(800d / 632d, bounds.Width / bounds.Height, 0.01);
        if (width >= 800 && height >= 632) Assert.AreEqual(new Size(800, 632), bounds.Size);
    }

    [TestMethod]
    public void ScaledPopupsAreNotScaledTwice()
    {
        // WPF already draws a Popup with its placement target's scale. Adding the
        // interface scale again made menus and drop-downs twice as large and
        // pushed them off the window on large screens.
        var popups = RepositorySource.ApplicationFiles("*.xaml")
            .SelectMany(file => XDocument.Load(file).Descendants()
                .Where(element => element.Name.LocalName == "Popup")
                .Select(element => (file, element))).ToArray();
        Assert.IsTrue(popups.Length > 0, "No application popup templates found.");
        foreach (var (file, popup) in popups)
        {
            Assert.IsFalse(popup.DescendantsAndSelf().Attributes().Any(a => a.Value.Contains("UiScaleTransform")),
                file + ": popup content must not add the interface scale.");
        }

        var theme = XDocument.Parse(ReadRepositoryFile("Resources/PanelTheme.xaml"));
        var tooltip = theme.Descendants().Single(e => e.Name.LocalName == "Style" && (string?)e.Attribute("TargetType") == "ToolTip");
        Assert.IsTrue(tooltip.Elements().Any(e => e.Name.LocalName == "Setter" &&
            (string?)e.Attribute("Property") == "LayoutTransform" && (string?)e.Attribute("Value") == "{DynamicResource UiScaleTransform}"),
            "Tool tips do not inherit the scale and keep their own.");

        RunWebsiteUiTest(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            var window = CreateUiTestWindow();
            try
            {
                window.Show();
                WaitOnDispatcher(System.Threading.Tasks.Task.Delay(1500));
                ((StackPanel)window.FindName("NavItemsPanel")).Children.OfType<RadioButton>()
                    .Single(button => (button.CommandParameter as string) == "Sites").IsChecked = true;
                WaitOnDispatcher(System.Threading.Tasks.Task.Delay(300));
                var menu = (Popup)window.FindName("PlatformBindingMenu");
                var button = (FrameworkElement)window.FindName("BindPlatformButton");
                menu.IsOpen = true;
                WaitOnDispatcher(System.Threading.Tasks.Task.Delay(300));
                var content = (FrameworkElement)menu.Child;
                double ScreenScale(FrameworkElement element) =>
                    (element.PointToScreen(new Point(element.ActualWidth, 0)).X - element.PointToScreen(new Point(0, 0)).X) / element.ActualWidth;
                Assert.AreEqual(ScreenScale(button), ScreenScale(content), 0.01d,
                    "The menu must be drawn at the same scale as the button it opens from.");
                menu.IsOpen = false;
            }
            finally
            {
                window.Close();
                PanelUiScale.Set(1d);
            }
        });
    }}
