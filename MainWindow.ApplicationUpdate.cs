using System.IO;
using System.Windows;

namespace MCPanel;

// Status-bar application update indicator: "检查更新" link → background
// download ring → "update ready" badge that applies the update on click.
// The flow itself lives in the App-owned ApplicationUpdateCoordinator so it
// keeps running while the window is torn down to the tray.
public partial class MainWindow
{
    private ApplicationUpdateCoordinator? _ownedApplicationUpdates;
    private CancellationTokenSource? _applicationUpdateWindowCancellation = new();

    internal ApplicationUpdateCoordinator ApplicationUpdates { get; private set; } = null!;

    private void InitializeApplicationUpdateIndicator()
    {
        if (Application.Current is App app)
        {
            ApplicationUpdates = app.Updates;
        }
        else
        {
            // Hosted without the MCPanel App (tests, designer): own a private,
            // never-started coordinator so the bindings still resolve.
            _ownedApplicationUpdates = new ApplicationUpdateCoordinator(
                new ApplicationUpdateService(),
                () => Application.Current?.Shutdown());
            ApplicationUpdates = _ownedApplicationUpdates;
        }

        ApplicationUpdateIndicator.DataContext = ApplicationUpdates;
        Closed += (_, _) =>
        {
            var cancellation = Interlocked.Exchange(ref _applicationUpdateWindowCancellation, null);
            try { cancellation?.Cancel(); } catch { }
            cancellation?.Dispose();
            _ownedApplicationUpdates?.Dispose();
        };
    }

    internal void UseApplicationUpdatesForTest(ApplicationUpdateCoordinator coordinator)
    {
        ApplicationUpdates = coordinator;
        ApplicationUpdateIndicator.DataContext = coordinator;
    }

    private async void CheckForUpdatesLink_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await ApplicationUpdates.CheckAsync(userInitiated: true);
        }
        catch (Exception error)
        {
            SuppressedErrorLog.Record("软件更新", error, "手动检查更新");
        }
    }

    private void ApplicationUpdateProgressHost_Click(object sender, RoutedEventArgs e) =>
        ApplicationUpdates.CancelApply();

    private async void ApplyUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await ApplicationUpdates.ApplyAsync(WaitForProductInstallQueueBeforeApplyingUpdateAsync);
        }
        catch (Exception error)
        {
            var logPath = EnvironmentOperationDiagnostics.RecordFailure(
                "软件更新",
                "启动更新器",
                error,
                Path.Combine(AppContext.BaseDirectory, "StoreData", "Work", "application-update-error.log"));
            if (!_isClosed)
            {
                PanelDialogService.ShowWarning(
                    this,
                    "软件更新",
                    $"更新未能启动：{error.GetBaseException().Message}\n\n已保留下载好的更新，可再次点击右下角的更新图标重试。\n详细日志：{logPath}");
            }
        }
    }

    /// <summary>
    /// Product downloads/installs keep running; the panel update is applied
    /// only after the queue drains, because the updater restarts MCPanel.
    /// </summary>
    private async Task WaitForProductInstallQueueBeforeApplyingUpdateAsync(
        IProgress<string> status,
        CancellationToken cancellationToken)
    {
        var windowToken = _applicationUpdateWindowCancellation?.Token ?? new CancellationToken(canceled: true);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, windowToken);
        if (!_productInstallQueue.HasActiveItems)
        {
            return;
        }

        status.Report("MCGoPanel 更新包已准备完成；当前产品下载/安装继续运行，队列完成后会自动应用面板更新...");
        while (_productInstallQueue.HasActiveItems)
        {
            linked.Token.ThrowIfCancellationRequested();
            await Task.Delay(500, linked.Token);
        }

        linked.Token.ThrowIfCancellationRequested();
        status.Report("产品下载/安装队列已完成，正在应用 MCGoPanel 更新...");
    }
}
