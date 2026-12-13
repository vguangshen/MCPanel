using System;
using System.IO;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MCPanel.Tests;

[TestClass]
public class ExpressDirectTests
{
    [TestMethod]
    public void FrpDirectUsesTheLongestApplicationPathWithoutChangingTheSavedRules()
    {
        var site = new ExpressSite { Name = "school", Port = 18088, DirectNginx = true };
        site.Applications[0].Backend = 18080;
        site.Applications.Add(new ExpressApp { Path = "/YX030105", Backend = 18081 });
        site.Applications.Add(new ExpressApp { Path = "/YX030105/api", Backend = 18082 });
        var config = new ExpressConfiguration { Sites = { site } };
        var plan = GlobalWebsiteRoutePlanner.Build(
            new GlobalWebsiteAccessSettings("school.example.com", GlobalWebsiteIngressMode.FrpHttpsToHttp, 18772, 443, @"C:\test\cert.pem", @"C:\test\key.pem"),
            Array.Empty<NginxProxyRule>(), new[] { new NginxProductProxyService.ProductRoute("YX030105", "/YX030105/", 18088) });
        var options = new NginxRuntimeOptions { Rules = plan.Rules.ToList() };
        var map = NginxUpstreams.From(config);
        var text = NginxRuntimeManager.BuildManagedConfig(options, null, map);
        StringAssert.Contains(text, "127.0.0.1:18772");
        StringAssert.Contains(text, "proxy_pass http://127.0.0.1:18081/YX030105/;");
        StringAssert.Contains(text, "location /YX030105/api/");
        StringAssert.Contains(text, "proxy_pass http://127.0.0.1:18082/YX030105/api/;");
        StringAssert.Contains(text, "Host localhost:18081;");
        StringAssert.Contains(text, "X-Forwarded-Host school.example.com;");
        StringAssert.Contains(text, "X-Forwarded-Proto https;");
        StringAssert.Contains(text, "Upgrade $http_upgrade;");
        Assert.IsFalse(text.Contains(":18088/"));
        Assert.IsTrue(site.Isolated);
        var root = new NginxProxyRule { LocationPath = "/school/", ProxyTarget = "http://localhost:18088/" };
        var resolved = map.Resolve(root).ToArray();
        Assert.AreEqual(18080, resolved[0].DirectPort);
        Assert.AreEqual("/school/YX030105/api/", resolved[2].Location);
        root.ProxyTarget = "http://outside.example.com:18088/";
        Assert.IsNull(map.Resolve(root).Single().DirectPort);
        site.DirectNginx = false;
        StringAssert.Contains(NginxRuntimeManager.BuildManagedConfig(options, null, NginxUpstreams.From(config)), ":18088/YX030105/");
    }

    [TestMethod]
    public void ConsoleDiagnosticsRemoveQueryStrings()
    {
        var text = ExpressTelemetry.WithoutQuery("error http://localhost:18088/hub?id=private&token=secret with HTTP status 502");
        Assert.AreEqual("error http://localhost:18088/hub?[redacted] with HTTP status 502", text);
    }

    [TestMethod]
    public void WorkerRecoveryBacksOffThenSuspendsUntilOperatorIntervenes()
    {
        var recovery = new ExpressRecovery();
        var now = DateTime.UtcNow;
        foreach (var seconds in new[] { 1, 3, 10, 30, 60 })
        {
            Assert.IsTrue(recovery.Ready(now));
            Assert.IsTrue(recovery.Schedule(now));
            Assert.IsFalse(recovery.Ready(now));
            now = now.AddSeconds(seconds);
        }
        Assert.IsFalse(recovery.Schedule(now));
        Assert.IsTrue(recovery.Paused);
        Assert.IsFalse(recovery.Ready(now.AddDays(1)));
    }

    [TestMethod]
    public void RetentionKeepsOperatorFilesAndLastTenSnapshots()
    {
        var root = Path.Combine(Path.GetTempPath(), "mcgo-history-" + Guid.NewGuid().ToString("N"));
        var logs = Directory.CreateDirectory(Path.Combine(root, "logs")).FullName;
        try
        {
            for (var i = 0; i < 12; i++)
                ConfigurationHistory.Save(root, dir => File.WriteAllText(Path.Combine(dir, "sites.json"), i.ToString()));
            Assert.AreEqual(10, Directory.GetDirectories(Path.Combine(root, "mcgo-backups")).Length);
            foreach (var name in new[] { "mcgo-gateway-2001-02-03.log", "error.log", "mcgo-gateway-notes.log" })
            {
                File.WriteAllText(Path.Combine(logs, name), "test");
                File.SetLastWriteTimeUtc(Path.Combine(logs, name), DateTime.UtcNow.AddDays(-31));
            }
            DailyLogs.Gateway(root);
            Assert.AreEqual(2, Directory.GetFiles(logs).Length);
            Assert.IsFalse(File.Exists(Path.Combine(logs, "mcgo-gateway-2001-02-03.log")));
        }
        finally { Directory.Delete(root, true); }
    }
}
