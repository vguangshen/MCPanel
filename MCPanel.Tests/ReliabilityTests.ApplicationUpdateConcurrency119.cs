using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MCPanel.Tests;

public sealed partial class ReliabilityTests
{
    [TestMethod]
    public void ApplicationUpdateRequestsElevationOnlyWhenTheUserClicksApply()
    {
        Assert.IsTrue(ApplicationUpdateService.ShouldRequestPreauthorizedUpdater(isAdministrator: false));
        Assert.IsFalse(ApplicationUpdateService.ShouldRequestPreauthorizedUpdater(isAdministrator: true));

        // The silent background flow never prompts for UAC: the elevated
        // updater is started from ApplyAsync, i.e. the status-bar click.
        var coordinator = ReadRepositoryFile("ApplicationUpdateCoordinator.cs");
        StringAssert.Contains(coordinator, "service.RequestUpdateAuthorization(prepared.PackageSha256)");
        StringAssert.Contains(coordinator, "service.LaunchUpdater(prepared, authorization)");
        StringAssert.Contains(coordinator, "error.NativeErrorCode == 1223");
        var check = coordinator.Substring(
            coordinator.IndexOf("public async Task CheckAsync", StringComparison.Ordinal),
            coordinator.IndexOf("public async Task ApplyAsync", StringComparison.Ordinal) -
            coordinator.IndexOf("public async Task CheckAsync", StringComparison.Ordinal));
        Assert.IsFalse(check.Contains("_authorize", StringComparison.Ordinal),
            "后台静默检查和下载不能弹出管理员授权。");

        var app = ReadRepositoryFile("App.xaml.cs");
        StringAssert.Contains(app, "--wait-update-plan");
        var updater = ReadRepositoryFile("ApplicationUpdateService.cs");
        StringAssert.Contains(updater, "elevated: true");
        StringAssert.Contains(updater, "WaitForAuthorizedUpdatePlanAsync");
    }

    [TestMethod]
    public void ApplicationUpdateCanPrepareWhileProductDownloadsRemainActive()
    {
        var window = ReadRepositoryFile("MainWindow.ApplicationUpdate.cs");
        StringAssert.Contains(window, "ApplicationUpdates.ApplyAsync(WaitForProductInstallQueueBeforeApplyingUpdateAsync)");
        StringAssert.Contains(window, "当前产品下载/安装继续运行");
        var coordinator = ReadRepositoryFile("ApplicationUpdateCoordinator.cs");
        Assert.IsFalse(coordinator.Contains("HasActiveItems", StringComparison.Ordinal),
            "后台检查和下载不能因产品下载/安装队列而阻塞。");
    }
}
