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
            service.SaveServer(custom);
            Assert.AreEqual(custom.IdServer, service.LoadSettings(out var defaults).IdServer);
            Assert.IsFalse(defaults);
            service.SaveServer(RustDeskServerSettings.Empty);
            Assert.AreEqual("", service.LoadSettings(out _).IdServer);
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
                window.OpenRemoteAssistance();
                var page = (RustDeskPage)window.FindName("RustDeskPageControl");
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
                Assert.IsFalse(page.PasswordDisplayText.Contains("demo"));
                SaveVectorIconPreview(window, 600, 632, "remote-narrow");
            }
            finally { window.Close(); }
        });
    }
}
