using System.IO;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace MCPanel;

internal sealed record ExpressCandidate(ExpressSite Site, string Source, string Note)
{
    public string Label => $"{Site.Name}   ·   {(Site.Port == 0 ? "自动端口" : Site.Port.ToString())}   ·   {Source}";
}

internal sealed class ExpressSiteDiscovery
{
    public List<ExpressCandidate> Candidates { get; } = new();
    public List<string> Warnings { get; } = new();

    internal static IEnumerable<string> Locations(string root, string documents)
    {
        foreach (var home in new[] { Path.Combine(root, "IIS Express"), Path.Combine(root, "IISExpress"), root })
        {
            yield return Path.Combine(home, "config", "applicationhost.config");
            yield return Path.Combine(home, "applicationhost.config");
        }
        if (!string.IsNullOrWhiteSpace(documents))
            yield return Path.Combine(documents, "IISExpress", "config", "applicationhost.config");
    }

    internal static ExpressSiteDiscovery Scan(IEnumerable<string> paths, ExpressConfiguration current, HashSet<int> occupied)
    {
        var result = new ExpressSiteDiscovery();
        var names = current.Sites.Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var known = current.Sites.Select(s => s.ImportKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ports = new HashSet<int>(occupied);
        ports.UnionWith(current.Ports);
        foreach (var path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(path)) continue;
            try
            {
                using var stream = File.OpenRead(path);
                using var reader = XmlReader.Create(stream, new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 8388608
                });
                var host = XDocument.Load(reader).Root?.Element("system.applicationHost");
                var sites = host?.Element("sites") ?? throw new InvalidDataException("未找到 sites 配置。");
                var pools = host!.Element("applicationPools");
                foreach (var node in sites.Elements("site"))
                {
                    string name = ((string?)node.Attribute("name") ?? "").Trim();
                    string key = FileUtil.Sha256Hex(Path.GetFullPath(path).ToUpperInvariant() + "|" +
                        ((string?)node.Attribute("id") ?? name));
                    if (known.Contains(key)) continue;
                    try
                    {
                        if (names.Contains(name)) throw new InvalidDataException("站点同名，未覆盖。");
                        var site = ReadSite(node, pools, path, name, out var note);
                        site.ImportKey = key;
                        if (site.Port < 1024 || ports.Contains(site.Port))
                        {
                            note += $"原端口 {site.Port} 已占用或受限，应用时将自动分配。";
                            site.Port = 0;
                        }
                        var check = new ExpressConfiguration { Sites = { site } };
                        ExpressConfiguration.Parse(check.Serialize()).ValidateAndAssign(new(), _ => true);
                        names.Add(name);
                        ports.Add(site.Port);
                        result.Candidates.Add(new(site, path, note));
                    }
                    catch (Exception error) { result.Warnings.Add($"{path} · {name}：{error.Message}"); }
                }
            }
            catch (Exception error) { result.Warnings.Add($"{path}：{error.Message}"); }
        }
        return result;
    }

    private static ExpressSite ReadSite(XElement node, XElement? pools, string source, string name, out string note)
    {
        var bindings = node.Element("bindings")?.Elements("binding").ToArray() ?? [];
        var http = bindings.Where(b => string.Equals((string?)b.Attribute("protocol"), "http", StringComparison.OrdinalIgnoreCase)).ToList();
        if (http.Count != 1)
            throw new InvalidDataException("需要一个 HTTP 绑定，纯 HTTPS 或多个 HTTP 绑定需单独配置。");
        note = bindings.Length > 1 ? "只导入 HTTP 端口，其他绑定和证书不会自动迁移。" : "";
        var binding = (string?)http[0].Attribute("bindingInformation") ?? "";
        var match = Regex.Match(binding, @"^.*:(\d+):[^:]*$");
        if (!match.Success || !int.TryParse(match.Groups[1].Value, out var port) || port is < 1 or > 65535)
            throw new InvalidDataException("HTTP 端口无效。");

        var home = new DirectoryInfo(Path.GetDirectoryName(source)!);
        if (home.Name.Equals("config", StringComparison.OrdinalIgnoreCase)) home = home.Parent ?? home;
        string Folder(XElement mount)
        {
            if (mount.Attribute("userName") != null || mount.Attribute("password") != null)
                throw new InvalidDataException("虚拟目录使用独立凭据，无法直接迁移。");
            var value = (string?)mount.Attribute("physicalPath") ?? "";
            value = Regex.Replace(value, "%IIS_USER_HOME%", _ => home.FullName, RegexOptions.IgnoreCase);
            value = Regex.Replace(value, "%IIS_SITES_HOME%", _ => Path.Combine((home.Parent ?? home).FullName, "My Web Sites"), RegexOptions.IgnoreCase);
            return Environment.ExpandEnvironmentVariables(value);
        }

        var site = new ExpressSite { Name = name, Port = port, LocalOnly = true, Applications = new() };
        foreach (var app in node.Elements("application"))
        {
            var poolName = (string?)app.Attribute("applicationPool")
                ?? (string?)node.Element("applicationDefaults")?.Attribute("applicationPool")
                ?? (string?)node.Parent?.Element("applicationDefaults")?.Attribute("applicationPool");
            var pool = pools?.Elements("add").FirstOrDefault(p => string.Equals((string?)p.Attribute("name"), poolName, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(poolName) && pool == null) throw new InvalidDataException($"找不到应用池 {poolName}。");
            string Setting(string key, string fallback) => (string?)pool?.Attribute(key)
                ?? (string?)pools?.Element("applicationPoolDefaults")?.Attribute(key) ?? fallback;
            var mounts = app.Elements("virtualDirectory").ToArray();
            var root = mounts.SingleOrDefault(m => (string?)m.Attribute("path") == "/")
                ?? throw new InvalidDataException("应用缺少根虚拟目录。");
            var clr = Setting("managedRuntimeVersion", "v4.0");
            var model = new ExpressApp
            {
                Path = (string?)app.Attribute("path") ?? "",
                Folder = Folder(root),
                Clr = clr == "" ? "None" : clr,
                Pipeline = Setting("managedPipelineMode", "Integrated"),
                Bits = Setting("enable32BitAppOnWin64", "false").Equals("true", StringComparison.OrdinalIgnoreCase) ? 32 : 64
            };
            foreach (var mount in mounts.Where(m => m != root))
                model.Directories.Add(new ExpressMount { Path = (string?)mount.Attribute("path") ?? "", Folder = Folder(mount) });
            site.Applications.Add(model);
        }
        return site;
    }
}
