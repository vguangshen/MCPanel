using System.Diagnostics;
using System.IO;
using System.ServiceProcess;
using System.Security.Principal;
using MarchCenter.AccountApi;
using Microsoft.Win32;

namespace MCPanel;

internal static class PanelBootServices
{
    internal const string Host = "MCGoPanelHost";
    internal const string Api = "MCGoPanelAccountApi";
    internal const string HostArgument = "--panel-service";
    internal const string ApiArgument = "--account-api-service";
    internal const string RegisterArgument = "--register-boot-services";
    private static string Root => ComponentPaths.ApplicationRoot.TrimEnd(Path.DirectorySeparatorChar);
    private static string Executable => Path.Combine(Root, "MCPanel.exe");

    internal static bool IsRequest(string[] args) =>
        ServiceHostArguments.IsRequest(args, HostArgument) || ServiceHostArguments.IsRequest(args, ApiArgument);

    internal static int Run(string[] args)
    {
        var api = ServiceHostArguments.IsRequest(args, ApiArgument);
        return ServiceHostArguments.Run(args, api ? ApiArgument : HostArgument, root =>
        {
            if (!PathUtil.PathsEqual(root, Root)) throw new InvalidOperationException("开机服务安装目录不匹配。");
            return new PanelService(api);
        });
    }

    internal static bool OwnsApi => PanelServiceUpgradeScope.Owns(Root, Api);

    internal static async Task EnsureInstalledAsync()
    {
        using var registration = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + Host);
        if (Equals(registration?.GetValue("MCGoPanelBootConfigured"), 1) && Equals(registration?.GetValue("Start"), 2) &&
            PanelServiceUpgradeScope.Owns(Root, Host) && OwnsApi &&
            ManagedWindowsServiceController.IsRunning(Host)) return;

        var result = await ProcessRunner.RunAsync(Executable, RegisterArgument, Root,
            elevated: true, CancellationToken.None, timeout: TimeSpan.FromMinutes(5));
        if (result.ExitCode != 0)
            throw new InvalidOperationException("无法配置开机后台服务，请以管理员身份运行安装程序修复。");
    }

    internal static void Register()
    {
        if (!ProcessRunner.IsAdministrator()) throw new UnauthorizedAccessException();
        if (!InstallDirectorySecurity.IsHardened(Root))
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            InstallDirectorySecurity.Harden(Root, identity.User);
        }
        foreach (var name in new[] { Host, Api })
            if (ManagedWindowsServiceController.IsInstalled(name) && !PanelServiceUpgradeScope.Owns(Root, name))
                throw new InvalidOperationException($"服务 {name} 已被其他安装目录使用。");
        using var api = new AccountApiManagerService();
        ManagedWindowsServiceController.EnsureRegistered(Api, "MCGoPanel Account API",
            "MCGoPanel 账号接口", Executable, ApiArgument, Root, elevated: false, automatic: api.IsEnabled, virtualAccount: true);
        GrantDataAccess(AccountApiStorage.RootPath, Api);
        ManagedWindowsServiceController.EnsureRegistered(Host, "MCGoPanel",
            "启动 MCGoPanel 后台组件", Executable, HostArgument, Root, elevated: false, virtualAccount: true);
        InstallDirectorySecurity.EnsureWebAccess(Root, new[] { ServiceSid(Host) });
        if (new ComponentLocator().FindTomcatRoot() is { } tomcat) PrepareTomcat(tomcat);
        using var host = new ServiceController(Host);
        if (host.Status == ServiceControllerStatus.Stopped) host.Start(new[] { "maintenance" });
        host.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromMinutes(1));
        if (api.IsEnabled) api.StartAsync().GetAwaiter().GetResult();
        RepairComponentStartup();
        using var registration = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + Host, writable: true);
        if (registration == null) throw new InvalidOperationException("面板服务注册项缺失。");
        registration.SetValue("MCGoPanelBootConfigured", 1, RegistryValueKind.DWord);
    }

    internal static SecurityIdentifier ServiceSid(string name) =>
        (SecurityIdentifier)new NTAccount(@"NT SERVICE\" + name).Translate(typeof(SecurityIdentifier));

    private static void GrantDataAccess(string path, string name)
    {
        var ancestor = new DirectoryInfo(path);
        while (!ancestor.Exists && ancestor.Parent != null) ancestor = ancestor.Parent;
        WebDirectorySecurity.RejectReparseAncestors(ancestor.FullName);
        Directory.CreateDirectory(path);
        WebDirectorySecurity.EnsureTreeAccess(path, new[] { ServiceSid(name) }, repairProtectedChildren: true);
    }

    internal static void PrepareTomcat(string root)
    {
        foreach (var directory in new[] { "logs", "temp", "work", "webapps" })
            GrantDataAccess(Path.Combine(root, directory), Host);
        EnvironmentInstaller.NormalizeTomcatJvmPropertiesFile(root);
    }

    private static void RepairComponentStartup()
    {
        var locator = new ComponentLocator();
        if (locator.FindNginxExecutable() is { } nginx)
            NginxWindowsServiceManager.EnsureRegistered(Executable, Path.GetDirectoryName(nginx)!);
        using var frp = new FrpManager();
        if (frp.IsInstalled) FrpWindowsServiceManager.EnsureRegistered(Executable, Root);
        foreach (var instance in MySqlInstallationDetector.Detect().Where(i => i.IsManaged && i.ServiceName != null))
            ManagedWindowsServiceController.SetAutomatic(instance.ServiceName!);

        foreach (var name in new[] { "WAS", "W3SVC" })
            if (ManagedWindowsServiceController.IsInstalled(name)) ManagedWindowsServiceController.SetAutomatic(name);

        if (SqlServerCredentialStore.HasSavedCredentials && ManagedWindowsServiceController.IsInstalled("MSSQLSERVER"))
            ManagedWindowsServiceController.SetAutomatic("MSSQLSERVER");

        var remote = RustDeskService.FindExecutable();
        if (remote != null && PathUtil.PathsEqual(EnvironmentRuntimeService.GetServiceExecutablePath(RustDeskService.ServiceName), remote))
            ManagedWindowsServiceController.SetAutomatic(RustDeskService.ServiceName);
        if (ManagedWindowsServiceController.IsRegisteredForRoot(WebsiteCertificateWindowsServiceManager.ServiceName,
                WebsiteCertificateWindowsServiceHost.ServiceArgument, Root))
            ManagedWindowsServiceController.SetAutomatic(WebsiteCertificateWindowsServiceManager.ServiceName);
    }

    internal static void EnsureListenerReservation(string address, int port)
    {
        var host = AccountApiHost.FormatListenerHost(address);
        if (port is < 1 or > 65535 ||
            (host != "+" && Uri.CheckHostName(host.Trim('[', ']')) == UriHostNameType.Unknown))
            throw new InvalidDataException("账号 API 监听地址或端口无效。");

        var sid = ServiceSid(Api);
        var url = $"url=http://{host}:{port}/";
        var existing = ProcessRunner.RunSynchronously(Path.Combine(Environment.SystemDirectory, "netsh.exe"),
            "http show urlacl " + url, Root, captureOutput: true, timeout: TimeSpan.FromSeconds(15));
        var reserved = existing.StandardOutput.Contains("(A;;GX;;;" + sid.Value + ")", StringComparison.OrdinalIgnoreCase);
        var remote = !ServerOptions.IsLoopback(address);
        if (reserved && (!remote || HasApiFirewallRule(port))) return;

        // Provision the service account and its named firewall rule together.
        // Never replace a URL reservation belonging to another application.
        var script = BuildListenerSetupScript(host, port, sid, reserved);
        ProcessRunner.EnsureSupportedWindowsPowerShell();
        var result = ProcessRunner.RunSynchronously(ProcessRunner.NativeWindowsPowerShellPath(),
            "-NoProfile -NonInteractive -Command " + Compat.QuoteCommandLineArgument(script),
            Root, elevated: true, timeout: TimeSpan.FromMinutes(1));
        if (result.ExitCode != 0)
            throw new InvalidOperationException(result.ExitCode == 2
                ? $"无法为账号 API 服务保留 {host}:{port}，请检查此地址的 HTTP.sys 授权。"
                : $"账号 API 端口 {port} 的防火墙规则配置失败，请检查管理员权限和 Windows 防火墙服务。");
    }

    private const string ApiRuleName = "MCPanel Account API";

    private static bool HasApiFirewallRule(int port)
    {
        try
        {
            dynamic policy = Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FwPolicy2", true)!);
            dynamic rule = policy.Rules.Item(ApiRuleName);
            return rule.Enabled && rule.Direction == 1 && rule.Action == 1 && rule.Protocol == 6 &&
                rule.LocalPorts == port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (Exception error) when (error is FileNotFoundException or System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static string BuildListenerSetupScript(string host, int port, SecurityIdentifier sid, bool reserved)
    {
        var script = new System.Text.StringBuilder().AppendLine("$ErrorActionPreference = 'Stop'");
        if (!reserved)
        {
            var url = $"url=http://{host}:{port}/".Replace("'", "''");
            script.AppendLine($"& (Join-Path $env:SystemRoot 'System32\\netsh.exe') http add urlacl '{url}' 'sddl=D:(A;;GX;;;{sid.Value})'");
            script.AppendLine("if ($LASTEXITCODE -ne 0) { exit 2 }");
        }
        if (!ServerOptions.IsLoopback(host))
        {
            script.AppendLine(WindowsFirewallScript.Functions);
            script.AppendLine($"Set-McPanelFirewallPort '{ApiRuleName}' 'TCP' {port}");
            script.AppendLine($"$rule = (New-Object -ComObject HNetCfg.FwPolicy2).Rules.Item('{ApiRuleName}')");
            script.AppendLine($"if (!$rule.Enabled -or $rule.Protocol -ne 6 -or $rule.LocalPorts -ne '{port}') {{ exit 3 }}");
        }
        return script.AppendLine("exit 0").ToString();
    }

    internal static bool ApiRunning => OwnsApi && ManagedWindowsServiceController.IsRunning(Api);
    internal static void StartApi()
    {
        if (!OwnsApi) throw new InvalidOperationException("账号 API 开机服务尚未注册，请修复 MCGoPanel 安装。");
        ManagedWindowsServiceController.Start(Api, Api);
    }
    internal static void StopApi()
    {
        if (OwnsApi) ManagedWindowsServiceController.Stop(Api, Api);
    }

    private sealed class PanelService : ServiceBase
    {
        private readonly bool _api;
        internal PanelService(bool api)
        {
            _api = api;
            ServiceName = api ? Api : Host;
            CanShutdown = true;
        }

        protected override void OnStart(string[] args)
        {
            Directory.SetCurrentDirectory(Root);
            if (_api)
            {
                using var manager = new AccountApiManagerService();
                manager.StartServiceListener();
                return;
            }

            RequestAdditionalTime(120000);
            // A maintenance restart must leave a deliberately stopped Tomcat alone.
            if (!args.Contains("maintenance", StringComparer.OrdinalIgnoreCase))
            {
                StartSharedTomcat();
            }
        }

        private static void StartSharedTomcat()
        {
            var root = new ComponentLocator().FindTomcatRoot();
            if (root is null || TomcatWindowsServiceManager.IsRegisteredForRoot(root) ||
                TomcatProductInstanceManager.IsSharedTomcatRunning()) return;
            var bin = Path.Combine(root, "bin");
            if (!File.Exists(Path.Combine(bin, "startup.bat"))) return;
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), @"/d /c .\startup.bat")
            {
                WorkingDirectory = bin, UseShellExecute = false, CreateNoWindow = true
            };
            start.EnvironmentVariables["CATALINA_HOME"] = root;
            start.EnvironmentVariables["CATALINA_BASE"] = root;
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Tomcat 启动失败。");
            if (!process.WaitForExit(30000) || process.ExitCode != 0)
                throw new InvalidOperationException("Tomcat 开机启动脚本未正常结束。");
        }

        protected override void OnStop()
        {
            if (_api) EmbeddedAccountApiRuntime.Stop();
        }
        protected override void OnShutdown() => OnStop();
    }
}
