using System;
using System.IO;
using System.Net.Http;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MCPanel.Tests;

[TestClass]
public class ExpressMonitorTests
{
    [TestMethod]
    public void SamplesSeparateLongConnectionsAndRestoreOnlyToday()
    {
        using var traffic = new ExpressTraffic();
        traffic.Enqueue();
        Assert.AreEqual(1, traffic.Capture().Queued);
        traffic.Begin();
        traffic.Upgrade('s');
        for (int i = 1; i <= 100; i++)
        {
            traffic.Enqueue();
            traffic.Begin();
            traffic.End('h', i == 1 ? 500 : i == 2 ? 502 : i == 3 ? 504 : 200, i);
        }
        var sample = traffic.Capture();
        Assert.AreEqual(0, sample.Executing);
        Assert.AreEqual(1, sample.Streams);
        Assert.AreEqual(0, sample.Queued);
        Assert.IsTrue(sample.Rate > 0);
        Assert.AreEqual(95d, sample.P95Ms);
        Assert.AreEqual(50.5, sample.AverageMs);
        Assert.AreEqual(1L, sample.Errors500);
        Assert.AreEqual(2L, sample.GatewayErrors);
        traffic.End('s', 200, 30000);
        Assert.AreEqual(50.5, traffic.Capture().AverageMs);
        using var restored = new ExpressTraffic();
        restored.Restore(sample with { Day = DateTime.Today.AddDays(-1) });
        Assert.AreEqual(0L, restored.Capture().Errors500);
        restored.Restore(sample);
        Assert.AreEqual(2L, restored.Capture().GatewayErrors);
        Assert.IsNull(restored.Capture().P95Ms);
    }

    [TestMethod]
    public async Task FailedSignalRestoresFilesWithoutSignallingAgain()
    {
        bool restored = false, reloaded = false;
        var message = NginxReload.DescribeFailure(1,
            """nginx: [error] OpenEvent("Global\ngx_reload_29604") failed (5: Access is denied)""");
        StringAssert.Contains(message, "Windows 拒绝访问");
        StringAssert.Contains(message, "ngx_reload_29604");
        var failure = await Assert.ThrowsExceptionAsync<InvalidOperationException>(() =>
            NginxReload.RestoreAsync(new NginxReload.SignalFailed("OpenEvent denied"), () => restored = true,
                () => { reloaded = true; return Task.CompletedTask; }));
        Assert.IsTrue(restored);
        Assert.IsFalse(reloaded);
        StringAssert.Contains(failure.Message, "OpenEvent denied");
        var both = await Assert.ThrowsExceptionAsync<AggregateException>(() =>
            NginxReload.RestoreAsync(new TimeoutException("probe failed"), () => { },
                () => throw new IOException("signal failed")));
        StringAssert.Contains(both.Message, "probe failed");
        StringAssert.Contains(both.Message, "signal failed");
    }

    [TestMethod, Timeout(45000)]
    public async Task IdleDirectSiteHasARealHeartbeatWithoutBusinessRequests()
    {
        var bundle = Environment.GetEnvironmentVariable("MCPANEL_NGINX_TOMCAT_ROOT");
        if (string.IsNullOrEmpty(bundle)) { Assert.Inconclusive("Missing Nginx fixture."); return; }
        var site = new ExpressSite { Name = "idle", DirectNginx = true };
        site.Applications[0].Folder = @"D:\Web\stats";
        var config = new ExpressConfiguration { Sites = { site } };
        config.ValidateAndAssign(SystemProbe.GetActiveTcpPorts(), SystemProbe.IsPortAvailable, false);
        using var traffic = new ExpressTraffic();
        traffic.Start(config, false);
        await traffic.Check.CheckAsync(new NginxRuntimeOptions(), "", default);
        StringAssert.Contains(traffic.Capture().MonitorIssue!, "没有启用");
        await NginxTomcatSubdirectoryIntegrationTests.ThroughNginxAsync(bundle!, site.Port,
            _ => Task.CompletedTask, config, idleMonitor: traffic);
    }

    [TestMethod, Timeout(45000)]
    public async Task DirectMonitorReceivesOpeningBeforeWebSocketCloses()
    {
        var bundle = Environment.GetEnvironmentVariable("MCPANEL_NGINX_TOMCAT_ROOT");
        if (string.IsNullOrEmpty(bundle)) { Assert.Inconclusive("Missing Nginx fixture."); return; }
        var site = new ExpressSite { Name = "stats", DirectNginx = true };
        site.Applications[0].Folder = @"D:\Web\stats";
        var config = new ExpressConfiguration { Sites = { site } };
        config.ValidateAndAssign(SystemProbe.GetActiveTcpPorts(), SystemProbe.IsPortAvailable, false);
        using var server = new HttpListener();
        server.Prefixes.Add($"http://localhost:{site.Applications[0].Backend}/");
        server.Start();
        using var receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, site.Port));
        using var deadline = new CancellationTokenSource(12000);
        var token = deadline.Token;
        async Task<string> Next()
        {
            var pending = receiver.ReceiveAsync();
            Assert.AreEqual(pending, await Task.WhenAny(pending, Task.Delay(4000, token)), "No UDP event");
            return System.Text.Encoding.ASCII.GetString((await pending).Buffer);
        }
        await NginxTomcatSubdirectoryIntegrationTests.ThroughNginxAsync(bundle!, site.Port, async port =>
        {
            using var client = new ClientWebSocket();
            client.Options.Proxy = null;
            var opening = client.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/stream?id=secret"), token);
            var incoming = server.GetContextAsync();
            if (await Task.WhenAny(incoming, opening) == opening) await opening;
            using var socket = (await (await incoming).AcceptWebSocketAsync(null)).WebSocket;
            await opening;
            var start = await Next();
            StringAssert.Contains(start, "mcstat B ");
            Assert.IsFalse(start.Contains("secret"));
            StringAssert.Contains(start, " w");
            await client.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "ok", token);
            await socket.ReceiveAsync(new ArraySegment<byte>(new byte[16]), token);
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "ok", token);
            await client.ReceiveAsync(new ArraySegment<byte>(new byte[16]), token);
            var end = await Next();
            StringAssert.Contains(end, "mcstat E " + start.Substring(start.IndexOf("mcstat B ") + 9, 32) + " 101 ");
            using var traffic = new ExpressTraffic();
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
            var post = http.PostAsync($"http://127.0.0.1:{port}/input", new StringContent("payload"), token);
            var upload = await server.GetContextAsync();
            using (var body = new StreamReader(upload.Request.InputStream))
                Assert.AreEqual("payload", await body.ReadToEndAsync());
            traffic.Observe(site.Port, await Next());
            Assert.AreEqual(1, traffic.Capture().Executing);
            upload.Response.StatusCode = 500;
            upload.Response.Close();
            using var failure = await post;
            Assert.AreEqual(500, (int)failure.StatusCode);
            traffic.Observe(site.Port, await Next());
            Assert.AreEqual(1L, traffic.Capture().Errors500);
            Assert.AreEqual(0, traffic.Capture().Executing);

            http.DefaultRequestHeaders.Accept.ParseAdd("text/event-stream");
            var pending = http.GetAsync($"http://127.0.0.1:{port}/events", HttpCompletionOption.ResponseHeadersRead, token);
            var events = (await server.GetContextAsync()).Response;
            events.ContentType = "text/event-stream";
            events.SendChunked = true;
            events.OutputStream.WriteByte(65);
            using var response = await pending;
            traffic.Observe(site.Port, await Next());
            Assert.AreEqual(1, traffic.Capture().Streams);
            Assert.AreEqual(0, traffic.Capture().Executing);
            events.Close();
            await response.Content.ReadAsByteArrayAsync();
            traffic.Observe(site.Port, await Next());
            Assert.AreEqual(0, traffic.Capture().Streams);
        }, config);
    }
}
