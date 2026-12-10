using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Tomlyn;
using Tomlyn.Model;

namespace MCPanel;

public sealed partial class FrpManager
{
    internal async Task<FrpGlobalHttpsConfigPlan> ApplyGlobalHttpsProxyAsync(
        GlobalWebsiteAccessSettings settings, bool adoptExisting,
        string? previousName, string? previousDomain,
        string expectedThumbprint, Action<FrpGlobalHttpsConfigPlan> prepareCommit, CancellationToken token)
    {
        ThrowIfDisposed();
        await _operationLock.WaitAsync(token);
        try
        {
            using var processLock = await CrossProcessFileLock.AcquireAsync(ConfigurationLockPath, token);
            await _frpFilesLock.WaitAsync(token);
            try
            {
                RequireInstalled();
                if (!IsRunning) throw new InvalidOperationException("请先启动 FRP 客户端。");
                var versionOutput = (await RunHttpsCommandAsync("--version", token)).Trim().TrimStart('v');
                if (!Version.TryParse(versionOutput, out var version) || version < new Version(0, 72, 0))
                    throw new InvalidOperationException("全局 HTTPS 需要 FRPC v0.72.0 或以上版本。");

                var originalBytes = File.ReadAllBytes(ConfigPath);
                var original = Encoding.UTF8.GetString(originalBytes).TrimStart('\uFEFF');
                var plan = FrpGlobalHttpsConfigPlanner.Build(original, settings, adoptExisting, previousName, previousDomain);
                if (plan.RequiresAdminListener)
                    throw new InvalidOperationException("请先启用 FRPC 的 127.0.0.1 管理接口及用户名密码；此操作不会自动重启 FRP。");

                var existingModel = Toml.ToModel(original);
                // An allowlist can silently prevent a newly generated proxy
                // from running. Refuse it unless our selected proxy is included.
                if (existingModel.TryGetValue("start", out var start) && start is TomlArray allowlist &&
                    allowlist.Count > 0 && !allowlist.Any(x => x is string name && name == plan.ProxyName))
                    throw new InvalidOperationException("FRP start 白名单未包含全局 HTTPS 代理。");

                var previousNames = existingModel.TryGetValue("proxies", out var value) && value is TomlTableArray proxies
                    ? proxies.Select(p => p.TryGetValue("name", out var name) ? name as string : null)
                        .Where(n => !string.IsNullOrEmpty(n)).Cast<string>().ToArray()
                    : Array.Empty<string>();
                var configArgument = "-c \"" + ConfigPath + "\"";
                var baseline = await RunHttpsCommandAsync("status " + configArgument, token);
                var previouslyRunning = previousNames.Where(name => ReportsRunning(baseline, name)).ToArray();

                // Verify the exact candidate before touching the active config.
                var candidate = Path.Combine(FrpWorkDirectory, "global-https-" + Guid.NewGuid().ToString("N") + ".toml");
                bool written = false;
                try
                {
                    AtomicFile.WriteAllText(candidate, plan.Toml, Utf8NoBom);
                    await RunHttpsCommandAsync("verify -c \"" + candidate + "\"", token);
                    if (!File.ReadAllBytes(ConfigPath).SequenceEqual(originalBytes))
                        throw new InvalidOperationException("FRP 配置已发生变化，请重新预览。");
                    prepareCommit(plan);
                    AtomicFile.WriteAllText(ConfigPath, plan.Toml, Utf8NoBom);
                    written = true;
                    await RunHttpsCommandAsync("reload " + configArgument, token);
                    await WaitForRunningAsync(previouslyRunning.Concat(new[] { plan.ProxyName }), configArgument, token);

                    // DNS must resolve to the FRPS HTTPS entrance for this mode.
                    // A CDN that terminates TLS with its own certificate does
                    // not satisfy direct-origin verification and is not silently accepted.
                    await GlobalWebsiteTlsProbe.VerifyAsync(settings.Domain, settings.HttpsPort,
                        settings.Domain, expectedThumbprint, token);
                    return plan;
                }
                catch (Exception error)
                {
                    if (written)
                    {
                        try
                        {
                            AtomicFile.WriteAllBytes(ConfigPath, originalBytes);
                            await RunHttpsCommandAsync("reload " + configArgument, CancellationToken.None);
                            await WaitForRunningAsync(previouslyRunning, configArgument, CancellationToken.None);
                        }
                        catch (Exception rollback)
                        {
                            throw new AggregateException("FRP HTTPS 应用失败，旧配置回滚未完全验证。", error, rollback);
                        }
                    }
                    throw;
                }
                finally { try { File.Delete(candidate); } catch { } }
            }
            finally { _frpFilesLock.Release(); }
        }
        finally { _operationLock.Release(); }
    }

    private async Task WaitForRunningAsync(IEnumerable<string> names, string configArgument, CancellationToken token)
    {
        var required = names.Distinct(StringComparer.Ordinal).ToArray();
        if (required.Length == 0) return;
        for (int attempt = 0; attempt < 12; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var status = await RunHttpsCommandAsync("status " + configArgument, token);
            if (required.All(name => ReportsRunning(status, name))) return;
            await Task.Delay(TimeSpan.FromSeconds(1), token);
        }
        throw new InvalidOperationException("FRP HTTPS 或原有代理尚未恢复运行。");
    }

    internal static bool ReportsRunning(string status, string name) =>
        Regex.IsMatch(status, @"(?m)^[ \t]*" + Regex.Escape(name) + @"[ \t]+running(?:[ \t]|\r?$)",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private async Task<string> RunHttpsCommandAsync(string arguments, CancellationToken token)
    {
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = FrpcPath, Arguments = arguments, WorkingDirectory = FrpWorkDirectory,
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        }) ?? throw new InvalidOperationException("无法启动 FRPC 验证命令。");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        try { await ProcessLifecycle.WaitForExitAsync(process, token, TimeSpan.FromSeconds(30)); }
        catch { try { if (!process.HasExited) process.Kill(); } catch { } throw; }
        await error;
        var result = await output;
        // The FRP config may contain credentials. Do not expose command
        // output/errors in logs or the UI.
        if (process.ExitCode != 0) throw new InvalidOperationException("FRPC 验证、状态查询或热重载命令失败，请检查 FRP 本地日志。");
        return result;
    }
}
