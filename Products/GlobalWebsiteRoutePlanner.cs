using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace MCPanel;

// Planning is intentionally side-effect free. Deployment, certificate issuance,
// and external reachability verification are separate operations.
public enum GlobalWebsiteIngressMode
{
    PublicNginx,
    FrpHttpsToHttp
}

public sealed record GlobalWebsiteAccessSettings(
    string Domain, GlobalWebsiteIngressMode Mode, int HttpPort, int HttpsPort,
    string CertificatePath, string PrivateKeyPath, bool RedirectHttpToHttps = false);

// Persist an explicit administrator-enabled binding with the generated Nginx
// rules, including when every product is temporarily uninstalled.
public sealed record GlobalWebsiteBindingProfile(
    GlobalWebsiteAccessSettings Settings, string[] ExcludedProductIds, string? FrpProxyName = null);

internal sealed record GlobalWebsitePublishedRoute(string ProductId, string Path, int BackendPort, string Url);
internal sealed record GlobalWebsiteSkippedRoute(string ProductId, string Reason);
internal sealed record GlobalWebsiteAccessPlan(
    GlobalWebsiteAccessSettings Settings,
    IReadOnlyList<NginxProxyRule> Rules,
    IReadOnlyList<GlobalWebsitePublishedRoute> PublishedRoutes,
    IReadOnlyList<GlobalWebsiteSkippedRoute> SkippedRoutes,
    string? FrpProxyToml);

internal static class GlobalWebsiteRoutePlanner
{
    internal const string ManagedPrefix = "global-domain:";
    internal const string FrpProxyName = "mcpanel_global_https";
    // Empty product ID is reserved for the fail-closed, health-only ingress.
    internal const string EmptyIngressId = ManagedPrefix;
    internal static bool IsEmptyIngress(NginxProxyRule rule) =>
        string.Equals(rule.ManagedWebsiteId, EmptyIngressId, StringComparison.OrdinalIgnoreCase);
    private const string IndependentPrefix = "product-domain:";
    private static readonly Regex SafeLabel = new Regex(@"\A[a-z0-9](?:[a-z0-9-]*[a-z0-9])?\z", RegexOptions.CultureInvariant);
    private static readonly Regex SafeSegment = new Regex(@"\A[A-Za-z0-9._~-]+\z", RegexOptions.CultureInvariant);

    internal static bool IsManagedRule(NginxProxyRule rule) =>
        (rule.ManagedWebsiteId ?? "").StartsWith(ManagedPrefix, StringComparison.OrdinalIgnoreCase);

    internal static bool IsLoopbackRule(NginxProxyRule rule) =>
        IsManagedRule(rule) && !rule.SslEnabled;

    internal static NginxRuntimeOptions Reconcile(NginxRuntimeOptions options,
        IEnumerable<NginxProductProxyService.ProductRoute> deployedRoutes)
    {
        // Legacy configurations are untouched unless a global binding exists.
        if (options.GlobalWebsiteBinding is null) return options;
        var profile = options.GlobalWebsiteBinding;
        var plan = Build(profile.Settings, options.Rules, deployedRoutes, profile.ExcludedProductIds, automatic: true);
        return NginxRuntimeManager.NormalizeOptions(new NginxRuntimeOptions
        {
            ListenPort = options.ListenPort,
            ProxyEnabled = options.ProxyEnabled,
            ProxyTarget = options.ProxyTarget,
            Rules = plan.Rules.ToList(),
            GlobalWebsiteBinding = profile with { Settings = plan.Settings }
        });
    }

    internal static NginxRuntimeOptions WithoutBinding(NginxRuntimeOptions current)
    {
        var legacy = current.Rules.Where(rule => !IsManagedRule(rule)).ToList();
        var port = NginxProductProxyService.ResolveDefaultPublicPort(current);
        if (legacy.Count == 0)
            legacy.Add(NginxRuntimeManager.CreateDefaultRule(port, "http://127.0.0.1:1", enabled: false));
        return NginxRuntimeManager.NormalizeOptions(new NginxRuntimeOptions
        {
            ListenPort = port, ProxyEnabled = legacy.Any(rule => rule.Enabled),
            Rules = legacy, GlobalWebsiteBinding = null
        });
    }

    internal static GlobalWebsiteAccessPlan Build(
        GlobalWebsiteAccessSettings requested, IEnumerable<NginxProxyRule> currentRules,
        IEnumerable<NginxProductProxyService.ProductRoute> deployedRoutes,
        IEnumerable<string>? excludedProductIds = null, bool automatic = false)
    {
        if (requested is null) throw new ArgumentNullException(nameof(requested));
        if (!Enum.IsDefined(typeof(GlobalWebsiteIngressMode), requested.Mode))
            throw new InvalidOperationException("不支持的全局网站接入模式。");
        if (!ValidPort(requested.HttpPort) || !ValidPort(requested.HttpsPort))
            throw new InvalidOperationException("HTTP / HTTPS 端口无效。");

        bool direct = requested.Mode == GlobalWebsiteIngressMode.PublicNginx;
        if (direct && requested.HttpPort == requested.HttpsPort)
            throw new InvalidOperationException("公网 HTTP 和 HTTPS 端口不能相同。");
        if (!direct && requested.RedirectHttpToHttps)
            throw new InvalidOperationException("FRP 本地中转端口不能启用 HTTPS 重定向。");

        var settings = requested with
        {
            Domain = NormalizeDomain(requested.Domain),
            CertificatePath = NormalizeFile(requested.CertificatePath),
            PrivateKeyPath = NormalizeFile(requested.PrivateKeyPath)
        };
        if (string.Equals(settings.CertificatePath, settings.PrivateKeyPath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("证书与私钥文件必须不同。");

        // Never modify the existing IP routes or manually managed sites.
        var preserved = currentRules.Where(rule => !IsManagedRule(rule)).ToList();
        var excluded = new HashSet<string>((excludedProductIds ?? Array.Empty<string>())
            .Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.Trim()), StringComparer.OrdinalIgnoreCase);
        var independent = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in preserved)
        {
            if (NginxProductProxyService.TryParseManagedProductId(rule.ManagedProductId, out var id, out var kind) &&
                (!rule.Enabled || kind != NginxProductProxyService.ManagedProductRuleKind.Automatic))
                excluded.Add(id);
            var websiteId = rule.ManagedWebsiteId ?? "";
            if (rule.Enabled && websiteId.StartsWith(IndependentPrefix, StringComparison.OrdinalIgnoreCase))
                independent.Add(websiteId.Substring(IndependentPrefix.Length));
        }

        var added = new List<NginxProxyRule>();
        var published = new List<GlobalWebsitePublishedRoute>();
        var skipped = new List<GlobalWebsiteSkippedRoute>();
        // Automatic lifecycle sync is fail-closed per product: an invalid
        // route must not prevent independent products or the legacy IP route
        // from updating. Explicit deployment remains strict.
        var candidates = new List<(string Id, string Path, int Port, bool StripPrefix)>();
        foreach (var group in deployedRoutes.GroupBy(r => (r.ProductId ?? "").Trim(), StringComparer.OrdinalIgnoreCase)
                     .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            var id = group.Key;
            if (id.Length == 0)
            {
                if (!automatic) throw new InvalidOperationException("部署记录缺少产品编号。");
                skipped.Add(new GlobalWebsiteSkippedRoute("(未知)", "部署记录缺少产品编号"));
                continue;
            }
            if (excluded.Contains(id) || independent.Contains(ProductKey(id)))
            {
                skipped.Add(new GlobalWebsiteSkippedRoute(id, "独立域名、管理员覆盖或不对外发布"));
                continue;
            }
            var route = group.First();
            try
            {
                if (group.Any(r => r.Port != route.Port || r.LocationPath != route.LocationPath || r.StripPrefix != route.StripPrefix))
                    throw new InvalidOperationException($"产品 {id} 的部署记录冲突。");
                if (!ValidPort(route.Port) || route.Port == settings.HttpPort ||
                    (direct && route.Port == settings.HttpsPort))
                    throw new InvalidOperationException($"产品 {id} 后端端口无效或会造成代理循环。");
                candidates.Add((id, NormalizePath(route.LocationPath), route.Port, route.StripPrefix));
            }
            catch (InvalidOperationException error) when (automatic)
            {
                skipped.Add(new GlobalWebsiteSkippedRoute(id, error.Message));
            }
        }

        foreach (var candidate in candidates)
        {
            var id = candidate.Id;
            var path = candidate.Path;
            // Never choose an arbitrary winner when two product URL trees
            // overlap. Both are excluded in automatic mode; unrelated products
            // continue to work. Explicit preview/apply surfaces the conflict.
            if (candidates.Any(other => other.Id != id && PathsOverlap(path, other.Path)))
            {
                if (!automatic) throw new InvalidOperationException($"全局产品路径冲突：{path}");
                skipped.Add(new GlobalWebsiteSkippedRoute(id, $"全局产品路径冲突：{path}"));
                continue;
            }
            added.Add(new NginxProxyRule
            {
                Enabled = true, Name = "全局域名 " + id, ServerName = settings.Domain,
                ListenPort = settings.HttpPort, LocationPath = path,
                ProxyTarget = candidate.StripPrefix
                    ? $"http://127.0.0.1:{candidate.Port}/" : $"http://127.0.0.1:{candidate.Port}{path}", WebSocket = true,
                ManagedWebsiteId = ManagedPrefix + id, SslEnabled = direct, HttpsPort = settings.HttpsPort,
                SslCertificatePath = direct ? settings.CertificatePath : "",
                SslCertificateKeyPath = direct ? settings.PrivateKeyPath : "",
                RedirectHttpToHttps = direct && settings.RedirectHttpToHttps
            });
            string authority = settings.Domain + (settings.HttpsPort == 443 ? "" : ":" + settings.HttpsPort.ToString(CultureInfo.InvariantCulture));
            published.Add(new GlobalWebsitePublishedRoute(id, path, candidate.Port, "https://" + authority + path));
        }

        // A committed binding keeps its dedicated listener even with zero
        // eligible products. FRPC must never forward to a port that was freed
        // and later reused by an unrelated local service.
        if (automatic && added.Count == 0)
        {
            added.Add(new NginxProxyRule
            {
                Enabled = true, Name = "全局域名（无可发布产品）",
                ManagedWebsiteId = EmptyIngressId, LocationPath = "/",
                ListenPort = settings.HttpPort, ServerName = settings.Domain,
                ProxyTarget = "http://127.0.0.1:1", WebSocket = false,
                SslEnabled = direct, HttpsPort = settings.HttpsPort,
                SslCertificatePath = direct ? settings.CertificatePath : "",
                SslCertificateKeyPath = direct ? settings.PrivateKeyPath : "",
                RedirectHttpToHttps = direct && settings.RedirectHttpToHttps
            });
        }
        if (added.Count > 0) EnsureListenerCompatibility(settings, preserved);
        return new GlobalWebsiteAccessPlan(settings, preserved.Concat(added).ToArray(),
            published.AsReadOnly(), skipped.AsReadOnly(),
            !direct && added.Count > 0 ? BuildFrpBlock(settings) : null);
    }

    private static bool PathsOverlap(string a, string b) =>
        a.StartsWith(b, StringComparison.OrdinalIgnoreCase) ||
        b.StartsWith(a, StringComparison.OrdinalIgnoreCase);

    internal static string NormalizeDomain(string? value)
    {
        string host;
        try { host = new IdnMapping().GetAscii((value ?? "").Trim().TrimEnd('.')).ToLowerInvariant(); }
        catch (ArgumentException) { throw new InvalidOperationException("请输入有效的完整域名。"); }
        if (host.Length > 253 || host.IndexOf('.') < 0 || Uri.CheckHostName(host) != UriHostNameType.Dns ||
            host.Split('.').Any(label => label.Length > 63 || !SafeLabel.IsMatch(label)))
            throw new InvalidOperationException("请输入有效的完整域名，不支持 URL、IP 或通配符。");
        return host;
    }

    private static string NormalizePath(string? value)
    {
        var path = (value ?? "").Trim().TrimEnd('/');
        if (string.Equals(path, GlobalWebsiteTlsProbe.HealthPath, StringComparison.OrdinalIgnoreCase) ||
            path.Length <= 1 || path[0] != '/' ||
            path.Substring(1).Split('/').Any(s => s == "." || s == ".." || !SafeSegment.IsMatch(s)))
            throw new InvalidOperationException("产品部署路径不适合全局子目录访问。");
        return path + "/";
    }

    private static bool ValidPort(int port) => port > 0 && port <= 65535;
    private static string ProductKey(string id) =>
        new string(id.Select(ch => char.IsLetterOrDigit(ch) || ch == '-' || ch == '_' || ch == '.' ? ch : '_').ToArray()).Trim('_');

    private static string NormalizeFile(string? value)
    {
        var path = (value ?? "").Trim();
        if (path.Length < 3 || path.Any(char.IsControl) || !Path.IsPathRooted(path))
            throw new InvalidOperationException("请选择证书和私钥的绝对文件路径。");
        // The deployment adapter must validate actual certificate/key content,
        // SAN, expiry, trust and file ACL before applying the plan.
        return Path.GetFullPath(path);
    }

    private static void EnsureListenerCompatibility(GlobalWebsiteAccessSettings s, IEnumerable<NginxProxyRule> existing)
    {
        foreach (var rule in existing.Where(r => r.Enabled))
        {
            if (s.Mode == GlobalWebsiteIngressMode.FrpHttpsToHttp)
            {
                if (rule.ListenPort == s.HttpPort || (rule.SslEnabled && rule.HttpsPort == s.HttpPort))
                    throw new InvalidOperationException("FRP 本地中转端口必须独立，不能与现有 Nginx 监听端口共用。");
                continue;
            }
            if (rule.ListenPort == s.HttpsPort || (rule.SslEnabled && rule.HttpsPort == s.HttpPort))
                throw new InvalidOperationException("全局网站监听端口与已有 HTTP/HTTPS 协议冲突。");
            if ((rule.ListenPort == s.HttpPort || (rule.SslEnabled && rule.HttpsPort == s.HttpsPort)) &&
                CouldMatchDomain(rule.ServerName, s.Domain))
                throw new InvalidOperationException("目标域名已被其他 Nginx 规则占用。");
        }
    }

    private static bool CouldMatchDomain(string? names, string domain)
    {
        // Regex and wildcard hosts require administrator review before sharing
        // the port; fail conservatively rather than shadowing an existing site.
        return (names ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Any(name => string.Equals(name.TrimEnd('.'), domain, StringComparison.OrdinalIgnoreCase) ||
                         name.Contains("*") || name.StartsWith("~") || name.StartsWith("."));
    }

    private static string BuildFrpBlock(GlobalWebsiteAccessSettings s) =>
        string.Join(Environment.NewLine, new[] {
            "[[proxies]]", "name = " + Quote(FrpProxyName), "type = \"https\"",
            "customDomains = [" + Quote(s.Domain) + "]", "",
            "[proxies.plugin]", "type = \"https2http\"",
            "localAddr = " + Quote("127.0.0.1:" + s.HttpPort.ToString(CultureInfo.InvariantCulture)),
            "crtPath = " + Quote(s.CertificatePath.Replace('\\', '/')),
            "keyPath = " + Quote(s.PrivateKeyPath.Replace('\\', '/'))
        }) + Environment.NewLine;

    private static string Quote(string value) =>
        "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
}
