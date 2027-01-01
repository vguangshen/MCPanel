using System;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MCPanel.Tests;

public sealed partial class ReliabilityTests
{
    [TestMethod]
    public void ManagedUploadLimitMigratesOnceAndHonorsCustomHttpSettings()
    {
        var root = Path.Combine(Path.GetTempPath(), "mcgo-upload-" + Guid.NewGuid().ToString("N"));
        var conf = Path.Combine(root, "conf");
        var custom = Path.Combine(conf, "custom");
        Directory.CreateDirectory(custom);
        try
        {
            var options = NginxRuntimeManager.NormalizeOptions(new NginxRuntimeOptions
            {
                ProxyEnabled = true, ListenPort = 18080, ProxyTarget = "http://127.0.0.1:8080"
            });
            var config = NginxRuntimeManager.BuildManagedConfig(options);
            const string limit = "client_max_body_size 1024m;";
            StringAssert.Contains(config, limit);
            var exe = Path.Combine(root, "nginx.exe");
            var path = Path.Combine(conf, "nginx.conf");
            File.WriteAllText(path, config.Replace(limit, "").Replace("# MCGoPanel upload policy v1", ""));
            Assert.IsTrue(NginxRuntimeManager.NeedsManagedConfigUpgradeOnDisk(exe, options));
            File.WriteAllText(path, config);
            Assert.IsFalse(NginxRuntimeManager.NeedsManagedConfigUpgradeOnDisk(exe, options));
            var file = Path.Combine(custom, "http-upload.conf");
            File.WriteAllText(file, "# client_max_body_size 12m;");
            Assert.IsFalse(NginxRuntimeManager.HasCustomBodyLimit(conf));
            File.WriteAllText(file, " client_max_body_size 50m;");
            Assert.IsTrue(NginxRuntimeManager.HasCustomBodyLimit(conf));
            Assert.IsFalse(NginxRuntimeManager.BuildManagedConfig(options, customBodyLimit: true).Contains(limit));
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public void NginxServiceRecoveryPolicyUsesLayeredRestartDelays()
    {
        var failure = NginxWindowsServiceManager.BuildRecoveryPolicyArguments();
        var failureFlag = NginxWindowsServiceManager.BuildFailureFlagArguments();

        StringAssert.Contains(failure, "failure");
        StringAssert.Contains(failure, "nginx");
        StringAssert.Contains(failure, "reset=");
        StringAssert.Contains(failure, "86400");
        StringAssert.Contains(failure, "restart/5000/restart/15000/restart/30000");
        StringAssert.Contains(failureFlag, "failureflag");
        StringAssert.Contains(failureFlag, "nginx");
        StringAssert.Contains(failureFlag, "1");
    }

    [TestMethod]
    public void NginxWatchdogBackoffAndEscalationAreBounded()
    {
        Assert.AreEqual(TimeSpan.FromSeconds(1), NginxWindowsService.GetRecoveryDelay(0));
        Assert.AreEqual(TimeSpan.FromSeconds(3), NginxWindowsService.GetRecoveryDelay(1));
        Assert.AreEqual(TimeSpan.FromSeconds(10), NginxWindowsService.GetRecoveryDelay(2));
        Assert.AreEqual(TimeSpan.FromSeconds(30), NginxWindowsService.GetRecoveryDelay(3));
        Assert.AreEqual(TimeSpan.FromSeconds(60), NginxWindowsService.GetRecoveryDelay(4));
        Assert.AreEqual(TimeSpan.FromSeconds(60), NginxWindowsService.GetRecoveryDelay(99));

        Assert.IsFalse(NginxWindowsService.ShouldEscalateWatchdog(
            NginxWindowsService.MaxWatchdogRecoveriesPerWindow - 1));
        Assert.IsTrue(NginxWindowsService.ShouldEscalateWatchdog(
            NginxWindowsService.MaxWatchdogRecoveriesPerWindow));
        Assert.AreEqual(TimeSpan.FromMinutes(10), NginxWindowsService.WatchdogRecoveryWindow);
    }

    [TestMethod]
    public void NginxWatchdogLogStaysInsideManagedNginxRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "MCPanel-Nginx-Test", "nginx-1.14.2");
        var log = NginxWindowsService.GetServiceLogPath(root);

        Assert.AreEqual(
            Path.Combine(root, "logs", "mcpanel-service.log"),
            log);
    }
}
