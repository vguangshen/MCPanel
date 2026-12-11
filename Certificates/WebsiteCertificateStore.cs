using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.OpenSsl;
using Org.BouncyCastle.Security;
using BcCertificate = Org.BouncyCastle.X509.X509Certificate;

namespace MCPanel;

internal sealed record WebsiteCertificateInfo(
    string[] Domains, DateTime NotBeforeUtc, DateTime NotAfterUtc, string Thumbprint,
    string Issuer, string CertificatePath, string PrivateKeyPath)
{
    internal bool Covers(string domain) => Domains.Any(name => WebsiteCertificateStore.MatchesDomain(name, domain));
    internal bool IsValidAt(DateTime now) => NotBeforeUtc <= now && now < NotAfterUtc;
}

/// <summary>
/// Shared certificate material for Nginx and FRPC. The private key is never
/// logged, passed on a command line or copied into an IIS-accessible web root.
/// Each imported version has immutable file paths; prior versions remain
/// available for deployment rollback.
/// </summary>
internal static class WebsiteCertificateStore
{
    private const int MaximumPemBytes = 1024 * 1024;
    private static readonly Regex CertificatePem = new(
        @"-----BEGIN CERTIFICATE-----\s*(?<body>[A-Za-z0-9+/=\r\n ]+?)\s*-----END CERTIFICATE-----",
        RegexOptions.CultureInvariant);
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier SystemAccount = new(WellKnownSidType.LocalSystemSid, null);
    private static string Root => Path.Combine(ComponentPaths.StoreDataRoot, "Certificates");

    internal static WebsiteCertificateInfo Inspect(string certPath, string keyPath, string? requiredDomain = null,
        bool requireCurrent = true, DateTime? now = null)
    {
        var certText = ReadBounded(certPath);
        var keyText = ReadBounded(keyPath);
        var certs = ParseCertificates(certText);
        var leaf = certs[0];
        var key = ParsePrivateKey(keyText);
        VerifyKeyPair(leaf, key);
        if (leaf.GetBasicConstraints() >= 0)
            throw new InvalidOperationException("不能使用 CA 证书作为网站终端证书。");
        var eku = leaf.GetExtendedKeyUsage();
        if (eku is not null && !eku.Any(oid => oid.Id == "1.3.6.1.5.5.7.3.1" || oid.Id == "2.5.29.37.0"))
            throw new InvalidOperationException("证书未授权 TLS 服务器身份验证。");

        var names = (leaf.GetSubjectAlternativeNames() ?? new List<IList<object>>())
            .Where(entry => entry.Count == 2 && entry[0] is int tag && tag == GeneralName.DnsName)
            .Select(entry => entry[1] as string ?? "").Where(name => name.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (names.Length == 0) throw new InvalidOperationException("证书缺少 DNS SAN，不能用于域名绑定。");

        using var windows = new X509Certificate2(leaf.GetEncoded());
        var info = new WebsiteCertificateInfo(names, windows.NotBefore.ToUniversalTime(), windows.NotAfter.ToUniversalTime(),
            windows.Thumbprint, windows.Issuer, Path.GetFullPath(certPath), Path.GetFullPath(keyPath));
        if (requiredDomain is not null && !info.Covers(requiredDomain))
            throw new InvalidOperationException("证书的 SAN 未包含目标域名。");
        if (requireCurrent && !info.IsValidAt((now ?? DateTime.UtcNow).ToUniversalTime()))
            throw new InvalidOperationException("证书尚未生效或已经过期。");
        return info;
    }

    internal static bool MatchesDomain(string certificateName, string domain)
    {
        try
        {
            var actual = GlobalWebsiteRoutePlanner.NormalizeDomain(domain);
            if (!certificateName.StartsWith("*.", StringComparison.Ordinal))
                return string.Equals(GlobalWebsiteRoutePlanner.NormalizeDomain(certificateName), actual, StringComparison.Ordinal);
            var suffix = GlobalWebsiteRoutePlanner.NormalizeDomain(certificateName.Substring(2));
            if (!actual.EndsWith("." + suffix, StringComparison.Ordinal)) return false;
            var prefix = actual.Substring(0, actual.Length - suffix.Length - 1);
            return prefix.Length > 0 && prefix.IndexOf('.') < 0;
        }
        catch (InvalidOperationException) { return false; }
    }

    internal static WebsiteCertificateInfo Import(string certPath, string keyPath, string? requiredDomain = null)
    {
        // Snapshot once, validate the copied files, and publish only complete
        // pairs. The source paths may belong to an interactive ACME client.
        return ImportPem(ReadBounded(certPath), ReadBounded(keyPath), requiredDomain);
    }

    internal static WebsiteCertificateInfo ImportPem(string certificate, string key, string? requiredDomain = null)
    {
        if (Encoding.UTF8.GetByteCount(certificate) > MaximumPemBytes || Encoding.UTF8.GetByteCount(key) > MaximumPemBytes)
            throw new InvalidOperationException("证书或私钥超过允许大小。");
        EnsureProtectedRoot();
        var version = Path.Combine(Root, Guid.NewGuid().ToString("N"));
        var versionSecurity = NewPrivateDirectorySecurity();
        Directory.CreateDirectory(version, versionSecurity);
        try
        {
            AssertProtectedDirectory(version, requireProtected: false);
            var fullchain = Path.Combine(version, "fullchain.pem");
            var privateKey = Path.Combine(version, "privkey.pem");
            AtomicFile.WriteAllText(fullchain, certificate, new UTF8Encoding(false));
            AtomicFile.WriteAllText(privateKey, key, new UTF8Encoding(false));
            var info = Inspect(fullchain, privateKey, requiredDomain);
            EnsureAdminOwner(fullchain);
            EnsureAdminOwner(privateKey);
            AssertProtectedFile(fullchain);
            AssertProtectedFile(privateKey);
            return info;
        }
        catch
        {
            // Never remove the input pair or a previously deployed version.
            try { Directory.Delete(version, recursive: true); } catch { }
            throw;
        }
    }

    internal static IReadOnlyList<WebsiteCertificateInfo> List()
    {
        if (!Directory.Exists(Root)) return Array.Empty<WebsiteCertificateInfo>();
        EnsureProtectedRoot();
        var results = new List<WebsiteCertificateInfo>();
        foreach (var path in Directory.EnumerateDirectories(Root))
        {
            // Only directories created by this store are eligible.
            if (!Guid.TryParseExact(Path.GetFileName(path), "N", out _)) continue;
            try
            {
                AssertProtectedDirectory(path, requireProtected: false);
                var cert = Path.Combine(path, "fullchain.pem");
                var key = Path.Combine(path, "privkey.pem");
                AssertProtectedFile(cert);
                AssertProtectedFile(key);
                results.Add(Inspect(cert, key, requireCurrent: false));
            }
            catch (Exception) { /* A corrupt or insecure entry must not be offered for binding. */ }
        }
        return results.OrderByDescending(info => info.NotAfterUtc).ToArray();
    }

    // Revocation information that merely cannot be fetched (restricted
    // outbound networks, CRL/OCSP outages) must not block a trusted,
    // unrevoked certificate. A certificate known to be revoked still fails.
    private const X509ChainStatusFlags RevocationUnavailable =
        X509ChainStatusFlags.RevocationStatusUnknown | X509ChainStatusFlags.OfflineRevocation;

    /// <summary>
    /// Verifies trust and that the PEM itself carries every intermediate.
    /// Windows silently downloads missing intermediates (AIA), so a leaf-only
    /// file would pass here and in the TLS probe while Android, Java and curl
    /// clients reject the site. Returns a warning when revocation could not
    /// be checked online.
    /// </summary>
    internal static string VerifyPublicTrust(WebsiteCertificateInfo info)
    {
        var certificates = ParseCertificates(ReadBounded(info.CertificatePath));
        using var leaf = new X509Certificate2(certificates[0].GetEncoded());
        using var chain = new X509Chain();
        var intermediates = new List<X509Certificate2>();
        try
        {
            foreach (var cert in certificates.Skip(1))
            {
                var intermediate = new X509Certificate2(cert.GetEncoded());
                intermediates.Add(intermediate);
                chain.ChainPolicy.ExtraStore.Add(intermediate);
            }
            chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));
            chain.ChainPolicy.RevocationMode = X509RevocationMode.Online;
            chain.ChainPolicy.RevocationFlag = X509RevocationFlag.ExcludeRoot;
            chain.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
            chain.ChainPolicy.UrlRetrievalTimeout = TimeSpan.FromSeconds(10);
            var warning = "";
            if (!chain.Build(leaf))
            {
                var failures = chain.ChainStatus.Aggregate(X509ChainStatusFlags.NoError, (all, s) => all | s.Status);
                if (failures == X509ChainStatusFlags.NoError || (failures & ~RevocationUnavailable) != 0)
                    throw new InvalidOperationException("证书链未通过本机可信根或吊销检查；请检查完整证书链、系统根证书及证书是否已被吊销。");
                warning = "证书吊销状态暂时无法在线确认（CRL/OCSP 不可达），已按可信证书链继续。";
            }
            EnsureChainIncluded(chain, intermediates.Select(cert => cert.Thumbprint));
            return warning;
        }
        finally { foreach (var cert in intermediates) cert.Dispose(); }
    }

    internal static void EnsureChainIncluded(X509Chain chain, IEnumerable<string> providedThumbprints)
    {
        var provided = new HashSet<string>(providedThumbprints, StringComparer.OrdinalIgnoreCase);
        // Elements: [0] leaf, [1..n-2] intermediates, [n-1] trust anchor.
        for (var index = 1; index < chain.ChainElements.Count - 1; index++)
        {
            var element = chain.ChainElements[index].Certificate;
            if (!provided.Contains(element.Thumbprint))
                throw new InvalidOperationException(
                    "证书链不完整：PEM 文件缺少中间证书“" + element.GetNameInfo(X509NameType.SimpleName, false) +
                    "”。请导入包含完整证书链的 fullchain 文件，否则部分手机和 Java 客户端会拒绝连接。");
        }
    }

    private static string ReadBounded(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length <= 0 || stream.Length > MaximumPemBytes)
            throw new InvalidOperationException("证书或私钥文件为空或超过允许大小。");
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true), true);
        return reader.ReadToEnd();
    }

    private static IReadOnlyList<BcCertificate> ParseCertificates(string pem)
    {
        var matches = CertificatePem.Matches(pem);
        if (matches.Count == 0 || matches.Count > 16 || CertificatePem.Replace(pem, "").Trim().Length != 0)
            throw new InvalidOperationException("请选择仅含 PEM 证书的完整证书链文件。");
        var parser = new Org.BouncyCastle.X509.X509CertificateParser();
        return matches.Cast<Match>().Select(match =>
            parser.ReadCertificate(Convert.FromBase64String(match.Groups["body"].Value))).ToArray();
    }

    private static AsymmetricKeyParameter ParsePrivateKey(string pem)
    {
        try
        {
            using var reader = new StringReader(pem);
            var parser = new PemReader(reader);
            var parsed = parser.ReadObject();
            var key = parsed is AsymmetricCipherKeyPair pair ? pair.Private : parsed as AsymmetricKeyParameter;
            if (key is null || !key.IsPrivate || parser.ReadObject() is not null)
                throw new InvalidOperationException();
            return key;
        }
        catch (Exception)
        {
            // Parser messages can contain raw input. Do not propagate them.
            throw new InvalidOperationException("无法读取私钥；请使用未加密的单个 RSA 或 EC PEM 私钥。");
        }
    }

    private static void VerifyKeyPair(BcCertificate leaf, AsymmetricKeyParameter privateKey)
    {
        string algorithm;
        var publicKey = leaf.GetPublicKey();
        if (publicKey is RsaKeyParameters rsa && rsa.Modulus.BitLength >= 2048 && privateKey is RsaKeyParameters)
            algorithm = "SHA256withRSA";
        else if (publicKey is ECPublicKeyParameters ec && ec.Parameters.Curve.FieldSize >= 256 && privateKey is ECPrivateKeyParameters)
            algorithm = "SHA256withECDSA";
        else
            throw new InvalidOperationException("证书和私钥必须使用匹配且安全的 RSA 或 EC 算法。");
        try
        {
            var challenge = new byte[32];
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(challenge);
            var signer = SignerUtilities.GetSigner(algorithm);
            signer.Init(true, privateKey);
            signer.BlockUpdate(challenge, 0, challenge.Length);
            var signature = signer.GenerateSignature();
            var verifier = SignerUtilities.GetSigner(algorithm);
            verifier.Init(false, publicKey);
            verifier.BlockUpdate(challenge, 0, challenge.Length);
            if (verifier.VerifySignature(signature)) return;
        }
        catch (Exception) { /* Report a generic mismatch without key material. */ }
        throw new InvalidOperationException("证书与私钥不匹配。");
    }

    internal static string GetProtectedRoot()
    {
        EnsureProtectedRoot();
        return Root;
    }

    internal static string GetProtectedStatePath(string name)
    {
        if (name != Path.GetFileName(name) || !name.StartsWith("acme-", StringComparison.Ordinal) ||
            !name.EndsWith(".json", StringComparison.Ordinal))
            throw new InvalidOperationException("证书账户文件名无效。");
        EnsureProtectedRoot();
        var path = Path.Combine(Root, name);
        if (File.Exists(path)) AssertProtectedFile(path);
        return path;
    }

    internal static void AssertProtectedStateFile(string path) => AssertProtectedFile(path);

    internal static void VerifyProtectedStateFile(string path)
    {
        if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("证书账户文件缺失或为重解析点。");
        EnsureAdminOwner(path);
        AssertProtectedFile(path);
    }

    private static void EnsureProtectedRoot()
    {
        // The install root must already be secured by MCPanel. Do not create
        // secrets beneath a directory a non-admin can rename or replace.
        if (!InstallDirectorySecurity.IsHardened(ComponentPaths.ApplicationRoot))
            throw new InvalidOperationException("请先完成 MCGoPanel 安装目录权限保护，再导入 SSL 私钥。");
        var parent = Path.GetDirectoryName(Root)!;
        Directory.CreateDirectory(parent);
        WebDirectorySecurity.RejectReparseAncestors(parent);
        if (!Directory.Exists(Root))
        {
            Directory.CreateDirectory(Root, NewPrivateDirectorySecurity());
        }
        AssertProtectedDirectory(Root, requireProtected: true);
    }

    private static DirectorySecurity NewPrivateDirectorySecurity()
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        security.SetOwner(Administrators);
        foreach (var identity in new[] { Administrators, SystemAccount })
            security.AddAccessRule(new FileSystemAccessRule(identity, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        return security;
    }

    private static void EnsureAdminOwner(string path)
    {
        var security = File.GetAccessControl(path, AccessControlSections.Owner);
        var owner = (SecurityIdentifier)security.GetOwner(typeof(SecurityIdentifier));
        if (!owner.Equals(Administrators) && !owner.Equals(SystemAccount))
        {
            security.SetOwner(Administrators);
            File.SetAccessControl(path, security);
        }
    }

    private static void AssertProtectedDirectory(string path, bool requireProtected)
    {
        WebDirectorySecurity.RejectReparseAncestors(path);
        AssertAcl(Directory.GetAccessControl(path, AccessControlSections.Access | AccessControlSections.Owner), requireProtected);
    }

    private static void AssertProtectedFile(string path)
    {
        if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("证书文件缺失或为重解析点。");
        AssertAcl(File.GetAccessControl(path, AccessControlSections.Access | AccessControlSections.Owner), false);
    }

    private static void AssertAcl(FileSystemSecurity security, bool requireProtected)
    {
        var owner = (SecurityIdentifier)security.GetOwner(typeof(SecurityIdentifier));
        if ((!owner.Equals(Administrators) && !owner.Equals(SystemAccount)) ||
            (requireProtected && !security.AreAccessRulesProtected))
            throw new InvalidOperationException("SSL 证书目录所有者或继承权限不安全。");
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
        if (rules.Any(r => r.AccessControlType == AccessControlType.Allow &&
            !r.IdentityReference.Equals(Administrators) && !r.IdentityReference.Equals(SystemAccount)))
            throw new InvalidOperationException("SSL 证书目录或文件存在未授权访问权限。");
        foreach (var identity in new[] { Administrators, SystemAccount })
            if (!rules.Any(r => r.AccessControlType == AccessControlType.Allow && r.IdentityReference.Equals(identity) &&
                (r.FileSystemRights & FileSystemRights.FullControl) == FileSystemRights.FullControl))
                throw new InvalidOperationException("SSL 证书目录缺少必要服务访问权限。");
    }
}
