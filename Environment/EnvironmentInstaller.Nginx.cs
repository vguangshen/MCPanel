using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;

namespace MCPanel;

public sealed partial class EnvironmentInstaller
{
    internal Task ChangeNginxAsync(string action, Action<InstallProgress> progress) =>
        NginxConfigurationCoordinator.RunAsync(async () =>
        {
            var exe = new ComponentLocator().FindNginxExecutable() ?? throw new FileNotFoundException("未找到 Nginx。");
            var root = Path.GetDirectoryName(exe)!;
            if (!NginxWindowsServiceManager.IsRegisteredForRoot(root))
                throw new InvalidOperationException("仅支持升级本面板托管的 Nginx 服务。");
            if (action != NginxUpgrade.ActionFor(exe, NginxUpgrade.ReadVersion(exe)))
                throw new InvalidOperationException("Nginx 版本或备份已变化，请刷新环境状态。");

            var rollback = action == NginxUpgrade.Rollback;
            var candidate = Path.Combine(root, "mcgo-" + Guid.NewGuid().ToString("N") + ".exe");
            try
            {
                if (rollback)
                {
                    File.Copy(NginxUpgrade.Previous(exe), candidate);
                    if (!Version.TryParse(NginxUpgrade.ReadVersion(candidate), out var old) || old >= new Version(NginxUpgrade.Target))
                        throw new InvalidDataException("无法确认备份的旧版本。");
                }
                else
                {
                    var archive = await DownloadAbsoluteFileAsync(EnvironmentDownloadSettings.Load().NginxPackageUrl,
                        GetPackageDirectory(), EnvironmentComponentCatalog.NginxPackageFileName, progress, 0, 65, CancellationToken.None);
                    NginxUpgrade.Stage(archive, candidate);
                }
                progress(InstallingProgress(75, "正在校验现有配置、备份并切换 Nginx 版本..."));
                var running = NginxWindowsServiceManager.IsRunningForRoot(root);
                if (!running && NginxRuntimeManager.IsRunningUnderRoot(root))
                    throw new InvalidOperationException("发现独立运行的 Nginx 进程，请先停止该进程。");
                await NginxUpgrade.SwitchAsync(exe, candidate, rollback,
                    path => RunProcessWithOutputAsync(path, "-t", root, CancellationToken.None),
                    running, NginxWindowsServiceManager.Stop, async () =>
                    {
                        NginxWindowsServiceManager.Start();
                        for (var i = 0; i < 20; i++)
                        {
                            await Task.Delay(500);
                            if (NginxWindowsServiceManager.IsRunningForRoot(root) &&
                                NginxRuntimeManager.IsRunningUnderRoot(root) &&
                                NginxRuntimeManager.AreConfiguredPortsListening(root, out _, out _)) return;
                        }
                        throw new InvalidOperationException("Nginx 服务、进程或监听端口检查失败。" + NginxRuntimeManager.ReadRecentErrorLog(root));
                    });
            }
            finally { PathUtil.TryDeleteFile(candidate); }
        });

    private Task InstallNginxAsync(EnvironmentDownloadSettings downloads, Action<InstallProgress> progress, CancellationToken cancellationToken)
        => NginxConfigurationCoordinator.RunAsync(() => InstallNginxCoreAsync(downloads, progress, cancellationToken), cancellationToken);

    private async Task InstallNginxCoreAsync(EnvironmentDownloadSettings downloads, Action<InstallProgress> progress, CancellationToken cancellationToken)
    {
        var root = ComponentPaths.SelectNginxInstallRoot();
        Directory.CreateDirectory(root);

        var locator = new ComponentLocator();
        var nginxExe = locator.FindNginxExecutable(root);
        if (nginxExe is null)
        {
            var archive = await DownloadAbsoluteFileAsync(downloads.NginxPackageUrl, GetPackageDirectory(), EnvironmentComponentCatalog.NginxPackageFileName, progress, 0, 65, cancellationToken);
            progress(InstallingProgress(70, "正在解压已校验的 Nginx 官方包...", 8));
            using var archiveLock = File.OpenRead(archive);
            NginxUpgrade.VerifyArchive(archive);
            await ExtractZipAsync(archive, root, cancellationToken);
            var nginxRoot = FindDirectory(root, NginxRuntimeManager.VersionDirectoryName) ?? Path.Combine(root, NginxRuntimeManager.VersionDirectoryName);
            nginxExe = Path.Combine(nginxRoot, "nginx.exe");
        }
        else
        {
            progress(InstallingProgress(70, "已找到现有 Nginx，正在检查并修复配置...", 0));
        }
        if (!File.Exists(nginxExe))
        {
            nginxExe = Directory.GetFiles(root, "nginx.exe", SearchOption.AllDirectories).FirstOrDefault() ?? nginxExe;
        }

        if (!File.Exists(nginxExe))
        {
            throw new FileNotFoundException("Nginx 解压完成，但未找到 nginx.exe。", nginxExe);
        }

        var nginxWorkDirectory = Path.GetDirectoryName(nginxExe)!;
        progress(InstallingProgress(76, "正在停止旧 Nginx 进程，准备注册 Windows 服务...", 20));
        if (NginxWindowsServiceManager.IsInstalled())
        {
            if (!NginxWindowsServiceManager.IsRegisteredForRoot(nginxWorkDirectory))
            {
                throw new InvalidOperationException(
                    $"Windows 服务 {NginxWindowsServiceManager.ServiceName} 已存在，但未指向当前 Nginx 目录，已停止安装以保护现有服务。");
            }

            NginxWindowsServiceManager.Stop();
        }

        NginxRuntimeManager.KillProcessesUnderRoot(nginxWorkDirectory);
        progress(InstallingProgress(82, "正在生成 Nginx 监听配置...", 32));

        progress(InstallingProgress(88, "正在校验 Nginx 配置和端口...", 48));
        var listenPort = await NginxConfigurator.ConfigureAndTestAsync(
            nginxWorkDirectory,
            token => RunProcessWithOutputAsync(nginxExe, "-t", nginxWorkDirectory, token),
            NginxSavedRulesPolicy.Install,
            cancellationToken);

        var serviceExecutable = Process.GetCurrentProcess().MainModule?.FileName;
        if (string.IsNullOrWhiteSpace(serviceExecutable) || !File.Exists(serviceExecutable))
        {
            throw new InvalidOperationException("无法定位 MCGoPanel 主程序，不能注册 Nginx Windows 服务。");
        }

        progress(InstallingProgress(92, "正在注册 Nginx Windows 服务...", 64));
        NginxWindowsServiceManager.EnsureRegistered(serviceExecutable!, nginxWorkDirectory);
        progress(InstallingProgress(95, $"正在启动 Nginx Windows 服务，监听端口 {listenPort}...", 78));
        NginxWindowsServiceManager.Start();
        await Task.Delay(1000, cancellationToken);
        if (!NginxConfigurator.IsProcessOrServiceRunning(nginxWorkDirectory))
        {
            var log = NginxRuntimeManager.ReadRecentErrorLog(nginxWorkDirectory);
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(log)
                ? "Nginx 启动失败，未检测到运行中的 nginx.exe。"
                : $"Nginx 启动失败。最近日志：{log}");
        }

        progress(InstallingProgress(97, "正在同步已安装产品的 Nginx 反向代理规则...", 90));
        var proxySyncSucceeded = await NginxProductProxyService.TrySyncAsync(cancellationToken);
        progress(InstallingProgress(100, proxySyncSucceeded
            ? $"Nginx 已注册为 Windows 服务并安装到 {Path.GetDirectoryName(nginxExe)}，监听端口 {listenPort}。"
            : $"Nginx 已注册为 Windows 服务并安装到 {Path.GetDirectoryName(nginxExe)}，监听端口 {listenPort}；产品反向代理规则同步失败，请查看日志后重试。"));
    }
}
