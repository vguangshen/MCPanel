using Certes;
using DnsClient;
using DnsClient.Protocol;
using System.IO;

namespace MCPanel;

internal static class WebsiteAcmeIssuance
{
    // Renewal windows scale with shorter CA certificate lifetimes. A failed
    // operation must not immediately create another order on each service boot.
    internal static bool IsDue(WebsiteCertificateInfo certificate, DateTime now)
    {
        var lifespan = certificate.NotAfterUtc - certificate.NotBeforeUtc;
        var window = TimeSpan.FromTicks(Math.Min(TimeSpan.FromDays(30).Ticks, Math.Max(TimeSpan.FromHours(1).Ticks, lifespan.Ticks / 3)));
        return now >= certificate.NotAfterUtc - window;
    }

    internal static bool RetryAllowed(WebsiteAcmeProfile profile, DateTime now) =>
        profile.LastAttemptUtc is null || now - profile.LastAttemptUtc.Value >= TimeSpan.FromHours(6);

    internal static WebsiteCertificateInfo? CurrentCertificate(WebsiteAcmeProfile profile)
    {
        if (string.IsNullOrWhiteSpace(profile.CertificatePath) || string.IsNullOrWhiteSpace(profile.PrivateKeyPath))
            return null;
        try { return WebsiteCertificateStore.Inspect(profile.CertificatePath, profile.PrivateKeyPath, profile.Domain, requireCurrent: false); }
        catch { return null; }
    }

    /// <summary>Caller holds the ACME profile operation lock throughout.</summary>
    internal static async Task<WebsiteCertificateInfo> IssueAsync(WebsiteAcmeProfile profile, CancellationToken token)
    {
        var domain = GlobalWebsiteRoutePlanner.NormalizeDomain(profile.Domain);
        var zone = WebsiteAcmeProfileStore.NormalizeZone(profile.Zone, domain);
        var email = WebsiteAcmeProfileStore.ValidateEmail(profile.Email);
        var secret = WebsiteAcmeProfileStore.Unprotect(profile.ProtectedToken);
        var stage = "准备 Cloudflare DNS";
        WebsiteAcmeProfileStore.Save(profile = profile with { LastAttemptUtc = DateTime.UtcNow, LastStatus = "正在签发" });

        using var cloudflare = new CloudflareDnsChallengeClient(secret);
        CloudflareChallengeLease? lease = null;
        try
        {
            if (profile.PendingZoneId is not null && profile.PendingRecordId is not null)
            {
                await cloudflare.DeleteAsync(new CloudflareChallengeLease(profile.PendingZoneId, profile.PendingRecordId), token);
                WebsiteAcmeProfileStore.Save(profile = profile with { PendingZoneId = null, PendingRecordId = null });
            }
            var zoneId = await cloudflare.FindZoneIdAsync(zone, domain, token);
            stage = "注册或恢复 ACME 账户";
            token.ThrowIfCancellationRequested();
            var accountKey = string.IsNullOrEmpty(profile.ProtectedAccountKey)
                ? KeyFactory.NewKey(KeyAlgorithm.ES256)
                : KeyFactory.FromPem(WebsiteAcmeProfileStore.Unprotect(profile.ProtectedAccountKey));
            if (string.IsNullOrEmpty(profile.ProtectedAccountKey))
                WebsiteAcmeProfileStore.Save(profile = profile with
                    { ProtectedAccountKey = WebsiteAcmeProfileStore.Protect(accountKey.ToPem()) });
            var acme = new AcmeContext(new Uri(profile.Staging ? "https://acme-staging-v02.api.letsencrypt.org/directory" : "https://acme-v02.api.letsencrypt.org/directory"), accountKey);
            // The UI requires the operator to accept Let's Encrypt subscriber
            // terms before creating or updating a profile.
            await acme.NewAccount(email, true);

            stage = "创建证书订单";
            token.ThrowIfCancellationRequested();
            var order = await acme.NewOrder(new[] { domain });
            var authorization = (await order.Authorizations()).Single();
            var authResource = await authorization.Resource();
            if (!string.Equals(authResource.Status.ToString(), "Valid", StringComparison.OrdinalIgnoreCase))
            {
                stage = "创建 ACME DNS-01 TXT 记录";
                var challenge = await authorization.Dns();
                var txt = acme.AccountKey.DnsTxt(challenge.Token);
                lease = await cloudflare.CreateAsync(zoneId, domain, txt, token);
                WebsiteAcmeProfileStore.Save(profile = profile with
                    { PendingZoneId = lease.ZoneId, PendingRecordId = lease.RecordId });

                stage = "等待 DNS 传播";
                await WaitForTxtAsync("_acme-challenge." + domain, txt, token);
                stage = "提交 ACME DNS 验证";
                token.ThrowIfCancellationRequested();
                await challenge.Validate();
                stage = "等待 ACME 验证结果";
                for (var attempt = 0; ; attempt++)
                {
                    token.ThrowIfCancellationRequested();
                    var status = (await authorization.Resource()).Status.ToString();
                    if (string.Equals(status, "Valid", StringComparison.OrdinalIgnoreCase)) break;
                    if (attempt >= 59 || string.Equals(status, "Invalid", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("ACME DNS 验证失败或超时。");
                    await Task.Delay(TimeSpan.FromSeconds(3), token);
                }
            }

            stage = "获取证书";
            token.ThrowIfCancellationRequested();
            var privateKey = KeyFactory.NewKey(KeyAlgorithm.RS256);
            var chain = await order.Generate(new CsrInfo(), privateKey);
            stage = "验证并保存证书";
            var certificate = WebsiteCertificateStore.ImportPem(chain.ToPem(), privateKey.ToPem(), domain);
            if (!profile.Staging) WebsiteCertificateStore.VerifyPublicTrust(certificate);
            WebsiteAcmeProfileStore.Save(profile = profile with
            {
                CertificatePath = certificate.CertificatePath,
                PrivateKeyPath = certificate.PrivateKeyPath,
                LastStatus = profile.Staging ? "测试证书签发成功（不用于正式 HTTPS）" : "证书签发成功"
            });
            return certificate;
        }
        catch (Exception error)
        {
            // Do not expose Certes/HTTP exceptions because they can include
            // challenge data, request contents, or secrets.
            WebsiteAcmeProfileStore.Save(profile = profile with
                { LastStatus = "签发失败：" + stage + "；保留原证书，稍后重试。" });
            if (error is OperationCanceledException) throw;
            throw new InvalidOperationException("证书签发失败：" + stage + "。请检查 SSL 管理状态及 DNS 权限。");
        }
        finally
        {
            if (lease is not null)
            {
                try
                {
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(40));
                    await cloudflare.DeleteAsync(lease, cleanup.Token);
                    WebsiteAcmeProfileStore.Save(profile with { PendingZoneId = null, PendingRecordId = null });
                }
                catch
                {
                    // Persisted lease remains; the next attempt will remove
                    // exactly that record ID rather than scanning/deleting TXT.
                    try { WebsiteAcmeProfileStore.Save(profile with { LastStatus = profile.LastStatus + " TXT 清理待重试。" }); }
                    catch { }
                }
            }
        }
    }

    private static async Task WaitForTxtAsync(string name, string expected, CancellationToken token)
    {
        var dns = new LookupClient(new LookupClientOptions
        {
            UseCache = false, Timeout = TimeSpan.FromSeconds(5), Retries = 1, ThrowDnsErrors = false
        });
        for (var attempt = 0; attempt < 30; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var answer = await dns.QueryAsync(name, QueryType.TXT, QueryClass.IN, token);
                if (answer.Answers.OfType<TxtRecord>().Any(record => string.Concat(record.Text) == expected))
                {
                    // Recursive resolver propagation is a preflight only;
                    // Let's Encrypt performs the authoritative validation.
                    await Task.Delay(TimeSpan.FromSeconds(30), token);
                    return;
                }
            }
            catch (Exception error) when (!(error is OperationCanceledException)) { }
            await Task.Delay(TimeSpan.FromSeconds(10), token);
        }
        throw new InvalidOperationException("DNS TXT 传播尚未完成。");
    }
}
