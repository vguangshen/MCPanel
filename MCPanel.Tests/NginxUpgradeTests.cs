using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MCPanel.Tests;

[TestClass]
public class NginxUpgradeTests
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "mcgo-switch-" + Guid.NewGuid().ToString("N"));
    private string Exe => Path.Combine(root, "nginx.exe");
    private string Candidate => Path.Combine(root, "candidate.exe");
    private string Config => Path.Combine(root, "conf", "custom", "site.conf");

    private sealed class BrokenStream : MemoryStream
    {
        public BrokenStream() : base(new byte[16]) { }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
            Position == Length ? Task.FromException<int>(new IOException("Unexpected EOF")) :
                base.ReadAsync(buffer, offset, count, token);
    }

    private sealed class PackageHandler(Func<int, HttpContent> content) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content(++Calls) });
    }

    private Task<string> Download(EnvironmentInstaller installer, CancellationToken token = default, Action<InstallProgress>? progress = null) =>
        installer.DownloadCoreAsync("https://cdn.example.test/package.zip?private=abc", root,
            EnvironmentComponentCatalog.NginxPackageFileName, progress ?? (_ => { }), 0, 65, token);

    [TestMethod]
    public async Task RepeatedEofShowsOfflineLocationWithoutPublishingPartialOrLeakingQuery()
    {
        using var handler = new PackageHandler(_ => new StreamContent(new BrokenStream()));
        using var installer = new EnvironmentInstaller(handler);
        var failure = await Assert.ThrowsExceptionAsync<IOException>(() => Download(installer));
        Assert.AreEqual(3, handler.Calls);
        StringAssert.Contains(failure.Message, Path.Combine(root, EnvironmentComponentCatalog.NginxPackageFileName));
        Assert.IsFalse(failure.Message.Contains("private=abc"));
        Assert.IsFalse(File.Exists(Path.Combine(root, EnvironmentComponentCatalog.NginxPackageFileName)));
        Assert.AreEqual(0, Directory.GetFiles(root, "*.download").Length);
    }

    [TestMethod]
    public async Task RetryStopsOnCancellationAndNeverAcceptsAnInvalidPackage()
    {
        using var cancel = new CancellationTokenSource();
        using var handler = new PackageHandler(_ => new StreamContent(new BrokenStream()));
        using var installer = new EnvironmentInstaller(handler);
        try
        {
            await Download(installer, cancel.Token, p => { if (p.Message.Contains("重新下载")) cancel.Cancel(); });
            Assert.Fail("Expected cancellation");
        }
        catch (OperationCanceledException) { Assert.IsTrue(cancel.IsCancellationRequested); }
        Assert.AreEqual(1, handler.Calls);
        using var invalid = new PackageHandler(_ => new ByteArrayContent(new byte[42]));
        using var second = new EnvironmentInstaller(invalid);
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() => Download(second));
        Assert.AreEqual(1, invalid.Calls);
        Assert.IsFalse(File.Exists(Path.Combine(root, EnvironmentComponentCatalog.NginxPackageFileName)));
    }

    [TestMethod]
    [TestCategory("NginxTomcatIntegration")]
    public async Task InterruptedOfficialDownloadRestartsCleanlyAndOfflineCacheAvoidsNetwork()
    {
        var bundle = Environment.GetEnvironmentVariable("MCPANEL_NGINX_TOMCAT_ROOT");
        if (string.IsNullOrEmpty(bundle)) Assert.Inconclusive("Run Verify-NginxTomcatSubdirectory.ps1");
        var zip = Path.Combine(bundle!, "dl-nginx", EnvironmentComponentCatalog.NginxPackageFileName);
        if (!File.Exists(zip)) Assert.Inconclusive("Official archive required.");
        using var handler = new PackageHandler(attempt =>
        {
            if (attempt == 1) return new StreamContent(new BrokenStream());
            if (attempt == 2)
            {
                var shortBody = new ByteArrayContent(new byte[15]);
                shortBody.Headers.ContentLength = 100;
                return shortBody;
            }
            return new ByteArrayContent(File.ReadAllBytes(zip));
        });
        using var installer = new EnvironmentInstaller(handler);
        var target = await Download(installer);
        Assert.AreEqual(3, handler.Calls);
        NginxUpgrade.VerifyArchive(target);
        Assert.AreEqual(0, Directory.GetFiles(root, "*.download").Length);
        using var offline = new PackageHandler(_ => throw new AssertFailedException("Unexpected network request"));
        using var offlineInstaller = new EnvironmentInstaller(offline);
        Assert.AreEqual(target, await Download(offlineInstaller));
        Assert.AreEqual(0, offline.Calls);
    }

    [TestInitialize]
    public void Prepare()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Config)!);
        File.WriteAllText(Config, "custom");
        File.WriteAllText(Exe, "nginx/1.14.2");
        File.WriteAllText(Candidate, "nginx/" + NginxUpgrade.Target);
    }

    [TestCleanup]
    public void Cleanup() => Directory.Delete(root, true);

    [TestMethod]
    public async Task StoppedServiceKeepsStateAndConfigAcrossUpgradeAndManualRollback()
    {
        File.WriteAllText(Exe, "nginx/1.17.8.1");
        Assert.AreEqual("1.17.8.1", NginxUpgrade.Detect(Exe));
        Assert.AreEqual(NginxUpgrade.Upgrade, NginxUpgrade.ActionFor(Exe, NginxUpgrade.Detect(Exe)));
        Assert.IsNull(NginxUpgrade.ActionFor(Exe, "1.99.0"));
        Assert.IsNull(NginxUpgrade.ActionFor(Exe, null));
        Task Switch(bool rollback) => NginxUpgrade.SwitchAsync(Exe, Candidate, rollback, _ => Task.CompletedTask,
            false, () => Assert.Fail(), () => throw new AssertFailedException());
        await Switch(false);
        Assert.AreEqual(NginxUpgrade.Rollback, NginxUpgrade.ActionFor(Exe, NginxUpgrade.Detect(Exe)));
        Assert.AreEqual("custom", File.ReadAllText(Directory.GetFiles(Path.Combine(root, "mcgo-backups"), "site.conf", SearchOption.AllDirectories)[0]));
        File.WriteAllText(Config, "edited");
        File.Copy(NginxUpgrade.Previous(Exe), Candidate);
        await Switch(true);
        Assert.AreEqual("nginx/1.17.8.1", File.ReadAllText(Exe));
        Assert.AreEqual("edited", File.ReadAllText(Config));
        File.WriteAllText(Candidate, "new");
        await Switch(false);
        Assert.AreEqual("nginx/1.17.8.1", File.ReadAllText(NginxUpgrade.Previous(Exe)));
    }

    [TestMethod]
    public async Task RejectsBadPackageAndConfigBeforeStopping()
    {
        Assert.ThrowsException<InvalidDataException>(() => NginxUpgrade.VerifyArchive(Candidate));
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() => NginxUpgrade.SwitchAsync(Exe, Candidate, false,
            _ => throw new InvalidDataException(), true, () => Assert.Fail(), () => throw new AssertFailedException()));
        Assert.AreEqual("nginx/1.14.2", File.ReadAllText(Exe));
        Assert.IsFalse(File.Exists(NginxUpgrade.Previous(Exe)));
    }

    [TestMethod]
    public async Task FailedHealthCheckRestoresAndRestartsOriginal()
    {
        int starts = 0, stops = 0;
        var error = await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => NginxUpgrade.SwitchAsync(
            Exe, Candidate, false, _ => Task.CompletedTask, true, () => stops++, () =>
            {
                if (++starts == 1) throw new IOException("port");
                Assert.AreEqual("nginx/1.14.2", File.ReadAllText(Exe));
                return Task.CompletedTask;
            }));
        StringAssert.Contains(error.Message, "port");
        Assert.AreEqual(2, starts);
        Assert.AreEqual(2, stops);
    }

    [TestMethod]
    [TestCategory("NginxTomcatIntegration")]
    public async Task OfficialPackageSwitchValidatesRealConfig()
    {
        var bundle = Environment.GetEnvironmentVariable("MCPANEL_NGINX_TOMCAT_ROOT");
        if (string.IsNullOrEmpty(bundle)) Assert.Inconclusive("Run Verify-NginxTomcatSubdirectory.ps1");
        var zip = Path.Combine(bundle!, "dl-nginx", EnvironmentComponentCatalog.NginxPackageFileName);
        if (!File.Exists(zip)) Assert.Inconclusive("The original official zip is required.");
        // Optional historical binary fixture is copied as data only, never executed.
        var legacy = Path.Combine(bundle!, "legacy.bin");
        if (File.Exists(legacy)) File.Copy(legacy, Exe, true);
        var original = File.ReadAllBytes(Exe);
        Assert.AreEqual(NginxUpgrade.Upgrade, NginxUpgrade.ActionFor(Exe, NginxUpgrade.ReadVersion(Exe)));
        File.Delete(Candidate);
        NginxUpgrade.Stage(zip, Candidate);
        File.WriteAllText(Path.Combine(root, "conf", "nginx.conf"), "events {} http { server { listen 127.0.0.1:18881; } }");
        await NginxUpgrade.SwitchAsync(Exe, Candidate, false, async path =>
        {
            var result = await ProcessRunner.RunAsync(path, "-t", root, elevated: false,
                cancellationToken: CancellationToken.None, captureOutput: true);
            Assert.AreEqual(0, result.ExitCode, result.CombinedOutput);
        }, false, () => Assert.Fail(), () => throw new AssertFailedException());
        Assert.AreEqual(NginxUpgrade.Target, NginxUpgrade.ReadVersion(Exe));
        File.Copy(NginxUpgrade.Previous(Exe), Candidate);
        await NginxUpgrade.SwitchAsync(Exe, Candidate, true, _ => Task.CompletedTask, false,
            () => Assert.Fail(), () => throw new AssertFailedException());
        CollectionAssert.AreEqual(original, File.ReadAllBytes(Exe));
    }
}
