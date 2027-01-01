using System;
using System.Windows;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MCPanel.Tests;

public sealed partial class ReliabilityTests
{
    /// <summary>The original ITMC panel (YunClient.exe) opens with an 800x632 client area.</summary>
    private const double ItmcWidth = 800d;
    private const double ItmcHeight = 632d;

    /// <summary>
    /// Work areas in DIPs (screen minus a 40-48 px taskbar, divided by the
    /// display scale) for common setups.
    /// </summary>
    [DataTestMethod]
    [DataRow(1920d, 1040d, DisplayName = "1080p at 100%")]
    [DataRow(1536d, 824d, DisplayName = "1080p at 125%")]
    [DataRow(1440d, 912d, DisplayName = "2880x1920 at 200%")]
    [DataRow(1280d, 680d, DisplayName = "1280x720")]
    [DataRow(1920d, 1032d, DisplayName = "4K at 200%")]
    public void DefaultWindowOpensAtTheOriginalItmcPanelSize(double workWidth, double workHeight)
    {
        var workArea = new Rect(0, 0, workWidth, workHeight);
        var bounds = ResponsiveWindowSizing.DefaultBounds(workArea);

        Assert.AreEqual(ItmcWidth, bounds.Width, "The window must open as wide as the ITMC panel.");
        Assert.AreEqual(ItmcHeight, bounds.Height, "The window must open as tall as the ITMC panel.");
        AssertCentredInside(workArea, bounds);
    }

    [TestMethod]
    public void LargeMonitorDoesNotEnlargeTheDefaultWindow()
    {
        var bounds = ResponsiveWindowSizing.DefaultBounds(new Rect(0, 0, 2560, 1400));

        Assert.AreEqual(ItmcWidth, bounds.Width);
        Assert.AreEqual(ItmcHeight, bounds.Height);
    }

    [DataTestMethod]
    [DataRow(640d, 350d, DisplayName = "Small work area with high DPI")]
    [DataRow(1093d, 547d, DisplayName = "1366x768 at 125%")]
    [DataRow(800d, 560d, DisplayName = "1024x600 netbook at 125%")]
    public void SmallScreensShrinkTheItmcAspectToFit(double workWidth, double workHeight)
    {
        var workArea = new Rect(0, 0, workWidth, workHeight);
        var bounds = ResponsiveWindowSizing.DefaultBounds(workArea);

        Assert.AreEqual(ItmcWidth / ItmcHeight, bounds.Width / bounds.Height, 0.01d, "Shrinking must keep the 800:632 aspect.");
        AssertCentredInside(workArea, bounds);
    }

    [TestMethod]
    public void DefaultWindowFollowsAWorkAreaThatDoesNotStartAtTheOrigin()
    {
        // A secondary monitor left of the primary one, with a top taskbar.
        var workArea = new Rect(-1920, 40, 1920, 1040);
        var bounds = ResponsiveWindowSizing.DefaultBounds(workArea);
        AssertCentredInside(workArea, bounds);
    }

    [TestMethod]
    public void MainWindowXamlDefaultsMatchTheItmcPanel()
    {
        var xaml = System.IO.File.ReadAllText(RepositorySource.Resolve("MainWindow.xaml"));
        StringAssert.Contains(xaml, "ResizeMode=\"CanMinimize\"");
        StringAssert.Contains(xaml, "ResizeBorderThickness=\"0\"");
        Assert.IsFalse(xaml.Contains("MaximizeButton"));
        StringAssert.Contains(xaml, "Width=\"800\"");
        StringAssert.Contains(xaml, "Height=\"632\"");
    }

    private static void AssertCentredInside(Rect workArea, Rect bounds)
    {
        Assert.IsTrue(bounds.Left >= workArea.Left && bounds.Top >= workArea.Top &&
                      bounds.Right <= workArea.Right && bounds.Bottom <= workArea.Bottom,
            $"Window {bounds} must stay inside the work area {workArea}.");
        Assert.IsTrue(bounds.Width <= ItmcWidth && bounds.Height <= ItmcHeight);
        Assert.AreEqual(bounds.Left - workArea.Left, workArea.Right - bounds.Right, 1d, "The window must be centred horizontally.");
        Assert.AreEqual(bounds.Top - workArea.Top, workArea.Bottom - bounds.Bottom, 1d, "The window must be centred vertically, like the ITMC panel.");
    }
}
