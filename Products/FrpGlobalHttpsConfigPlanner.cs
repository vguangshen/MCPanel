using System.Collections;
using System.IO;
using Tomlyn;
using Tomlyn.Model;

namespace MCPanel;

internal sealed record FrpGlobalHttpsConfigPlan(string Toml, string ProxyName,
    bool RequiresAdminListener, bool AdoptedExistingProxy);

/// <summary>
/// Plans a single HTTPS proxy change in an existing TOML document. Unknown
/// configuration is retained by the TOML model and checked after serialization.
/// No process, FRPS server, or file is modified by this class.
/// </summary>
internal static class FrpGlobalHttpsConfigPlanner
{
    internal static FrpGlobalHttpsConfigPlan Build(string original, GlobalWebsiteAccessSettings settings,
        bool allowAdoptExisting = false, string? previouslyOwnedProxy = null, string? previouslyOwnedDomain = null,
        GlobalWebsiteAccessSettings? expectedPreviousSettings = null)
    {
        if (settings.Mode != GlobalWebsiteIngressMode.FrpHttpsToHttp)
            throw new InvalidOperationException("只有 FRP 接入模式可以规划 HTTPS 代理。");
        if (settings.HttpPort is <= 0 or > 65535 || settings.HttpsPort is <= 0 or > 65535)
            throw new InvalidOperationException("FRP HTTPS 端口无效。");
        var domain = GlobalWebsiteRoutePlanner.NormalizeDomain(settings.Domain);
        var model = Parse(original);
        if (model.TryGetValue("includes", out var includes) &&
            (includes is not TomlArray includeArray || includeArray.Count != 0))
            throw new InvalidOperationException("FRP 配置引用了其他文件，无法安全确认域名冲突，请先合并配置。");
        if (model.TryGetValue("proxies", out var existing) && existing is not TomlTableArray)
            throw new InvalidOperationException("FRP proxies 必须使用 TOML 数组表。");
        var proxies = existing as TomlTableArray ?? new TomlTableArray();
        if (existing is null) model["proxies"] = proxies;

        var seenNames = new HashSet<string>(StringComparer.Ordinal);
        TomlTable? owned = null;
        TomlTable? sameDomain = null;
        string? oldDomain = previouslyOwnedDomain is null ? null : GlobalWebsiteRoutePlanner.NormalizeDomain(previouslyOwnedDomain);
        foreach (var proxy in proxies)
        {
            var name = ReadString(proxy, "name");
            if (name.Length == 0 || !seenNames.Add(name))
                throw new InvalidOperationException("FRP 配置存在空白或重复代理名称。");

            var domains = ReadDomains(proxy);
            if (previouslyOwnedProxy is not null && name == previouslyOwnedProxy)
            {
                if (oldDomain is null || !IsCompatible(proxy, oldDomain) ||
                    (expectedPreviousSettings is not null && !MatchesManagedEndpoint(proxy, expectedPreviousSettings)))
                    throw new InvalidOperationException("原受管 FRP 代理已被修改，不能自动覆盖。");
                owned = proxy;
            }
            if (domains.Any(d => string.Equals(d.TrimEnd('.'), domain, StringComparison.OrdinalIgnoreCase)))
            {
                if (sameDomain is not null) throw new InvalidOperationException("目标域名被多个 FRP 代理使用。");
                sameDomain = proxy;
            }
            if (domains.Any(d => d.StartsWith("*.", StringComparison.Ordinal) &&
                domain.EndsWith(d.Substring(1), StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("现有 FRP 泛域名代理可能与目标域名冲突。");
        }

        if (previouslyOwnedProxy is not null && owned is null)
            throw new InvalidOperationException("原受管 FRP 代理不存在，需重新确认接管。");
        if (owned is not null && sameDomain is not null && !ReferenceEquals(owned, sameDomain))
            throw new InvalidOperationException("新域名已被另一个 FRP 代理使用。");
        var target = owned ?? sameDomain;
        var adopted = owned is null && sameDomain is not null;
        if (adopted && (!allowAdoptExisting || !IsCompatible(sameDomain!, domain)))
            throw new InvalidOperationException("目标域名已有 FRP 代理。仅可明确接管单域名 https2http 代理。");

        if (target is null)
        {
            if (seenNames.Contains(GlobalWebsiteRoutePlanner.FrpProxyName))
                throw new InvalidOperationException("全局 HTTPS 保留代理名称已被占用。");
            target = new TomlTable();
            target["name"] = GlobalWebsiteRoutePlanner.FrpProxyName;
            target["type"] = "https";
            target["plugin"] = new TomlTable { ["type"] = "https2http" };
            proxies.Add(target);
        }

        var proxyName = ReadString(target, "name");
        var beforeUnrelated = SnapshotUnrelated(model, proxyName);
        target["customDomains"] = new TomlArray { domain };
        var plugin = (TomlTable)target["plugin"];
        plugin["localAddr"] = "127.0.0.1:" + settings.HttpPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
        plugin["crtPath"] = Path.GetFullPath(settings.CertificatePath).Replace('\\', '/');
        plugin["keyPath"] = Path.GetFullPath(settings.PrivateKeyPath).Replace('\\', '/');
        var output = Toml.FromModel(model);
        var reparsed = Parse(output);
        if (!SameValue(beforeUnrelated, SnapshotUnrelated(reparsed, proxyName)) || !SameValue(model, reparsed))
            throw new InvalidOperationException("FRP TOML 往返校验失败，未生成配置。");
        bool needsAdminListener = !HasLocalAdminListener(reparsed);
        return new FrpGlobalHttpsConfigPlan(output, proxyName, needsAdminListener, adopted);
    }

    internal static string BuildRemoval(string original, GlobalWebsiteBindingProfile binding)
    {
        var settings = binding.Settings;
        if (settings.Mode != GlobalWebsiteIngressMode.FrpHttpsToHttp ||
            string.IsNullOrWhiteSpace(binding.FrpProxyName))
            throw new InvalidOperationException("当前全局域名没有明确的受管 FRP 代理。");
        var model = Parse(original);
        if (model.TryGetValue("includes", out var includes) &&
            (includes is not TomlArray includeArray || includeArray.Count != 0))
            throw new InvalidOperationException("FRP 配置引用外部文件，不能安全解除绑定。");
        if (!model.TryGetValue("proxies", out var existing) || existing is not TomlTableArray proxies)
            throw new InvalidOperationException("无法确认受管 FRP 代理。");
        var name = binding.FrpProxyName!;
        var matches = proxies.Where(p => ReadString(p, "name") == name).ToArray();
        if (matches.Length != 1 || !IsCompatible(matches[0], settings.Domain))
            throw new InvalidOperationException("受管 FRP 代理已被修改或移除，请核对配置后再解除绑定。");
        if (!MatchesManagedEndpoint(matches[0], settings))
            throw new InvalidOperationException("FRP 中转地址或证书文件已被手动修改，不能自动删除该代理。");
        // Removing the final member of a non-empty start allowlist would
        // turn it into an unrestricted allowlist and activate other proxies.
        if (model.TryGetValue("start", out var start))
        {
            if (start is not TomlArray list || list.Any(value => value is not string))
                throw new InvalidOperationException("无法安全识别 FRP start 白名单。");
            if (list.Any(value => Equals(value, name)))
            {
                var remaining = list.Where(value => !Equals(value, name)).ToArray();
                if (remaining.Length == 0 && proxies.Count > 1)
                    throw new InvalidOperationException("解除绑定会清空 FRP start 白名单并意外启用其他代理，请先明确调整白名单。");
                var next = new TomlArray();
                foreach (var item in remaining) next.Add(item);
                model["start"] = next;
            }
        }
        var before = SnapshotUnrelated(model, name);
        proxies.Remove(matches[0]);
        if (proxies.Count == 0) model.Remove("proxies");
        var output = Toml.FromModel(model);
        var reparsed = Parse(output);
        if (!SameValue(before, SnapshotUnrelated(reparsed, name)) || !SameValue(model, reparsed))
            throw new InvalidOperationException("FRP 解除绑定配置往返校验失败。");
        return output;
    }

    internal static void EnsureManualEditPreservesBinding(string proposed, GlobalWebsiteBindingProfile? binding)
    {
        if (binding?.Settings.Mode != GlobalWebsiteIngressMode.FrpHttpsToHttp) return;
        if (string.IsNullOrWhiteSpace(binding.FrpProxyName))
            throw new InvalidOperationException("全局 HTTPS 代理记录不完整，请先在网站管理中处理。");
        // Reuse the same ownership, collision and endpoint checks as renewal.
        // This is validation only: the editor keeps the user's actual TOML.
        var plan = Build(proposed, binding.Settings, previouslyOwnedProxy: binding.FrpProxyName,
            previouslyOwnedDomain: binding.Settings.Domain, expectedPreviousSettings: binding.Settings);
        if (plan.RequiresAdminListener)
            throw new InvalidOperationException("全局 HTTPS 正在使用 FRPC 本地认证管理接口，不能将其关闭或改为外部监听。");
        var model = Parse(proposed);
        if (model.TryGetValue("start", out var start) &&
            (start is not TomlArray list || list.Any(x => x is not string) ||
             (list.Count > 0 && !list.Any(x => Equals(x, binding.FrpProxyName)))))
            throw new InvalidOperationException("FRP start 白名单不能排除受管 HTTPS 代理，请在网站管理中解除绑定后再修改。");
    }

    private static bool MatchesManagedEndpoint(TomlTable proxy, GlobalWebsiteAccessSettings settings)
    {
        if (!IsCompatible(proxy, settings.Domain)) return false;
        var plugin = (TomlTable)proxy["plugin"];
        return ReadString(plugin, "localAddr") == "127.0.0.1:" + settings.HttpPort.ToString(System.Globalization.CultureInfo.InvariantCulture) &&
            SamePath(ReadString(plugin, "crtPath"), settings.CertificatePath) &&
            SamePath(ReadString(plugin, "keyPath"), settings.PrivateKeyPath);
    }

    private static bool SamePath(string left, string right)
    {
        if (!Path.IsPathRooted(left) || !Path.IsPathRooted(right)) return false;
        try { return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase); }
        catch (Exception) { return false; }
    }

    internal static bool HasLocalAdminListener(TomlTable model)
    {
        if (!model.TryGetValue("webServer", out var value) || value is not TomlTable web) return false;
        return ReadString(web, "addr") == "127.0.0.1" &&
               web.TryGetValue("port", out var port) && port is long n && n > 0 && n <= 65535 &&
               ReadString(web, "user").Length > 0 && ReadString(web, "password").Length > 0;
    }

    private static bool IsCompatible(TomlTable proxy, string domain)
    {
        var domains = ReadDomains(proxy);
        return ReadString(proxy, "type") == "https" && ReadString(proxy, "subdomain").Length == 0 &&
            domains.Length == 1 && string.Equals(domains[0].TrimEnd('.'), domain, StringComparison.OrdinalIgnoreCase) &&
            proxy.TryGetValue("plugin", out var p) && p is TomlTable plugin && ReadString(plugin, "type") == "https2http";
    }

    private static TomlTable Parse(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) throw new InvalidOperationException("FRP 配置为空。");
        try { return Toml.ToModel(input.TrimStart('\uFEFF')); }
        catch (Exception) { throw new InvalidOperationException("FRP TOML 无法解析；原文件未修改。"); }
    }

    private static string ReadString(TomlTable table, string key) =>
        table.TryGetValue(key, out var v) && v is string s ? s : "";

    private static string[] ReadDomains(TomlTable table)
    {
        if (!table.TryGetValue("customDomains", out var value)) return Array.Empty<string>();
        if (value is not TomlArray array || array.Any(x => x is not string))
            throw new InvalidOperationException("FRP customDomains 格式无法安全识别。");
        return array.Cast<string>().ToArray();
    }

    private static Dictionary<string, object> SnapshotUnrelated(TomlTable model, string proxyName)
    {
        var result = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var item in model)
        {
            if (item.Key == "proxies" && item.Value is TomlTableArray proxies)
            {
                var remaining = proxies.Where(p => ReadString(p, "name") != proxyName).ToArray();
                if (remaining.Length > 0) result[item.Key] = remaining;
            }
            else result[item.Key] = item.Value!;
        }
        return result;
    }

    private static bool SameValue(object? a, object? b)
    {
        if (a is IDictionary<string, object> left && b is IDictionary<string, object> right)
            return left.Count == right.Count && left.All(item =>
                right.TryGetValue(item.Key, out var value) && SameValue(item.Value, value));
        if (a is IEnumerable l && a is not string && b is IEnumerable r && b is not string)
        {
            var x = l.Cast<object?>().ToArray();
            var y = r.Cast<object?>().ToArray();
            return x.Length == y.Length && x.Zip(y, SameValue).All(same => same);
        }
        return Equals(a, b);
    }
}
