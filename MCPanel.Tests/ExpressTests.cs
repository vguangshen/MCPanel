using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static MCPanel.ExpressConfiguration;

namespace MCPanel.Tests;

public sealed partial class ReliabilityTests
{
    [TestMethod]
    public void ExpressNavigationOpensInlineEditor()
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
                window.UpdateLayout();
                var nav = ((StackPanel)window.FindName("NavItemsPanel")).Children.OfType<RadioButton>().ToList();
                int index = nav.FindIndex(button => Equals(button.CommandParameter, "Environment"));
                Assert.AreEqual("Express", nav[index + 1].CommandParameter);
                Assert.AreEqual("IIS Plus", nav[index + 1].Content);
                nav[index + 1].IsChecked = true;
                window.UpdateLayout();
                var page = (ExpressPage)window.FindName("ExpressPageControl");
                Assert.IsTrue(page.IsVisible);
                FindVisualChildren<Button>(page).Single(b => Equals(b.Content, "新增网站"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                Assert.AreEqual("/", ((ExpressApp)((ComboBox)page.FindName("Apps")).SelectedItem).Path);
                SaveVectorIconPreview(window, 800, 632, "express");
                var choices = (ComboBox)page.FindName("Candidates");
                choices.ItemsSource = new[] { new ExpressCandidate(
                    new ExpressSite { Name = "导入测试", ImportKey = "test-site", LocalOnly = true }, "applicationhost.config", "") };
                choices.SelectedIndex = 0;
                var import = FindVisualChildren<Button>(page).Single(b => Equals(b.Content, "全部导入"));
                import.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                window.UpdateLayout();
                var imported = (ExpressSite)((ComboBox)page.FindName("Sites")).SelectedItem;
                Assert.AreEqual("导入测试", imported.Name);
                Assert.IsTrue(imported.LocalOnly);
            }
            finally { window.Close(); }
        });
    }

    [TestMethod]
    public void ExpressRoutesGroupByCompatibilityAndRejectBindingConflicts()
    {
        var folder = CreateTemporaryDirectory();
        try
        {
            var config = new ExpressConfiguration();
            var site = new ExpressSite { Name = "alpha" };
            site.Applications[0].Folder = folder;
            site.Applications.Add(new ExpressApp { Path = "/a", Folder = folder });
            site.Applications.Add(new ExpressApp { Path = "/a/b", Folder = folder, Bits = 32 });
            site.Applications.Add(new ExpressApp { Path = "/b", Folder = folder, Pipeline = "Classic" });
            site.Applications.Add(new ExpressApp { Path = "/c", Folder = folder, Clr = "v2.0" });
            config.Sites.Add(site);
            config.ValidateAndAssign(new() { 18080 }, p => p != 18081);
            Assert.AreEqual(18082, site.Port);
            Assert.AreEqual(4, config.Apps.GroupBy(a => a.Key).Count());
            Assert.AreEqual(6, config.Ports.Distinct().Count());
            Assert.AreEqual("/a/b", ExpressService.Match(site, "/a/b/index").Path);
            Assert.AreEqual("/", ExpressService.Match(site, "/ab").Path);
            Assert.AreEqual(config.Serialize(), Parse(config.Serialize()).Serialize());
            Assert.ThrowsException<InvalidDataException>(() => config.ValidateAndAssign(new() { site.Port }, _ => true));
            site.Applications[1].Path = "/../";
            Assert.ThrowsException<InvalidDataException>(() => config.ValidateAndAssign(new(), _ => true));
        }
        finally { DeleteTemporaryTree(folder); }
    }

    [TestMethod]
    public void ExpressLocalIncompleteImageRequiresDownload()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var standalone = Directory.CreateDirectory(Path.Combine(root, "IISExpress")).FullName;
            var exe = Path.Combine(standalone, "iisexpress.exe");
            Assert.IsFalse(ExpressLocalRuntime.Detected(root));
            File.WriteAllText(exe, "broken");
            Assert.IsTrue(ExpressLocalRuntime.Detected(root));
            int downloads = 0;
            ExpressLocalRuntime.Prepare(root, Path.Combine(root, "stage"), new[] { 64 }, _ => downloads++);
            Assert.AreEqual(1, downloads);
            Assert.AreEqual("broken", File.ReadAllText(exe));
        }
        finally { DeleteTemporaryTree(root); }
    }

    [TestMethod]
    public void ExpressLocalReusesVerifiedStandaloneAndManagedImages()
    {
        var image = Environment.GetEnvironmentVariable("MCPANEL_EXPRESS_TEST_IMAGE");
        if (string.IsNullOrEmpty(image)) { Assert.Inconclusive("Requires the official administrative MSI image."); return; }
        var root = CreateTemporaryDirectory();
        try
        {
            var native = Path.Combine(root, "IIS Express");
            FileUtil.CopyDirectory(Path.Combine(image, "IIS Express"), native);
            var original = Path.Combine(native, "config", "applicationhost.config");
            File.WriteAllText(original, "<configuration><!--original--></configuration>");
            File.WriteAllText(Path.Combine(native, "extra.dll"), "unmanaged");
            var plus = Directory.CreateDirectory(Path.Combine(native, "Plus")).FullName;
            var sites = Path.Combine(plus, "sites.json");
            var config = new ExpressConfiguration { Sites = { new ExpressSite { Name = "legacy", Port = 18181 } } };
            File.WriteAllText(sites, config.Serialize());
            ExpressInstaller.BackupConfiguration(plus, config);
            Assert.AreEqual(config.Serialize(), File.ReadAllText(Path.Combine(plus, "before-repair", "sites.json")));
            var runtime = Path.Combine(plus, "runtime");
            var stage = Path.Combine(plus, "stage");
            void Offline(string _) => Assert.Fail("Unexpected download");
            Assert.IsTrue(ExpressLocalRuntime.Prepare(root, runtime, new[] { 64 }, Offline));
            Assert.IsFalse(File.Exists(Path.Combine(runtime, "IIS Express", "extra.dll")));
            Assert.IsFalse(ExpressLocalRuntime.Prepare(root, stage, new[] { 64 }, Offline));
            FileUtil.CopyDirectory(Path.Combine(image, "WowOnly"), Path.Combine(root, "WowOnly"));
            Assert.IsTrue(ExpressLocalRuntime.Prepare(root, stage, new[] { 64, 32 }, Offline));
            Assert.IsTrue(File.Exists(Path.Combine(stage, "WowOnly", "iisexpress.exe")));
            Assert.AreEqual("<configuration><!--original--></configuration>", File.ReadAllText(original));
            Assert.AreEqual(config.Serialize(), File.ReadAllText(sites));
            File.AppendAllText(Path.Combine(runtime, "IIS Express", "iiscore.dll"), "corrupt");
            File.AppendAllText(Path.Combine(native, "iiscore.dll"), "corrupt");
            int downloads = 0;
            ExpressLocalRuntime.Prepare(root, Path.Combine(plus, "repair"), new[] { 64 }, _ => downloads++);
            Assert.AreEqual(1, downloads);
        }
        finally { DeleteTemporaryTree(root); }
    }

    [TestMethod]
    [DoNotParallelize]
    public async Task ExpressRealMultiSiteAndRecovery()
    {
        var image = Environment.GetEnvironmentVariable("MCPANEL_EXPRESS_TEST_IMAGE");
        if (string.IsNullOrEmpty(image)) { Assert.Inconclusive("Requires the official administrative MSI image."); return; }
        Assert.IsFalse(Directory.Exists(Root));
        var folder = CreateTemporaryDirectory();
        try
        {
            Assert.IsTrue(ExpressLocalRuntime.Prepare(image, Engine, new[] { 64, 32 }, _ => Assert.Fail("Unexpected download")));
            Assert.IsFalse(ExpressLocalRuntime.Prepare(ComponentPaths.ApplicationRoot, Path.Combine(Root, "stage"),
                new[] { 64, 32 }, _ => Assert.Fail("Unexpected download")));
            var config = new ExpressConfiguration();
            foreach (var name in new[] { "alpha", "beta", "gamma" })
            {
                var site = new ExpressSite { Name = name };
                var app = site.Applications[0];
                app.Folder = Directory.CreateDirectory(Path.Combine(folder, name)).FullName;
                File.WriteAllText(Path.Combine(app.Folder, "index.txt"), name);
                File.WriteAllText(Path.Combine(app.Folder, "slow.aspx"),
                    "<%@ Page Language=\"C#\" %><% System.Threading.Thread.Sleep(4500); %>ok");
                File.WriteAllText(Path.Combine(app.Folder, "probe.aspx"), "<%@ Page Language=\"C#\" %><%= IntPtr.Size * 8 %>");
                if (name == "gamma") app.Bits = 32;
                config.Sites.Add(site);
            }
            var source = Path.Combine(folder, "applicationhost.config");
            File.WriteAllText(source, """
                <configuration><system.applicationHost><sites>
                  <site id="1" name="alpha">
                    <application path="/">
                      <virtualDirectory path="/" physicalPath="%IIS_USER_HOME%\alpha" />
                      <virtualDirectory path="/files" physicalPath="%IIS_USER_HOME%\gamma" />
                    </application>
                    <application path="/api"><virtualDirectory path="/" physicalPath="%IIS_USER_HOME%\beta" /></application>
                    <bindings><binding protocol="http" bindingInformation="*:8080:localhost" /></bindings>
                  </site>
                </sites></system.applicationHost></configuration>
                """);
            config.Sites.RemoveAt(0);
            var discovered = ExpressSiteDiscovery.Scan(new[] { source }, config, new() { 8080 });
            config.Sites.Insert(0, discovered.Candidates.Single().Site);
            config.ValidateAndAssign(SystemProbe.GetActiveTcpPorts(), SystemProbe.IsPortAvailable);
            foreach (var group in config.Apps.GroupBy(a => a.Key))
                Generate(Path.Combine(Root, "groups", group.Key), group, Bin(group.First().Bits), Logs);
            using var service = new ExpressService();
            service.StartWorkers(config, "127.0.0.1");
            using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
            async Task<string> Fetch(ExpressSite site, string path = "")
            {
                for (int i = 0; i < 35; i++)
                {
                    using var reply = await client.GetAsync($"http://127.0.0.1:{site.Port}/{path}index.txt");
                    if (reply.IsSuccessStatusCode) return await reply.Content.ReadAsStringAsync();
                    await Task.Delay(300);
                }
                Assert.Fail(File.ReadAllText(Path.Combine(Logs, "service.log")));
                return "";
            }
            foreach (var site in config.Sites) Assert.AreEqual(site.Name, await Fetch(site));
            Assert.AreEqual("beta", await Fetch(config.Sites[0], "api/"));
            Assert.AreEqual("gamma", await Fetch(config.Sites[0], "files/"));
            foreach (var site in config.Sites)
            {
                using var reply = await client.GetAsync($"http://127.0.0.1:{site.Port}/probe.aspx");
                var output = (await reply.Content.ReadAsStringAsync()).Trim();
                Assert.AreEqual(site.Applications[0].Bits.ToString(), output.Substring(0, Math.Min(350, output.Length)));
            }
            var slow = config.Sites.Take(2).Select(site =>
                client.GetStringAsync($"http://127.0.0.1:{site.Port}/slow.aspx")).ToArray();
            ExpressSample[] Samples() => JsonSerializer.Deserialize<ExpressSample[]>(File.ReadAllText(Status))!;
            for (var i = 0; i < 40 && Samples().Sum(s => s.Requests) < 2; i++) await Task.Delay(100);
            var samples = Samples();
            Assert.AreEqual(2, samples.Sum(s => s.Requests));
            await Task.WhenAll(slow);
            Assert.AreEqual(2, samples.Length);
            using var process = Process.GetProcessById(samples.Single(s => s.Group.StartsWith("x64")).Pid);
            Assert.IsTrue(PathUtil.PathsEqual(process.MainModule!.FileName, Path.Combine(Bin(64), "iisexpress.exe")));
            process.Kill();
            process.WaitForExit(5000);
            Assert.AreEqual("alpha", await Fetch(config.Sites[0]));
            // Force a threshold crossing without allocating hundreds of MB in CI.
            config.MemoryMb = 1;
            for (int i = 0; i < 60 && !File.ReadAllText(Path.Combine(Logs, "service.log")).Contains("内存超限"); i++)
                await Task.Delay(100);
            config.MemoryMb = 1024;
            StringAssert.Contains(File.ReadAllText(Path.Combine(Logs, "service.log")), "内存超限");
            Assert.AreEqual("gamma", await Fetch(config.Sites[2]));
            Assert.AreEqual("alpha", await Fetch(config.Sites[0]));
            config.RecycleMinutes = 1;
            for (var i = 0; i < 135 && !File.ReadAllText(Path.Combine(Logs, "service.log")).Contains("定时回收"); i++)
                await Task.Delay(500);
            StringAssert.Contains(File.ReadAllText(Path.Combine(Logs, "service.log")), "定时回收");
            Assert.AreEqual("alpha", await Fetch(config.Sites[0]));
        }
        finally
        {
            DeleteTemporaryTree(folder);
            DeleteTemporaryTree(Root);
        }
    }
}
