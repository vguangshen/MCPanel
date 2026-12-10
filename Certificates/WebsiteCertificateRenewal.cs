using System.IO;

namespace MCPanel;

internal static class WebsiteCertificateRenewal
{
    private static Task<FileStream> LockAsync(CancellationToken token) =>
        CrossProcessFileLock.AcquireAsync(Path.Combine(WebsiteCertificateStore.GetProtectedRoot(), "acme-operation.lock"), token);

    internal static async Task<string> ConfigureAsync(string domain, string zone, string email, string apiToken,
        bool automatic, bool staging, bool acceptTerms, bool issueNow, CancellationToken token = default)
    {
        domain = GlobalWebsiteRoutePlanner.NormalizeDomain(domain);
        zone = WebsiteAcmeProfileStore.NormalizeZone(zone, domain);
        email = WebsiteAcmeProfileStore.ValidateEmail(email);
        if (!acceptTerms) throw new InvalidOperationException("请先同意 Let's Encrypt 服务条款。");
        if (staging && automatic) throw new InvalidOperationException("测试证书不能启用自动部署。");
        using var operation = await LockAsync(token);
        var previous = WebsiteAcmeProfileStore.Load(domain, staging);
        var secret = apiToken.Trim();
        if (previous?.PendingRecordId is not null && (secret.Length > 0 || zone != previous.Zone))
            throw new InvalidOperationException("原 DNS 验证记录尚待清理，请保留原 Token 和区域再次运行检查。");
        if (secret.Length == 0 && previous is null)
            throw new InvalidOperationException("请输入 Cloudflare API Token。");
        var profile = new WebsiteAcmeProfile(domain, zone, email,
            secret.Length > 0 ? WebsiteAcmeProfileStore.Protect(secret) : previous!.ProtectedToken,
            automatic, staging, previous?.ProtectedAccountKey ?? "", previous?.CertificatePath ?? "",
            previous?.PrivateKeyPath ?? "", previous?.LastAttemptUtc, previous?.LastStatus ?? "尚未签发",
            previous?.PendingZoneId, previous?.PendingRecordId);
        // Enrolling a working global certificate does not require immediately
        // replacing it with a newly issued certificate.
        if (!staging && WebsiteAcmeIssuance.CurrentCertificate(profile) is null)
        {
            var active = GetActiveCertificate(domain);
            if (active is not null && active.IsValidAt(DateTime.UtcNow))
                profile = profile with { CertificatePath = active.CertificatePath,
                    PrivateKeyPath = active.PrivateKeyPath, LastStatus = "已接管现有证书的续期计划" };
        }
        WebsiteAcmeProfileStore.Save(profile);
        if (automatic) WebsiteCertificateWindowsServiceManager.EnsureStarted();
        if (!issueNow) return automatic ? "已保存续期计划，Windows 服务已启动。" : "已保存账户配置，自动续期已关闭。";
        return await ProcessAsync(profile, manual: true, token);
    }

    internal static async Task CheckAllAsync(CancellationToken token)
    {
        using var operation = await LockAsync(token);
        foreach (var profile in WebsiteAcmeProfileStore.List())
        {
            token.ThrowIfCancellationRequested();
            if (!profile.AutoRenew || profile.Staging) continue;
            try { await ProcessAsync(profile, manual: false, token); }
            catch (OperationCanceledException) { throw; }
            catch (Exception)
            {
                // The issuance method records a sanitized stage. Deployment
                // errors must not expose private-key paths or FRP credentials.
                PanelLog.Write(Path.Combine(ComponentPaths.LogsRoot, "certificate-service.log"),
                    "Certificate renewal check failed for " + profile.Domain + "; retry scheduled.");
            }
        }
    }

    private static async Task<string> ProcessAsync(WebsiteAcmeProfile profile, bool manual, CancellationToken token)
    {
        // Retry outstanding DNS cleanup on every check, even when the newly
        // issued certificate is not yet due. Never create a second TXT lease
        // while the previous record still needs cleanup.
        if (profile.PendingZoneId is not null && profile.PendingRecordId is not null)
        {
            using var cloudflare = new CloudflareDnsChallengeClient(WebsiteAcmeProfileStore.Unprotect(profile.ProtectedToken));
            try
            {
                await cloudflare.DeleteAsync(new CloudflareChallengeLease(profile.PendingZoneId, profile.PendingRecordId), token);
                WebsiteAcmeProfileStore.Save(profile = profile with { PendingZoneId = null, PendingRecordId = null });
            }
            catch (Exception e) when (!(e is OperationCanceledException))
            {
                WebsiteAcmeProfileStore.Save(profile with { LastStatus = "上次 DNS 验证记录清理待重试，保留现有证书" });
                throw new InvalidOperationException("上次 DNS 验证记录尚未清理，已暂停新证书申请。");
            }
        }
        var current = WebsiteAcmeIssuance.CurrentCertificate(profile);
        var active = profile.Staging ? null : GetActiveCertificate(profile.Domain);
        // A manually installed newer certificate is authoritative; avoid
        // rolling a newer working website back to a stale ACME certificate.
        if (active is not null && active.IsValidAt(DateTime.UtcNow) &&
            (current is null || (active.NotAfterUtc >= current.NotAfterUtc &&
                !SameCertificate(active, current))))
        {
            current = active;
            WebsiteAcmeProfileStore.Save(profile = profile with
            { CertificatePath = active.CertificatePath, PrivateKeyPath = active.PrivateKeyPath });
        }
        if (current is null || WebsiteAcmeIssuance.IsDue(current, DateTime.UtcNow))
        {
            if (!WebsiteAcmeIssuance.RetryAllowed(profile, DateTime.UtcNow))
                return "签发请求尚处于六小时重试间隔，保留当前证书。";
            current = await WebsiteAcmeIssuance.IssueAsync(profile, token);
            profile = WebsiteAcmeProfileStore.Load(profile.Domain, profile.Staging)!;
        }
        else if (manual && !profile.AutoRenew)
            return "已有有效证书，尚未进入续期窗口，无需重复申请。";

        if (profile.Staging) return profile.LastStatus;
        if (profile.AutoRenew)
        {
            try
            {
                var runtime = new EnvironmentRuntimeService();
                var options = runtime.GetNginxOptions();
                var binding = options.GlobalWebsiteBinding;
                if (binding is not null && binding.Settings.Domain == profile.Domain)
                {
                    // Issuance may take minutes. The interactive user can
                    // replace a certificate while DNS validation is pending.
                    // Re-read the active certificate from the very same
                    // configuration snapshot used for the optimistic revision.
                    var latest = InspectActive(binding.Settings);
                    if (latest is not null && ShouldRetainActive(active, latest, current, DateTime.UtcNow))
                    {
                        WebsiteAcmeProfileStore.Save(profile with
                        {
                            CertificatePath = latest.CertificatePath, PrivateKeyPath = latest.PrivateKeyPath,
                            LastStatus = SameCertificate(latest, current) ? "证书已绑定且有效" :
                                "续期期间发现手动更新或更晚到期的证书，保留当前 HTTPS 绑定"
                        });
                        return "保留当前有效 HTTPS 证书，到期：" + latest.NotAfterUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
                    }
                    // Use immutable, validated certificate versions and the
                    // existing transactional Nginx/FRP reload. Unrelated FRP
                    // proxies are preserved and checked after reload.
                    using var frp = new FrpManager();
                    var settings = binding.Settings with
                    { CertificatePath = current.CertificatePath, PrivateKeyPath = current.PrivateKeyPath };
                    await runtime.ApplyGlobalWebsiteAsync(settings, binding.ExcludedProductIds, frp,
                        false, NginxConfigurationCoordinator.Revision(options), token, renewal: true);
                    WebsiteAcmeProfileStore.Save(profile with { LastStatus = "续期证书已验证并应用到全局 HTTPS 入口" });
                    return "续期证书已验证并应用到全局 HTTPS 入口。";
                }
            }
            catch (Exception e)
            {
                WebsiteAcmeProfileStore.Save(profile with { LastStatus = "新证书已保存，绑定更新失败；保留原配置并等待重试" });
                if (e is OperationCanceledException) throw;
                throw new InvalidOperationException("新证书已保存，HTTPS 绑定更新失败，原配置已尝试恢复。");
            }
        }
        return "证书有效，到期：" + current.NotAfterUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm") +
            "；未绑定的证书可在全局域名绑定中选择。";
    }

    private static WebsiteCertificateInfo? GetActiveCertificate(string domain)
    {
        var settings = new EnvironmentRuntimeService().GetNginxOptions().GlobalWebsiteBinding?.Settings;
        if (settings is null || settings.Domain != domain) return null;
        return InspectActive(settings);
    }

    private static WebsiteCertificateInfo? InspectActive(GlobalWebsiteAccessSettings settings)
    {
        try { return WebsiteCertificateStore.Inspect(settings.CertificatePath, settings.PrivateKeyPath, settings.Domain, requireCurrent: false); }
        catch { return null; }
    }

    private static bool SameCertificate(WebsiteCertificateInfo a, WebsiteCertificateInfo b) =>
        string.Equals(a.Thumbprint, b.Thumbprint, StringComparison.OrdinalIgnoreCase);

    internal static bool ShouldRetainActive(WebsiteCertificateInfo? before, WebsiteCertificateInfo latest,
        WebsiteCertificateInfo issued, DateTime now)
    {
        if (!latest.IsValidAt(now)) return false;
        // Respect an operator's certificate change even if its lifetime is
        // shorter. The next cycle can renew that chosen certificate normally.
        return SameCertificate(latest, issued) || latest.NotAfterUtc >= issued.NotAfterUtc ||
            before is null || !SameCertificate(before, latest);
    }
}
