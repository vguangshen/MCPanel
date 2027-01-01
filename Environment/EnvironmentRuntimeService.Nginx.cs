using System.Diagnostics;
using System.Globalization;
using System.IO;
using Microsoft.Win32;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;
using ServiceControllerStatus = System.ServiceProcess.ServiceControllerStatus;

namespace MCPanel;

public sealed partial class EnvironmentRuntimeService
{
    public NginxRuntimeOptions GetNginxOptions()
    {
        return NginxRuntimeManager.LoadOptions() ?? new NginxRuntimeOptions();
    }

    public Task<string> SaveNginxOptionsAsync(NginxRuntimeOptions options, CancellationToken cancellationToken = default,
        string? expectedRevision = null) => NginxConfigurationCoordinator.RunAsync(async () =>
    {
        NginxConfigurationCoordinator.EnsureUnchanged(expectedRevision, GetNginxOptions());
        return await SaveNginxOptionsCoreAsync(options, cancellationToken);
    }, cancellationToken);

    private async Task<string> SaveNginxOptionsCoreAsync(NginxRuntimeOptions options, CancellationToken cancellationToken)
    {
        var normalized = NginxRuntimeManager.NormalizeOptions(options);
        if (normalized.GlobalWebsiteBinding is not null)
            normalized = GlobalWebsiteRoutePlanner.Reconcile(normalized, NginxProductProxyService.LoadProductRoutes());
        NginxRuntimeManager.ValidateOptions(normalized);

        var nginxExe = RequireNginxExe();
        var nginxRoot = Path.GetDirectoryName(nginxExe)!;
        var isRunning = NginxConfigurator.IsProcessOrServiceRunning(nginxRoot);
        var savedOptions = NginxRuntimeManager.LoadOptions();
        var currentPorts = NginxRuntimeManager.ReadConfiguredListenPorts(nginxRoot).ToHashSet();
        if (currentPorts.Count == 0 && savedOptions is not null)
        {
            currentPorts = NginxRuntimeManager.GetEffectiveListenPorts(savedOptions).ToHashSet();
        }
        var portsToCheck = NginxRuntimeManager.GetEffectiveListenPorts(normalized).ToArray();
        if (portsToCheck.Length == 0)
        {
            portsToCheck = [normalized.ListenPort];
        }

        foreach (var port in portsToCheck)
        {
            var ownedByRunningNginx = isRunning && currentPorts.Contains(port);
            if (!ownedByRunningNginx && !SystemProbe.IsPortAvailable(port))
            {
                throw new InvalidOperationException($"端口 {port} 已被占用，请换一个监听端口。");
            }
        }

        var transaction = CaptureNginxTransaction(nginxRoot);
        string probe;
        try
        {
            NginxRuntimeManager.CleanConfigFiles(nginxRoot);
            probe = NginxRuntimeManager.WriteManagedConfig(nginxRoot, normalized);
            await RunFileAsync(nginxExe, "-t", nginxRoot, false, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            NginxRuntimeManager.SaveOptions(normalized);
        }
        catch (Exception ex)
        {
            try { transaction.Rollback(); }
            catch (Exception rollbackError) { throw new AggregateException("Nginx 配置保存失败，且回滚未完成。", ex, rollbackError); }
            throw new InvalidOperationException($"Nginx 配置保存失败，已恢复原配置：{ex.Message}", ex);
        }

        if (!isRunning) return $"Nginx 配置已保存。{normalized.Summary}";
        try
        {
            await NginxReload.SendAsync(nginxRoot, cancellationToken);
            await VerifyListenersAsync(nginxRoot, normalized, probe, cancellationToken);
            return $"Nginx 配置已重载并通过访问验证。{normalized.Summary}";
        }
        catch (Exception error)
        {
            await NginxReload.RestoreAsync(error, () => transaction.Rollback(), async () =>
            {
                await RunFileAsync(nginxExe, "-t", nginxRoot, false, CancellationToken.None);
                await NginxReload.SendAsync(nginxRoot, CancellationToken.None);
            });
            throw;
        }
    }

    internal static async Task VerifyListenersAsync(string root, NginxRuntimeOptions options, string probe, CancellationToken token)
    {
        using var client = new System.Net.Http.HttpClient(new System.Net.Http.HttpClientHandler
            { UseProxy = false, AllowAutoRedirect = false, UseCookies = false });
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        var pending = options.EnabledRules.Select(r => r.ListenPort).DefaultIfEmpty(options.ListenPort).ToHashSet();
        try
        {
            while (true)
            {
                deadline.Token.ThrowIfCancellationRequested();
                foreach (var port in pending.ToArray())
                {
                    try
                    {
                        using var request = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get,
                            $"http://127.0.0.1:{port}{probe}");
                        request.Headers.ConnectionClose = true;
                        using var reply = await client.SendAsync(request, System.Net.Http.HttpCompletionOption.ResponseHeadersRead, deadline.Token);
                        if (reply.StatusCode == HttpStatusCode.NoContent) pending.Remove(port);
                    }
                    catch (System.Net.Http.HttpRequestException) { }
                }
                if (pending.Count == 0 && NginxRuntimeManager.AreConfiguredPortsListening(root, out _, out _)) return;
                await Task.Delay(250, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            NginxRuntimeManager.AreConfiguredPortsListening(root, out _, out var missing);
            throw new IOException("监听或访问验证超时，端口 " + string.Join("、", pending.Union(missing)));
        }
    }

    private static ConfigurationFileTransaction CaptureNginxTransaction(string nginxRoot)
    {
        var transaction = new ConfigurationFileTransaction();
        transaction.Capture(NginxRuntimeManager.StateFile);
        var directory = Path.Combine(nginxRoot, "conf");
        transaction.Capture(Path.Combine(directory, "nginx.conf"));
        if (Directory.Exists(directory))
            foreach (var path in Directory.EnumerateFiles(directory, "*.conf", SearchOption.AllDirectories))
                transaction.Capture(path);
        return transaction;
    }

    private static async Task<string> StartNginxAsync(CancellationToken cancellationToken)
    {
        var nginxExe = RequireNginxExe();
        var nginxRoot = Path.GetDirectoryName(nginxExe)!;

        if (IsNginxOperational(nginxRoot))
        {
            var current = NginxRuntimeManager.LoadOptions();
            return current is not null ? $"Nginx 已在运行。{current.Summary}" : "Nginx 已在运行。";
        }

        if (NginxWindowsServiceManager.IsInstalled())
        {
            if (!NginxWindowsServiceManager.IsRegisteredForRoot(nginxRoot))
            {
                throw new InvalidOperationException(
                    $"Windows 服务 {NginxWindowsServiceManager.ServiceName} 已存在，但未指向当前 Nginx 目录，已停止启动以保护现有服务。");
            }

            await RunNginxServiceActionAsync("start", cancellationToken);
            for (var attempt = 0; attempt < 10; attempt++)
            {
                await Task.Delay(300, cancellationToken);
                if (IsNginxOperational(nginxRoot))
                {
                    var options = NginxRuntimeManager.LoadOptions();
                    return options is not null
                        ? $"Nginx Windows 服务已启动。{options.Summary}"
                        : "Nginx Windows 服务已启动。";
                }
            }

            var serviceLog = NginxRuntimeManager.ReadRecentErrorLog(nginxRoot);
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(serviceLog)
                ? "Nginx Windows 服务已启动，但未检测到 nginx.exe。"
                : $"Nginx Windows 服务启动失败。最近日志：{serviceLog}");
        }

        var listenPort = await ConfigureAndTestNginxAsync(nginxExe, nginxRoot, cancellationToken);
        StartDetached(nginxExe, nginxRoot);

        for (var attempt = 0; attempt < 10; attempt++)
        {
            await Task.Delay(300, cancellationToken);
            if (IsNginxOperational(nginxRoot))
            {
                var options = NginxRuntimeManager.LoadOptions();
                return options is not null ? $"Nginx 已启动。{options.Summary}" : $"Nginx 已启动，监听端口 {listenPort}。";
            }
        }

        var log = NginxRuntimeManager.ReadRecentErrorLog(nginxRoot);
        throw new InvalidOperationException(string.IsNullOrWhiteSpace(log)
            ? "Nginx 启动失败，未检测到运行中的 nginx.exe。"
            : $"Nginx 启动失败。最近日志：{log}");
    }

    private static async Task<string> StopNginxAsync(CancellationToken cancellationToken)
    {
        var nginxExe = RequireNginxExe();
        var nginxRoot = Path.GetDirectoryName(nginxExe)!;

        var nginxIsRunning = NginxConfigurator.IsProcessOrServiceRunning(nginxRoot);
        if (NginxWindowsServiceManager.IsInstalled())
        {
            if (!NginxWindowsServiceManager.IsRegisteredForRoot(nginxRoot))
            {
                if (NginxWindowsServiceManager.IsRunning())
                {
                    throw new InvalidOperationException(
                        $"Windows 服务 {NginxWindowsServiceManager.ServiceName} 已运行，但未指向当前 Nginx 目录，已停止操作以保护现有服务。");
                }

                // A stopped foreign service must not block stopping a
                // separately launched MCPanel Nginx process below.
            }
            else
            {
                if (!nginxIsRunning && !NginxWindowsServiceManager.IsRunning())
                {
                    return "Nginx 当前未运行。";
                }

                await RunNginxServiceActionAsync("stop", cancellationToken);
                for (var attempt = 0; attempt < 10; attempt++)
                {
                    await Task.Delay(250, cancellationToken);
                    if (!NginxWindowsServiceManager.IsRunningForRoot(nginxRoot))
                    {
                        return "Nginx Windows 服务已停止。";
                    }
                }

                NginxRuntimeManager.KillProcessesUnderRoot(nginxRoot);
                if (NginxRuntimeManager.IsRunningUnderRoot(nginxRoot))
                {
                    throw new InvalidOperationException(
                        "Nginx Windows 服务已收到停止请求，但 nginx.exe 仍在运行，已取消后续卸载。请先结束占用进程后重试。");
                }

                return "Nginx Windows 服务已停止。";
            }
        }

        if (!nginxIsRunning)
        {
            return "Nginx 当前未运行。";
        }

        try
        {
            await RunFileAsync(nginxExe, "-s quit", nginxRoot, false, cancellationToken);
        }
        catch
        {
            try
            {
                await RunFileAsync(nginxExe, "-s stop", nginxRoot, false, cancellationToken);
            }
            catch
            {
                // Fall back to killing only the nginx.exe instances under the configured Nginx root.
            }
        }

        for (var attempt = 0; attempt < 10; attempt++)
        {
            await Task.Delay(250, cancellationToken);
            if (!NginxRuntimeManager.IsRunningUnderRoot(nginxRoot))
            {
                return "Nginx 已停止。";
            }
        }

        NginxRuntimeManager.KillProcessesUnderRoot(nginxRoot);
        if (NginxRuntimeManager.IsRunningUnderRoot(nginxRoot))
        {
            throw new InvalidOperationException(
                "Nginx 进程未能完全停止，已取消后续卸载。请先结束占用进程后重试。");
        }

        return "Nginx 已停止。";
    }

    private static Task<int> ConfigureAndTestNginxAsync(string nginxExe, string nginxRoot, CancellationToken cancellationToken) =>
        NginxConfigurationCoordinator.RunAsync(async () =>
        {
            var transaction = CaptureNginxTransaction(nginxRoot);
            try
            {
                return await NginxConfigurator.ConfigureAndTestAsync(
                    nginxRoot,
                    token => RunFileAsync(nginxExe, "-t", nginxRoot, false, token),
                    NginxSavedRulesPolicy.Start,
                    cancellationToken);
            }
            catch (Exception error)
            {
                try { transaction.Rollback(); }
                catch (Exception rollbackError) { throw new AggregateException("Nginx 启动配置失败，且回滚未完成。", error, rollbackError); }
                throw;
            }
        }, cancellationToken);

    private static EnvironmentRuntimeState GetNginxState(ComponentLocator locator)
    {
        var nginxExe = locator.FindNginxExecutable();
        if (nginxExe is null)
        {
            return NotInstalled();
        }

        var nginxRoot = Path.GetDirectoryName(nginxExe)!;
        var runtimePresent = NginxConfigurator.IsProcessOrServiceRunning(nginxRoot);
        var portsHealthy = NginxRuntimeManager.AreConfiguredPortsListening(
            nginxRoot,
            out var configuredPorts,
            out var missingPorts);
        var isRunning = runtimePresent && portsHealthy;
        var options = NginxRuntimeManager.LoadOptions();
        var optionText = options is null ? string.Empty : options.Summary;
        var healthText = !runtimePresent
            ? "当前未检测到 Nginx 进程。"
            : configuredPorts.Count == 0
                ? "未从实际 nginx.conf 读取到有效监听端口，已判定为启动异常。"
                : missingPorts.Count > 0
                    ? $"检测到 Nginx 进程，但实际配置端口 {string.Join("、", missingPorts)} 未监听，已判定为启动异常。"
                    : "实际 nginx.conf 配置端口均已监听。";
        var actualPortText = configuredPorts.Count == 0
            ? string.Empty
            : $"实际监听端口：{string.Join("、", configuredPorts)}。";
        var version = NginxUpgrade.Detect(nginxExe);
        return Installed(isRunning, $"Nginx 已安装到 {nginxRoot}。{healthText}{actualPortText}{optionText}") with
        {
            NginxVersion = version,
            NginxAction = NginxWindowsServiceManager.IsRegisteredForRoot(nginxRoot)
                ? NginxUpgrade.ActionFor(nginxExe, version) : null
        };
    }

    private static string RequireNginxExe() => FindNginxExe() ?? throw new FileNotFoundException("未找到 nginx.exe。");

    private static bool IsNginxOperational(string nginxRoot)
    {
        if (!NginxConfigurator.IsProcessOrServiceRunning(nginxRoot))
        {
            return false;
        }

        return NginxRuntimeManager.AreConfiguredPortsListening(
            nginxRoot,
            out _,
            out _);
    }

    private static string? FindNginxExe() => new ComponentLocator().FindNginxExecutable();
    private static Task RunNginxServiceActionAsync(string action, CancellationToken cancellationToken)
        => Task.Run(() => RunNginxServiceActionCoreAsync(action, cancellationToken), cancellationToken);

    private static async Task RunNginxServiceActionCoreAsync(string action, CancellationToken cancellationToken)
    {
        try
        {
            switch (action)
            {
                case "start":
                    NginxWindowsServiceManager.Start();
                    break;
                case "stop":
                    NginxWindowsServiceManager.Stop();
                    break;
                case "delete":
                    NginxWindowsServiceManager.Delete();
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(action), action, "不支持的 Nginx 服务操作。");
            }
        }
        catch (Exception ex) when (NginxWindowsServiceManager.IsAccessDenied(ex))
        {
            await RunElevatedPowerShellAsync($"sc.exe {action} {NginxWindowsServiceManager.ServiceName}", cancellationToken);
            switch (action)
            {
                case "start":
                    NginxWindowsServiceManager.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
                    break;
                case "stop":
                    NginxWindowsServiceManager.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
                    break;
                case "delete":
                    NginxWindowsServiceManager.WaitUntilMissing(TimeSpan.FromSeconds(20));
                    break;
            }
        }
    }
}
