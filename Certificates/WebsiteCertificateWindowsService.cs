using System.Diagnostics;
using System.IO;
using System.ServiceProcess;

namespace MCPanel;

internal static class WebsiteCertificateWindowsServiceManager
{
    internal const string ServiceName = "MCPanelCertificate";
    private const string DisplayName = "SSL Certificate Renewal (MCGoPanel)";

    internal static void EnsureStarted()
    {
        WebsiteCertificateStore.GetProtectedRoot();
        var root = ComponentPaths.ApplicationRoot;
        var executable = Process.GetCurrentProcess().MainModule?.FileName;
        if (string.IsNullOrWhiteSpace(executable)) throw new InvalidOperationException("找不到 MCGoPanel 服务程序。");
        if (!ManagedWindowsServiceController.IsRegisteredForRoot(ServiceName, WebsiteCertificateWindowsServiceHost.ServiceArgument, root))
            ManagedWindowsServiceController.EnsureRegistered(ServiceName, DisplayName,
                "MCGoPanel SSL DNS-01 certificate renewal service", executable!,
                WebsiteCertificateWindowsServiceHost.ServiceArgument, root);
        ManagedWindowsServiceController.Start(ServiceName, DisplayName);
    }

    internal static void RemoveIfOwned(string root)
    {
        if (!ManagedWindowsServiceController.IsRegisteredForRoot(ServiceName, WebsiteCertificateWindowsServiceHost.ServiceArgument, root))
            return;
        ManagedWindowsServiceController.Stop(ServiceName, DisplayName, timeout: TimeSpan.FromMinutes(4));
        ManagedWindowsServiceController.Delete(ServiceName, DisplayName);
    }
}

internal static class WebsiteCertificateWindowsServiceHost
{
    internal const string ServiceArgument = "--certificate-service";
    internal static bool IsServiceRequest(string[] args) => ServiceHostArguments.IsRequest(args, ServiceArgument);
    internal static int Run(string[] args) =>
        ServiceHostArguments.Run(args, ServiceArgument, root => new WebsiteCertificateWindowsService(root));
}

internal sealed class WebsiteCertificateWindowsService : ServiceBase
{
    private CancellationTokenSource? _cancellation;
    private Task? _worker;
    internal WebsiteCertificateWindowsService(string root)
    {
        if (!string.Equals(Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar),
            ComponentPaths.ApplicationRoot.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("证书服务安装目录不匹配。");
        ServiceName = WebsiteCertificateWindowsServiceManager.ServiceName;
        CanStop = true;
        CanShutdown = true;
        AutoLog = true;
    }

    protected override void OnStart(string[] args)
    {
        WebsiteCertificateStore.GetProtectedRoot();
        _cancellation = new CancellationTokenSource();
        var token = _cancellation.Token;
        _worker = Task.Run(async () =>
        {
            try
            {
                // Wait for the Nginx/FRP services and network after Windows boot.
                await Task.Delay(TimeSpan.FromMinutes(2), token);
                while (!token.IsCancellationRequested)
                {
                    try { await WebsiteCertificateRenewal.CheckAllAsync(token); }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                    catch (Exception) { PanelLog.Write(Path.Combine(ComponentPaths.LogsRoot, "certificate-service.log"),
                        "Certificate check failed; retry scheduled."); }
                    await Task.Delay(TimeSpan.FromHours(1), token);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        });
    }

    protected override void OnStop()
    {
        _cancellation?.Cancel();
        RequestAdditionalTime(180000);
        // Never throw here: ServiceBase would report the service as Running
        // again while its renewal loop is already cancelled, leaving a
        // "running" service that never renews and an upgrade that cannot
        // stop it. Deployment rollbacks are bounded, so after the grace
        // period the stop completes and the process exits.
        if (!WaitForWorker(TimeSpan.FromMinutes(3)))
            PanelLog.Write(Path.Combine(ComponentPaths.LogsRoot, "certificate-service.log"),
                "Certificate service stop grace period elapsed; the pending check will be retried on next start.");
        else _cancellation?.Dispose();
        _cancellation = null;
        _worker = null;
    }

    protected override void OnShutdown()
    {
        _cancellation?.Cancel();
        // Give an in-flight Nginx/FRP rollback a short, bounded chance to
        // restore the previous configuration before Windows ends the process.
        WaitForWorker(TimeSpan.FromSeconds(15));
        base.OnShutdown();
    }

    private bool WaitForWorker(TimeSpan timeout)
    {
        try { return _worker is null || _worker.Wait(timeout); }
        catch (AggregateException) { return true; }
    }
}
