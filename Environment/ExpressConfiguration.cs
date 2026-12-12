using System.Collections.ObjectModel;
using System.IO;
using System.ComponentModel;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace MCPanel;

internal sealed class ExpressConfiguration
{
    public ObservableCollection<ExpressSite> Sites { get; set; } = new();
    public int MemoryMb { get; set; } = 1024;
    public int RecycleMinutes { get; set; }
    public int HealthSeconds { get; set; } = 15;

    internal static string Root => Path.Combine(ComponentPaths.ApplicationRoot, "IIS Express", "Plus");
    internal static string Config => Path.Combine(Root, "sites.json");
    internal static string Logs => Path.Combine(Root, "logs");
    internal static string Status => Path.Combine(Logs, "status.json");
    internal static string Engine => Path.Combine(Root, "runtime");
    internal static string Bin(int bits) => Path.Combine(Engine, bits == 64 ? "IIS Express" : "WowOnly");
    internal static string Read() => File.Exists(Config) ? File.ReadAllText(Config) : "{}";
    internal static ExpressConfiguration Parse(string text) =>
        JsonSerializer.Deserialize<ExpressConfiguration>(text) ?? throw new InvalidDataException("配置为空。");
    internal string Serialize() => JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
    internal IEnumerable<ExpressApp> Apps => Sites.SelectMany(site => site.Applications);
    internal IEnumerable<int> Ports => Sites.Select(site => site.Port).Concat(Apps.Select(app => app.Backend));
    private static ExpressConfiguration ReadForRouting()
    {
        try
        {
            var settings = Parse(Read());
            _ = settings.Ports.ToArray();
            return settings;
        }
        catch (Exception error)
        {
            PanelLog.Write(PanelLog.WorkLog("express-install.log"), "读取 IIS Express 端口失败", error);
            return new();
        }
    }

    internal static HashSet<int> Reserved() => ReadForRouting().Ports.ToHashSet();

    internal static IEnumerable<NginxProductProxyService.ProductRoute> Routes() =>
        ReadForRouting().Sites.Where(site => site.Publish && !site.LocalOnly)
            .Select(site => new NginxProductProxyService.ProductRoute("express-" + site.Name, "/" + site.Name + "/", site.Port, StripPrefix: true));

    internal static HashSet<int> OtherPorts()
    {
        var ports = SystemProbe.GetActiveTcpPorts(throwOnError: true);
        ports.UnionWith(new[] { 80, 443, AccountApiManagerService.ReservedPort() });
        var nginx = NginxRuntimeManager.LoadOptions();
        if (nginx != null)
        {
            ports.Add(nginx.ListenPort);
            ports.UnionWith(nginx.Rules.SelectMany(rule => new[] { rule.ListenPort, rule.HttpsPort }));
        }
        if (new ComponentLocator().FindNginxExecutable() is { } exe)
            ports.UnionWith(NginxRuntimeManager.ReadConfiguredListenPorts(Path.GetDirectoryName(exe)!));
        var iis = Path.Combine(Environment.SystemDirectory, "inetsrv", "config", "applicationHost.config");
        if (File.Exists(iis))
        {
            foreach (var binding in XDocument.Load(iis).Descendants("binding"))
            {
                var parts = ((string?)binding.Attribute("bindingInformation") ?? "").Split(':');
                if (parts.Length >= 2 && int.TryParse(parts[parts.Length - 2], out var port)) ports.Add(port);
            }
        }
        if (new ComponentLocator().FindTomcatRoot() is { } tomcat)
            ports.UnionWith(TomcatRuntimeProbe.ReadHttpPorts(tomcat));
        return ports;
    }

    internal void ValidateAndAssign(HashSet<int> used, Func<int, bool> available, bool requireFolders = true)
    {
        if (MemoryMb is < 64 or > 1048576 || RecycleMinutes is < 0 or > 525600 || HealthSeconds is < 5 or > 300)
            throw new InvalidDataException("内存上限至少 64 MB，回收间隔 0–525600 分钟，探测间隔 5–300 秒。");
        if (Sites.Count > 256 || Apps.Count() > 512) throw new InvalidDataException("最多支持 256 个网站、512 个应用。");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var site in Sites)
        {
            if (site.LocalOnly && site.Publish)
                throw new InvalidDataException("仅本机访问的网站不能同时启用全局域名。");
            if (site.Publish && !Regex.IsMatch(site.Name, @"\A[A-Za-z0-9][A-Za-z0-9_-]{0,62}\z"))
                throw new InvalidDataException("全局域名路径须以字母或数字开头，只能包含字母、数字、下划线和短横线。");
            if (!Regex.IsMatch(site.Name, @"\A[\p{L}\p{N}][\p{L}\p{N} _.-]{0,62}\z") || site.Name != site.Name.Trim() || !names.Add(site.Name))
                throw new InvalidDataException("站点名须唯一，以文字或数字开头，可含空格、点、下划线和短横线。");
            if (site.Port != 0 && (site.Port is < 1024 or > 65535 || !used.Add(site.Port) || !available(site.Port)))
                throw new InvalidDataException($"端口 {site.Port} 无效或已占用，填 0 可自动分配。");
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var app in site.Applications)
            {
                ValidateMount(app, paths, requireFolders);
                if (app.Bits is not (32 or 64) || app.Clr is not ("v4.0" or "v2.0" or "None") ||
                    app.Pipeline is not ("Integrated" or "Classic"))
                    throw new InvalidDataException("应用程序池设置无效。");
                var aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "/" };
                foreach (var alias in app.Directories) ValidateMount(alias, aliases, requireFolders);
            }
            if (!paths.Contains("/")) throw new InvalidDataException($"{site.Name} 需要一个路径为 / 的根应用。");
        }

        int Next()
        {
            for (var port = 18080; port < 49152; port++)
                if (used.Add(port) && available(port)) return port;
            throw new InvalidOperationException("没有可分配的端口。");
        }
        foreach (var site in Sites.Where(site => site.Port == 0)) site.Port = Next();
        foreach (var app in Apps)
            if (app.Backend is < 18080 or >= 49152 || !used.Add(app.Backend) || !available(app.Backend)) app.Backend = Next();
    }

    private static void ValidateMount(ExpressMount mount, HashSet<string> paths, bool requireFolders)
    {
        if (mount.Path != "/" && !Regex.IsMatch(mount.Path, @"\A(?:/[A-Za-z0-9_~-][A-Za-z0-9_.~-]*)+\z") || !paths.Add(mount.Path))
            throw new InvalidDataException($"路径 {mount.Path} 重复或无效，请填写 / 或 /app 这样的路径。");
        if (!Regex.IsMatch(mount.Folder, @"\A[A-Za-z]:[\\/]") || mount.Folder.Contains('%'))
            throw new InvalidDataException("请选择现有本地网站目录。");
        var folder = Path.GetFullPath(mount.Folder).TrimEnd('\\');
        if (folder.Length <= 3 || (requireFolders && !Directory.Exists(folder)) ||
            MySqlOwnership.IsSameOrUnder(ComponentPaths.ApplicationRoot, folder) ||
            (MySqlOwnership.IsSameOrUnder(folder, ComponentPaths.ApplicationRoot) &&
             !MySqlOwnership.IsSameOrUnder(folder, ComponentPaths.WebRoot)) ||
            MySqlOwnership.IsSameOrUnder(folder, Environment.GetFolderPath(Environment.SpecialFolder.Windows)))
            throw new InvalidDataException($"网站目录无效或属于受保护目录：{folder}");
        if (Directory.Exists(folder)) WebDirectorySecurity.RejectReparseAncestors(folder);
        mount.Folder = folder;
    }

    internal static string Generate(string home, IGrouping<string, ExpressApp> group, string bin, string logs)
    {
        var config = Path.Combine(home, "config");
        Directory.CreateDirectory(config);
        Directory.CreateDirectory(Path.Combine(home, "empty"));
        var template = Path.Combine(bin, "config", "templates", "PersonalWebServer");
        foreach (var file in new[] { "aspnet.config", "redirection.config" })
            File.Copy(Path.Combine(template, file), Path.Combine(config, file), true);
        var xml = XDocument.Load(Path.Combine(template, "applicationhost.config"));
        var host = xml.Root!.Element("system.applicationHost")!;
        var pools = host.Element("applicationPools")!;
        var first = group.First();
        pools.Elements("add").Remove();
        pools.AddFirst(new XElement("add", new XAttribute("name", "Plus"),
            new XAttribute("managedRuntimeVersion", first.Clr == "None" ? "" : first.Clr),
            new XAttribute("managedPipelineMode", first.Pipeline),
            new XAttribute("CLRConfigFile", @"%IIS_USER_HOME%\config\aspnet.config")));
        var sites = host.Element("sites")!;
        sites.Elements("site").Remove();
        sites.Element("applicationDefaults")!.SetAttributeValue("applicationPool", "Plus");
        var log = sites.Element("siteDefaults")!.Element("logFile")!;
        log.SetAttributeValue("enabled", true);
        log.SetAttributeValue("directory", Path.Combine(logs, group.Key));
        XElement DirectoryNode(string path, string folder) => new("virtualDirectory",
            new XAttribute("path", path), new XAttribute("physicalPath", folder));
        foreach (var app in group)
        {
            var application = new XElement("application", new XAttribute("path", app.Path),
                DirectoryNode("/", app.Folder), app.Directories.Select(d => DirectoryNode(d.Path, d.Folder)));
            var site = new XElement("site", new XAttribute("id", app.Backend), new XAttribute("name", "app" + app.Backend),
                new XAttribute("serverAutoStart", true), application,
                new XElement("bindings", new XElement("binding", new XAttribute("protocol", "http"),
                    new XAttribute("bindingInformation", $"*:{app.Backend}:localhost"))));
            if (app.Path != "/") site.AddFirst(new XElement("application", new XAttribute("path", "/"),
                DirectoryNode("/", Path.Combine(home, "empty"))));
            sites.AddFirst(site);
        }
        var fileName = Path.Combine(config, "applicationhost.config");
        xml.Save(fileName);
        return fileName;
    }
}

internal class ExpressMount : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    private string _label = "/";
    public string Path
    {
        get => _label;
        set { _label = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Path))); }
    }
    public string Folder { get; set; } = "";
}

internal sealed class ExpressApp : ExpressMount
{
    public int Bits { get; set; } = 64;
    public string Clr { get; set; } = "v4.0";
    public string Pipeline { get; set; } = "Integrated";
    public int Backend { get; set; }
    public ObservableCollection<ExpressMount> Directories { get; set; } = new();
    internal string Key => $"x{Bits}-{Clr}-{Pipeline}";
}

internal sealed class ExpressSite : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    private string _label = "";
    public string Name
    {
        get => _label;
        set { _label = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name))); }
    }
    public int Port { get; set; }
    public bool Publish { get; set; }
    public bool LocalOnly { get; set; }
    public string ImportKey { get; set; } = "";
    public ObservableCollection<ExpressApp> Applications { get; set; } = new() { new ExpressApp() };
}
