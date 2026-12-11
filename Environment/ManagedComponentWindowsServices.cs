using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using Microsoft.Win32;
using ServiceBase = System.ServiceProcess.ServiceBase;
using ServiceController = System.ServiceProcess.ServiceController;
using ServiceControllerStatus = System.ServiceProcess.ServiceControllerStatus;

namespace MCPanel;

internal static class ManagedWindowsServiceController
{
    internal sealed record ScResult(int ExitCode, string Output, string Error);

    public static bool IsInstalled(string serviceName)
    {
        try
        {
            using var controller = new ServiceController(serviceName);
            _ = controller.Status;
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (Win32Exception)
        {
            return false;
        }
    }

    public static bool IsRunning(string serviceName)
    {
        try
        {
            using var controller = new ServiceController(serviceName);
            return controller.Status is ServiceControllerStatus.Running or ServiceControllerStatus.StartPending;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (Win32Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// True when the service's image path points into <paramref name="componentRoot"/>
    /// and, unless <paramref name="serviceArgument"/> is null, carries that host argument.
    /// </summary>
    public static bool IsRegisteredForRoot(string serviceName, string? serviceArgument, string componentRoot)
    {
        if (!IsInstalled(serviceName) || string.IsNullOrWhiteSpace(componentRoot))
        {
            return false;
        }

        try
        {
            var expectedRoot = Path.GetFullPath(componentRoot)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{serviceName}");
            var imagePath = key?.GetValue("ImagePath")?.ToString();
            if (string.IsNullOrWhiteSpace(imagePath))
            {
                return false;
            }

            var expanded = Environment.ExpandEnvironmentVariables(imagePath);
            return (serviceArgument is null || expanded.Contains(serviceArgument, StringComparison.OrdinalIgnoreCase)) &&
                   ImagePathContainsRoot(expanded, expectedRoot);
        }
        catch
        {
            return false;
        }
    }

    internal static bool ImagePathContainsRoot(string imagePath, string componentRoot)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || string.IsNullOrWhiteSpace(componentRoot))
        {
            return false;
        }

        var expectedRoot = Path.GetFullPath(componentRoot)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var searchStart = 0;
        while (searchStart < imagePath.Length)
        {
            var match = imagePath.IndexOf(expectedRoot, searchStart, StringComparison.OrdinalIgnoreCase);
            if (match < 0)
            {
                return false;
            }

            var end = match + expectedRoot.Length;
            if (end == imagePath.Length ||
                imagePath[end] == '"' ||
                imagePath[end] == '\'' ||
                char.IsWhiteSpace(imagePath[end]) ||
                (imagePath[end] == Path.DirectorySeparatorChar &&
                 (end + 1 == imagePath.Length || imagePath[end + 1] == '"' || char.IsWhiteSpace(imagePath[end + 1]))))
            {
                return true;
            }

            searchStart = match + 1;
        }

        return false;
    }

    public static string BuildServiceImagePath(string executablePath, string serviceArgument, string componentRoot)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            throw new ArgumentException("MCGoPanel 主程序路径不能为空。", nameof(executablePath));
        }

        if (string.IsNullOrWhiteSpace(componentRoot))
        {
            throw new ArgumentException("服务组件目录不能为空。", nameof(componentRoot));
        }

        return string.Join(" ",
            Compat.QuoteCommandLineArgument(Path.GetFullPath(executablePath)),
            serviceArgument,
            Compat.QuoteCommandLineArgument(Path.GetFullPath(componentRoot)));
    }

    public static void EnsureRegistered(
        string serviceName,
        string displayName,
        string description,
        string executablePath,
        string serviceArgument,
        string componentRoot,
        bool configureRecovery = true,
        bool elevated = true,
        bool ownershipRequiresServiceArgument = true,
        bool automatic = true,
        bool virtualAccount = false)
    {
        // An existing service counts as ours when its image path points into the root;
        // older registrations (for example an nginx wrapper) may lack the host argument.
        var ownership = ownershipRequiresServiceArgument ? serviceArgument : null;
        var imagePath = BuildServiceImagePath(executablePath, serviceArgument, componentRoot);
        if (IsInstalled(serviceName) && !IsRegisteredForRoot(serviceName, ownership, componentRoot))
        {
            throw new InvalidOperationException(
                $"Windows 服务 {serviceName} 已存在，但未指向当前 MCGoPanel 组件目录，已停止操作以保护现有服务。");
        }

        var operation = IsInstalled(serviceName) ? "config" : "create";
        RunScOrThrow(
            BuildScArguments(
                operation,
                serviceName,
                "binPath=",
                imagePath,
                "start=",
                automatic ? "auto" : "demand",
                "DisplayName=",
                displayName) + (virtualAccount ? " obj= " + Compat.QuoteCommandLineArgument(@"NT SERVICE\" + serviceName) : string.Empty),
            $"{(operation == "create" ? "注册" : "更新")} {displayName} Windows 服务",
            elevated);

        RunScOrThrow(
            BuildScArguments("description", serviceName, description),
            $"写入 {displayName} Windows 服务说明",
            elevated);
        if (configureRecovery)
        {
            ConfigureRecovery(serviceName, displayName, elevated);
        }
        else
        {
            DisableRecovery(serviceName, displayName, elevated);
        }
    }

    /// <summary>SCM restarts the service host after 5 s, 15 s and 30 s; the counter resets daily.</summary>
    public static void ConfigureRecovery(string serviceName, string displayName, bool elevated = true)
    {
        RunScOrThrow(BuildRecoveryPolicyArguments(serviceName), $"配置 {displayName} Windows 服务自动恢复", elevated);
        RunScOrThrow(BuildFailureFlagArguments(serviceName), $"启用 {displayName} Windows 服务失败恢复", elevated);
    }

    public static void DisableRecovery(string serviceName, string displayName, bool elevated = true)
    {
        RunScOrThrow(BuildDisableRecoveryPolicyArguments(serviceName), $"清除 {displayName} Windows 服务自动恢复", elevated);
        RunScOrThrow(BuildFailureFlagArguments(serviceName, enabled: false), $"禁用 {displayName} Windows 服务失败恢复", elevated);
    }

    internal static string BuildRecoveryPolicyArguments(string serviceName) =>
        BuildScArguments(
            "failure",
            serviceName,
            "reset=",
            "86400",
            "actions=",
            "restart/5000/restart/15000/restart/30000");

    internal static string BuildDisableRecoveryPolicyArguments(string serviceName) =>
        BuildScArguments(
            "failure",
            serviceName,
            "reset=",
            "0",
            "actions=",
            string.Empty);

    internal static string BuildFailureFlagArguments(string serviceName, bool enabled = true) =>
        BuildScArguments("failureflag", serviceName, enabled ? "1" : "0");

    public static void StopWithoutStatusWait(string serviceName, string displayName)
    {
        if (!IsInstalled(serviceName))
        {
            return;
        }

        var result = RunSc(BuildScArguments("stop", serviceName), elevated: true);
        if (result.ExitCode != 0 && result.ExitCode != 1062)
        {
            ThrowCommandFailure($"停止 {displayName} Windows 服务", result);
        }
    }

    public static void DeleteWithoutStatusWait(string serviceName, string displayName)
    {
        if (!IsInstalled(serviceName))
        {
            return;
        }

        var result = RunSc(BuildScArguments("delete", serviceName), elevated: true);
        if (result.ExitCode != 0 && result.ExitCode != 1060)
        {
            ThrowCommandFailure($"删除 {displayName} Windows 服务", result);
        }
    }
    public static void Start(string serviceName, string displayName, bool elevated = true, TimeSpan? timeout = null)
    {
        if (!IsInstalled(serviceName))
        {
            throw new InvalidOperationException($"{displayName} Windows 服务尚未注册，请先重新安装该组件。");
        }

        if (!IsRunning(serviceName))
        {
            var result = RunSc(BuildScArguments("start", serviceName), elevated);
            if (result.ExitCode != 0 && !IsAlreadyRunning(result))
            {
                ThrowCommandFailure($"启动 {displayName} Windows 服务", result);
            }
        }

        WaitForStatus(serviceName, displayName, ServiceControllerStatus.Running, timeout ?? TimeSpan.FromSeconds(45));
    }

    public static void Stop(string serviceName, string displayName, bool elevated = true, TimeSpan? timeout = null)
    {
        if (!IsInstalled(serviceName) || !IsRunning(serviceName))
        {
            return;
        }

        var result = RunSc(BuildScArguments("stop", serviceName), elevated);
        if (result.ExitCode != 0 && !IsAlreadyStopped(result))
        {
            ThrowCommandFailure($"停止 {displayName} Windows 服务", result);
        }

        WaitForStatus(serviceName, displayName, ServiceControllerStatus.Stopped, timeout ?? TimeSpan.FromSeconds(45));
    }

    public static void Delete(string serviceName, string displayName, bool elevated = true, TimeSpan? timeout = null)
    {
        if (!IsInstalled(serviceName))
        {
            return;
        }

        var result = RunSc(BuildScArguments("delete", serviceName), elevated);
        if (result.ExitCode != 0 && !IsServiceMissing(result))
        {
            ThrowCommandFailure($"删除 {displayName} Windows 服务", result);
        }

        WaitUntilMissing(serviceName, displayName, timeout ?? TimeSpan.FromSeconds(25));
    }

    internal static void WaitUntilMissing(string serviceName, string displayName, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (!IsInstalled(serviceName))
            {
                return;
            }
            Thread.Sleep(250);
        }

        throw new TimeoutException($"{displayName} Windows 服务正在等待系统删除，请稍后重试。");
    }

    /// <summary>True when sc.exe or the SCM refused the call for lack of rights.</summary>
    public static bool IsAccessDenied(Exception exception) =>
        exception is ServiceCommandException { ExitCode: 5 } ||
        exception.Message.Contains("Access is denied", StringComparison.OrdinalIgnoreCase) ||
        exception.Message.Contains("拒绝访问", StringComparison.Ordinal);

    internal static void WaitForStatus(
        string serviceName,
        string displayName,
        ServiceControllerStatus expected,
        TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var controller = new ServiceController(serviceName);
                controller.Refresh();
                if (controller.Status == expected)
                {
                    return;
                }
            }
            catch (InvalidOperationException) when (expected == ServiceControllerStatus.Stopped)
            {
                return;
            }

            Thread.Sleep(250);
        }

        throw new TimeoutException($"{displayName} Windows 服务未能在规定时间内变为“{expected}”状态。");
    }

    private static string BuildScArguments(params string[] arguments) =>
        string.Join(" ", arguments.Select(Compat.QuoteCommandLineArgument));

    private static ScResult RunSc(string arguments, bool elevated)
    {
        var result = ProcessRunner.RunSynchronously(
            Path.Combine(Environment.SystemDirectory, "sc.exe"),
            arguments,
            ComponentPaths.ApplicationRoot,
            elevated: elevated,
            captureOutput: !elevated,
            timeout: TimeSpan.FromMinutes(2));
        return new ScResult(result.ExitCode, result.StandardOutput, result.StandardError);
    }

    internal static void SetAutomatic(string name, bool automatic = true, bool elevated = false) =>
        RunScOrThrow(BuildScArguments("config", name, "start=", automatic ? "auto" : "demand"), $"设置 {name} 开机启动", elevated);

    private static void RunScOrThrow(string arguments, string action, bool elevated)
    {
        var result = RunSc(arguments, elevated);
        if (result.ExitCode != 0)
        {
            ThrowCommandFailure(action, result);
        }
    }

    private static void ThrowCommandFailure(string action, ScResult result)
    {
        var detail = string.Join(Environment.NewLine, new[] { result.Output, result.Error }
            .Where(text => !string.IsNullOrWhiteSpace(text)))
            .Trim();
        throw new ServiceCommandException(
            result.ExitCode,
            string.IsNullOrWhiteSpace(detail)
                ? $"{action}失败，sc.exe 退出码：{result.ExitCode}"
                : $"{action}失败：{detail}");
    }

    // Exit codes 1056 / 1062 / 1060, or the same condition in sc.exe's English or Chinese output.
    private static bool IsAlreadyRunning(ScResult result) =>
        result.ExitCode == 1056 || OutputContains(result, "already been started", "正在运行");

    private static bool IsAlreadyStopped(ScResult result) =>
        result.ExitCode == 1062 || OutputContains(result, "1062", "not started", "已停止");

    private static bool IsServiceMissing(ScResult result) =>
        result.ExitCode == 1060 || OutputContains(result, "1060", "does not exist");

    private static bool OutputContains(ScResult result, params string[] markers) =>
        markers.Any(marker =>
            (result.Output ?? string.Empty).Contains(marker, StringComparison.OrdinalIgnoreCase) ||
            (result.Error ?? string.Empty).Contains(marker, StringComparison.OrdinalIgnoreCase));
}

/// <summary>An sc.exe call that failed; <see cref="ExitCode"/> is sc.exe's exit code.</summary>
internal sealed class ServiceCommandException : InvalidOperationException
{
    public ServiceCommandException(int exitCode, string message)
        : base(message)
    {
        ExitCode = exitCode;
    }

    public int ExitCode { get; }
}

internal static class TomcatWindowsServiceManager
{
    public const string ServiceName = "MCPanelTomcat";
    public const string ServiceDisplayName = "Tomcat Server (MCPanel)";

    // Cleanup-only compatibility for services registered by older MCPanel builds.
    // Current Tomcat startup must never register or start an SCM service again.
    public static bool IsRegisteredForRoot(string tomcatRoot) =>
        ManagedWindowsServiceController.IsRegisteredForRoot(ServiceName, TomcatWindowsServiceHost.ServiceArgument, tomcatRoot);

    public static void Stop() => ManagedWindowsServiceController.StopWithoutStatusWait(ServiceName, ServiceDisplayName);
    public static void Delete() => ManagedWindowsServiceController.DeleteWithoutStatusWait(ServiceName, ServiceDisplayName);
}

internal static class FrpWindowsServiceManager
{
    public const string ServiceName = "MCPanelFrp";
    public const string ServiceDisplayName = "FRP Client (MCPanel)";
    public const string ServiceDescription = "FRP 内网穿透客户端（由 MCGoPanel 管理）。";

    public static bool IsInstalled() => ManagedWindowsServiceController.IsInstalled(ServiceName);
    public static bool IsRunning() => ManagedWindowsServiceController.IsRunning(ServiceName);
    public static bool IsRunningForRoot(string applicationRoot) =>
        IsRunning() && ManagedWindowsServiceController.IsRegisteredForRoot(ServiceName, FrpWindowsServiceHost.ServiceArgument, applicationRoot);
    public static bool IsRegisteredForRoot(string applicationRoot) =>
        ManagedWindowsServiceController.IsRegisteredForRoot(ServiceName, FrpWindowsServiceHost.ServiceArgument, applicationRoot);

    public static string BuildServiceImagePath(string executablePath, string applicationRoot) =>
        ManagedWindowsServiceController.BuildServiceImagePath(executablePath, FrpWindowsServiceHost.ServiceArgument, applicationRoot);

    public static void EnsureRegistered(string executablePath, string applicationRoot) =>
        ManagedWindowsServiceController.EnsureRegistered(
            ServiceName,
            ServiceDisplayName,
            ServiceDescription,
            executablePath,
            FrpWindowsServiceHost.ServiceArgument,
            applicationRoot);

    public static void Start() => ManagedWindowsServiceController.Start(ServiceName, ServiceDisplayName);
    public static void Stop() => ManagedWindowsServiceController.Stop(ServiceName, ServiceDisplayName);
    public static void Delete() => ManagedWindowsServiceController.Delete(ServiceName, ServiceDisplayName);
    internal static string BuildRecoveryPolicyArguments() => ManagedWindowsServiceController.BuildRecoveryPolicyArguments(ServiceName);
    internal static string BuildFailureFlagArguments() => ManagedWindowsServiceController.BuildFailureFlagArguments(ServiceName);
}

internal static class TomcatWindowsServiceHost
{
    public const string ServiceArgument = "--tomcat-service";

    public static bool IsServiceRequest(string[] args) => ServiceHostArguments.IsRequest(args, ServiceArgument);

    public static int Run(string[] args) =>
        ServiceHostArguments.Run(args, ServiceArgument, root => new TomcatWindowsService(root));
}

internal static class FrpWindowsServiceHost
{
    public const string ServiceArgument = "--frp-service";

    public static bool IsServiceRequest(string[] args) => ServiceHostArguments.IsRequest(args, ServiceArgument);

    public static int Run(string[] args) =>
        ServiceHostArguments.Run(args, ServiceArgument, root => new FrpWindowsService(root));
}

internal sealed class TomcatWindowsService : ServiceBase
{
    private readonly string _tomcatRoot;
    private int _stopStarted;

    public TomcatWindowsService(string tomcatRoot)
    {
        _tomcatRoot = Path.GetFullPath(tomcatRoot);
        ServiceName = TomcatWindowsServiceManager.ServiceName;
        CanStop = true;
        CanShutdown = true;
        AutoLog = true;
    }

    internal static string GetServiceLogPath(string tomcatRoot) => Path.Combine(tomcatRoot, "logs", "mcpanel-service.log");

    protected override void OnStart(string[] args)
    {
        Interlocked.Exchange(ref _stopStarted, 0);
        RequestAdditionalTime(120000);
        StartTomcatAndVerify(CancellationToken.None, "service start");
        WriteServiceLog("Tomcat Windows service started; automatic recovery disabled.");
    }

    protected override void OnStop()
    {
        if (Interlocked.Exchange(ref _stopStarted, 1) != 0)
        {
            return;
        }

        WriteServiceLog("Tomcat Windows service wrapper stopped; runtime cleanup delegated to MCPanel controller.");
    }

    protected override void OnShutdown()
    {
        StopTomcat(waitForExitAndForce: true);
        base.OnShutdown();
    }

    private void StartTomcatAndVerify(CancellationToken cancellationToken, string reason)
    {
        var startup = Path.Combine(_tomcatRoot, "bin", "startup.bat");
        if (!File.Exists(startup))
        {
            throw new FileNotFoundException("未找到 Tomcat startup.bat。", startup);
        }

        var ports = TomcatRuntimeProbe.ReadHttpPorts(_tomcatRoot).ToArray();
        if (ports.Length == 0)
        {
            throw new InvalidDataException("Tomcat server.xml 中没有可用的 HTTP 端口。");
        }

        TomcatProductInstanceManager.StopAllProductInstancesAsync(cancellationToken).GetAwaiter().GetResult();
        if (TomcatProductInstanceManager.IsSharedTomcatRunning())
        {
            if (TomcatRuntimeProbe.ArePortsListening(ports))
            {
                return;
            }
            StopSharedTomcatBestEffort();
        }

        EnvironmentInstaller.NormalizeTomcatJvmPropertiesFile(_tomcatRoot);
        WriteServiceLog($"Starting shared Tomcat ({reason}).");
        var result = ProcessRunner.RunFileAsync(
                startup,
                string.Empty,
                Path.Combine(_tomcatRoot, "bin"),
                elevated: false,
                cancellationToken,
                captureOutput: false,
                timeout: TimeSpan.FromSeconds(30))
            .GetAwaiter().GetResult();
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"Tomcat startup.bat 退出码：{result.ExitCode}");
        }

        // Do not block the Windows service on connector/application readiness; startup.bat returning successfully is sufficient here.
    }

    private void StopTomcat(bool waitForExitAndForce)
    {
        if (Interlocked.Exchange(ref _stopStarted, 1) != 0)
        {
            return;
        }

        StopSharedTomcatBestEffort(waitForExitAndForce);
        WriteServiceLog(waitForExitAndForce
            ? "Tomcat Windows service stopped."
            : "Tomcat Windows service stop request sent; runtime cleanup delegated to MCPanel controller.");
    }

    private void StopSharedTomcatBestEffort(bool waitForExitAndForce = true)
    {
        try
        {
            var shutdown = Path.Combine(_tomcatRoot, "bin", "shutdown.bat");
            if (File.Exists(shutdown))
            {
                try
                {
                    ProcessRunner.RunFileAsync(
                            shutdown,
                            string.Empty,
                            Path.Combine(_tomcatRoot, "bin"),
                            elevated: false,
                            CancellationToken.None,
                            captureOutput: false,
                            timeout: TimeSpan.FromSeconds(30))
                        .GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    WriteServiceLog("Tomcat shutdown.bat failed: " + ex.Message);
                }
            }

            if (!waitForExitAndForce)
            {
                return;
            }

            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
            while (DateTime.UtcNow < deadline && TomcatProductInstanceManager.IsSharedTomcatRunning())
            {
                Thread.Sleep(250);
            }

            if (TomcatProductInstanceManager.IsSharedTomcatRunning())
            {
                TomcatProductInstanceManager.StopAllTomcatProcessesAsync(CancellationToken.None, throwOnFailure: false)
                    .GetAwaiter().GetResult();
            }
        }
        catch (Exception ex)
        {
            WriteServiceLog("Tomcat forced stop failed: " + ex.Message);
        }
    }

    private void WriteServiceLog(string message) => PanelLog.Write(GetServiceLogPath(_tomcatRoot), message);
}

internal sealed class FrpWindowsService : ServiceBase
{
    internal const int MaxRecoveriesPerWindow = WatchdogRecoveryBudget.MaxRecoveriesPerWindow;
    internal static readonly TimeSpan RecoveryWindow = WatchdogRecoveryBudget.Window;

    private readonly string _applicationRoot;
    private readonly object _processGate = new();
    private Process? _process;
    private CancellationTokenSource? _watchdogCancellation;
    private Task? _watchdogTask;
    private int _stopStarted;

    public FrpWindowsService(string applicationRoot)
    {
        _applicationRoot = Path.GetFullPath(applicationRoot);
        ServiceName = FrpWindowsServiceManager.ServiceName;
        CanStop = true;
        CanShutdown = true;
        AutoLog = true;
    }

    private string WorkRoot => Path.Combine(_applicationRoot, EnvironmentComponentCatalog.FrpDirectoryName);
    private string FrpcPath => Path.Combine(WorkRoot, "frpc.exe");
    private string ConfigPath => Path.Combine(WorkRoot, "frpc.toml");
    internal static string GetServiceLogPath(string applicationRoot) => Path.Combine(applicationRoot, EnvironmentComponentCatalog.FrpDirectoryName, "frp-service.log");
    internal static TimeSpan GetRecoveryDelay(int previousAttempts) => WatchdogRecoveryBudget.GetDelay(previousAttempts);
    internal static bool ShouldEscalate(int attemptsInWindow) => WatchdogRecoveryBudget.ShouldEscalate(attemptsInWindow);

    protected override void OnStart(string[] args)
    {
        Interlocked.Exchange(ref _stopStarted, 0);
        RequestAdditionalTime(60000);
        _watchdogCancellation?.Dispose();
        _watchdogCancellation = new CancellationTokenSource();
        try
        {
            StartFrpAndVerify("service start");
            WriteServiceLog("FRP Windows service started; watchdog active.");
            var token = _watchdogCancellation.Token;
            _watchdogTask = Task.Run(() => WatchdogLoop(token), token);
        }
        catch
        {
            _watchdogCancellation.Cancel();
            _watchdogCancellation.Dispose();
            _watchdogCancellation = null;
            throw;
        }
    }

    protected override void OnStop() => StopFrpService();

    protected override void OnShutdown()
    {
        StopFrpService();
        base.OnShutdown();
    }

    private void WatchdogLoop(CancellationToken cancellationToken)
    {
        var budget = new WatchdogRecoveryBudget();
        while (!cancellationToken.WaitHandle.WaitOne(TimeSpan.FromSeconds(2)))
        {
            if (IsChildRunning())
            {
                continue;
            }

            var now = DateTime.UtcNow;
            var attempts = budget.AttemptsInWindow(now);
            if (ShouldEscalate(attempts))
            {
                WriteServiceLog("FRP repeatedly exited; escalating to SCM recovery.");
                ExitCode = 1;
                try { Stop(); } catch { }
                return;
            }

            var delay = GetRecoveryDelay(attempts);
            budget.Record(now);
            WriteServiceLog($"FRP child exited; recovery in {delay.TotalSeconds:0}s.");
            if (cancellationToken.WaitHandle.WaitOne(delay))
            {
                return;
            }

            try
            {
                StartFrpAndVerify("watchdog recovery");
                WriteServiceLog("FRP watchdog recovery succeeded.");
            }
            catch (Exception ex)
            {
                WriteServiceLog("FRP watchdog recovery failed: " + ex.Message);
            }
        }
    }

    private bool IsChildRunning()
    {
        lock (_processGate)
        {
            try
            {
                return _process is { HasExited: false };
            }
            catch
            {
                return false;
            }
        }
    }

    private void StartFrpAndVerify(string reason)
    {
        if (!File.Exists(FrpcPath))
        {
            throw new FileNotFoundException("未找到 frpc.exe。", FrpcPath);
        }
        if (!File.Exists(ConfigPath))
        {
            throw new FileNotFoundException("未找到 frpc.toml。", ConfigPath);
        }

        VerifyConfiguration();
        StopOwnedChild();
        KillLegacyFrpProcesses();

        var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = FrpcPath,
                Arguments = $"-c {Compat.QuoteCommandLineArgument(ConfigPath)}",
                WorkingDirectory = WorkRoot,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            },
            EnableRaisingEvents = true
        };
        process.OutputDataReceived += (_, eventArgs) =>
        {
            if (!string.IsNullOrWhiteSpace(eventArgs.Data)) WriteServiceLog("frpc: " + eventArgs.Data);
        };
        process.ErrorDataReceived += (_, eventArgs) =>
        {
            if (!string.IsNullOrWhiteSpace(eventArgs.Data)) WriteServiceLog("frpc stderr: " + eventArgs.Data);
        };

        WriteServiceLog($"Starting frpc ({reason}).");
        if (!process.Start())
        {
            process.Dispose();
            throw new InvalidOperationException("无法启动 frpc.exe。");
        }
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        lock (_processGate)
        {
            _process = process;
        }

        Thread.Sleep(1000);
        if (process.HasExited)
        {
            var exitCode = process.ExitCode;
            StopOwnedChild();
            throw new InvalidOperationException($"frpc 启动后立即退出，退出码：{exitCode}");
        }
    }

    private void VerifyConfiguration()
    {
        var result = ProcessRunner.RunSynchronously(
            FrpcPath,
            $"verify -c {Compat.QuoteCommandLineArgument(ConfigPath)}",
            WorkRoot,
            elevated: false,
            captureOutput: true,
            timeout: TimeSpan.FromSeconds(30),
            // frpc is a Go program and always writes UTF-8.
            outputEncoding: Encoding.UTF8);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(result.CombinedOutput)
                ? $"frpc 配置验证失败，退出码：{result.ExitCode}"
                : result.CombinedOutput);
        }
    }

    private void StopFrpService()
    {
        if (Interlocked.Exchange(ref _stopStarted, 1) != 0)
        {
            return;
        }

        try { _watchdogCancellation?.Cancel(); } catch { }
        try { _watchdogTask?.Wait(TimeSpan.FromSeconds(10)); } catch { }
        _watchdogTask = null;
        _watchdogCancellation?.Dispose();
        _watchdogCancellation = null;
        StopOwnedChild();
        WriteServiceLog("FRP Windows service stopped.");
    }

    private void StopOwnedChild()
    {
        Process? process;
        lock (_processGate)
        {
            process = _process;
            _process = null;
        }

        if (process is null)
        {
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(10000);
            }
        }
        catch
        {
        }
        finally
        {
            process.Dispose();
        }
    }

    private void KillLegacyFrpProcesses()
    {
        foreach (var process in Process.GetProcessesByName("frpc"))
        {
            try
            {
                var executable = process.MainModule?.FileName;
                if (!string.IsNullOrWhiteSpace(executable) &&
                    Path.GetFullPath(executable).Equals(Path.GetFullPath(FrpcPath), StringComparison.OrdinalIgnoreCase))
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(5000);
                }
            }
            catch
            {
            }
            finally
            {
                process.Dispose();
            }
        }
    }

    private void WriteServiceLog(string message) => PanelLog.Write(GetServiceLogPath(_applicationRoot), message);
}
