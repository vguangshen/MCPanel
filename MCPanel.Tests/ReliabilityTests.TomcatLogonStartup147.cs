using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MCPanel.Tests;

public sealed partial class ReliabilityTests
{
    [TestMethod]
    public void BootEntryPointsRunWithoutInteractiveStartupRegistration()
    {
        Assert.IsTrue(App.IsNonInteractiveLaunch(new[] { PanelBootServices.HostArgument }));
        Assert.IsTrue(App.IsNonInteractiveLaunch(new[] { PanelBootServices.ApiArgument }));
        Assert.IsTrue(App.IsNonInteractiveLaunch(new[] { PanelBootServices.RegisterArgument }));
        Assert.IsFalse(App.IsNonInteractiveLaunch(new[] { ApplicationLaunchMode.TrayArgument }));
    }

    [TestMethod]
    public void TomcatLogonStartup148_DoesNotReviveLegacyPerProductRunRegistration()
    {
        var legacy = ReadRepositoryFile("TomcatProductStartupManager.cs");
        StringAssert.Contains(legacy, "RemoveRegistration();");
        StringAssert.Contains(legacy, "已跳过自动启动并清理启动项");
    }
}
