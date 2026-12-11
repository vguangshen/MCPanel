using System.Diagnostics;
using System.IO;
using System.Text;
using Tomlyn;
using Tomlyn.Model;

namespace MCPanel;

public sealed partial class FrpManager
{
    internal async Task<FrpGlobalHttpsConfigPlan> ApplyGlobalHttpsProxyAsync(
        GlobalWebsiteAccessSettings settings, bool adoptExisting,
        string? previousName, string? previousDomain,
        string expectedThumbprint, Action<FrpGlobalHttpsConfigPlan> prepareCommit, CancellationToken token,
        GlobalWebsiteAccessSettings? expectedPreviousSettings = null)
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
                var plan = FrpGlobalHttpsConfigPlanner.Build(original, settings, adoptExisting, previousName, previousDomain,
                    expectedPreviousSettings);
                if (plan.RequiresAdminListener)
                    throw new InvalidOperationException("请先启用 FRPC 的 127.0.0.1 管理接口及用户名密码；此操作不会自动重启 FRP。");

                var existingModel = Toml.ToModel(original);
                // An allowlist can silently prevent a newly generated proxy
                // from running. Refuse it unless our selected proxy is included.
                if (existingModel.TryGetValue("start", out var start) && start is TomlArray allowlist &&
                    allowlist.Count > 0 && !allowlist.Any(x => x is string name && name == plan.ProxyName))
                    throw new InvalidOperationException("FRP start 白名单未包含全局 HTTPS 代理。");

                var configArgument = "-c \"" + ConfigPath + "\"";
                using var statusClient = new FrpLocalStatusClient(existingModel);
                var baseline = await statusClient.QueryAsync(token);
                if (baseline.TryGetValue(plan.ProxyName, out var selected) && selected.Source == "store")
                    throw new InvalidOperationException("目标 FRP 代理由动态 Store API 管理，不能通过 TOML 接管。");
                // Include dynamically managed proxies, not just names present
                // in the on-disk file. Preserve their actual endpoint state.
                var previouslyRunning = baseline.Values.Where(p => p.Running).ToArray();
                var unrelated = previouslyRunning.Where(p => p.Name != plan.ProxyName).ToArray();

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
                    await WaitForRunningAsync(statusClient, unrelated, plan.ProxyName, token);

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
                            await WaitForRunningAsync(statusClient, previouslyRunning, null, CancellationToken.None);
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

    // Remove only our exact managed mapping; complete the local Nginx
    // transaction while holding the FRP lock, after FRPC confirms removal.
    internal async Task RemoveGlobalHttpsProxyAsync(GlobalWebsiteBindingProfile binding,
        Func<Task> removeLocalIngress, CancellationToken token)
    {
        ThrowIfDisposed();
        await _operationLock.WaitAsync(token);
        try
        {
            using var processLock = await CrossProcessFileLock.AcquireAsync(ConfigurationLockPath, token);
            await _frpFilesLock.WaitAsync(token);
            try
            {
                if (!File.Exists(ConfigPath) && !IsRunning &&
                    !FrpWindowsServiceManager.IsRegisteredForRoot(_applicationRoot))
                {
                    // The local FRP component has already been uninstalled.
                    await removeLocalIngress();
                    return;
                }
                RequireInstalled();
                if (!IsRunning) throw new InvalidOperationException("请先启动 FRP，以确认公网 HTTPS 代理已解除。");
                var originalBytes = File.ReadAllBytes(ConfigPath);
                var original = Encoding.UTF8.GetString(originalBytes).TrimStart('\uFEFF');
                var output = FrpGlobalHttpsConfigPlanner.BuildRemoval(original, binding);
                using var status = new FrpLocalStatusClient(Toml.ToModel(original));
                var baseline = await status.QueryAsync(token);
                var name = binding.FrpProxyName!;
                if (baseline.TryGetValue(name, out var selected) && selected.Source == "store")
                    throw new InvalidOperationException("代理已由动态 Store API 管理，不能通过 TOML 解除。");
                var running = baseline.Values.Where(p => p.Running).ToArray();
                var preserve = running.Where(p => p.Name != name).ToArray();
                var configArgument = "-c \"" + ConfigPath + "\"";
                var candidate = Path.Combine(FrpWorkDirectory, "global-https-remove-" + Guid.NewGuid().ToString("N") + ".toml");
                bool written = false;
                try
                {
                    AtomicFile.WriteAllText(candidate, output, Utf8NoBom);
                    await RunHttpsCommandAsync("verify -c \"" + candidate + "\"", token);
                    if (!File.ReadAllBytes(ConfigPath).SequenceEqual(originalBytes))
                        throw new InvalidOperationException("FRP 配置已发生变化，请重新打开网站管理。");
                    AtomicFile.WriteAllText(ConfigPath, output, Utf8NoBom);
                    written = true;
                    await RunHttpsCommandAsync("reload " + configArgument, token);
                    await WaitForRunningAsync(status, preserve, null, token, absent: name);
                    await removeLocalIngress();
                }
                catch (Exception error)
                {
                    if (written)
                    {
                        try
                        {
                            AtomicFile.WriteAllBytes(ConfigPath, originalBytes);
                            await RunHttpsCommandAsync("reload " + configArgument, CancellationToken.None);
                            await WaitForRunningAsync(status, running, null, CancellationToken.None);
                        }
                        catch (Exception rollback)
                        {
                            throw new AggregateException("解除 FRP HTTPS 绑定失败，旧代理回滚未完全验证。", error, rollback);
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

    private static async Task WaitForRunningAsync(FrpLocalStatusClient client,
        IEnumerable<FrpProxyRuntimeStatus> preserve, string? target, CancellationToken token, string? absent = null)
    {
        // Bounded total budget (each status query may itself take up to 6 s):
        // callers hold the cross-process configuration locks meanwhile.
        var budget = Stopwatch.StartNew();
        for (int attempt = 0; attempt < 30 && (attempt == 0 || budget.Elapsed < TimeSpan.FromSeconds(60)); attempt++)
        {
            token.ThrowIfCancellationRequested();
            var status = await client.QueryAsync(token);
            if (FrpLocalStatusClient.Matches(status, preserve, target) &&
                (absent is null || !status.ContainsKey(absent))) return;
            await Task.Delay(TimeSpan.FromSeconds(1), token);
        }
        throw new InvalidOperationException("FRP HTTPS 或原有代理未恢复健康状态、端点发生变化或证书刷新失败。");
    }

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
