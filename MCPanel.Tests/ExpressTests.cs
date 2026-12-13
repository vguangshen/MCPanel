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
    public void ExpressNavigationOpensModalEditor()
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
                Assert.IsFalse(FindVisualChildren<TextBox>(page).Any());
                var sites = (ItemsControl)page.FindName("Sites");
                var before = sites.Items.Count;
                SaveVectorIconPreview(window, 800, 632, "express");
                void Open(string action, Action<ExpressSettingsDialog> check)
                {
                    Exception? failure = null;
                    window.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, new Action(() =>
                    {
                        var editor = window.OwnedWindows.OfType<ExpressSettingsDialog>().Single();
                        try { editor.UpdateLayout(); check(editor); }
                        catch (Exception error) { failure = error; }
                        finally { if (editor.IsVisible) editor.Close(); }
                    }));
                    FindVisualChildren<Button>(page).Single(b => b.Content.ToString()!.StartsWith(action, StringComparison.Ordinal))
                        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    if (failure != null) throw failure;
                    window.UpdateLayout();
                }
                Open("新增网站", editor =>
                {
                    Assert.AreEqual("/", ((ExpressApp)((ComboBox)editor.FindName("Apps")).SelectedItem).Path);
                    SaveVectorIconPreview(editor, 800, 632, "express-editor");
                    var sections = FindVisualChildren<Expander>(editor).ToArray();
                    Assert.AreEqual(2, sections.Length);
                    foreach (var section in sections) section.IsExpanded = true;
                    editor.UpdateLayout();
                    var direct = (CheckBox)editor.FindName("DirectMode");
                    direct.IsChecked = true;
                    editor.UpdateLayout();
                    Assert.AreEqual("通过 Nginx 访问", ((ComboBoxItem)((ComboBox)editor.FindName("Access")).Items[1]).Content);
                    SaveVectorIconPreview(editor, 800, 632, "express-options");
                    ((TextBox)editor.FindName("SiteName")).Text = "取消新增";
                });
                Assert.AreEqual(before, sites.Items.Count);
                Open("导入网站", editor =>
                {
                    var choices = (ComboBox)editor.FindName("Candidates");
                    var example = new ExpressSite { Name = "培训平台", Port = 18080, ImportKey = "test-site", LocalOnly = true };
                    example.Applications[0].Folder = @"D:\Web\Training";
                    choices.ItemsSource = new[] { new ExpressCandidate(
                        example, "applicationhost.config", "") };
                    choices.SelectedIndex = 0;
                    var import = (Button)editor.FindName("All");
                    import.IsEnabled = true;
                    import.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                });
                Assert.AreEqual(before + 1, sites.Items.Count);
                Assert.IsTrue(FindVisualChildren<TextBlock>(page).Any(t => t.Text == "培训平台"));
                SaveVectorIconPreview(window, 800, 632, "express-sites");
                Open("回收设置", editor =>
                {
                    var fields = FindVisualChildren<TextBox>((StackPanel)editor.FindName("PolicyForm")).ToArray();
                    Assert.AreEqual(5, fields.Length);
                    Assert.AreEqual("60", fields[3].Text);
                    Assert.AreEqual("300", fields[4].Text);
                    SaveVectorIconPreview(editor, 800, 632, "express-policy");
                });
                Open("编辑", editor =>
                {
                    Assert.AreEqual("培训平台", ((TextBox)editor.FindName("SiteName")).Text);
                    Assert.AreEqual(0, ((ComboBox)editor.FindName("Access")).SelectedIndex);
                    ((TextBox)editor.FindName("SiteName")).Text = "取消编辑";
                });
                Assert.IsTrue(FindVisualChildren<TextBlock>(page).Any(t => t.Text == "培训平台"));
                var folder = CreateTemporaryDirectory();
                try
                {
                    Open("编辑", editor =>
                    {
                        var input = FindVisualChildren<TextBox>(editor).Single(b =>
                            System.Windows.Automation.AutomationProperties.GetName(b) == "应用目录");
                        input.Text = folder;
                        ((TextBox)editor.FindName("SiteName")).Text = "培训平台演示";
                        ((Button)editor.FindName("Confirm")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        Assert.IsTrue(editor.DialogResult == true, ((TextBlock)editor.FindName("Error")).Text);
                    });
                    Assert.IsTrue(FindVisualChildren<TextBlock>(page).Any(t => t.Text == "培训平台演示"));
                }
                finally { DeleteTemporaryTree(folder); }
                PanelThemeService.Apply(false, window.Resources);
                page.DisplayServiceState(true, true, false, true);
                ((TextBlock)page.FindName("Feedback")).Text = "应用配置时会重启 IIS Express Plus。";
                var random = new Random(7);
                for (int i = 0; i < 35; i++)
                    page.DisplaySamples(new[] { new ExpressSample("x64-v4.0-Integrated", 1234,
                        random.Next(5, 50), 120 + i + random.Next(12), random.Next(15), "运行中") });
                window.UpdateLayout();
                Assert.AreEqual(30, ((System.Windows.Shapes.Polyline)page.FindName("CpuTrend")).Points.Count);
                var details = (Expander)page.FindName("TrafficPanel");
                Assert.IsFalse(details.IsExpanded);
                var rows = (ItemsControl)page.FindName("TrafficRows");
                var measured = new ExpressTrafficSample(286, 186, 12, 18, 0, 126, 32, 105, 0, 2,
                    84 * 3600, DateTime.Today, 1, 0)
                { RequestsSinceStart = 55741, DirectRequests = 55740, LastRequest = DateTime.Now };
                page.DisplaySamples(new[] { new ExpressSample("x64-v4.0-Integrated", 1234,
                    12.4, 228, 216, "运行中") }, measured);
                Assert.AreEqual("18", ((TextBlock)page.FindName("Requests")).Text);
                Assert.AreEqual(10, rows.Items.Count);
                Assert.AreEqual("3 天 12 小时", ((ExpressPage.Metric)rows.Items[5]).Value);
                Assert.IsTrue(((ExpressPage.Metric)rows.Items[9]).Alert);
                window.UpdateLayout();
                SaveVectorIconPreview(window, 800, 632, "express-metrics");
                details.IsExpanded = true;
                window.UpdateLayout();
                SaveVectorIconPreview(window, 800, 632, "express-monitor-expanded");
                window.Width = 600;
                window.UpdateLayout();
                SaveVectorIconPreview(window, 600, 632, "express-narrow");
                page.DisplaySamples(Array.Empty<ExpressSample>(), measured with
                {
                    SilentSites = 1, MonitorIssue = "YX030105（18088）：Nginx 缺少监控配置，请重新保存代理规则",
                    WebSockets = 0, Streams = 0, Executing = 0, Rate = 0, AverageMs = null,
                    P95Ms = null, Connections = 0, GatewayErrors = 0
                });
                Assert.AreEqual("—", ((TextBlock)page.FindName("Requests")).Text);
                Assert.AreEqual("—", ((ExpressPage.Metric)rows.Items[0]).Value);
                Assert.AreEqual(Visibility.Visible, ((Button)page.FindName("ResyncMonitor")).Visibility);
                window.UpdateLayout();
                SaveVectorIconPreview(window, 600, 632, "express-monitor-repair");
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
                File.WriteAllText(Path.Combine(app.Folder, "cache.aspx"), "<%@ Page Language=\"C#\" %><%= System.Web.HttpRuntime.CodegenDir %>");
                if (name == "gamma")
                {
                    app.Bits = 32;
                    site.DirectNginx = true;
                    site.WarmupPath = "/index.txt";
                    site.SmoothRecycle = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MCPANEL_NGINX_TOMCAT_ROOT"));
                    File.WriteAllText(Path.Combine(app.Folder, "pid.aspx"),
                        """<%@ Page Language="C#" %><%= System.Diagnostics.Process.GetCurrentProcess().Id %>""");
                    if (site.SmoothRecycle)
                    {
                        var child = new ExpressApp { Bits = 64, Path = "/child", Folder = Directory.CreateDirectory(Path.Combine(folder, "child")).FullName };
                        File.Copy(Path.Combine(app.Folder, "pid.aspx"), Path.Combine(child.Folder, "pid.aspx"));
                        File.WriteAllText(Path.Combine(child.Folder, "pressure.aspx"),
                            """<%@ Page Language="C#" %><% Application["hold"] = new byte[96 * 1024 * 1024]; %>ok""");
                        site.Applications.Add(child);
                    }
                    File.WriteAllText(Path.Combine(app.Folder, "headers.aspx"),
                        """<%@ Page Language="C#" %><%= Request.Headers["X-Forwarded-Host"] %>|<%= Request.Headers["X-Forwarded-Proto"] %>|<%= Request.Headers["X-Forwarded-Prefix"] %>""");
                    foreach (var status in new[] { 502, 504 })
                        File.WriteAllText(Path.Combine(app.Folder, $"error{status}.aspx"),
                            $"<%@ Page Language=\"C#\" %><% Response.StatusCode = {status}; %>");
                }
                if (name is "beta" or "gamma")
                {
                    File.WriteAllText(Path.Combine(app.Folder, "web.config"),
                        """<configuration><system.web><httpRuntime targetFramework="4.6.2"/><compilation targetFramework="4.6.2"/></system.web></configuration>""");
                    File.WriteAllText(Path.Combine(app.Folder, "echo.ashx"), """
                        <%@ WebHandler Language="C#" Class="Echo" %>
                        using System;
                        using System.Web;
                        using System.Net.WebSockets;
                        using System.Threading;
                        public class Echo : IHttpHandler {
                            public bool IsReusable { get { return false; } }
                            public void ProcessRequest(HttpContext context) {
                                context.AcceptWebSocketRequest(async ws => {
                                    var data = new ArraySegment<byte>(new byte[1024]);
                                    var msg = await ws.WebSocket.ReceiveAsync(data, CancellationToken.None);
                                    await ws.WebSocket.SendAsync(new ArraySegment<byte>(data.Array, 0, msg.Count),
                                        msg.MessageType, true, CancellationToken.None);
                                    await ws.WebSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, "ok", CancellationToken.None);
                                });
                            }
                        }
                        """);
                }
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
                Assert.Fail(File.ReadAllText(ExpressTelemetry.ServiceLog));
                return "";
            }
            foreach (var site in config.Sites) Assert.AreEqual(site.Name, await Fetch(site));
            Assert.AreEqual("beta", await Fetch(config.Sites[0], "api/"));
            Assert.AreEqual("gamma", await Fetch(config.Sites[0], "files/"));
            await ExpressInstaller.VerifyApplicationsAsync(config);
            foreach (var site in config.Sites)
            {
                using var reply = await client.GetAsync($"http://127.0.0.1:{site.Port}/probe.aspx");
                var output = (await reply.Content.ReadAsStringAsync()).Trim();
                Assert.AreEqual(site.Applications[0].Bits.ToString(), output.Substring(0, Math.Min(350, output.Length)));
            }
            var cache = await client.GetStringAsync($"http://127.0.0.1:{config.Sites[1].Port}/cache.aspx");
            StringAssert.Contains(cache.ToLowerInvariant(), Logs.ToLowerInvariant());
            using (var socket = new System.Net.WebSockets.ClientWebSocket())
            using (var deadline = new System.Threading.CancellationTokenSource(15000))
            {
                socket.Options.Proxy = null;
                await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{config.Sites[0].Port}/api/echo.ashx"), deadline.Token);
                await service.ChangeSiteAsync(config.Sites[1].Port, "stop", default);
                var data = new ArraySegment<byte>(new byte[] { 65 });
                await socket.SendAsync(data, System.Net.WebSockets.WebSocketMessageType.Text, true, deadline.Token);
                data.Array![0] = 0;
                Assert.AreEqual(1, (await socket.ReceiveAsync(data, deadline.Token)).Count);
                Assert.AreEqual(65, (int)data.Array[0]);
                await socket.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "ok", deadline.Token);
            }
            var other = config.Sites[1];

            Assert.AreEqual(503, (int)(await client.GetAsync($"http://127.0.0.1:{other.Port}/")).StatusCode);
            Assert.AreEqual("alpha", await Fetch(config.Sites[0]));
            await service.ChangeSiteAsync(other.Port, "start", default);
            Assert.AreEqual("beta", await Fetch(other));
            Assert.AreEqual("alpha", await Fetch(config.Sites[0]));
            await service.ChangeSiteAsync(config.Sites[2].Port, config.Sites[2].Rolling ? "restart" : "recycle", default);
            Assert.AreEqual("gamma", await Fetch(config.Sites[2]));
            var serviceLog = ExpressTelemetry.ServiceLog;
            for (var i = 0; i < 60 && File.ReadAllText(serviceLog).Split(new[] { "gamma 预热 HTTP 200" }, StringSplitOptions.None).Length < 3; i++)
                await Task.Delay(100);
            Assert.IsTrue(File.ReadAllText(serviceLog).Split(new[] { "gamma 预热 HTTP 200" }, StringSplitOptions.None).Length >= 3);
            await service.ChangeSiteAsync(config.Sites[2].Port, "restart", default);
            Assert.AreEqual("gamma", await Fetch(config.Sites[2]));
            var bundle = Environment.GetEnvironmentVariable("MCPANEL_NGINX_TOMCAT_ROOT");
            if (!string.IsNullOrEmpty(bundle))
                await NginxTomcatSubdirectoryIntegrationTests.ThroughNginxAsync(bundle!, config.Sites[2].Port, async port =>
                {
                    using var socket = new System.Net.WebSockets.ClientWebSocket();
                    using var deadline = new System.Threading.CancellationTokenSource(60000);
                    socket.Options.Proxy = null;
                    await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/echo.ashx"), deadline.Token);
                    for (int i = 0; i < 40 && service.Traffic.Capture().WebSockets == 0; i++) await Task.Delay(50);
                    Assert.AreEqual(1, service.Traffic.Capture().WebSockets);
                    var gamma = config.Sites[2];
                    service.ReadRoutes = () => new NginxRuntimeOptions { Rules = { new NginxProxyRule
                        { ListenPort = port, ProxyTarget = $"http://127.0.0.1:{gamma.Port}" } } };
                    var pidPage = $"http://127.0.0.1:{port}/pid.aspx";
                    var original = await client.GetStringAsync(pidPage);
                    var childPage = $"http://127.0.0.1:{port}/child/pid.aspx";
                    var childPid = await client.GetStringAsync(childPage);
                    gamma.WarmupPath = "/missing.txt";
                    await Assert.ThrowsExceptionAsync<IOException>(() => service.ChangeSiteAsync(gamma.Port, "recycle", default));
                    Assert.AreEqual(original, await client.GetStringAsync(pidPage));
                    gamma.WarmupPath = "/index.txt";
                    // Exercise the automatic path with a real allocation in the x64 child.
                    // Use a relative limit so the fixture need not consume two gigabytes.
                    Assert.AreEqual("ok", (await client.GetStringAsync($"http://127.0.0.1:{port}/child/pressure.aspx")).Trim());
                    using var loaded = Process.GetProcessById(int.Parse(childPid.Trim()));
                    config.PressureSeconds = 5;
                    gamma.MemoryMb = (int)Math.Ceiling(loaded.PrivateMemorySize64 / 1048576d * 1.06);
                    for (var i = 0; i < 150 && !File.Exists(ExpressRotation.Marker(gamma.Port)); i++)
                        await Task.Delay(200);
                    gamma.MemoryMb = null;
                    Assert.IsTrue(File.Exists(ExpressRotation.Marker(gamma.Port)), File.ReadAllText(serviceLog));
                    var replacement = await client.GetStringAsync(pidPage);
                    Assert.AreNotEqual(original, replacement);
                    Assert.AreNotEqual(childPid, await client.GetStringAsync(childPage));
                    await Task.Delay(7100);
                    StringAssert.Contains(File.ReadAllText(serviceLog), "持续高内存");
                    var data = new ArraySegment<byte>(new byte[] { 67 });
                    await socket.SendAsync(data, System.Net.WebSockets.WebSocketMessageType.Text, true, deadline.Token);
                    data.Array![0] = 0;
                    Assert.AreEqual(1, (await socket.ReceiveAsync(data, deadline.Token)).Count);
                    Assert.AreEqual(67, (int)data.Array[0]);
                    await socket.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "ok", deadline.Token);
                    for (var i = 0; i < 60 && gamma.Applications.Any(a => SystemProbe.IsTcpPortListening(a.Backend)); i++)
                        await Task.Delay(200);
                    await service.ChangeSiteAsync(gamma.Port, "recycle", deadline.Token);
                    Assert.AreNotEqual(replacement, await client.GetStringAsync(pidPage));
                    Assert.AreEqual("gamma", await client.GetStringAsync($"http://127.0.0.1:{port}/index.txt"));
                }, config, checkFrp: true);
            if (!string.IsNullOrEmpty(bundle))
            {
                var traffic = service.Traffic.Capture();
                Assert.AreEqual(0, traffic.WebSockets);
                Assert.AreEqual(0, traffic.SilentSites);
                Assert.IsTrue(traffic.GatewayErrors >= 2);
            }
            Assert.IsFalse(File.ReadAllText(ExpressTelemetry.ServiceLog).Contains("private-test-value"));
            var slow = config.Sites.Take(2).Select(site =>
                client.GetStringAsync($"http://127.0.0.1:{site.Port}/slow.aspx")).ToArray();
            ExpressSample[] Samples() => JsonSerializer.Deserialize<ExpressSample[]>(ReadSnapshot(Status))!;
            for (var i = 0; i < 40 && Samples().Sum(s => s.Requests) < 2; i++) await Task.Delay(100);
            var samples = Samples();
            Assert.AreEqual(2, samples.Sum(s => s.Requests));
            await Task.WhenAll(slow);
            var active = samples.Where(s => s.State != "等待连接结束").ToArray();
            Assert.AreEqual(config.Apps.Select(a => a.Key).Distinct().Count(), active.Length);
            using var process = Process.GetProcessById(active.Single(s => s.Group == config.Sites[0].Applications[0].Key).Pid);
            Assert.IsTrue(PathUtil.PathsEqual(process.MainModule!.FileName, Path.Combine(Bin(64), "iisexpress.exe")));
            process.Kill();
            process.WaitForExit(5000);
            Assert.AreEqual("alpha", await Fetch(config.Sites[0]));
            // Force a threshold crossing without allocating hundreds of MB in CI.
            config.MemoryMb = 1;
            for (int i = 0; i < 60 && !File.ReadAllText(ExpressTelemetry.ServiceLog).Contains("内存超限"); i++)
                await Task.Delay(100);
            config.MemoryMb = 1024;
            StringAssert.Contains(File.ReadAllText(ExpressTelemetry.ServiceLog), "内存超限");
            Assert.AreEqual("gamma", await Fetch(config.Sites[2]));
            Assert.AreEqual("alpha", await Fetch(config.Sites[0]));
            config.RecycleMinutes = 1;
            for (var i = 0; i < 135 && !File.ReadAllText(ExpressTelemetry.ServiceLog).Contains("定时回收"); i++)
                await Task.Delay(500);
            StringAssert.Contains(File.ReadAllText(ExpressTelemetry.ServiceLog), "定时回收");
            Assert.AreEqual("alpha", await Fetch(config.Sites[0]));
        }
        finally
        {
            DeleteTemporaryTree(folder);
            DeleteTemporaryTree(Root);
        }
    }
}
