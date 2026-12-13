using System.IO;
using System.Text.Json;
using ServiceController = System.ServiceProcess.ServiceController;

namespace MCPanel;

// Signal the Nginx master from its own Windows service session.
internal static class NginxReload
{
    internal const int Command = 148;
    internal sealed class SignalFailed(string message) : IOException(message);
    private sealed record Receipt(Guid Id, string Digest, string? Error);
    private static string ReceiptPath(string root) => Path.Combine(root, "logs", "mcgo-reload.json");
    private static string Digest(string root) => FileUtil.ComputeSha256(Path.Combine(root, "conf", "nginx.conf"));

    internal static void Signal(string root)
    {
        var result = ProcessRunner.RunSynchronously(Path.Combine(root, "nginx.exe"), "-s reload", root,
            captureOutput: true, timeout: TimeSpan.FromSeconds(10));
        if (result.ExitCode != 0)
            throw new SignalFailed(DescribeFailure(result.ExitCode, result.CombinedOutput));
    }

    internal static string DescribeFailure(int code, string output)
    {
        var hint = output.Contains("OpenEvent") && output.Contains("(5:")
            ? "Windows 拒绝访问 Nginx 重载事件，请确认 Nginx 由本面板的 Windows 服务启动。" : "";
        return $"{hint}nginx -s reload 退出码 {code}：{output.Trim()}";
    }

    internal static void Handle(string root)
    {
        var hash = Digest(root);
        string? failure = null;
        try { Signal(root); }
        catch (SignalFailed error) { failure = error.Message; }
        var path = ReceiptPath(root);
        WebDirectorySecurity.RejectReparseAncestors(Path.GetDirectoryName(path)!);
        AtomicFile.WriteAllText(path, JsonSerializer.Serialize(new Receipt(Guid.NewGuid(), hash, failure)));
        if (failure != null) PanelLog.Write(NginxWindowsService.GetServiceLogPath(root), failure);
    }

    internal static async Task SendAsync(string root, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!NginxWindowsServiceManager.IsRunningForRoot(root) ||
            !PanelServiceUpgradeScope.Owns(ComponentPaths.ApplicationRoot, NginxWindowsServiceManager.ServiceName) ||
            !ManagedWindowsServiceController.IsRegisteredForRoot(NginxWindowsServiceManager.ServiceName,
                NginxWindowsServiceHost.ServiceArgument, root))
        {
            await Task.Run(() => Signal(root), token);
            return;
        }
        await SendViaServiceAsync(root, token, () =>
        {
            using var controller = new ServiceController(NginxWindowsServiceManager.ServiceName);
            controller.ExecuteCommand(Command);
        });
    }

    internal static async Task SendViaServiceAsync(string root, CancellationToken token, Action dispatch)
    {
        var file = ReceiptPath(root);
        var hash = Digest(root);
        var before = File.Exists(file) ? ExpressConfiguration.ReadSnapshot(file) : null;
        try { dispatch(); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            try { await Task.Run(() => Signal(root), token); }
            catch (SignalFailed error)
            {
                throw new SignalFailed($"服务控制失败：{ex.GetBaseException().Message}。{error.Message}");
            }
            return;
        }
        // After SCM accepts the command, wait for its result even on cancellation.
        for (var i = 0; i < 120; i++)
        {
            await Task.Delay(100).ConfigureAwait(false);
            if (!File.Exists(file)) continue;
            var text = ExpressConfiguration.ReadSnapshot(file);
            if (before == text) continue;
            var result = JsonSerializer.Deserialize<Receipt>(text);
            if (result?.Digest != hash) continue;
            if (result.Error != null) throw new SignalFailed(result.Error);
            return;
        }
        throw new TimeoutException("Nginx 服务未返回重载结果，请检查服务版本和 mcpanel-service.log。");
    }

    internal static async Task RestoreAsync(Exception failure, Action restoreFiles, Func<Task> reload)
    {
        try { restoreFiles(); }
        catch (Exception ex)
        {
            throw new AggregateException($"Nginx 重载失败：{failure.Message}。恢复配置文件失败：{ex.Message}", failure, ex);
        }
        if (failure is SignalFailed)
            throw new InvalidOperationException($"Nginx 未能发送重载信号，原配置文件已恢复。{failure.Message}", failure);
        try { await reload(); }
        catch (Exception ex)
        {
            throw new AggregateException($"Nginx 重载失败：{failure.Message}。原文件已恢复，但重新载入失败：{ex.Message}", failure, ex);
        }
        throw new InvalidOperationException($"Nginx 新配置未生效，已恢复原文件并重新发送重载信号。{failure.Message}", failure);
    }
}
