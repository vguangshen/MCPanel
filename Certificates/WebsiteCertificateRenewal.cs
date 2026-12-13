using System.IO;

namespace MCPanel;

internal static class WebsiteCertificateRenewal
{
    private static Task<FileStream> LockAsync(CancellationToken token) =>
        CrossProcessFileLock.AcquireAsync(Path.Combine(WebsiteCertificateStore.GetProtectedRoot(), "acme-operation.lock"), token);

    internal static async Task<string> ConfigureAsync(string domain, string zone, string email, string apiToken,
        bool automatic, bool staging, bool acceptTerms, bool issueNow, CancellationToken token = default,
        WebsiteCertificateInfo? imported = null)
    {
        domain = GlobalWebsiteRoutePlanner.NormalizeDomain(domain);
        zone = WebsiteAcmeProfileStore.NormalizeZone(zone, domain);
        email = WebsiteAcmeProfileStore.ValidateEmail(email);
        if (!acceptTerms) throw new InvalidOperationException("请先同意 Let's Encrypt 服务条款。");
        if (staging && automatic) throw new InvalidOperationException("测试证书不能启用自动部署。");
        using var operation = await LockAsync(token);
        var previous = WebsiteAcmeProfileStore.Load(domain, staging);
        var secret = apiToken.Trim();
        if (secret.Length == 0 && previous is null)
            throw new InvalidOperationException("请输入 Cloudflare API Token。");
        var profile = new WebsiteAcmeProfile(domain, zone, email,
            secret.Length > 0 ? WebsiteAcmeProfileStore.Protect(secret) : previous!.ProtectedToken,
            automatic, staging, previous?.ProtectedAccountKey ?? "", previous?.CertificatePath ?? "",
            previous?.PrivateKeyPath ?? "", previous?.LastAttemptUtc, previous?.LastStatus ?? "尚未签发",
            previous?.PendingZoneId, previous?.PendingRecordId);
        var cleanupWarning = "";
        if (profile.PendingZoneId is not null && profile.PendingRecordId is not null &&
            (secret.Length > 0 || zone != previous!.Zone))
        {
            // The old token may have been revoked, which would otherwise make
            // the outstanding lease impossible to clear. An operator-supplied
            // credential or zone change gets one exact cleanup attempt; if it
            // fails, the lease is released with a precise manual-cleanup note
            // instead of blocking every future renewal.
            (profile, cleanupWarning) = await ReleasePendingLeaseAsync(profile, token);
        }
        // Enrolling a working global certificate does not require immediately
        // replacing it with a newly issued certificate.
        if (!staging && WebsiteAcmeIssuance.CurrentCertificate(profile) is null)
        {
            var active = GetActiveCertificate(domain);
            if (automatic && (active == null || !active.IsValidAt(DateTime.UtcNow)) && imported?.Covers(domain) == true)
                active = WebsiteCertificateStore.Inspect(imported.CertificatePath, imported.PrivateKeyPath, domain, requireCurrent: true);
            if (active is not null && active.IsValidAt(DateTime.UtcNow))
                profile = profile with { CertificatePath = active.CertificatePath,
                    PrivateKeyPath = active.PrivateKeyPath, LastStatus = automatic ? "已接管现有证书的续期计划" : "已关联现有证书，未启用自动续期" };
        }
        WebsiteAcmeProfileStore.Save(profile);
        if (automatic) WebsiteCertificateWindowsServiceManager.EnsureStarted();
        if (!issueNow)
            return (automatic ? "已保存续期计划，Windows 服务已启动。" : "已保存账户配置，自动续期已关闭。") + cleanupWarning;
        return await ProcessAsync(profile, manual: true, token) + cleanupWarning;
    }

    private static async Task<(WebsiteAcmeProfile Profile, string Warning)> ReleasePendingLeaseAsync(
        WebsiteAcmeProfile profile, CancellationToken token)
    {
        var lease = new CloudflareChallengeLease(profile.PendingZoneId!, profile.PendingRecordId!);
        try
        {
            using var cloudflare = new CloudflareDnsChallengeClient(WebsiteAcmeProfileStore.Unprotect(profile.ProtectedToken));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(40));
            await cloudflare.DeleteAsync(lease, timeout.Token);
            return (profile with { PendingZoneId = null, PendingRecordId = null }, "");
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            return (profile with { PendingZoneId = null, PendingRecordId = null },
                $" 注意：上次遗留的 DNS 验证记录无法用当前凭据删除，请在 Cloudflare 手动删除 _acme-challenge.{profile.Domain} 的 TXT 记录（记录 ID {lease.RecordId}）。");
        }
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
                WebsiteAcmeProfileStore.Save(profile with
                    { LastStatus = "上次 DNS 验证记录清理待重试，保留现有证书；如 Token 已失效，请在 SSL 证书管理中重新输入 Token" });
                throw new InvalidOperationException("上次 DNS 验证记录尚未清理，已暂停新证书申请。");
            }
        }
        var current = WebsiteAcmeIssuance.CurrentCertificate(profile);
        var active = profile.Staging ? null : GetActiveCertificate(profile.Domain);
        var selected = SelectCurrent(active, current, DateTime.UtcNow);
        if (selected is not null && (current is null || !SameCertificate(selected, current)))
        {
            current = selected;
            WebsiteAcmeProfileStore.Save(profile = profile with
            { CertificatePath = selected.CertificatePath, PrivateKeyPath = selected.PrivateKeyPath });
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
            var deploying = false;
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
                    // A failing entrance (FRPS/DNS outage) must not trigger a
                    // full Nginx/FRP reload and rollback every hour while
                    // holding the shared configuration locks.
                    if (!manual && !DeployRetryAllowed(profile, latest, DateTime.UtcNow))
                        return "HTTPS 绑定更新处于失败退避间隔，保留当前证书。";
                    // Use immutable, validated certificate versions and the
                    // existing transactional Nginx/FRP reload. Unrelated FRP
                    // proxies are preserved and checked after reload.
                    deploying = true;
                    using var frp = new FrpManager();
                    var settings = binding.Settings with
                    { CertificatePath = current.CertificatePath, PrivateKeyPath = current.PrivateKeyPath };
                    await runtime.ApplyGlobalWebsiteAsync(settings, binding.ExcludedProductIds, frp,
                        false, NginxConfigurationCoordinator.Revision(options), token, renewal: true);
                    WebsiteAcmeProfileStore.Save(profile with
                    {
                        LastStatus = "续期证书已验证并应用到全局 HTTPS 入口",
                        DeployFailures = 0, LastDeployAttemptUtc = DateTime.UtcNow
                    });
                    return "续期证书已验证并应用到全局 HTTPS 入口。";
                }
            }
            catch (Exception e)
            {
                // A service stop (cancellation) is not a deployment failure.
                WebsiteAcmeProfileStore.Save(deploying && !(e is OperationCanceledException)
                    ? profile with
                    {
                        LastStatus = "新证书已保存，绑定更新失败；保留原配置并等待重试",
                        DeployFailures = Math.Min(profile.DeployFailures + 1, 16), LastDeployAttemptUtc = DateTime.UtcNow
                    }
                    : profile with { LastStatus = "新证书已保存，绑定更新失败；保留原配置并等待重试" });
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

    /// <summary>
    /// Chooses the certificate the renewal cycle is responsible for. The
    /// certificate actually bound to the global entrance is the operator's
    /// choice while it is valid and outside its renewal window, even when the
    /// ACME profile holds a certificate that expires later. A newer profile
    /// certificate is kept only when the bound one needs renewal (for example
    /// a previous deployment failed), so a retry redeploys instead of
    /// ordering yet another certificate.
    /// </summary>
    internal static WebsiteCertificateInfo? SelectCurrent(WebsiteCertificateInfo? active,
        WebsiteCertificateInfo? profileCertificate, DateTime now)
    {
        if (active is null || !active.IsValidAt(now)) return profileCertificate;
        if (profileCertificate is null || SameCertificate(active, profileCertificate)) return active;
        if (!WebsiteAcmeIssuance.IsDue(active, now)) return active;
        return profileCertificate.IsValidAt(now) && !WebsiteAcmeIssuance.IsDue(profileCertificate, now) &&
            profileCertificate.NotAfterUtc > active.NotAfterUtc ? profileCertificate : active;
    }

    /// <summary>
    /// Exponential back-off for automatic deployment retries: 1, 2, 4 … 12
    /// hours. Close to expiry the bound certificate is retried hourly.
    /// </summary>
    internal static bool DeployRetryAllowed(WebsiteAcmeProfile profile, WebsiteCertificateInfo? bound, DateTime now)
    {
        if (profile.DeployFailures <= 0 || profile.LastDeployAttemptUtc is null) return true;
        var hours = Math.Min(12, 1 << Math.Min(profile.DeployFailures - 1, 4));
        if (bound is null || !bound.IsValidAt(now) || bound.NotAfterUtc - now <= TimeSpan.FromDays(3))
            hours = 1;
        return now - profile.LastDeployAttemptUtc.Value >= TimeSpan.FromHours(hours);
    }

    internal static bool ShouldRetainActive(WebsiteCertificateInfo? before, WebsiteCertificateInfo latest,
        WebsiteCertificateInfo issued, DateTime now)
    {
        if (!latest.IsValidAt(now)) return false;
        // Respect an operator's certificate change even if its lifetime is
        // shorter: a changed binding, or any bound certificate that is not yet
        // inside its renewal window, is never replaced automatically.
        return SameCertificate(latest, issued) || latest.NotAfterUtc >= issued.NotAfterUtc ||
            before is null || !SameCertificate(before, latest) || !WebsiteAcmeIssuance.IsDue(latest, now);
    }
}
