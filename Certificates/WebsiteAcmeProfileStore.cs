using System.IO;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MCPanel;

internal sealed record WebsiteAcmeProfile(
    string Domain, string Zone, string Email, string ProtectedToken, bool AutoRenew,
    bool Staging, string ProtectedAccountKey = "", string CertificatePath = "", string PrivateKeyPath = "",
    DateTime? LastAttemptUtc = null, string LastStatus = "尚未签发",
    string? PendingZoneId = null, string? PendingRecordId = null,
    int DeployFailures = 0, DateTime? LastDeployAttemptUtc = null);

internal static class WebsiteAcmeProfileStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("MCPanel.WebsiteAcme.v1");

    internal static string NormalizeZone(string zone, string domain)
    {
        var canonical = GlobalWebsiteRoutePlanner.NormalizeDomain(zone);
        if (domain != canonical && !domain.EndsWith("." + canonical, StringComparison.Ordinal))
            throw new InvalidOperationException("证书域名必须属于配置的 Cloudflare DNS 区域。");
        return canonical;
    }

    internal static string ValidateEmail(string value)
    {
        var email = (value ?? "").Trim();
        try
        {
            if (new MailAddress(email).Address != email || email.Length > 254)
                throw new FormatException();
        }
        catch (Exception) { throw new InvalidOperationException("请输入有效的 ACME 联系邮箱。"); }
        return email;
    }

    internal static string Protect(string secret)
    {
        if (string.IsNullOrEmpty(secret)) return "";
        var raw = Encoding.UTF8.GetBytes(secret);
        try { return Convert.ToBase64String(ProtectedData.Protect(raw, Entropy, DataProtectionScope.LocalMachine)); }
        finally { Array.Clear(raw, 0, raw.Length); }
    }

    internal static string Unprotect(string encrypted)
    {
        if (string.IsNullOrEmpty(encrypted)) return "";
        byte[] raw;
        try { raw = ProtectedData.Unprotect(Convert.FromBase64String(encrypted), Entropy, DataProtectionScope.LocalMachine); }
        catch (Exception) { throw new InvalidOperationException("无法解密证书账户凭据，请在 SSL 证书管理中重新配置。"); }
        try { return Encoding.UTF8.GetString(raw); }
        finally { Array.Clear(raw, 0, raw.Length); }
    }

    internal static WebsiteAcmeProfile? Load(string domain, bool staging = false)
    {
        domain = GlobalWebsiteRoutePlanner.NormalizeDomain(domain);
        var path = WebsiteCertificateStore.GetProtectedStatePath(FileName(domain, staging));
        if (!File.Exists(path)) return null;
        var result = JsonSerializer.Deserialize<WebsiteAcmeProfile>(File.ReadAllText(path, Encoding.UTF8));
        if (result is null || result.Domain != domain || result.Staging != staging)
            throw new InvalidOperationException("ACME 账户配置与文件标识不一致。");
        return result;
    }

    internal static void Save(WebsiteAcmeProfile profile)
    {
        var path = WebsiteCertificateStore.GetProtectedStatePath(FileName(profile.Domain, profile.Staging));
        AtomicFile.WriteAllText(path, JsonSerializer.Serialize(profile, Json), new UTF8Encoding(false));
        WebsiteCertificateStore.VerifyProtectedStateFile(path);
    }

    internal static IReadOnlyList<WebsiteAcmeProfile> List()
    {
        var directory = WebsiteCertificateStore.GetProtectedRoot();
        var profiles = new List<WebsiteAcmeProfile>();
        foreach (var file in Directory.EnumerateFiles(directory, "acme-*.json"))
        {
            WebsiteCertificateStore.AssertProtectedStateFile(file);
            var profile = JsonSerializer.Deserialize<WebsiteAcmeProfile>(File.ReadAllText(file, Encoding.UTF8));
            if (profile is null || FileName(profile.Domain, profile.Staging) != Path.GetFileName(file))
                throw new InvalidOperationException("ACME 账户配置损坏。");
            profiles.Add(profile);
        }
        return profiles.ToArray();
    }

    private static string FileName(string domain, bool staging)
    {
        domain = GlobalWebsiteRoutePlanner.NormalizeDomain(domain);
        using var sha = SHA256.Create();
        var hash = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(domain))).Replace("-", "").ToLowerInvariant();
        return "acme-" + (staging ? "staging-" : "production-") + hash + ".json";
    }
}
