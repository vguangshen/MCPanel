using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Xml.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MCPanel.Tests;

public sealed partial class ReliabilityTests
{
    [TestMethod]
    public void RemoteSessionOnlyNotifiesOnEntryAndFinalDisconnect()
    {
        var tracker = new RemoteSessionTracker();
        var now = new DateTime(2026, 12, 12, 9, 14, 0);
        Assert.IsNull(tracker.Observe(0, now));
        var first = tracker.Observe(1, now)!;
        Assert.IsTrue(first.Active);
        StringAssert.Contains(first.Message, "09:14");
        Assert.IsNull(tracker.Observe(null, now));
        Assert.IsNull(tracker.Observe(1, now));
        StringAssert.Contains(tracker.Observe(2, now)!.Message, "2 个");
        Assert.IsNull(tracker.Observe(1, now));
        Assert.IsFalse(tracker.Observe(0, now)!.Active);
        Assert.IsNull(tracker.Observe(0, now));
        Assert.IsTrue(tracker.Observe(1, now)!.Active);
    }

    [TestMethod]
    public void RemoteSessionServerOrderAndFallback()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "MCPanel.csproj"))) dir = dir.Parent;
        var settings = XDocument.Load(Path.Combine(dir!.FullName, "App.config")).Root!.Element("appSettings")!
            .Elements("add").ToDictionary(x => (string)x.Attribute("key")!, x => (string)x.Attribute("value")!);
        string Read(string k) => settings.TryGetValue(k, out var value) ? value : "";
        var preset = RustDeskService.DeploymentServer(Read);
        Assert.AreEqual("rustdesk.mcgo.app", preset.IdServer);
        Assert.AreEqual("rustdesk.mcgo.app:21117", preset.RelayServer);
        Assert.AreEqual(32, Convert.FromBase64String(preset.Key).Length);
        Assert.IsTrue(RustDeskService.IsValidForInstallation(preset));
        Assert.IsFalse(RustDeskService.IsValidForInstallation(preset with { IdServer = "host:99999" }));
        Assert.IsFalse(RustDeskService.IsValidForInstallation(preset with { Key = "bad" }));
        Assert.IsTrue(RustDeskService.DeploymentServer(_ => "").UsesPublicServer);
        settings["RustDesk.IdServer"] = "school.example";
        var custom = RustDeskService.DeploymentServer(Read);
        Assert.AreEqual("school.example", custom.IdServer);
        Assert.AreEqual("", custom.RelayServer);
        Assert.AreEqual("", custom.Key);
        var root = CreateTemporaryDirectory();
        try
        {
            using var client = new HttpClient();
            using var service = new RustDeskService(root, client);
            var initial = service.LoadSettings(out var defaults);
            Assert.IsTrue(defaults);
            Assert.AreEqual(RustDeskService.DeploymentServer().IdServer, initial.IdServer);

            // Retain settings written by the old server editor, including an explicit public server.
            var path = Path.Combine(root, "settings.json");
            File.WriteAllText(path, """{"IdServer":"school.example","RelayServer":"relay.example:21117","ApiServer":"","Key":"AbC="}""");
            var stored = service.LoadSettings(out defaults);
            Assert.IsFalse(defaults);
            Assert.AreEqual(custom.IdServer, stored.IdServer);
            Assert.AreEqual("relay.example:21117", stored.RelayServer);
            Assert.AreEqual("AbC=", stored.Key);
            File.WriteAllText(path, """{"IdServer":"","RelayServer":"","ApiServer":"","Key":""}""");
            var empty = service.LoadSettings(out defaults);
            Assert.IsFalse(defaults, "显式选择公共服务后不应重新载入部署默认值。");
            Assert.AreEqual("", empty.IdServer);
            Assert.AreEqual("", empty.RelayServer);
            Assert.AreEqual("", empty.Key);
        }
        finally { DeleteTemporaryTree(root); }
    }

    [TestMethod]
    public void RemoteSessionOpensAtTheTopWithStopAction()
    {
        RunWebsiteUiTest(() =>
        {
            var window = CreateUiTestWindow();
            try
            {
                window.Width = 800;
                window.Height = 632;
                window.Show();
                window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                var page = (RustDeskPage)window.FindName("RustDeskPageControl");
                // Opening the page starts a live service probe. Render the fixed snapshots
                // before navigation so an asynchronous result cannot overwrite them.
                window.HomePage.Visibility = System.Windows.Visibility.Collapsed;
                page.Visibility = System.Windows.Visibility.Visible;
                void Render()
                {
                    window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                    window.UpdateLayout();
                }
                var server = new RustDeskServerSettings("rustdesk.mcgo.app", "rustdesk.mcgo.app:21117", "", "");
                page.ApplySnapshot(new RustDeskSnapshot(true, true, true, "1.5.3", "123456789", "", server, false, true, null, DateTime.Now)
                { SessionCount = 2, Online = true, PublicFallback = true }, "demo-password");
                Render();
                Assert.IsTrue(page.IsVisible);
                Assert.AreEqual(System.Windows.Visibility.Visible, page.StopVisibility);
                StringAssert.Contains(page.ServerSummaryText, "公共");
                StringAssert.Contains(page.StatusText, "2 个");
                Assert.IsTrue(page.CanStop);
                Assert.AreEqual(System.Windows.Visibility.Visible, page.InstalledVisibility);
                Assert.AreEqual(System.Windows.Visibility.Visible, page.RetryVisibility);
                Assert.IsFalse(FindVisualChildren<System.Windows.Controls.TextBox>(page).Any());
                SaveVectorIconPreview(window, 800, 632, "remote-notice");
                PanelThemeService.Apply(false, window.Resources);
                page.ApplySnapshot(new RustDeskSnapshot(false, false, false, "", "", "", server, true, false, null, DateTime.Now));
                Render();
                Assert.AreEqual(System.Windows.Visibility.Collapsed, page.InstalledVisibility);
                Assert.AreEqual(System.Windows.Visibility.Visible, page.MissingVisibility);
                Assert.IsTrue(page.CanInstall);
                Assert.IsTrue(page.InstallButton.IsVisible);
                SaveVectorIconPreview(window, 800, 632, "remote-install");
                window.Width = 600;
                page.ApplySnapshot(new RustDeskSnapshot(true, true, true, "1.5.3", "123456789", "", server, false, true, null, DateTime.Now)
                { SessionCount = 0, Online = true }, "demo-password");
                Render();
                Assert.AreEqual(System.Windows.Visibility.Collapsed, page.RetryVisibility);
                Assert.IsFalse(page.InstallButton.IsVisible);
                Assert.AreEqual("demo-password", page.PasswordDisplayText, "The fixed password shows without a click.");
                SaveVectorIconPreview(window, 600, 632, "remote-narrow");

                // 链接远程: active, expired and turned off.
                window.Width = 820;
                window.Height = 1040;
                page.ApplySnapshot(new RustDeskSnapshot(true, true, true, "1.5.3", "123456789", "", server, false, true, null, DateTime.Now)
                { SessionCount = 0, Online = true }, "482913");
                const string url = "https://rustdesk.mcgo.app:18843/?id=123456789#k=AbCdEfGhIjKlMnOpQrStUvWxYz012345";
                page.PreviewLink(new RustDeskRemoteLink(url, DateTime.UtcNow.AddDays(7).AddMinutes(-1), 168));
                Render();
                Assert.AreEqual("482 913", page.PasswordDisplayText);
                Assert.IsTrue(page.RemoteLinkCard.IsVisible);
                Assert.AreEqual("Active", page.LinkState);
                Assert.IsTrue(page.IsValidity168);
                SaveVectorIconPreview(window, 820, 1040, "remote-link-active");
                page.PreviewLink(new RustDeskRemoteLink(url, DateTime.UtcNow.AddHours(-2), 24));
                Render();
                Assert.AreEqual("Expired", page.LinkState);
                Assert.AreEqual("续期 1 天", page.RenewText);
                SaveVectorIconPreview(window, 820, 1040, "remote-link-expired");
                page.PreviewLink(null);
                Render();
                Assert.AreEqual("None", page.LinkState);
                SaveVectorIconPreview(window, 820, 1040, "remote-link-off");
                window.Width = 600;
                window.Height = 632;

                page.PageScroll.MaxHeight = 120;
                Render();
                page.PageScroll.ScrollToBottom();
                Render();
                Assert.IsTrue(page.PageScroll.VerticalOffset > 0, "需先将页面滚离顶部再验证导航复位。");
                page.Visibility = System.Windows.Visibility.Collapsed;
                window.HomePage.Visibility = System.Windows.Visibility.Visible;
                window.OpenRemoteAssistance();
                Render();
                Assert.IsTrue(page.IsVisible);
                Assert.AreEqual(0d, page.PageScroll.VerticalOffset, 0.01d, "从通知打开远程协助应返回页面顶部。");
            }
            finally { window.Close(); }
        });
    }
}
