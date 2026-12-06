using System;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MCPanel.Tests;

public sealed partial class ReliabilityTests
{
    private sealed class FakeUpdateHarness
    {
        public int Launches;
        public int Discards;
        public int Exits;
        public Exception? LaunchError;
        public readonly PreparedApplicationUpdate Prepared = new() { Version = "99.0.0", ReleaseNotes = "notes" };

        public ApplicationUpdateCoordinator Create(Func<CancellationToken, Task<ApplicationUpdateOffer?>> check) =>
            new(
                check,
                _ => { Launches++; if (LaunchError is not null) throw LaunchError; },
                _ => Discards++,
                () => Exits++);

        public ApplicationUpdateOffer Offer(Func<IProgress<double>, CancellationToken, Task>? beforeReady = null) =>
            new("99.0.0", "notes", async (progress, _, token) =>
            {
                if (beforeReady is not null) await beforeReady(progress, token);
                return Prepared;
            });
    }

    [TestMethod]
    public async Task SilentUpdateCheckStaysQuietWhenUpToDateOrFailing()
    {
        var harness = new FakeUpdateHarness();
        using var upToDate = harness.Create(_ => Task.FromResult<ApplicationUpdateOffer?>(null));
        await upToDate.CheckAsync(userInitiated: false);
        Assert.AreEqual(ApplicationUpdateStage.Idle, upToDate.Stage);
        Assert.AreEqual("检查更新", upToDate.CheckLinkText);

        using var failing = harness.Create(_ => throw new InvalidOperationException("offline"));
        await failing.CheckAsync(userInitiated: false);
        Assert.AreEqual(ApplicationUpdateStage.Idle, failing.Stage, "启动时静默检查失败不能打扰用户。");
    }

    [TestMethod]
    public async Task ManualUpdateCheckReportsUpToDateAndFailures()
    {
        var harness = new FakeUpdateHarness();
        using var upToDate = harness.Create(_ => Task.FromResult<ApplicationUpdateOffer?>(null));
        await upToDate.CheckAsync(userInitiated: true);
        Assert.AreEqual(ApplicationUpdateStage.UpToDate, upToDate.Stage);
        Assert.AreEqual("已是最新版本", upToDate.CheckLinkText);
        Assert.IsTrue(upToDate.CanCheck);

        using var failing = harness.Create(_ => throw new InvalidOperationException("offline"));
        await failing.CheckAsync(userInitiated: true);
        Assert.AreEqual(ApplicationUpdateStage.Failed, failing.Stage);
        StringAssert.Contains(failing.ToolTipText, "offline");
        Assert.IsTrue(failing.CanCheck, "检查失败后必须可以重试。");
    }

    [TestMethod]
    public async Task PendingUpdateCheckIsAbandonedOnExit()
    {
        var harness = new FakeUpdateHarness();
        using var coordinator = harness.Create(async token =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return null;
        });
        var check = coordinator.CheckAsync(userInitiated: true);
        Assert.IsTrue(ApplicationUpdateCoordinator.CheckTimeout <= TimeSpan.FromMinutes(1));
        Assert.AreEqual(ApplicationUpdateStage.Checking, coordinator.Stage);
        coordinator.Dispose();
        await check;
        Assert.AreEqual(ApplicationUpdateStage.Checking, coordinator.Stage,
            "释放后不能再改变状态。");
    }

    [TestMethod]
    public async Task NewerReleaseDownloadsSilentlyThenWaitsForClick()
    {
        var harness = new FakeUpdateHarness();
        var release = new TaskCompletionSource<bool>();
        var reported = new TaskCompletionSource<bool>();
        using var coordinator = harness.Create(_ => Task.FromResult<ApplicationUpdateOffer?>(harness.Offer(async (progress, _) =>
        {
            progress.Report(42);
            reported.TrySetResult(true);
            await release.Task;
        })));

        var check = coordinator.CheckAsync(userInitiated: false);
        await reported.Task;
        Assert.AreEqual(ApplicationUpdateStage.Downloading, coordinator.Stage);
        Assert.IsTrue(coordinator.IsProgressVisible);
        Assert.IsFalse(coordinator.IsCheckLinkVisible, "下载期间以环形进度替代文字入口。");
        Assert.IsFalse(coordinator.IsReady);

        release.SetResult(true);
        await check;
        Assert.AreEqual(ApplicationUpdateStage.Ready, coordinator.Stage);
        Assert.IsTrue(coordinator.IsReady);
        Assert.IsFalse(coordinator.IsProgressVisible);
        Assert.AreEqual("99.0.0", coordinator.TargetVersion);
        StringAssert.Contains(coordinator.ToolTipText, "点击立即更新");
        Assert.AreEqual(0, harness.Launches, "下载完成后只能在用户点击时应用更新。");
        Assert.AreEqual(0, harness.Discards);
    }

    [TestMethod]
    public async Task DecliningElevationKeepsTheDownloadedUpdateReady()
    {
        var harness = new FakeUpdateHarness { LaunchError = new Win32Exception(1223) };
        using var coordinator = harness.Create(_ => Task.FromResult<ApplicationUpdateOffer?>(harness.Offer()));
        await coordinator.CheckAsync(userInitiated: false);
        Assert.AreEqual(ApplicationUpdateStage.Ready, coordinator.Stage);

        await coordinator.ApplyAsync(null);
        Assert.AreEqual(ApplicationUpdateStage.Ready, coordinator.Stage);
        Assert.AreEqual(1, harness.Launches);
        Assert.AreEqual(0, harness.Exits, "取消 UAC 后 MCPanel 不能退出。");
        Assert.AreEqual(0, harness.Discards, "取消 UAC 后必须保留已下载的更新。");

        harness.LaunchError = null;
        await coordinator.ApplyAsync(null);
        Assert.AreEqual(2, harness.Launches);
        Assert.AreEqual(1, harness.Exits);
        coordinator.Dispose();
        Assert.AreEqual(0, harness.Discards, "更新器接管后不能删除其暂存文件。");
    }

    [TestMethod]
    public async Task ApplyFailureIsRaisedAndUpdateStaysReady()
    {
        var harness = new FakeUpdateHarness { LaunchError = new InvalidOperationException("boom") };
        using var coordinator = harness.Create(_ => Task.FromResult<ApplicationUpdateOffer?>(harness.Offer()));
        await coordinator.CheckAsync(userInitiated: false);
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => coordinator.ApplyAsync(null));
        Assert.AreEqual(ApplicationUpdateStage.Ready, coordinator.Stage);
        Assert.AreEqual(0, harness.Exits);
    }

    [TestMethod]
    public async Task ApplyWaitsForProductQueueAndCancelKeepsReady()
    {
        var harness = new FakeUpdateHarness();
        using var coordinator = harness.Create(_ => Task.FromResult<ApplicationUpdateOffer?>(harness.Offer()));
        await coordinator.CheckAsync(userInitiated: false);
        var gate = new TaskCompletionSource<bool>();
        var apply = coordinator.ApplyAsync(async (status, _) =>
        {
            status.Report("waiting");
            await gate.Task;
        });
        Assert.AreEqual(ApplicationUpdateStage.Applying, coordinator.Stage);
        Assert.IsTrue(coordinator.IsProgressIndeterminate);
        Assert.AreEqual(0, harness.Launches, "产品队列运行期间不能启动更新器。");
        gate.SetException(new OperationCanceledException());
        await apply;
        Assert.AreEqual(ApplicationUpdateStage.Ready, coordinator.Stage);
        Assert.AreEqual(0, harness.Launches);
    }

    [TestMethod]
    public async Task ApplyAuthorizesAtClickAndCancellingWaitReleasesAuthorization()
    {
        var events = new System.Collections.Generic.List<string>();
        var authorization = new ApplicationUpdateAuthorization { PackageSha256 = new string('a', 64) };
        var prepared = new PreparedApplicationUpdate { Version = "99.0.0", PackageSha256 = new string('a', 64) };
        using var coordinator = new ApplicationUpdateCoordinator(
            _ => Task.FromResult<ApplicationUpdateOffer?>(new ApplicationUpdateOffer("99.0.0", "", (_, _, _) => Task.FromResult(prepared))),
            p => { events.Add("authorize:" + p.PackageSha256.Substring(0, 1)); return authorization; },
            (_, a) => events.Add(ReferenceEquals(a, authorization) ? "launch:authorized" : "launch:other"),
            a => events.Add(a is null ? "cancel:null" : "cancel:authorized"),
            _ => events.Add("discard"),
            () => events.Add("exit"));
        await coordinator.CheckAsync(userInitiated: false);
        Assert.AreEqual(0, events.Count, "后台下载不能请求管理员授权。");

        var gate = new TaskCompletionSource<bool>();
        var apply = coordinator.ApplyAsync(async (_, token) =>
        {
            using (token.Register(() => gate.TrySetCanceled()))
                await gate.Task;
        });
        CollectionAssert.AreEqual(new[] { "authorize:a" }, events, "管理员授权应在点击时立即请求，而不是等队列结束后。");
        Assert.IsTrue(coordinator.CanCancelApply);
        coordinator.CancelApply();
        await apply;
        Assert.AreEqual(ApplicationUpdateStage.Ready, coordinator.Stage);
        // Revoking runs off the UI thread because it may wait for the helper.
        Assert.IsTrue(SpinWait.SpinUntil(() => events.Count >= 2, TimeSpan.FromSeconds(5)));
        CollectionAssert.AreEqual(new[] { "authorize:a", "cancel:authorized" }, events,
            "取消等待后必须撤销已获得的管理员授权会话。");

        events.Clear();
        await coordinator.ApplyAsync(null);
        CollectionAssert.AreEqual(new[] { "authorize:a", "launch:authorized", "exit" }, events);
    }

    [TestMethod]
    public async Task DecliningConsentBeforeWaitingKeepsUpdateReady()
    {
        var launches = 0;
        using var coordinator = new ApplicationUpdateCoordinator(
            _ => Task.FromResult<ApplicationUpdateOffer?>(new ApplicationUpdateOffer("99.0.0", "", (_, _, _) => Task.FromResult(new PreparedApplicationUpdate { Version = "99.0.0" }))),
            _ => throw new OperationCanceledException("declined"),
            (_, _) => launches++,
            _ => { },
            _ => { },
            () => { });
        await coordinator.CheckAsync(userInitiated: false);
        var waited = false;
        await coordinator.ApplyAsync((_, _) => { waited = true; return Task.CompletedTask; });
        Assert.AreEqual(ApplicationUpdateStage.Ready, coordinator.Stage);
        Assert.IsFalse(waited, "拒绝授权后不应继续等待产品队列。");
        Assert.AreEqual(0, launches);
    }

    [TestMethod]
    public async Task DelayedStartupCheckDoesNotOverrideManualCheckResult()
    {
        var harness = new FakeUpdateHarness();
        var calls = 0;
        using var coordinator = harness.Create(_ =>
        {
            calls++;
            throw new InvalidOperationException("offline");
        });
        await coordinator.CheckAsync(userInitiated: true);
        Assert.AreEqual(ApplicationUpdateStage.Failed, coordinator.Stage);
        await coordinator.CheckAsync(userInitiated: false);
        Assert.AreEqual(ApplicationUpdateStage.Failed, coordinator.Stage, "启动静默检查不能覆盖用户手动检查的结果。");
        Assert.AreEqual(1, calls);
        await coordinator.CheckAsync(userInitiated: true);
        Assert.AreEqual(2, calls, "手动重试必须始终可以执行。");
    }

    [TestMethod]
    public async Task ExitingWithoutApplyingDiscardsTheStagedPayload()
    {
        var harness = new FakeUpdateHarness();
        var coordinator = harness.Create(_ => Task.FromResult<ApplicationUpdateOffer?>(harness.Offer()));
        await coordinator.CheckAsync(userInitiated: false);
        coordinator.Dispose();
        Assert.AreEqual(1, harness.Discards);
        coordinator.Dispose();
        Assert.AreEqual(1, harness.Discards);
    }

    [TestMethod]
    public void ApplicationUpdateMovedToStatusBarWithoutLocalPackageOption()
    {
        var window = ReadRepositoryFile("MainWindow.xaml");
        Assert.IsFalse(window.Contains("SoftwareUpdateCard", StringComparison.Ordinal));
        Assert.IsFalse(window.Contains("LocalUpdate_Click", StringComparison.Ordinal), "本地更新入口已移除。");
        Assert.IsFalse(window.Contains("选择更新包", StringComparison.Ordinal));
        StringAssert.Contains(window, "x:Name=\"CheckForUpdatesLink\"");
        StringAssert.Contains(window, "x:Name=\"ApplicationUpdateProgressRing\"");
        StringAssert.Contains(window, "x:Name=\"ApplyUpdateButton\"");

        var app = ReadRepositoryFile("App.xaml.cs");
        StringAssert.Contains(app, "StartSilentUpdateCheckAsync();");
        StringAssert.Contains(app, "Updates.CheckAsync(userInitiated: false)");
        StringAssert.Contains(app, "_updates?.Dispose();");
    }

    [TestMethod]
    public void StatusBarUpdateIndicatorFollowsDownloadAndReadyStates()
    {
        RunWebsiteUiTest(() =>
        {
            var window = CreateUiTestWindow();
            var harness = new FakeUpdateHarness { LaunchError = new Win32Exception(1223) };
            var release = new TaskCompletionSource<bool>();
            var coordinator = harness.Create(_ => Task.FromResult<ApplicationUpdateOffer?>(harness.Offer(async (progress, _) =>
            {
                progress.Report(40);
                await release.Task;
            })));
            try
            {
                window.UseApplicationUpdatesForTest(coordinator);
                window.Show();
                PumpUntil(window, () => true);
                var link = (Button)window.FindName("CheckForUpdatesLink");
                var ring = (CircularProgress)window.FindName("ApplicationUpdateProgressRing");
                var ready = (Button)window.FindName("ApplyUpdateButton");
                var ringHost = (FrameworkElement)ring.Parent;
                Assert.AreEqual(Visibility.Visible, link.Visibility);
                Assert.AreEqual("检查更新", link.Content as string);
                Assert.AreEqual(Visibility.Collapsed, ringHost.Visibility);
                Assert.AreEqual(Visibility.Collapsed, ready.Visibility);
                Assert.IsTrue(link.ActualWidth > 0d && link.ActualHeight > 0d, "检查更新链接必须在状态栏中可见。");

                _ = coordinator.CheckAsync(userInitiated: false);
                PumpUntil(window, () => ring.Value >= 40d);
                Assert.AreEqual(Visibility.Collapsed, link.Visibility);
                Assert.AreEqual(Visibility.Visible, ringHost.Visibility);
                Assert.AreEqual(40d, ring.Value, 0.01d);
                Assert.IsFalse(ring.IsIndeterminate);
                SaveVectorIconPreview(window, (int)Math.Ceiling(window.ActualWidth),
                    (int)Math.Ceiling(window.ActualHeight), "status-bar-update-downloading");

                release.SetResult(true);
                PumpUntil(window, () => ready.Visibility == Visibility.Visible);
                Assert.AreEqual(Visibility.Collapsed, ringHost.Visibility);
                Assert.AreEqual(Visibility.Visible, ready.Visibility);
                Assert.IsTrue(ready.ActualWidth > 0d);
                StringAssert.Contains(ready.ToolTip as string, "99.0.0");
                SaveVectorIconPreview(window, (int)Math.Ceiling(window.ActualWidth),
                    (int)Math.Ceiling(window.ActualHeight), "status-bar-update-ready");

                ready.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                PumpUntil(window, () => harness.Launches == 1 && coordinator.Stage == ApplicationUpdateStage.Ready);
                Assert.AreEqual(Visibility.Visible, ready.Visibility, "取消 UAC 后更新图标应保留。");
                Assert.AreEqual(0, harness.Exits);
            }
            finally
            {
                window.Close();
                coordinator.Dispose();
            }
        });
    }

    private static void PumpUntil(Window window, Func<bool> condition)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            window.UpdateLayout();
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            if (condition()) return;
            Thread.Sleep(10);
        }

        Assert.Fail("等待状态栏更新指示器状态超时。");
    }
}
