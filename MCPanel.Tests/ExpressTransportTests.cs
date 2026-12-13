using System;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MCPanel.Tests;

[TestClass]
public class ExpressTransportTests
{
    [DataTestMethod, DataRow(false), DataRow(true), Timeout(150000)]
    public async Task RealSignalRHub(bool direct)
    {
        var fixture = Environment.GetEnvironmentVariable("MCPANEL_SIGNALR_TEST_HOST");
        if (string.IsNullOrEmpty(fixture)) { Assert.Inconclusive("Run Verify-ExpressSignalR.ps1."); return; }
        var bundle = Environment.GetEnvironmentVariable("MCPANEL_NGINX_TOMCAT_ROOT");
        if (direct && string.IsNullOrEmpty(bundle)) { Assert.Inconclusive("Missing Nginx fixture."); return; }
        var site = new ExpressSite { Name = "hub", LocalOnly = true, DirectNginx = direct };
        site.Applications[0].Folder = @"D:\Web\test";
        var settings = new ExpressConfiguration { Sites = { site } };
        settings.ValidateAndAssign(SystemProbe.GetActiveTcpPorts(), SystemProbe.IsPortAvailable, false);
        using var deadline = new CancellationTokenSource(120000);
        var token = deadline.Token;
        using var app = Process.Start(new ProcessStartInfo("dotnet",
            $"\"{fixture}\" --urls http://127.0.0.1:{site.Applications[0].Backend}")
            { UseShellExecute = false, CreateNoWindow = true })!;
        using var service = new ExpressService();
        try
        {
            if (!direct) service.StartListener(settings, "localhost");
            else service.Traffic.Start(settings, false);
            if (string.IsNullOrEmpty(bundle)) await RunSessions(site.Port);
            else await NginxTomcatSubdirectoryIntegrationTests.ThroughNginxAsync(bundle!, site.Port, RunSessions, direct ? settings : null);
        }
        finally { if (!app.HasExited) { app.Kill(); app.WaitForExit(5000); } }

        async Task RunSessions(int port)
        {
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false })
                { BaseAddress = new Uri($"http://localhost:{port}/") };
            while (!(await http.GetAsync("/", token)).IsSuccessStatusCode)
            {
                Assert.IsFalse(app.HasExited);
                await Task.Delay(200, token);
            }
            const int total = 64;
            ServicePointManager.FindServicePoint(http.BaseAddress, null).ConnectionLimit = total * 2;
            var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = token.Register(() => ready.TrySetCanceled());
            int connected = 0;
            async Task Session(int id)
            {
                using var reply = await http.PostAsync("hub/negotiate?negotiateVersion=1", new ByteArrayContent(Array.Empty<byte>()), token);
                reply.EnsureSuccessStatusCode();
                using var negotiation = JsonDocument.Parse(await reply.Content.ReadAsStringAsync());
                var key = negotiation.RootElement.GetProperty("connectionToken").GetString();
                using var socket = new ClientWebSocket();
                socket.Options.Proxy = null;
                await socket.ConnectAsync(new Uri($"ws://localhost:{port}/hub?id={key}"), token);
                async Task<string> Exchange(string payload)
                {
                    var bytes = new ArraySegment<byte>(Encoding.UTF8.GetBytes(payload + "\u001e"));
                    await socket.SendAsync(bytes, WebSocketMessageType.Text, true, token);
                    var buffer = new ArraySegment<byte>(new byte[4096]);
                    var result = await socket.ReceiveAsync(buffer, token);
                    return Encoding.UTF8.GetString(buffer.Array!, 0, result.Count);
                }
                Assert.AreEqual("{}\u001e", await Exchange("""{"protocol":"json","version":1}"""));
                if (Interlocked.Increment(ref connected) == total) ready.TrySetResult(true);
                await ready.Task;
                if (id == 0)
                {
                    for (int i = 0; i < 40 && service.Traffic.Capture().WebSockets != total; i++) await Task.Delay(50, token);
                    Assert.AreEqual(total, service.Traffic.Capture().WebSockets);
                }
                await Task.Delay(TimeSpan.FromSeconds(65), token);
                var answer = await Exchange($$"""{"type":1,"invocationId":"1","target":"Ping","arguments":["client-{{id}}"]}""");
                StringAssert.Contains(answer, $"\"result\":\"client-{id}\"");
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", token);
            }
            await Task.WhenAll(Enumerable.Range(0, total).Select(Session));
        }
    }

    [TestMethod, Timeout(25000)]
    public async Task SignalRUpgradeAndStreaming()
    {
        using var timeout = new CancellationTokenSource(15000);
        var token = timeout.Token;
        var site = new ExpressSite { Name = "test", LocalOnly = true };
        site.Applications[0].Folder = @"D:\Web\test";
        var settings = new ExpressConfiguration { Sites = { site } };
        settings.ValidateAndAssign(SystemProbe.GetActiveTcpPorts(), SystemProbe.IsPortAvailable, false);
        using var backend = new HttpListener();
        backend.Prefixes.Add($"http://localhost:{site.Applications[0].Backend}/");
        backend.Start();
        using var service = new ExpressService();
        service.StartListener(settings, "localhost");
        using var client = new ClientWebSocket();
        client.Options.Proxy = null;
        client.Options.SetRequestHeader("Cookie", "test=auth");
        client.Options.SetRequestHeader("Origin", "https://example.org");
        client.Options.AddSubProtocol("json");
        var opening = client.ConnectAsync(new Uri($"ws://localhost:{site.Port}/signalr/connect?id=a%2Bb"), token);
        var requestTask = backend.GetContextAsync();
        if (await Task.WhenAny(requestTask, opening) == opening) await opening;
        var request = await requestTask;
        Assert.AreEqual("/signalr/connect?id=a%2Bb", request.Request.RawUrl);
        Assert.AreEqual("test=auth", request.Request.Headers["Cookie"]);
        Assert.AreEqual("https://example.org", request.Request.Headers["Origin"]);
        using var server = (await request.AcceptWebSocketAsync("json")).WebSocket;
        await opening;
        Assert.AreEqual("json", client.SubProtocol);
        for (int i = 0; i < 30 && service.Traffic.Capture().WebSockets == 0; i++) await Task.Delay(25);
        Assert.AreEqual(1, service.Traffic.Capture().WebSockets);
        Assert.AreEqual(0, service.Traffic.Capture().Executing);
        var buffer = new ArraySegment<byte>(new byte[] { 42, 43 });
        await client.SendAsync(buffer, WebSocketMessageType.Binary, false, token);
        await client.SendAsync(buffer, WebSocketMessageType.Binary, true, token);
        var received = new ArraySegment<byte>(new byte[8]);
        Assert.IsFalse((await server.ReceiveAsync(received, token)).EndOfMessage);
        Assert.IsTrue((await server.ReceiveAsync(received, token)).EndOfMessage);
        await server.SendAsync(buffer, WebSocketMessageType.Text, true, token);
        Assert.AreEqual(WebSocketMessageType.Text, (await client.ReceiveAsync(received, token)).MessageType);
        await client.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", token);
        Assert.AreEqual("done", (await server.ReceiveAsync(received, token)).CloseStatusDescription);
        await server.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "ok", token);
        Assert.AreEqual("ok", (await client.ReceiveAsync(received, token)).CloseStatusDescription);

        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        var pending = http.GetAsync($"http://localhost:{site.Port}/events", HttpCompletionOption.ResponseHeadersRead, token);
        var events = (await backend.GetContextAsync()).Response;
        events.ContentType = "text/event-stream";
        events.SendChunked = true;
        events.OutputStream.WriteByte(65);
        using var reply = await pending;
        Assert.AreEqual("no", string.Join("", reply.Headers.GetValues("X-Accel-Buffering")));
        Assert.AreEqual(65, (await reply.Content.ReadAsStreamAsync()).ReadByte());
        Assert.AreEqual(1, service.Traffic.Capture().Streams);
        events.Close();
        for (int i = 0; i < 30 && service.Traffic.Capture().Streams != 0; i++) await Task.Delay(25);
        Assert.AreEqual(0, service.Traffic.Capture().Streams);
        Assert.IsNull(service.Traffic.Capture().AverageMs);
    }
}
