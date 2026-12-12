using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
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
using Tomlyn;
using BcCertificate = Org.BouncyCastle.X509.X509Certificate;

namespace MCPanel.Tests;

[TestClass]
[DoNotParallelize]
public sealed class FrpHttpsLoopbackIntegrationTests
{
    private const string Domain = "mcpanel-https.test";

    [TestMethod]
    [TestCategory("FrpLoopbackIntegration")]
    public async Task RealFrpcAdoptsHttpsPreservesTcpAndRollsBackWrongCertificate()
    {
        var binaries = Environment.GetEnvironmentVariable("MCPANEL_FRP_LOOPBACK_BIN");
        if (string.IsNullOrWhiteSpace(binaries))
        {
            Assert.Inconclusive("Run Verify-FrpHttpsLoopback.ps1 on an isolated Windows CI runner.");
            return;
        }
        Assert.AreEqual("true", Environment.GetEnvironmentVariable("GITHUB_ACTIONS"));
        var resolved = await Dns.GetHostAddressesAsync(Domain);
        Assert.IsTrue(resolved.Length > 0 && resolved.All(IPAddress.IsLoopback),
            "The test hostname must resolve only to loopback.");
        var folder = Path.Combine(Path.GetTempPath(), "mcpanel-frp-e2e-" + Guid.NewGuid().ToString("N"));
        var frpFolder = Path.Combine(folder, EnvironmentComponentCatalog.FrpDirectoryName);
        Directory.CreateDirectory(frpFolder);
        Process? server = null, client = null;
        TcpListener? backend = null;
        Task? backendTask = null;
        using var cancel = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        using var roots = new X509Store(StoreName.Root, StoreLocation.LocalMachine);
        X509Certificate2? trusted = null;
        bool trustedAdded = false;
        try
        {
            var caKeys = Keys();
            var ca = Certificate(caKeys, null, null, "MCPanel Loopback CI " + Guid.NewGuid().ToString("N"), true, 1);
            trusted = new X509Certificate2(ca.GetEncoded());
            roots.Open(OpenFlags.ReadWrite);
            roots.Add(trusted);
            trustedAdded = true;

            var first = CreatePair(folder, "first", ca, caKeys, 2);
            var second = CreatePair(folder, "second", ca, caKeys, 3);
            backend = new TcpListener(IPAddress.Loopback, 0);
            backend.Start();
            var localPort = ((IPEndPoint)backend.LocalEndpoint).Port;
            backendTask = ServeAsync(backend, cancel.Token);
            var ports = new HashSet<int> { localPort };
            int Port()
            {
                while (true)
                {
                    var listener = new TcpListener(IPAddress.Loopback, 0);
                    listener.Start();
                    var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                    listener.Stop();
                    if (ports.Add(port)) return port;
                }
            }
            int bind = Port(), https = Port(), admin = Port(), tcp = Port();
            var password = Guid.NewGuid().ToString("N");
            var auth = Guid.NewGuid().ToString("N");
            string PathToml(string file) => file.Replace('\\', '/');
            string serverConfig = $"""
                bindAddr = "127.0.0.1"
                bindPort = {bind}
                proxyBindAddr = "127.0.0.1"
                vhostHTTPSPort = {https}
                auth.method = "token"
                auth.token = "{auth}"
                """;
            string clientConfig = $"""
                serverAddr = "127.0.0.1"
                serverPort = {bind}
                user = "ci"
                auth.method = "token"
                auth.token = "{auth}"
                loginFailExit = false
                webServer.addr = "127.0.0.1"
                webServer.port = {admin}
                webServer.user = "ci"
                webServer.password = "{password}"
                [[proxies]]
                name = "other_tcp"
                type = "tcp"
                localIP = "127.0.0.1"
                localPort = {localPort}
                remotePort = {tcp}
                [[proxies]]
                name = "itmc_https"
                type = "https"
                customDomains = ["{Domain}"]
                [proxies.plugin]
                type = "https2http"
                localAddr = "127.0.0.1:{localPort}"
                crtPath = "{PathToml(first.CertificatePath)}"
                keyPath = "{PathToml(first.PrivateKeyPath)}"
                """;
            var serverFile = Path.Combine(frpFolder, "frps.toml");
            var config = Path.Combine(frpFolder, "frpc.toml");
            File.WriteAllText(serverFile, serverConfig, new UTF8Encoding(false));
            File.WriteAllText(config, clientConfig, new UTF8Encoding(false));
            foreach (var executable in new[] { "frps.exe", "frpc.exe" })
                File.Copy(Path.Combine(binaries!, executable), Path.Combine(frpFolder, executable));
            server = Start(Path.Combine(frpFolder, "frps.exe"), serverFile, frpFolder);
            await WaitPortAsync(bind, cancel.Token);
            client = Start(Path.Combine(frpFolder, "frpc.exe"), config, frpFolder);
            using var status = new FrpLocalStatusClient(Toml.ToModel(clientConfig));
            var baseline = await WaitStatusAsync(status, cancel.Token);
            await GlobalWebsiteTlsProbe.VerifyAsync("127.0.0.1", https, Domain, first.Thumbprint, cancel.Token);

            using var manager = new FrpManager(folder);
            var settings = new GlobalWebsiteAccessSettings(Domain, GlobalWebsiteIngressMode.FrpHttpsToHttp,
                localPort, https, second.CertificatePath, second.PrivateKeyPath);
            var applied = await manager.ApplyGlobalHttpsProxyAsync(settings, true, null, null,
                second.Thumbprint, _ => { }, cancel.Token);
            Assert.AreEqual("itmc_https", applied.ProxyName);
            Assert.IsTrue(applied.AdoptedExistingProxy);
            Assert.IsFalse(client.HasExited, "The entire FRPC process must remain running.");
            var after = await WaitStatusAsync(status, cancel.Token);
            Assert.IsTrue(after["other_tcp"].Preserves(baseline["other_tcp"]));
            await GlobalWebsiteTlsProbe.VerifyAsync("127.0.0.1", https, Domain, second.Thumbprint, cancel.Token);
            await CheckPlainTcpAsync(tcp, cancel.Token);

            // Valid certificate, intentionally mismatching expected fingerprint:
            // verify failure must restore the original config and serving cert.
            var committed = File.ReadAllBytes(config);
            await Assert.ThrowsExceptionAsync<InvalidOperationException>(() =>
                manager.ApplyGlobalHttpsProxyAsync(settings with
                {
                    CertificatePath = first.CertificatePath, PrivateKeyPath = first.PrivateKeyPath
                }, false, "itmc_https", Domain, second.Thumbprint, _ => { }, cancel.Token));
            CollectionAssert.AreEqual(committed, File.ReadAllBytes(config));
            await GlobalWebsiteTlsProbe.VerifyAsync("127.0.0.1", https, Domain, second.Thumbprint, cancel.Token);
            Assert.IsTrue((await WaitStatusAsync(status, cancel.Token))["other_tcp"].Preserves(baseline["other_tcp"]));
            await CheckPlainTcpAsync(tcp, cancel.Token);
            Assert.IsFalse(client.HasExited);

            // A local ingress failure must restore the removed FRP mapping,
            // then a confirmed removal must leave the original TCP route live.
            var binding = new GlobalWebsiteBindingProfile(settings, Array.Empty<string>(), "itmc_https");
            await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => manager.RemoveGlobalHttpsProxyAsync(
                binding, () => throw new InvalidOperationException("simulated local failure"), cancel.Token));
            CollectionAssert.AreEqual(committed, File.ReadAllBytes(config));
            await GlobalWebsiteTlsProbe.VerifyAsync("127.0.0.1", https, Domain, second.Thumbprint, cancel.Token);
            await manager.RemoveGlobalHttpsProxyAsync(binding, () => Task.CompletedTask, cancel.Token);
            var removed = await status.QueryAsync(cancel.Token);
            Assert.IsFalse(removed.ContainsKey("itmc_https"));
            Assert.IsTrue(removed["other_tcp"].Preserves(baseline["other_tcp"]));
            await CheckPlainTcpAsync(tcp, cancel.Token);
            Assert.IsFalse(client.HasExited);
        }
        finally
        {
            cancel.Cancel();
            backend?.Stop();
            foreach (var process in new[] { client, server })
                if (process is not null)
                {
                    ProcessLifecycle.TryKill(process);
                    process.Dispose();
                }
            if (backendTask is not null)
                try { await Task.WhenAny(backendTask, Task.Delay(3000)); } catch (Exception) { }
            if (trustedAdded) roots.Remove(trusted!);
            trusted?.Dispose();
            Directory.Delete(folder, true);
        }
    }

    private static async Task<IReadOnlyDictionary<string, FrpProxyRuntimeStatus>> WaitStatusAsync(
        FrpLocalStatusClient client, CancellationToken token)
    {
        for (int i = 0; i < 40; i++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var status = await client.QueryAsync(token);
                if (status.TryGetValue("other_tcp", out var tcp) && tcp.Healthy &&
                    status.TryGetValue("itmc_https", out var https) && https.Healthy) return status;
            }
            catch (InvalidOperationException) { }
            await Task.Delay(500, token);
        }
        throw new AssertFailedException("The real FRPC proxies did not become healthy.");
    }

    private static Process Start(string exe, string config, string folder) =>
        Process.Start(new ProcessStartInfo
        {
            FileName = exe, Arguments = "-c \"" + config + "\"", WorkingDirectory = folder,
            UseShellExecute = false, CreateNoWindow = true
        }) ?? throw new AssertFailedException("Unable to start isolated FRP process.");

    private static async Task WaitPortAsync(int port, CancellationToken token)
    {
        for (int i = 0; i < 40; i++)
        {
            token.ThrowIfCancellationRequested();
            using var tcp = new TcpClient();
            try { await tcp.ConnectAsync(IPAddress.Loopback, port); return; }
            catch (SocketException) { await Task.Delay(250, token); }
        }
        throw new AssertFailedException("The loopback FRPS port did not open.");
    }

    private static async Task ServeAsync(TcpListener server, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await server.AcceptTcpClientAsync(); }
            catch (SocketException) when (token.IsCancellationRequested) { return; }
            catch (ObjectDisposedException) when (token.IsCancellationRequested) { return; }
            using (client)
            {
                try
                {
                    using var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, true);
                    var request = await reader.ReadLineAsync();
                    if (request is null) continue;
                    while (!string.IsNullOrEmpty(await reader.ReadLineAsync())) { }
                    var response = request.Contains(GlobalWebsiteTlsProbe.HealthPath)
                        ? "HTTP/1.1 204 No Content\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
                        : "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nOK";
                    var data = Encoding.ASCII.GetBytes(response);
                    await stream.WriteAsync(data, 0, data.Length, token);
                }
                catch (IOException) { }
            }
        }
    }

    private static async Task CheckPlainTcpAsync(int port, CancellationToken token)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        using var stream = tcp.GetStream();
        var request = Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(request, 0, request.Length, token);
        using var reader = new StreamReader(stream, Encoding.ASCII);
        var read = reader.ReadLineAsync();
        if (await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(10), token)) != read)
            throw new AssertFailedException("Existing TCP proxy did not return its response in time.");
        StringAssert.Contains(await read, "200 OK");
    }

    private static AsymmetricCipherKeyPair Keys()
    {
        var gen = new RsaKeyPairGenerator();
        gen.Init(new KeyGenerationParameters(new SecureRandom(), 2048));
        return gen.GenerateKeyPair();
    }

    private static BcCertificate Certificate(AsymmetricCipherKeyPair keys, BcCertificate? ca,
        AsymmetricCipherKeyPair? caKeys, string name, bool isCa, int serial)
    {
        var gen = new X509V3CertificateGenerator();
        var subject = new X509Name("CN=" + name);
        gen.SetSerialNumber(BigInteger.ValueOf(serial));
        gen.SetIssuerDN(ca?.SubjectDN ?? subject);
        gen.SetSubjectDN(subject);
        gen.SetNotBefore(DateTime.UtcNow.AddDays(-1));
        gen.SetNotAfter(DateTime.UtcNow.AddDays(3));
        gen.SetPublicKey(keys.Public);
        gen.AddExtension(X509Extensions.BasicConstraints, true, new BasicConstraints(isCa));
        gen.AddExtension(X509Extensions.KeyUsage, true,
            new KeyUsage(isCa ? KeyUsage.KeyCertSign | KeyUsage.CrlSign : KeyUsage.DigitalSignature | KeyUsage.KeyEncipherment));
        if (!isCa)
        {
            gen.AddExtension(X509Extensions.SubjectAlternativeName, false,
                new GeneralNames(new GeneralName(GeneralName.DnsName, name)));
            gen.AddExtension(X509Extensions.ExtendedKeyUsage, false, new ExtendedKeyUsage(KeyPurposeID.id_kp_serverAuth));
        }
        return gen.Generate(new Asn1SignatureFactory("SHA256WITHRSA", (caKeys ?? keys).Private));
    }

    private static WebsiteCertificateInfo CreatePair(string folder, string label, BcCertificate ca,
        AsymmetricCipherKeyPair caKeys, int serial)
    {
        var keys = Keys();
        var leaf = Certificate(keys, ca, caKeys, Domain, false, serial);
        var cert = Path.Combine(folder, label + ".pem");
        var key = Path.Combine(folder, label + ".key");
        using (var writer = File.CreateText(cert))
        {
            var pem = new PemWriter(writer);
            pem.WriteObject(leaf);
            pem.WriteObject(ca);
        }
        using (var writer = File.CreateText(key)) new PemWriter(writer).WriteObject(keys.Private);
        return WebsiteCertificateStore.Inspect(cert, key, Domain);
    }
}
