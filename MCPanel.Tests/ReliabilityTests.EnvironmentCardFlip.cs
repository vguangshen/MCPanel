using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MCPanel.Tests;

public sealed partial class ReliabilityTests
{
    [TestMethod]
    public void NginxActionsFitTheFixedEnvironmentCard()
    {
        RunEnvironmentCardUiTest(() =>
        {
            var window = CreateUiTestWindow();
            try
            {
                var items = ShowInstalledEnvironmentCards(window);
                var card = EnvironmentCardBorders(items).Single(element => ((EnvironmentItem)element.DataContext).Kind == EnvironmentKind.Nginx);
                var nginx = (EnvironmentItem)card.DataContext;
                foreach (var rollback in new[] { false, true })
                {
                    nginx.ApplyRuntimeState(new EnvironmentRuntimeState(true, true, "正在运行", RuntimeStatusKind.Running,
                        NginxVersion: rollback ? NginxUpgrade.Target : "1.17.8.1",
                        NginxAction: rollback ? NginxUpgrade.Rollback : NginxUpgrade.Upgrade));
                    PumpEnvironmentCardUi(window);
                    var action = FindVisualChildren<Button>(card).Single(button =>
                        button.IsVisible && Equals(button.Content, rollback ? "回滚" : "升级"));
                    var rect = action.TransformToAncestor(card).TransformBounds(new Rect(action.RenderSize));
                    Assert.IsTrue(action.IsEnabled && rect.Width > 0 && rect.Height > 0 &&
                        rect.Right <= card.ActualWidth + 1 && rect.Bottom <= card.ActualHeight + 1);
                    SaveVectorIconPreview(window, 800, 632, rollback ? "nginx-rollback" : "nginx-upgrade");
                }
            }
            finally { window.Close(); }
        });
    }

    [TestMethod]
    public void TomcatBackContentCannotStretchEnvironmentCards()
    {
        RunEnvironmentCardUiTest(() =>
        {
            var window = CreateUiTestWindow();
            try
            {
                var items = ShowInstalledEnvironmentCards(window);
                var cards = EnvironmentCardBorders(items);
                var before = CaptureEnvironmentCardBounds(items);
                var outerScroll = FindVisualChildren<ScrollViewer>((Grid)window.FindName("EnvironmentPage")).First();
                var beforeExtent = outerScroll.ExtentHeight;
                var tomcat = (EnvironmentItem)cards.Single(card => ((EnvironmentItem)card.DataContext).Kind == EnvironmentKind.Tomcat).DataContext;
                var tomcatCard = cards.Single(card => ReferenceEquals(card.DataContext, tomcat));
                for (var index = 0; index < 24; index++)
                {
                    var id = index switch
                    {
                        22 => "PT1002",
                        23 => "YT00129",
                        _ => "card-layout-test-" + index
                    };
                    tomcat.TomcatPorts.Add(new TomcatPortItem(new TomcatProductDeploymentInfo(
                        id, "Catalina" + (9000 + index), "Catalina", "webapps", "/" + id,
                        @"C:\MCPanel-layout-fixture", 9000 + index, "http://localhost/" + id)));
                }

                foreach (var flipped in new[] { false, true, false, true })
                {
                    tomcat.IsFlipped = flipped;
                    PumpEnvironmentCardUi(window);
                    AssertEnvironmentCardBounds(before, CaptureEnvironmentCardBounds(items));
                    Assert.AreEqual(beforeExtent, outerScroll.ExtentHeight, 1d,
                        "Back content must not enlarge the outer page's scrolling extent.");
                    if (!flipped) continue;
                    var innerScroll = FindVisualChildren<ScrollViewer>(tomcatCard).Single(scroll =>
                        scroll.IsVisible && scroll.Content is ItemsControl content && ReferenceEquals(content.ItemsSource, tomcat.TomcatPorts));
                    Assert.IsTrue(innerScroll.ViewportHeight > 20d && innerScroll.ScrollableHeight > 0d,
                        "Long port lists must scroll inside the card.");
                    innerScroll.ScrollToBottom();
                    PumpEnvironmentCardUi(window);
                    Assert.AreEqual(innerScroll.ScrollableHeight, innerScroll.VerticalOffset, 1d);
                    foreach (var port in tomcat.TomcatPorts.Skip(22))
                    {
                        AssertTomcatProductPortRow(tomcatCard, port);
                    }
                    var lastEditor = FindVisualChildren<TextBox>(tomcatCard)
                        .Single(editor => ReferenceEquals(editor.DataContext, tomcat.TomcatPorts.Last()));
                    var point = lastEditor.TransformToAncestor(innerScroll).Transform(new Point());
                    Assert.IsTrue(point.Y >= -1d && point.Y + lastEditor.ActualHeight <= innerScroll.ActualHeight + 1d,
                        "The last port must remain reachable within the card's scroll viewport.");
                }

                AssertEnvironmentCardBounds(before, CaptureEnvironmentCardBounds(items));
            }
            finally { window.Close(); }
        });
    }

    [DataTestMethod]
    [DataRow(EnvironmentKind.MySql)]
    [DataRow(EnvironmentKind.SqlServer)]
    [DataRow(EnvironmentKind.Tomcat)]
    public void ActualFlipClicksPreserveCardBoundsAndIgnoreReentry(EnvironmentKind kind)
    {
        RunEnvironmentCardUiTest(() =>
        {
            var window = CreateUiTestWindow();
            try
            {
                var items = ShowInstalledEnvironmentCards(window);
                var card = EnvironmentCardBorders(items).Single(element => ((EnvironmentItem)element.DataContext).Kind == kind);
                var item = (EnvironmentItem)card.DataContext;
                var before = CaptureEnvironmentCardBounds(items);
                for (var attempt = 0; attempt < 4; attempt++)
                {
                    var initialFace = item.IsFlipped;
                    var flip = FindVisualChildren<Button>(card).Single(button => button.IsVisible && Equals(button.Content, "\uE8AB"));
                    flip.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.IsTrue(item.IsFlipAnimating, "The actual template click must start the flip handler.");
                    flip.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    WaitForEnvironmentCardFlip(window, item);
                    Assert.AreEqual(!initialFace, item.IsFlipped, "A second click during the animation must be ignored.");
                    AssertEnvironmentCardBounds(before, CaptureEnvironmentCardBounds(items));
                    var scale = (ScaleTransform)card.RenderTransform;
                    Assert.AreEqual(1d, scale.ScaleX, 0.001d);
                    Assert.AreEqual(1d, scale.ScaleY, 0.001d);
                }
            }
            finally { window.Close(); }
        });
    }

    [DataTestMethod]
    [DataRow(EnvironmentKind.MySql)]
    [DataRow(EnvironmentKind.SqlServer)]
    public void CredentialBackFaceKeepsLongValuesWithinCard(EnvironmentKind kind)
    {
        RunEnvironmentCardUiTest(() =>
        {
            var window = CreateUiTestWindow();
            try
            {
                var items = ShowInstalledEnvironmentCards(window);
                var card = EnvironmentCardBorders(items).Single(element => ((EnvironmentItem)element.DataContext).Kind == kind);
                var item = (EnvironmentItem)card.DataContext;
                var before = CaptureEnvironmentCardBounds(items);
                var fields = FindVisualChildren<ItemsControl>(card).Single(control => control.ItemsSource is IEnumerable<CredentialField>);
                fields.ItemsSource = Enumerable.Range(0, 12).Select(index =>
                    new CredentialField("测试字段 " + index, new string('x', 300), CredentialEditKind.Password)).ToArray();
                item.IsFlipped = true;
                PumpEnvironmentCardUi(window);
                AssertEnvironmentCardBounds(before, CaptureEnvironmentCardBounds(items));
                var scroll = FindVisualChildren<ScrollViewer>(card).Single(viewer => viewer.IsVisible);
                Assert.IsTrue(scroll.ScrollableHeight > 0d && scroll.ViewportWidth > 0d);
                scroll.ScrollToBottom();
                PumpEnvironmentCardUi(window);
                Assert.AreEqual(scroll.ScrollableHeight, scroll.VerticalOffset, 1d);
                var connect = FindVisualChildren<Button>(card).Single(button => button.IsVisible && Equals(button.Content, "连接工具"));
                var point = connect.TransformToAncestor(card).Transform(new Point());
                Assert.IsTrue(point.X >= 0d && point.Y >= 0d &&
                    point.X + connect.ActualWidth <= card.ActualWidth + 1d &&
                    point.Y + connect.ActualHeight <= card.ActualHeight + 1d,
                    "The connection action must remain inside the card.");
            }
            finally { window.Close(); }
        });
    }

    private static void AssertTomcatProductPortRow(Border card, TomcatPortItem port)
    {
        var productCode = FindVisualChildren<TextBlock>(card).Single(text =>
            ReferenceEquals(text.DataContext, port) && text.Text == port.ProductId);
        var textWidth = new FormattedText(productCode.Text, CultureInfo.CurrentUICulture, productCode.FlowDirection,
            new Typeface(productCode.FontFamily, productCode.FontStyle, productCode.FontWeight, productCode.FontStretch),
            productCode.FontSize, productCode.Foreground, VisualTreeHelper.GetDpi(productCode).PixelsPerDip).Width;
        Assert.IsTrue(productCode.ActualWidth + 1d >= textWidth,
            $"Product code {port.ProductId} must fit without clipping or ellipsis.");

        var startupButton = FindVisualChildren<Button>(card).Single(button =>
            ReferenceEquals(button.DataContext, port) && Equals(button.Content, "\uE71A"));
        Assert.AreEqual("下次启动时跳过", startupButton.ToolTip);
        Assert.AreEqual("\uE71A", FindVisualChildren<PanelIcon>(startupButton).Single().Text);

        port.IsStartupPaused = true;
        card.UpdateLayout();
        Assert.AreEqual("下次启动时加载", startupButton.ToolTip);
        Assert.AreEqual("\uE768", startupButton.Content);
        Assert.AreEqual("\uE768", FindVisualChildren<PanelIcon>(startupButton).Single().Text);

        port.IsStartupPaused = false;
        card.UpdateLayout();
    }

    private static ItemsControl ShowInstalledEnvironmentCards(MainWindow window)
    {
        window.Show();
        PumpEnvironmentCardUi(window);
        CheckEnvironmentCardViewport(window);
        foreach (var item in ((MainViewModel)window.DataContext).EnvironmentItems) item.IsInstalled = true;
        FindVisualChildren<RadioButton>(window).Single(button => Equals(button.CommandParameter, "Environment")).IsChecked = true;
        PumpEnvironmentCardUi(window);
        return (ItemsControl)window.FindName("EnvironmentItemsControl");
    }

    private static void CheckEnvironmentCardViewport(MainWindow window)
    {
        PumpEnvironmentCardUi(window);
        Assert.AreEqual(3, ((MainViewModel)window.DataContext).EnvironmentColumnCount);
    }

    private static Border[] EnvironmentCardBorders(DependencyObject items) =>
        FindVisualChildren<Border>(items).Where(border => border.Name == "EnvironmentCard").ToArray();

    private static Dictionary<EnvironmentKind, Rect> CaptureEnvironmentCardBounds(ItemsControl items) =>
        EnvironmentCardBorders(items).ToDictionary(card => ((EnvironmentItem)card.DataContext).Kind,
            card => new Rect(card.TranslatePoint(new Point(), items), card.RenderSize));

    private static void AssertEnvironmentCardBounds(Dictionary<EnvironmentKind, Rect> expected, Dictionary<EnvironmentKind, Rect> actual)
    {
        Assert.AreEqual(6, actual.Count);
        foreach (var pair in expected)
        {
            var current = actual[pair.Key];
            Assert.AreEqual(pair.Value.Width, current.Width, 1d, pair.Key + " width changed after flipping.");
            Assert.AreEqual(pair.Value.Height, current.Height, 1d, pair.Key + " height changed after flipping.");
            Assert.AreEqual(pair.Value.X, current.X, 1d, pair.Key + " horizontal position changed after flipping.");
            Assert.AreEqual(pair.Value.Y, current.Y, 1d, pair.Key + " vertical position changed after flipping.");
        }
    }

    private static void PumpEnvironmentCardUi(MainWindow window)
    {
        window.UpdateLayout();
        window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        window.UpdateLayout();
    }

    private static void WaitForEnvironmentCardFlip(MainWindow window, EnvironmentItem item)
    {
        var frame = new DispatcherFrame();
        var deadline = DateTime.UtcNow.AddSeconds(5);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
        timer.Tick += (_, _) => { if (!item.IsFlipAnimating || DateTime.UtcNow >= deadline) frame.Continue = false; };
        timer.Start();
        try { Dispatcher.PushFrame(frame); }
        finally { timer.Stop(); }
        Assert.IsFalse(item.IsFlipAnimating, "Card animation did not finish.");
        PumpEnvironmentCardUi(window);
    }

    private static void RunEnvironmentCardUiTest(Action action)
    {
        Exception? failure = null;
        using var completed = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            try { action(); }
            catch (Exception error) { failure = error; }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); completed.Set(); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.IsTrue(completed.Wait(TimeSpan.FromSeconds(45)), "Environment card UI regression timed out.");
        if (failure is not null) Assert.Fail(failure.ToString());
    }
}
