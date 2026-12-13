using System.IO;

namespace MCPanel;

public sealed partial class EnvironmentRuntimeService
{
    /// <summary>
    /// Explicit, opt-in deployment. No automatic full restart is allowed:
    /// preserve existing business routes and restore the prior files on failure.
    /// </summary>
    internal Task<string> ApplyGlobalWebsiteAsync(GlobalWebsiteAccessSettings requested, string[] excluded,
        FrpManager frpManager, bool adoptExisting, string expectedRevision,
        CancellationToken token = default, bool renewal = false) => NginxConfigurationCoordinator.RunAsync(async () =>
    {
        var current = NginxRuntimeManager.NormalizeOptions(GetNginxOptions());
        NginxConfigurationCoordinator.EnsureUnchanged(expectedRevision, current);
        var previous = current.GlobalWebsiteBinding;
        if (renewal && (previous is null ||
            previous.Settings.Domain != GlobalWebsiteRoutePlanner.NormalizeDomain(requested.Domain)))
            throw new InvalidOperationException("续期期间全局域名已被修改或解除，请保留新证书供手动绑定。");
        if (previous is not null && previous.Settings.Mode != requested.Mode)
            throw new InvalidOperationException("请先解除现有全局绑定，再切换接入方式。当前版本不自动移除另一种入口。");

        var routes = NginxProductProxyService.LoadProductRoutes().ToArray();
        var preview = GlobalWebsiteRoutePlanner.Build(requested, current.Rules, routes, excluded, automatic: renewal);
        if (!renewal && preview.PublishedRoutes.Count == 0)
            throw new InvalidOperationException("没有可发布的教学产品。");

        // Validate and copy to an ACL-protected location; never deploy directly
        // from a user's editable certificate file or DPAPI-specific directory.
        var cert = WebsiteCertificateStore.Import(preview.Settings.CertificatePath,
            preview.Settings.PrivateKeyPath, preview.Settings.Domain);
        var trustWarning = WebsiteCertificateStore.VerifyPublicTrust(cert);
        var settings = preview.Settings with
        {
            CertificatePath = cert.CertificatePath,
            PrivateKeyPath = cert.PrivateKeyPath
        };
        var plan = GlobalWebsiteRoutePlanner.Build(settings, current.Rules, routes, excluded, automatic: renewal);
        var candidate = NginxRuntimeManager.NormalizeOptions(new NginxRuntimeOptions
        {
            ListenPort = current.ListenPort,
            ProxyEnabled = current.ProxyEnabled,
            ProxyTarget = current.ProxyTarget,
            Rules = plan.Rules.ToList(),
            GlobalWebsiteBinding = new GlobalWebsiteBindingProfile(plan.Settings, excluded)
        });
        NginxRuntimeManager.ValidateOptions(candidate);

        var nginxExe = RequireNginxExe();
        var nginxRoot = Path.GetDirectoryName(nginxExe)!;
        if (!IsNginxOperational(nginxRoot))
            throw new InvalidOperationException("请先启动 Nginx，再执行全局 HTTPS 绑定。");

        var currentPorts = NginxRuntimeManager.ReadConfiguredListenPorts(nginxRoot).ToHashSet();
        foreach (var port in NginxRuntimeManager.GetEffectiveListenPorts(candidate))
        {
            if (!currentPorts.Contains(port) && !SystemProbe.IsPortAvailable(port))
                throw new InvalidOperationException($"全局 HTTPS 所需端口 {port} 已被其他服务占用。");
        }

        var transaction = CaptureNginxTransaction(nginxRoot);
        bool changed = false;
        try
        {
            changed = true;
            NginxRuntimeManager.CleanConfigFiles(nginxRoot);
            var probe = NginxRuntimeManager.WriteManagedConfig(nginxRoot, candidate);
            await RunFileAsync(nginxExe, "-t", nginxRoot, false, token);
            await NginxReload.SendAsync(nginxRoot, token);

            await VerifyListenersAsync(nginxRoot, candidate, probe, token);
            if (settings.Mode == GlobalWebsiteIngressMode.FrpHttpsToHttp)
            {
                // Save Nginx state before entering FRP's transaction. If FRP
                // fails, restore both the previous config and persisted state.
                await frpManager.ApplyGlobalHttpsProxyAsync(settings, adoptExisting,
                    previous?.FrpProxyName, previous?.Settings.Domain, cert.Thumbprint, frpPlan =>
                    {
                        candidate.GlobalWebsiteBinding = candidate.GlobalWebsiteBinding! with { FrpProxyName = frpPlan.ProxyName };
                        NginxRuntimeManager.SaveOptions(candidate);
                    }, token, previous?.Settings);
                return $"已验证 FRP HTTPS 入口，绑定 {plan.PublishedRoutes.Count} 个产品。{trustWarning}";
            }

            await GlobalWebsiteTlsProbe.VerifyAsync("127.0.0.1", settings.HttpsPort, settings.Domain, cert.Thumbprint, token);
            NginxRuntimeManager.SaveOptions(candidate);
            return $"已验证本机 HTTPS 入口，绑定 {plan.PublishedRoutes.Count} 个产品。公网 DNS、路由器和防火墙仍需从外网确认。{trustWarning}";
        }
        catch (Exception error)
        {
            if (changed)
            {
                try
                {
                    transaction.Rollback();
                    await RunFileAsync(nginxExe, "-t", nginxRoot, false, CancellationToken.None);
                    if (error is not NginxReload.SignalFailed) await NginxReload.SendAsync(nginxRoot, CancellationToken.None);
                }
                catch (Exception rollback)
                {
                    throw new AggregateException("全局 HTTPS 应用失败，Nginx 回滚未完全验证。", error, rollback);
                }
            }
            throw;
        }
    }, token);

    internal Task<string> RemoveGlobalWebsiteAsync(FrpManager frpManager, string expectedRevision,
        CancellationToken token = default) => NginxConfigurationCoordinator.RunAsync(async () =>
    {
        var current = NginxRuntimeManager.NormalizeOptions(GetNginxOptions());
        NginxConfigurationCoordinator.EnsureUnchanged(expectedRevision, current);
        var binding = current.GlobalWebsiteBinding;
        if (binding is null) return "当前没有全局域名绑定。";
        var candidate = GlobalWebsiteRoutePlanner.WithoutBinding(current);
        NginxRuntimeManager.ValidateOptions(candidate);

        async Task RemoveLocalAsync()
        {
            var nginxExe = new ComponentLocator().FindNginxExecutable();
            if (nginxExe is null)
            {
                // Nginx has been uninstalled; only remove our persisted state.
                NginxRuntimeManager.SaveOptions(candidate);
                return;
            }
            var nginxRoot = Path.GetDirectoryName(nginxExe)!;
            var running = IsNginxOperational(nginxRoot);
            var transaction = CaptureNginxTransaction(nginxRoot);
            try
            {
                NginxRuntimeManager.CleanConfigFiles(nginxRoot);
                var probe = NginxRuntimeManager.WriteManagedConfig(nginxRoot, candidate);
                await RunFileAsync(nginxExe, "-t", nginxRoot, false, token);
                if (running)
                {
                    await NginxReload.SendAsync(nginxRoot, token);
                    await VerifyListenersAsync(nginxRoot, candidate, probe, token);
                }
                NginxRuntimeManager.SaveOptions(candidate);
            }
            catch (Exception error)
            {
                try
                {
                    transaction.Rollback();
                    await RunFileAsync(nginxExe, "-t", nginxRoot, false, CancellationToken.None);
                    if (running && error is not NginxReload.SignalFailed) await NginxReload.SendAsync(nginxRoot, CancellationToken.None);
                }
                catch (Exception rollback)
                {
                    throw new AggregateException("解除全局域名失败，Nginx 回滚未完全验证。", error, rollback);
                }
                throw;
            }
        }

        // Never release the private listener before removing its FRP proxy.
        if (binding.Settings.Mode == GlobalWebsiteIngressMode.FrpHttpsToHttp)
            await frpManager.RemoveGlobalHttpsProxyAsync(binding, RemoveLocalAsync, token);
        else await RemoveLocalAsync();
        return "已解除全局域名绑定。证书库、独立域名和原有访问配置已保留；可重新选择接入方式。";
    }, token);
}
