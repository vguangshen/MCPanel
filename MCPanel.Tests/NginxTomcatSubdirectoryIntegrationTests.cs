using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Operators;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.OpenSsl;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.X509;
using BcCertificate = Org.BouncyCastle.X509.X509Certificate;

namespace MCPanel.Tests;

/// <summary>
/// Real nginx + Tomcat validation of the shared-domain subdirectory routes:
/// legacy default server on shared ports, public authority forwarding,
/// classic JSP basePath, redirects, cookie paths, sessions and WebSocket.
/// Everything runs on loopback in a temporary directory; no hosts file,
/// trust store or service is changed. Run Verify-NginxTomcatSubdirectory.ps1.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class NginxTomcatSubdirectoryIntegrationTests
{
    private const string Domain = "itmc.example.test";
    private const string Product = "YT00127";

    [TestMethod]
    [TestCategory("NginxTomcatIntegration")]
    [Timeout(600000)]
    public async Task RealNginxServesSharedDomainProductsWithoutBreakingLegacyAccess()
    {
        var bundle = Environment.GetEnvironmentVariable("MCPANEL_NGINX_TOMCAT_ROOT");
        if (string.IsNullOrWhiteSpace(bundle))
        {
            Assert.Inconclusive("Run MCPanel.Tests/Verify-NginxTomcatSubdirectory.ps1.");
            return;
        }

        var nginxDist = Directory.GetDirectories(Path.Combine(bundle, "nginx")).Single();
        var tomcatHome = Directory.GetDirectories(Path.Combine(bundle, "tomcat")).Single();
        var jdk = Directory.GetDirectories(Path.Combine(bundle, "jdk")).Single();
        // nginx for Windows does not support non-ASCII prefix paths.
        var work = Path.Combine(Path.GetTempPath(), "mcpanel-nginx-it-" + Guid.NewGuid().ToString("N"));
        Process? tomcat = null;
        var nginxRoot = Path.Combine(work, "nginx");
        try
        {
            Directory.CreateDirectory(work);
            CopyDirectory(nginxDist, nginxRoot);
            var (certPath, keyPath, thumbprint) = CreateCertificate(work);
            var tomcatPort = FreePort();
            var legacyPort = FreePort();
            var httpsPort = FreePort();
            var loopbackPort = FreePort();

            tomcat = StartTomcat(jdk, tomcatHome, Path.Combine(work, "tomcat-base"), tomcatPort);
            await WaitForAsync(async () =>
                (await SendAsync(tomcatPort, "127.0.0.1", null, "GET", "/" + Product + "/index.jsp")).Status == 200,
                TimeSpan.FromMinutes(2), "Tomcat did not serve the test product.");

            // Updating a product in the shared JVM must never request an individual stop.
            var runtime = TomcatProductInstanceManager.InspectRuntime(tomcatPort,
                Path.Combine(work, "tomcat-base"), Path.Combine(work, "independent"));
            Assert.AreEqual(tomcat.Id, runtime.ProcessId);
            var mode = await ProductInstallWorker.PrepareTomcatUpdateAsync(Product, runtime,
                (_, _) => throw new AssertFailedException("Shared Tomcat must remain online."), default);
            Assert.AreEqual(TomcatProductRuntimeMode.Shared, mode);
            var occupied = new TcpListener(IPAddress.Loopback, 0);
            occupied.Start();
            try
            {
                var conflict = TomcatProductInstanceManager.InspectRuntime(
                    ((IPEndPoint)occupied.LocalEndpoint).Port, Path.Combine(work, "tomcat-base"), Path.Combine(work, "independent"));
                Assert.AreEqual(TomcatProductRuntimeMode.PortConflict, conflict.Mode);
            }
            finally { occupied.Stop(); }

            var legacy = new NginxProxyRule
            {
                Name = "legacy", ListenPort = legacyPort, ServerName = "localhost",
                LocationPath = "/", ProxyTarget = "http://127.0.0.1:" + tomcatPort
            };
            var routes = new[] { new NginxProductProxyService.ProductRoute(Product, "/" + Product, tomcatPort) };

            await CheckUploadAsync(tomcatPort, "localhost:" + tomcatPort, null);
            // Phase A: public Nginx mode sharing the legacy HTTP port, with
            // HTTP-to-HTTPS redirect enabled for the global domain.
            var publicSettings = new GlobalWebsiteAccessSettings(Domain, GlobalWebsiteIngressMode.PublicNginx,
                legacyPort, httpsPort, certPath, keyPath, RedirectHttpToHttps: true);
            await RunNginxAsync(nginxRoot, publicSettings, legacy, routes);
            try
            {
                var authority = Domain + ":" + httpsPort;
                foreach (var ipHost in new[] { "127.0.0.1:" + legacyPort, "localhost", "192.0.2.10" })
                {
                    var legacyRoot = await SendAsync(legacyPort, ipHost, null, "GET", "/");
                    Assert.AreEqual(200, legacyRoot.Status, "IP/other Host must keep reaching the legacy server: " + ipHost);
                    StringAssert.Contains(legacyRoot.Body, "LEGACY-ROOT");
                }

                var redirect = await SendAsync(legacyPort, Domain + ":" + legacyPort, null, "GET", "/" + Product + "/index.jsp");
                Assert.AreEqual(301, redirect.Status);
                Assert.AreEqual("https://" + Domain + ":" + httpsPort + "/" + Product + "/index.jsp", redirect.Header("Location"));

                var page = await SendAsync(httpsPort, authority, thumbprint, "GET", "/" + Product + "/index.jsp");
                Assert.AreEqual(200, page.Status);
                StringAssert.Contains(page.Header("Content-Security-Policy") ?? "", "upgrade-insecure-requests");
                StringAssert.Contains(page.Body, "basePath=http://" + authority + "/" + Product + "/");
                StringAssert.Contains(page.Body, "xfh=" + authority);
                StringAssert.Contains(page.Body, "xfp=https");
                StringAssert.Contains(page.Body, "xfport=" + httpsPort);

                await CheckUploadAsync(httpsPort, authority, thumbprint);
                await AssertLoginAsync(httpsPort, authority, thumbprint, "https://" + authority);

                var noSlash = await SendAsync(httpsPort, authority, thumbprint, "GET", "/" + Product);
                Assert.AreEqual(301, noSlash.Status);
                StringAssert.EndsWith(noSlash.Header("Location") ?? "", "/" + Product + "/");
                Assert.AreEqual(404, (await SendAsync(httpsPort, authority, thumbprint, "GET", "/")).Status);
                Assert.AreEqual(204, (await SendAsync(httpsPort, authority, thumbprint, "GET", GlobalWebsiteTlsProbe.HealthPath)).Status);
                Assert.AreEqual("echo:hello", await WebSocketEchoAsync(httpsPort, authority, thumbprint, "/" + Product + "/echo", "hello"));
            }
            finally { await StopNginxAsync(nginxRoot); }

            // Phase B: FRP mode. FRPC's https2http plugin forwards plain HTTP
            // with the public Host to the private loopback listener; the FRPS
            // HTTPS entrance uses a non-default port.
            var frpSettings = new GlobalWebsiteAccessSettings(Domain, GlobalWebsiteIngressMode.FrpHttpsToHttp,
                loopbackPort, 8443, certPath, keyPath);
            await RunNginxAsync(nginxRoot, frpSettings, legacy, routes);
            try
            {
                var authority = Domain + ":8443";
                var legacyRoot = await SendAsync(legacyPort, "127.0.0.1:" + legacyPort, null, "GET", "/");
                StringAssert.Contains(legacyRoot.Body, "LEGACY-ROOT");

                var page = await SendAsync(loopbackPort, authority, null, "GET", "/" + Product + "/index.jsp");
                Assert.AreEqual(200, page.Status);
                StringAssert.Contains(page.Header("Content-Security-Policy") ?? "", "upgrade-insecure-requests");
                StringAssert.Contains(page.Body, "basePath=http://" + authority + "/" + Product + "/");
                StringAssert.Contains(page.Body, "xfp=https");
                StringAssert.Contains(page.Body, "xfport=8443");

                await CheckUploadAsync(loopbackPort, authority, null);
                var bin = Environment.GetEnvironmentVariable("MCPANEL_COMBINED_FRP");
                if (!string.IsNullOrEmpty(bin))
                    await CheckRealFrpAsync(bin!, work, frpSettings.HttpsPort, thumbprint,
                        GlobalWebsiteRoutePlanner.Build(frpSettings, new[] { legacy }, routes).FrpProxyToml!);
                await AssertLoginAsync(loopbackPort, authority, null, "https://" + authority);

                var noSlash = await SendAsync(loopbackPort, authority, null, "GET", "/" + Product);
                Assert.AreEqual(301, noSlash.Status);
                Assert.AreEqual("/" + Product + "/", noSlash.Header("Location"));
                Assert.AreEqual("echo:frp", await WebSocketEchoAsync(loopbackPort, authority, null, "/" + Product + "/echo", "frp"));
            }
            finally { await StopNginxAsync(nginxRoot); }
        }
        finally
        {
            try { if (tomcat is { HasExited: false }) { tomcat.Kill(); tomcat.WaitForExit(15000); } } catch { }
            KillProcessesUnder(work);
            try { Directory.Delete(work, recursive: true); } catch { }
        }
    }

    private static async Task CheckUploadAsync(int port, string host, string? thumbprint)
    {
        const string boundary = "mcgo-test-1744";
        const string filename = "作品-视频.mp4";
        var payload = new byte[3 * 1024 * 1024 + 17];
        new Random(42).NextBytes(payload);
        var prefix = Encoding.UTF8.GetBytes("--" + boundary + "\r\nContent-Disposition: form-data; name=\"file\"; filename=\"" +
            filename + "\"\r\nContent-Type: video/mp4\r\n\r\n");
        var suffix = Encoding.ASCII.GetBytes("\r\n--" + boundary + "--\r\n");
        var length = prefix.Length + payload.Length + suffix.Length;
        var head = Encoding.ASCII.GetBytes($"POST /{Product}/upload HTTP/1.1\r\nHost: {host}\r\nConnection: close\r\n" +
            $"Content-Type: multipart/form-data; boundary={boundary}\r\nContent-Length: {length}\r\n\r\n");
        using var tcp = new TcpClient();
        using var stream = await ConnectAsync(tcp, port, thumbprint);
        try
        {
            foreach (var block in new[] { head, prefix, payload, suffix }) await stream.WriteAsync(block, 0, block.Length);
        }
        catch (IOException) { /* Read a possible rejection sent before the body completed. */ }
        using var reader = new StreamReader(stream);
        var response = await reader.ReadToEndAsync();
        StringAssert.StartsWith(response, "HTTP/1.1 200", response.Substring(0, Math.Min(response.Length, 350)));
        using var sha = System.Security.Cryptography.SHA256.Create();
        StringAssert.Contains(response, filename + "|" + payload.Length + "|" + Convert.ToBase64String(sha.ComputeHash(payload)));
        Console.WriteLine($"Multipart verified: {host}, {payload.Length} bytes, UTF-8 filename and SHA-256");
    }

    private static async Task CheckRealFrpAsync(string bin, string work, int web, string thumbprint, string proxy)
    {
        var control = FreePort();
        var auth = Guid.NewGuid().ToString("N");
        Process Start(string name, string text)
        {
            var file = Path.Combine(work, name + ".toml");
            File.WriteAllText(file, text, new UTF8Encoding(false));
            return Process.Start(new ProcessStartInfo(Path.Combine(bin, name + ".exe"), "-c \"" + file + "\"")
                { WorkingDirectory = work, UseShellExecute = false, CreateNoWindow = true })!;
        }
        using var server = Start("frps", $"bindAddr=\"127.0.0.1\"\nproxyBindAddr=\"127.0.0.1\"\nbindPort={control}\nvhostHTTPSPort={web}\nauth.token=\"{auth}\"\n");
        Process? client = null;
        try
        {
            await WaitForAsync(() => Task.FromResult(IsListening(control)), TimeSpan.FromSeconds(15), "frps startup");
            client = Start("frpc", $"serverAddr=\"127.0.0.1\"\nserverPort={control}\nauth.token=\"{auth}\"\n" + proxy);
            await Task.Delay(3000);
            Assert.IsFalse(client.HasExited);
            var host = Domain + ":" + web;
            var page = await SendAsync(web, host, thumbprint, "GET", "/" + Product + "/index.jsp");
            Assert.AreEqual(200, page.Status);
            StringAssert.Contains(page.Body, "xff=127.0.0.2\n");
            StringAssert.Contains(page.Body, "real=127.0.0.2\n");
            StringAssert.Contains(page.Body, "xfp=https");
            await CheckUploadAsync(web, host, thumbprint);
            await AssertLoginAsync(web, host, thumbprint, "https://" + host);
            Assert.AreEqual("echo:tls", await WebSocketEchoAsync(web, host, thumbprint, "/" + Product + "/echo", "tls"));
            var media = await SendAsync(web, host, thumbprint, "GET", "/" + Product + "/sample.mp4", range: "bytes=5-9");
            Assert.AreEqual(206, media.Status);
            Assert.AreEqual("bytes 5-9/16", media.Header("Content-Range"));
            Assert.AreEqual("56789", media.Body);
            Console.WriteLine("Verified FRPS/FRPC HTTPS -> nginx -> Tomcat: client IP, session, redirects, WebSocket, Range");
        }
        finally
        {
            foreach (var p in new[] { client, server })
                if (p != null && !p.HasExited) { p.Kill(); p.WaitForExit(5000); }
            client?.Dispose();
        }
    }

    private static async Task AssertLoginAsync(int port, string authority, string? thumbprint, string publicOrigin)
    {
        var login = await SendAsync(port, authority, thumbprint, "POST", "/" + Product + "/login.jsp");
        Assert.AreEqual(302, login.Status);
        // Absolute http:// redirect built from the classic basePath must be
        // rewritten to the public HTTPS authority.
        Assert.AreEqual(publicOrigin + "/" + Product + "/index.jsp", login.Header("Location"));
        var cookies = login.All("Set-Cookie").ToArray();
        var session = cookies.Single(c => c.StartsWith("JSESSIONID=", StringComparison.Ordinal));
        StringAssert.Contains(session, "Path=/" + Product);
        var pref = cookies.Single(c => c.StartsWith("PREF=", StringComparison.Ordinal));
        StringAssert.Contains(pref, "Path=/" + Product + "/");

        var relative = await SendAsync(port, authority, thumbprint, "GET", "/" + Product + "/rel.jsp");
        Assert.AreEqual(302, relative.Status);
        // Browsers resolve a relative Location against the request URL.
        var location = relative.Header("Location") ?? "";
        var resolved = new Uri(new Uri(publicOrigin + "/" + Product + "/rel.jsp"), location);
        Assert.AreEqual(publicOrigin + "/" + Product + "/index.jsp", resolved.AbsoluteUri,
            "Relative redirect escaped the product subtree: " + location);

        var sessionCookie = session.Split(';')[0];
        var after = await SendAsync(port, authority, thumbprint, "GET", "/" + Product + "/index.jsp", sessionCookie);
        StringAssert.Contains(after.Body, "user=alice");
    }

    private static async Task RunNginxAsync(string nginxRoot, GlobalWebsiteAccessSettings settings,
        NginxProxyRule legacy, IReadOnlyList<NginxProductProxyService.ProductRoute> routes)
    {
        var plan = GlobalWebsiteRoutePlanner.Build(settings, new[] { legacy }, routes);
        var options = new NginxRuntimeOptions
        {
            Rules = plan.Rules.ToList(),
            GlobalWebsiteBinding = new GlobalWebsiteBindingProfile(plan.Settings, Array.Empty<string>())
        };
        NginxRuntimeManager.ValidateOptions(options);
        var probe = NginxRuntimeManager.WriteManagedConfig(nginxRoot, options);
        var exe = Path.Combine(nginxRoot, "nginx.exe");
        var test = Run(exe, "-p \"" + nginxRoot + "/\" -t", nginxRoot);
        Assert.AreEqual(0, test.ExitCode, "nginx -t failed:" + Environment.NewLine + test.Output);
        Process.Start(new ProcessStartInfo(exe, "-p \"" + nginxRoot + "/\"")
        {
            WorkingDirectory = nginxRoot, UseShellExecute = false, CreateNoWindow = true
        });
        var port = settings.Mode == GlobalWebsiteIngressMode.PublicNginx ? settings.HttpsPort : settings.HttpPort;
        await WaitForAsync(() => Task.FromResult(IsListening(port)), TimeSpan.FromSeconds(30), "nginx did not start listening.");
        await EnvironmentRuntimeService.VerifyListenersAsync(nginxRoot, options, probe, default);
        var custom = Path.Combine(nginxRoot, "conf", "custom",
            $"server-{legacy.ListenPort}-{FileUtil.Sha256Hex("localhost").Substring(0, 12)}-test.conf");
        File.WriteAllText(custom, "location = /custom-test { return 202; }", new UTF8Encoding(false));
        probe = NginxRuntimeManager.WriteManagedConfig(nginxRoot, options);
        var reload = Run(exe, "-p \"" + nginxRoot + "/\" -s reload", nginxRoot);
        Assert.AreEqual(0, reload.ExitCode, reload.Output);
        await EnvironmentRuntimeService.VerifyListenersAsync(nginxRoot, options, probe, default);
        Assert.AreEqual(202, (await SendAsync(legacy.ListenPort, "localhost", null, "GET", "/custom-test")).Status);
    }

    internal static async Task ThroughNginxAsync(string bundle, int backend, Func<int, Task> run, ExpressConfiguration? direct = null, bool checkFrp = false, ExpressTraffic? idleMonitor = null)
    {
        var root = Path.Combine(Path.GetTempPath(), "mcgo-hub-nginx-" + Guid.NewGuid().ToString("N"));
        try
        {
            CopyDirectory(Directory.GetDirectories(Path.Combine(bundle, "nginx")).Single(), root);
            var port = FreePort();
            var options = new NginxRuntimeOptions { Rules = { new NginxProxyRule
                { ListenPort = port, ProxyTarget = $"http://127.0.0.1:{backend}" } } };
            var frpPort = 0;
            if (checkFrp)
            {
                do { frpPort = FreePort(); } while (frpPort == port);
                var plan = GlobalWebsiteRoutePlanner.Build(
                    new GlobalWebsiteAccessSettings(Domain, GlobalWebsiteIngressMode.FrpHttpsToHttp,
                        frpPort, 8443, Path.Combine(root, "cert.pem"), Path.Combine(root, "key.pem")),
                    options.Rules, new[] { new NginxProductProxyService.ProductRoute("express-YX030105", "/YX030105/", backend, true) });
                options = new NginxRuntimeOptions { Rules = plan.Rules.ToList() };
            }
            var probe = NginxRuntimeManager.WriteManagedConfig(root, options);
            var file = Path.Combine(root, "conf", "nginx.conf");
            var config = direct == null ? File.ReadAllText(file) :
                NginxRuntimeManager.BuildManagedConfig(options, probe, NginxUpstreams.From(direct));
            if (direct != null)
            {
                var site = direct.Sites.Single(s => s.Port == backend);
                StringAssert.Contains(config, site.Rolling ? "proxy_pass http://127.0.0.1:$mcgo_backend;" :
                    $"proxy_pass http://127.0.0.1:{site.Applications[0].Backend};");
                Assert.IsFalse(config.Contains($"proxy_pass http://127.0.0.1:{backend};"));
            }
            File.WriteAllText(file, config.Replace($"listen       {port};", $"listen       127.0.0.1:{port};"),
                new UTF8Encoding(false));
            Process.Start(new ProcessStartInfo(Path.Combine(root, "nginx.exe"), "-p \"" + root + "/\"")
                { WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true });
            try { await EnvironmentRuntimeService.VerifyListenersAsync(root, options, probe, default); }
            catch (Exception error) { throw new IOException(File.ReadAllText(Path.Combine(root, "logs", "error.log")), error); }
            try
            {
                if (idleMonitor != null)
                {
                    var exe = Path.Combine(root, "nginx.exe");
                    var old = config.Replace("location = /.__mcgo_traffic_", "location = /legacy_");
                    File.WriteAllText(file, old.Replace($"listen       {port};", $"listen       127.0.0.1:{port};"), new UTF8Encoding(false));
                    Assert.IsTrue(DirectTrafficCheck.NeedsUpgrade(exe, options, direct!));
                    await idleMonitor.Check.CheckAsync(options, old, default);
                    StringAssert.Contains(idleMonitor.Capture().MonitorIssue!, "缺少监控配置");
                    var path = "/.__mcgo_" + Guid.NewGuid().ToString("N");
                    config = config.Replace(probe, path);
                    File.WriteAllText(file, config.Replace($"listen       {port};", $"listen       127.0.0.1:{port};"), new UTF8Encoding(false));
                    Assert.IsFalse(DirectTrafficCheck.NeedsUpgrade(exe, options, direct!));
                    await NginxReload.SendViaServiceAsync(root, default, () => NginxReload.Handle(root));
                    await EnvironmentRuntimeService.VerifyListenersAsync(root, options, path, default);
                    await idleMonitor.Check.CheckAsync(options, config, default);
                    var snapshot = idleMonitor.Capture();
                    Assert.AreEqual(0, snapshot.SilentSites, snapshot.MonitorIssue);
                    Assert.AreEqual(0L, snapshot.RequestsSinceStart);
                    Assert.AreEqual(0d, snapshot.Rate);
                    Assert.IsNull(snapshot.AverageMs);
                    Assert.AreEqual(0L, snapshot.GatewayErrors);
                    return;
                }
                await run(port);
                if (checkFrp)
                {
                    var page = await SendAsync(frpPort, Domain, null, "GET", "/YX030105/headers.aspx");
                    Assert.AreEqual(200, page.Status);
                    StringAssert.Contains(page.Body, Domain + ":8443|https|/YX030105/");
                    foreach (var status in new[] { 502, 504 })
                        Assert.AreEqual(status, (await SendAsync(frpPort, Domain, null, "GET",
                            $"/YX030105/error{status}.aspx?token=private-test-value")).Status);
                }
            }
            finally { await StopNginxAsync(root); }
            if (direct != null)
            {
                var log = Directory.GetFiles(Path.Combine(root, "logs"), "mcgo-gateway-????-??-??.log").Single();
                var records = File.ReadAllText(log);
                StringAssert.Contains(records, " 101 upstream=127.0.0.1:");
                if (checkFrp)
                {
                    StringAssert.Contains(records, " 502 upstream=");
                    StringAssert.Contains(records, " 504 upstream=");
                    Assert.IsFalse(records.Contains("private-test-value"));
                }
            }
        }
        finally
        {
            KillProcessesUnder(root);
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static async Task StopNginxAsync(string nginxRoot)
    {
        Run(Path.Combine(nginxRoot, "nginx.exe"), "-p \"" + nginxRoot + "/\" -s stop", nginxRoot);
        var exe = Path.GetFullPath(Path.Combine(nginxRoot, "nginx.exe"));
        await WaitForAsync(() => Task.FromResult(!Process.GetProcessesByName("nginx").Any(p => SameImage(p, exe))),
            TimeSpan.FromSeconds(20), "nginx did not stop.");
    }

    private static Process StartTomcat(string jdk, string home, string baseDir, int port)
    {
        foreach (var name in new[] { "logs", "temp", "work", "webapps" })
            Directory.CreateDirectory(Path.Combine(baseDir, name));
        CopyDirectory(Path.Combine(home, "conf"), Path.Combine(baseDir, "conf"));
        var serverXml = Path.Combine(baseDir, "conf", "server.xml");
        File.WriteAllText(serverXml, File.ReadAllText(serverXml)
            .Replace("port=\"8005\"", "port=\"-1\"")
            .Replace("port=\"8080\"", "port=\"" + port + "\""));

        var root = Path.Combine(baseDir, "webapps", "ROOT");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "index.jsp"), "<%@ page contentType=\"text/plain\" %>LEGACY-ROOT");

        var app = Path.Combine(baseDir, "webapps", Product);
        var classes = Path.Combine(app, "WEB-INF", "classes");
        Directory.CreateDirectory(classes);
        // The classic MyEclipse/JSP template used by many teaching systems.
        const string basePath =
            "String path = request.getContextPath();" +
            "String basePath = request.getScheme()+\"://\"+request.getServerName()+\":\"+request.getServerPort()+path+\"/\";";
        File.WriteAllText(Path.Combine(app, "index.jsp"),
            "<%@ page contentType=\"text/plain;charset=UTF-8\" %><%" + basePath +
            "out.print(\"basePath=\" + basePath + \"\\n\");" +
            "out.print(\"xff=\" + request.getHeader(\"X-Forwarded-For\") + \"\\n\");" +
            "out.print(\"real=\" + request.getHeader(\"X-Real-IP\") + \"\\n\");" +
            "out.print(\"xfh=\" + request.getHeader(\"X-Forwarded-Host\") + \"\\n\");" +
            "out.print(\"xfp=\" + request.getHeader(\"X-Forwarded-Proto\") + \"\\n\");" +
            "out.print(\"xfport=\" + request.getHeader(\"X-Forwarded-Port\") + \"\\n\");" +
            "out.print(\"user=\" + session.getAttribute(\"user\") + \"\\n\");%>");
        File.WriteAllText(Path.Combine(app, "login.jsp"),
            "<%" + basePath + "session.setAttribute(\"user\", \"alice\");" +
            "javax.servlet.http.Cookie pref = new javax.servlet.http.Cookie(\"PREF\", \"1\"); pref.setPath(\"/\"); response.addCookie(pref);" +
            "response.sendRedirect(basePath + \"index.jsp\");%>");
        File.WriteAllText(Path.Combine(app, "rel.jsp"), "<%response.sendRedirect(\"index.jsp\");%>");
        File.WriteAllText(Path.Combine(app, "sample.mp4"), "0123456789abcdef", Encoding.ASCII);
        var upload = Path.Combine(baseDir, "Upload.java");
        File.WriteAllText(upload, """
            import javax.servlet.http.*;
            import javax.servlet.annotation.*;
            import java.io.*;
            @WebServlet("/upload") @MultipartConfig
            public class Upload extends HttpServlet {
                protected void doPost(HttpServletRequest req, HttpServletResponse resp) throws IOException {
                    try {
                        req.setCharacterEncoding("UTF-8");
                        Part part = req.getPart("file");
                        byte[] bytes = new byte[16384];
                        java.security.MessageDigest hash = java.security.MessageDigest.getInstance("SHA-256");
                        try (InputStream in = part.getInputStream()) {
                            for (int n; (n = in.read(bytes)) != -1;) hash.update(bytes, 0, n);
                        }
                        resp.setContentType("text/plain;charset=UTF-8");
                        resp.getWriter().print(part.getSubmittedFileName() + "|" + part.getSize() + "|" +
                            java.util.Base64.getEncoder().encodeToString(hash.digest()));
                    } catch (Exception e) { throw new IOException(e); }
                }
            }
            """, new UTF8Encoding(false));
        var compileUpload = Run(Path.Combine(jdk, "bin", "javac.exe"),
            "--release 8 -cp \"" + Path.Combine(home, "lib", "servlet-api.jar") + "\" -d \"" + classes + "\" \"" + upload + "\"", baseDir);
        Assert.AreEqual(0, compileUpload.ExitCode, compileUpload.Output);
        var echo = Path.Combine(baseDir, "Echo.java");
        File.WriteAllText(echo,
            "import javax.websocket.OnMessage; import javax.websocket.server.ServerEndpoint;" +
            "@ServerEndpoint(\"/echo\") public class Echo { @OnMessage public String onMessage(String text) { return \"echo:\" + text; } }");
        var javac = Run(Path.Combine(jdk, "bin", "javac.exe"),
            "--release 8 -cp \"" + Path.Combine(home, "lib", "websocket-api.jar") + "\" -d \"" + classes + "\" \"" + echo + "\"", baseDir);
        Assert.AreEqual(0, javac.ExitCode, "javac failed: " + javac.Output);

        var arguments = string.Join(" ", new[]
        {
            "-Djava.util.logging.manager=org.apache.juli.ClassLoaderLogManager",
            "-Djava.util.logging.config.file=\"" + Path.Combine(baseDir, "conf", "logging.properties") + "\"",
            "-Dcatalina.home=\"" + home + "\"", "-Dcatalina.base=\"" + baseDir + "\"",
            "-Djava.io.tmpdir=\"" + Path.Combine(baseDir, "temp") + "\"",
            "-cp \"" + Path.Combine(home, "bin", "bootstrap.jar") + ";" + Path.Combine(home, "bin", "tomcat-juli.jar") + "\"",
            "org.apache.catalina.startup.Bootstrap start"
        });
        return Process.Start(new ProcessStartInfo(Path.Combine(jdk, "bin", "java.exe"), arguments)
        {
            WorkingDirectory = baseDir, UseShellExecute = false, CreateNoWindow = true
        })!;
    }

    private sealed class RawResponse
    {
        internal RawResponse(int status, List<KeyValuePair<string, string>> headers, string body)
        { Status = status; Headers = headers; Body = body; }
        internal int Status { get; }
        internal List<KeyValuePair<string, string>> Headers { get; }
        internal string Body { get; }
        internal string? Header(string name) => All(name).FirstOrDefault();
        internal IEnumerable<string> All(string name) =>
            Headers.Where(h => h.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Select(h => h.Value);
    }

    private static async Task<Stream> ConnectAsync(TcpClient tcp, int port, string? thumbprint)
    {
        if (thumbprint != null && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MCPANEL_COMBINED_FRP")))
            tcp.Client.Bind(new IPEndPoint(IPAddress.Parse("127.0.0.2"), 0));
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        Stream stream = tcp.GetStream();
        if (thumbprint is null) return stream;
        // Accept only the exact ephemeral test certificate, with SNI = domain.
        var tls = new SslStream(stream, false, (_, certificate, _, _) =>
            certificate is not null && string.Equals(new System.Security.Cryptography.X509Certificates.X509Certificate2(certificate).Thumbprint,
                thumbprint, StringComparison.OrdinalIgnoreCase));
        await tls.AuthenticateAsClientAsync(Domain, null, SslProtocols.Tls12, false);
        return tls;
    }

    private static async Task<RawResponse> SendAsync(int port, string host, string? thumbprint, string method,
        string path, string? cookie = null, string? range = null)
    {
        using var tcp = new TcpClient();
        using var stream = await ConnectAsync(tcp, port, thumbprint);
        var request = method + " " + path + " HTTP/1.1\r\nHost: " + host + "\r\nConnection: close\r\nUser-Agent: MCPanel-IT\r\n" +
            (range is null ? "" : "Range: " + range + "\r\n") +
            (cookie is null ? "" : "Cookie: " + cookie + "\r\n") +
            (method == "POST" ? "Content-Length: 0\r\n" : "") + "\r\n";
        var bytes = Encoding.ASCII.GetBytes(request);
        await stream.WriteAsync(bytes, 0, bytes.Length);
        using var buffer = new MemoryStream();
        var copy = stream.CopyToAsync(buffer);
        if (await Task.WhenAny(copy, Task.Delay(TimeSpan.FromSeconds(30))) != copy)
            throw new TimeoutException("HTTP response timed out: " + path);
        await copy;
        var raw = buffer.ToArray();
        var split = IndexOf(raw, Encoding.ASCII.GetBytes("\r\n\r\n"));
        if (split < 0) throw new InvalidDataException("Malformed HTTP response for " + path);
        var head = Encoding.ASCII.GetString(raw, 0, split).Split(new[] { "\r\n" }, StringSplitOptions.None);
        var status = int.Parse(head[0].Split(' ')[1]);
        var headers = head.Skip(1).Select(line => line.Split(new[] { ':' }, 2))
            .Select(parts => new KeyValuePair<string, string>(parts[0].Trim(), parts.Length > 1 ? parts[1].Trim() : ""))
            .ToList();
        var body = raw.Skip(split + 4).ToArray();
        if (headers.Any(h => h.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) &&
                             h.Value.IndexOf("chunked", StringComparison.OrdinalIgnoreCase) >= 0))
            body = Dechunk(body);
        return new RawResponse(status, headers, Encoding.UTF8.GetString(body));
    }

    private static async Task<string> WebSocketEchoAsync(int port, string host, string? thumbprint, string path, string message)
    {
        using var tcp = new TcpClient();
        using var stream = await ConnectAsync(tcp, port, thumbprint);
        var handshake = Encoding.ASCII.GetBytes("GET " + path + " HTTP/1.1\r\nHost: " + host +
            "\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Version: 13\r\n" +
            "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n\r\n");
        await stream.WriteAsync(handshake, 0, handshake.Length);
        var head = new StringBuilder();
        while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            var one = await ReadExactAsync(stream, 1);
            head.Append((char)one[0]);
        }
        StringAssert.StartsWith(head.ToString(), "HTTP/1.1 101", "WebSocket upgrade failed: " + head);

        var payload = Encoding.UTF8.GetBytes(message);
        var mask = new byte[] { 1, 2, 3, 4 };
        var frame = new List<byte> { 0x81, (byte)(0x80 | payload.Length) };
        frame.AddRange(mask);
        frame.AddRange(payload.Select((b, i) => (byte)(b ^ mask[i % 4])));
        await stream.WriteAsync(frame.ToArray(), 0, frame.Count);
        var header = await ReadExactAsync(stream, 2);
        Assert.AreEqual(0x81, header[0]);
        var length = header[1] & 0x7F;
        return Encoding.UTF8.GetString(await ReadExactAsync(stream, length));
    }

    private static async Task<byte[]> ReadExactAsync(Stream stream, int count)
    {
        var result = new byte[count];
        var offset = 0;
        while (offset < count)
        {
            var read = stream.ReadAsync(result, offset, count - offset);
            if (await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(20))) != read)
                throw new TimeoutException("WebSocket read timed out.");
            var n = await read;
            if (n == 0) throw new EndOfStreamException();
            offset += n;
        }
        return result;
    }

    private static byte[] Dechunk(byte[] body)
    {
        using var output = new MemoryStream();
        var position = 0;
        while (position < body.Length)
        {
            var lineEnd = IndexOf(body, Encoding.ASCII.GetBytes("\r\n"), position);
            if (lineEnd < 0) break;
            var size = Convert.ToInt32(Encoding.ASCII.GetString(body, position, lineEnd - position).Split(';')[0].Trim(), 16);
            if (size == 0) break;
            output.Write(body, lineEnd + 2, size);
            position = lineEnd + 2 + size + 2;
        }
        return output.ToArray();
    }

    private static int IndexOf(byte[] data, byte[] pattern, int start = 0)
    {
        for (var i = start; i <= data.Length - pattern.Length; i++)
        {
            var match = true;
            for (var j = 0; j < pattern.Length && match; j++) match = data[i + j] == pattern[j];
            if (match) return i;
        }
        return -1;
    }

    private static (string Cert, string Key, string Thumbprint) CreateCertificate(string folder)
    {
        var caKeys = GenerateKeys();
        var leafKeys = GenerateKeys();
        var ca = Issue("CN=MCPanel IT Root", caKeys.Public, "CN=MCPanel IT Root", caKeys.Private, null);
        var leaf = Issue("CN=" + Domain, leafKeys.Public, "CN=MCPanel IT Root", caKeys.Private, Domain);
        var cert = Path.Combine(folder, "fullchain.pem");
        var key = Path.Combine(folder, "privkey.pem");
        using (var writer = File.CreateText(cert))
        {
            var pem = new PemWriter(writer);
            pem.WriteObject(leaf);
            pem.WriteObject(ca);
        }
        using (var writer = File.CreateText(key)) new PemWriter(writer).WriteObject(leafKeys.Private);
        using var windows = new System.Security.Cryptography.X509Certificates.X509Certificate2(leaf.GetEncoded());
        return (cert, key, windows.Thumbprint);
    }

    private static AsymmetricCipherKeyPair GenerateKeys()
    {
        var generator = new RsaKeyPairGenerator();
        generator.Init(new KeyGenerationParameters(new SecureRandom(), 2048));
        return generator.GenerateKeyPair();
    }

    private static BcCertificate Issue(string subject, AsymmetricKeyParameter publicKey, string issuer,
        AsymmetricKeyParameter issuerKey, string? dnsName)
    {
        var generator = new X509V3CertificateGenerator();
        generator.SetSerialNumber(BigInteger.ValueOf(DateTime.UtcNow.Ticks));
        generator.SetIssuerDN(new X509Name(issuer));
        generator.SetSubjectDN(new X509Name(subject));
        generator.SetNotBefore(DateTime.UtcNow.AddDays(-1));
        generator.SetNotAfter(DateTime.UtcNow.AddDays(7));
        generator.SetPublicKey(publicKey);
        generator.AddExtension(X509Extensions.BasicConstraints, true,
            dnsName is null ? new BasicConstraints(0) : new BasicConstraints(false));
        if (dnsName is not null)
            generator.AddExtension(X509Extensions.SubjectAlternativeName, false,
                new GeneralNames(new GeneralName(GeneralName.DnsName, dnsName)));
        return generator.Generate(new Asn1SignatureFactory("SHA256WITHRSA", issuerKey));
    }

    private static (int ExitCode, string Output) Run(string file, string arguments, string workingDirectory)
    {
        using var process = Process.Start(new ProcessStartInfo(file, arguments)
        {
            WorkingDirectory = workingDirectory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        })!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(120000)) { process.Kill(); throw new TimeoutException(file + " timed out."); }
        return (process.ExitCode, output.Result + error.Result);
    }

    private static async Task WaitForAsync(Func<Task<bool>> condition, TimeSpan timeout, string message)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < timeout)
        {
            try { if (await condition()) return; } catch (Exception) { }
            await Task.Delay(500);
        }
        Assert.Fail(message);
    }

    private static bool IsListening(int port)
    {
        try
        {
            using var client = new TcpClient();
            return client.ConnectAsync(IPAddress.Loopback, port).Wait(1000) && client.Connected;
        }
        catch (Exception) { return false; }
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try { return ((IPEndPoint)listener.LocalEndpoint).Port; }
        finally { listener.Stop(); }
    }

    private static bool SameImage(Process process, string image)
    {
        try { return string.Equals(process.MainModule?.FileName, image, StringComparison.OrdinalIgnoreCase); }
        catch (Exception) { return false; }
    }

    private static void KillProcessesUnder(string root)
    {
        var prefix = Path.GetFullPath(root).TrimEnd('\\') + "\\";
        foreach (var process in Process.GetProcessesByName("nginx"))
        {
            try
            {
                if ((process.MainModule?.FileName ?? "").StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    process.Kill();
            }
            catch (Exception) { }
        }
    }

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var directory in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(directory.Replace(source, target));
        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            File.Copy(file, file.Replace(source, target), overwrite: true);
    }
}
