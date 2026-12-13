using System.IO;
using System.Text.RegularExpressions;

namespace MCPanel;

// A snapshot of logical loopback endpoints. Persisted rules always keep the
// stable site address, so switching modes never edits an operator's rule.
internal sealed record NginxUpstream(string Location, string Target, int? DirectPort = null, int TimeoutSeconds = 600, int MonitorPort = 0, int Standby = 0);

internal sealed class NginxUpstreams
{
    private readonly Dictionary<int, string> _mapping = new();
    internal string Mapping(int port) => _mapping[port];
    private readonly Dictionary<int, int> _spares = new();
    private readonly Dictionary<int, (Dictionary<string, int> Paths, int Timeout)> _sites = new();

    internal static NginxUpstreams From(ExpressConfiguration configuration)
    {
        var map = new NginxUpstreams();
        foreach (var site in configuration.Sites.Where(s => s.DirectNginx))
        {
            if (site.Port <= 0) continue;
            if (site.Rolling) map._mapping[site.Port] = ExpressRotation.MappingId(site);
            var paths = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var app in site.Applications)
            {
                if (app.Backend is < 18080 or >= 49152 || app.Backend == site.Port ||
                    !Regex.IsMatch(app.Path, @"\A/(?:[A-Za-z0-9_~-][A-Za-z0-9_.~-]*(?:/[A-Za-z0-9_~-][A-Za-z0-9_.~-]*)*)?\z"))
                    throw new InvalidDataException($"网站 {site.Name} 的直连映射无效，请重新应用配置。");
                paths.Add(app.Path, app.Backend);
                if (site.Rolling)
                {
                    if (app.Standby is < 18080 or >= 49152 || app.Standby == app.Backend)
                        throw new InvalidDataException("平滑回收备用端口尚未分配，请保存并应用。");
                    map._spares.Add(app.Backend, app.Standby);
                }
            }
            if (!paths.ContainsKey("/")) throw new InvalidDataException($"网站 {site.Name} 缺少根应用。");
            map._sites.Add(site.Port, (paths, site.TimeoutSeconds));
        }
        return map;
    }

    internal IEnumerable<NginxUpstream> Resolve(NginxProxyRule rule)
    {
        if (!Uri.TryCreate(rule.ProxyTarget, UriKind.Absolute, out var uri) || uri.Scheme != "http" ||
            !uri.IsLoopback || !_sites.TryGetValue(uri.Port, out var site))
        {
            yield return new(rule.LocationPath, rule.ProxyTarget);
            yield break;
        }
        var apps = site.Paths;
        var slash = rule.ProxyTarget.IndexOf('/', "http://".Length);
        var suffix = slash < 0 ? "" : rule.ProxyTarget.Substring(slash);
        var path = (suffix.Length == 0 ? rule.LocationPath : uri.AbsolutePath).TrimEnd('/');
        var selected = apps.Keys.Where(p => p == "/" || path.Equals(p, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(p + "/", StringComparison.OrdinalIgnoreCase)).OrderByDescending(p => p.Length).First();
        int Spare(int backend) => _spares.TryGetValue(backend, out var spare) ? spare : 0;
        var port = apps[selected];
        yield return new(rule.LocationPath, $"http://127.0.0.1:{port}{suffix}", port, site.Timeout, uri.Port, Spare(port));
        var prefix = path + "/";
        foreach (var item in apps.Where(p => p.Key != "/" && p.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
        {
            var location = rule.LocationPath.TrimEnd('/') + "/" + item.Key.Substring(prefix.Length) + "/";
            yield return new(location, $"http://127.0.0.1:{item.Value}{item.Key}/", item.Value, site.Timeout, uri.Port, Spare(item.Value));
        }
    }
}
