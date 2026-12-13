using System;
using System.IO;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MCPanel.Tests;

[TestClass]
public class ExpressRotationTests
{
    [TestMethod]
    public void ShortSpikesResetAndLimitIsImmediate()
    {
        var watch = new ExpressMemoryWatch();
        var time = DateTime.UtcNow;
        ExpressPressure At(int seconds, int mb) => watch.Observe(mb * 1048576L, 2048, 60, time.AddSeconds(seconds));
        Assert.AreEqual(ExpressPressure.Normal, At(0, 1843));
        Assert.AreEqual(ExpressPressure.Watching, At(1, 1844));
        Assert.AreEqual(ExpressPressure.Normal, At(57, 1700));
        Assert.AreEqual(ExpressPressure.Watching, At(60, 1910));
        Assert.AreEqual(ExpressPressure.Watching, At(119, 1910));
        Assert.AreEqual(ExpressPressure.Sustained, At(120, 1910));
        Assert.AreEqual(ExpressPressure.Normal, At(121, 1610));
        Assert.AreEqual(ExpressPressure.Limit, At(122, 2048));
        Assert.AreEqual(2048L, watch.PeakMb);
        Assert.IsNull(watch.ChangeMb);
        At(300, 1840);
        Assert.AreEqual(-3L, watch.ChangeMb);
        At(730, 1841);
        Assert.IsNull(watch.ChangeMb);
    }

    [TestMethod]
    public void ForecastRequiresTwoCompleteRisingWindowsAndResetsAfterGap()
    {
        var trend = new ExpressMemoryTrend();
        var now = DateTime.UtcNow;
        for (var i = 0; i <= 21; i++)
        {
            trend.Observe(now.AddSeconds(15 * i), 300 + 27 * i + (i == 7 ? 300 : 0), 1000);
            Assert.AreEqual(i == 21, trend.Imminent);
        }
        Assert.AreEqual(108d, trend.MbPerMinute);
        Assert.AreEqual(89, trend.SecondsLeft);
        trend.Observe(now.AddMinutes(8), 930, 1000);
        Assert.IsFalse(trend.Imminent);
        Assert.IsNull(trend.SecondsLeft);
    }

    [TestMethod]
    public void FlatCachesBurstsAndSawtoothDoNotPredictExhaustion()
    {
        foreach (Func<int, double> pattern in new Func<int, double>[]
        {
            _ => 905, i => i == 49 ? 999 : 815, i => i < 27 ? 410 : 894,
            i => 805 + (i % 5) * 41, i => Math.Min(860, 300 + 40 * i)
        })
        {
            var trend = new ExpressMemoryTrend();
            var start = DateTime.UtcNow;
            for (var i = 0; i < 70; i++)
            {
                trend.Observe(start.AddSeconds(15 * i), pattern(i), 1000);
                Assert.IsFalse(trend.Imminent);
            }
        }
    }

    [TestMethod]
    public void PoorReclamationDefersOnlyRepeatSoftPressure()
    {
        var watch = new ExpressMemoryWatch();
        var now = DateTime.UtcNow;
        watch.Observe(922L * 1048576, 1000, 60, now);
        Assert.IsTrue(watch.Ineffective(930, 1000));
        Assert.IsFalse(watch.Ineffective(999, 1000));
        watch.Observe(970L * 1048576, 1000, 60, now.AddSeconds(1));
        Assert.IsFalse(watch.Ineffective(930, 1000));
        Assert.AreEqual(ExpressPressure.Limit, watch.Observe(1000L * 1048576, 1000, 60, now.AddSeconds(2)));
    }

    [TestMethod]
    public void DirectAppsShareOneSwitchAndHaveUniqueReservedPorts()
    {
        var site = new ExpressSite { Name = "demo", Port = 18088, DirectNginx = true };
        site.Applications[0].Folder = @"D:\web";
        site.Applications.Add(new ExpressApp { Path = "/YX030105", Folder = @"D:\app" });
        var settings = new ExpressConfiguration { Sites = { site } };
        settings.ValidateAndAssign(new(), _ => true, false);
        Assert.AreEqual(3, settings.AllocatedPorts.Count());
        site.SmoothRecycle = true;
        settings.ValidateAndAssign(new(), _ => true, false);
        Assert.AreEqual(5, settings.AllocatedPorts.Distinct().Count());
        var options = new NginxRuntimeOptions { Rules = { new NginxProxyRule { ProxyTarget = "http://127.0.0.1:18088" } } };
        var text = NginxRuntimeManager.BuildManagedConfig(options, null, NginxUpstreams.From(settings));
        StringAssert.Contains(text, "location /YX030105/");
        StringAssert.Contains(text, "active-b-18088.flag");
        foreach (var app in settings.Apps)
        {
            StringAssert.Contains(text, $"set $mcgo_backend {app.Backend};");
            StringAssert.Contains(text, $"set $mcgo_backend {app.Standby};");
        }
        var restored = ExpressConfiguration.Parse(settings.Serialize());
        CollectionAssert.AreEqual(settings.AllocatedPorts.ToArray(), restored.AllocatedPorts.ToArray());
        restored.DrainSeconds = -1;
        Assert.ThrowsException<InvalidDataException>(() => restored.ValidateAndAssign(new(), _ => true, false));
    }
}
