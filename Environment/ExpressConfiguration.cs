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
    public int PressureSeconds { get; set; } = 60;
    public int DrainSeconds { get; set; } = 300;
    public int HealthSeconds { get; set; } = 15;

    internal static string Root => Path.Combine(ComponentPaths.ApplicationRoot, "IIS Express", "Plus");
    internal static string Config => Path.Combine(Root, "sites.json");
    internal static string Logs => Path.Combine(Root, "logs");
    // AtomicFile replaces the pathname. Keep the old snapshot readable during the rename.
    internal static string ReadSnapshot(string path)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                return reader.ReadToEnd();
            }
            catch (Exception error) when (attempt < 5 &&
                (error is FileNotFoundException or UnauthorizedAccessException ||
                 error is IOException && (error.HResult & 0xffff) is 32 or 33))
            {
                Thread.Sleep(10);
            }
        }
    }
    internal static string Status => Path.Combine(Logs, "status.json");
    internal static string Engine => Path.Combine(Root, "runtime");
    internal static string Bin(int bits) => Path.Combine(Engine, bits == 64 ? "IIS Express" : "WowOnly");
    internal static string Read() => File.Exists(Config) ? File.ReadAllText(Config) : "{}";
    internal static ExpressConfiguration Parse(string text) =>
        JsonSerializer.Deserialize<ExpressConfiguration>(text) ?? throw new InvalidDataException("配置为空。");
    internal ExpressConfiguration CloneDraft()
    {
        var copy = Parse(Serialize());
        foreach (var pair in Apps.Zip(copy.Apps, (source, target) => new { source, target }))
            pair.target.Pending = pair.source.Pending;
        return copy;
    }
    internal string Serialize() => JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
    internal IEnumerable<ExpressApp> Apps
    {
        get
        {
            foreach (var site in Sites)
                foreach (var app in site.Applications)
                {
                    app.Owner = site;
                    yield return app;
                }
        }
    }
    internal IEnumerable<int> Ports => Sites.Select(site => site.Port).Concat(Apps.Select(app => app.Backend));
    internal IEnumerable<int> AllocatedPorts => Ports.Concat(Apps.Select(a => a.Standby).Where(p => p > 0));
    internal static ExpressConfiguration ReadForRouting()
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

    internal static HashSet<int> Reserved() => ReadForRouting().AllocatedPorts.ToHashSet();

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
        if (PressureSeconds is < 5 or > 3600 || DrainSeconds is < 5 or > 3600)
            throw new InvalidDataException("持续高内存和连接等待时间须为 5–3600 秒。");
        if (MemoryMb is < 64 or > 1048576 || RecycleMinutes is < 0 or > 525600 || HealthSeconds is < 5 or > 300)
            throw new InvalidDataException("内存上限至少 64 MB，回收间隔 0–525600 分钟，探测间隔 5–300 秒。");
        if (Sites.Count > 256 || Apps.Count() > 512) throw new InvalidDataException("最多支持 256 个网站、512 个应用。");
        var products = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var site in Sites)
        {
            if (site.MemoryMb is < 64 or > 1048576 || site.RecycleMinutes is < 0 or > 525600 ||
                site.TimeoutSeconds is < 1 or > 86400)
                throw new InvalidDataException("网站内存须为 64–1048576 MB，回收周期为 0–525600 分钟，超时为 1–86400 秒。");
            if (!string.IsNullOrWhiteSpace(site.WarmupPath))
            {
                var page = site.WarmupPath.Trim();
                if (!page.StartsWith("/") || page.StartsWith("//") || page.Contains('\\') || page.Contains('#') ||
                    page.Any(char.IsControl) || !Uri.TryCreate("http://localhost" + page, UriKind.Absolute, out var url) ||
                    url.Host != "localhost")
                    throw new InvalidDataException("预热地址须为站内路径，例如 /home.aspx。");
                site.WarmupPath = url.PathAndQuery;
            }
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
                app.Owner = site;
                if (app.Account.Length > 0 && !Regex.IsMatch(app.Account, @"\A[\p{L}\p{N}_-][\p{L}\p{N}_.-]{0,19}\z"))
                    throw new InvalidDataException("运行身份请填写本机普通用户名称。");
                _ = app.WritePaths(requireFolders).ToArray();
                if (app.ProductId is { Length: > 0 } id && !products.Add(id))
                    throw new InvalidDataException($"产品 {app.ProductId} 重复绑定。");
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
        foreach (var app in Apps)
        {
            if (!app.Owner!.Rolling) app.Standby = 0;
            else if (app.Standby is < 18080 or >= 49152 || !used.Add(app.Standby) || !available(app.Standby))
                app.Standby = Next();
        }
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
             !MySqlOwnership.IsSameOrUnder(folder, ComponentPaths.WebRoot) &&
             !PathUtil.PathsEqual(folder, Path.Combine(ComponentPaths.RuntimeRoot, "IISRoot"))) ||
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
        if (first.Owner?.DirectNginx == true)
        {
            var filter = xml.Root.Element("system.webServer")!.Element("security")!.Element("ipSecurity")!;
            filter.SetAttributeValue("allowUnlisted", false);
            foreach (var address in new[] { "127.0.0.1", "::1" })
                filter.Add(new XElement("add", new XAttribute("ipAddress", address), new XAttribute("allowed", true)));
        }
        var sites = host.Element("sites")!;
        sites.Elements("site").Remove();
        sites.Element("applicationDefaults")!.SetAttributeValue("applicationPool", "Plus");
        var log = sites.Element("siteDefaults")!.Element("logFile")!;
        log.SetAttributeValue("enabled", true);
        log.SetAttributeValue("period", "Daily");
        log.SetAttributeValue("logFormat", "W3C");
        log.SetAttributeValue("logExtFileFlags", "Date,Time,ClientIP,ServerIP,Method,UriStem,HttpStatus,HttpSubStatus,Win32Status,TimeTaken,ServerPort,UserAgent");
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
            if (app.Clr != "None")
            {
                var cache = Path.Combine(logs, group.Key, "aspnet", app.Backend.ToString());
                Directory.CreateDirectory(cache);
                xml.Root.Add(new XElement("location", new XAttribute("path", "app" + app.Backend + app.Path.TrimEnd('/')),
                    new XElement("system.web", new XElement("compilation", new XAttribute("tempDirectory", cache)))));
            }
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
    public string? ProductId { get; set; }
    public int Bits { get; set; } = 64;
    public string Clr { get; set; } = "v4.0";
    public string Pipeline { get; set; } = "Integrated";
    public int Backend { get; set; }
    public int Standby { get; set; }
    public ObservableCollection<ExpressMount> Directories { get; set; } = new();
    public string PoolName { get; set; } = "";
    public string Account { get; set; } = "";
    internal byte[]? Pending { get; set; }
    public string CredentialId { get; set; } = "";
    public string Writable { get; set; } = "";
    internal ExpressSite? Owner { get; set; }
    internal string Key => $"x{Bits}-{Clr}-{Pipeline}" +
        (PoolName.Length > 0 ? "-pool" + FileUtil.Sha256Hex(PoolName.ToUpperInvariant()).Substring(0, 10) : "") +
        (Owner?.Isolated == true ? "-site" + Owner.Port : "") +
        (Account.Length > 0 ? "-" + FileUtil.Sha256Hex(Account.ToUpperInvariant() + "|" + CredentialId).Substring(0, 12) : "");

    internal IEnumerable<string> WritePaths(bool requireFolders)
    {
        foreach (var entry in Writable.Split(new[] { ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var name = entry.Trim().Replace('/', '\\');
            if (name.Length == 0) continue;
            if (name.Split('\\').Any(s => !Regex.IsMatch(s, @"\A[\p{L}\p{N}_-][\p{L}\p{N} _.\-]*\z") ||
                s.EndsWith(".") || s.EndsWith(" ")) || Regex.IsMatch(name, @"(?i)^(bin|app_code|app_globalresources)(\\|$)"))
                throw new InvalidDataException($"请指定应用内的数据子目录：{name}");
            var directory = System.IO.Path.GetFullPath(System.IO.Path.Combine(Folder, name));
            if (!MySqlOwnership.IsSameOrUnder(directory, Folder) || PathUtil.PathsEqual(directory, Folder))
                throw new InvalidDataException("可写目录不能越过应用根目录。");
            if (requireFolders && !Directory.Exists(directory)) throw new DirectoryNotFoundException(directory);
            if (Directory.Exists(directory)) WebDirectorySecurity.RejectReparseAncestors(directory);
            yield return directory;
        }
    }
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
    public bool DirectNginx { get; set; }
    public bool SmoothRecycle { get; set; }
    internal bool Rolling => DirectNginx && SmoothRecycle;
    public bool Dedicated { get; set; }
    public int? MemoryMb { get; set; }
    public int? RecycleMinutes { get; set; }
    public int TimeoutSeconds { get; set; } = 600;
    public string WarmupPath { get; set; } = "";
    internal bool Isolated => DirectNginx || Dedicated || MemoryMb.HasValue || RecycleMinutes.HasValue || Applications.Any(a => a.Account.Length > 0);

    internal ExpressSite Copy(IEnumerable<ExpressSite> existing)
    {
        var copy = JsonSerializer.Deserialize<ExpressSite>(JsonSerializer.Serialize(this))!;
        var suffix = 1;
        var prefix = Name.Substring(0, Math.Min(50, Name.Length));
        do { copy.Name = prefix + "-copy" + suffix++; }
        while (existing.Any(s => s.Name.Equals(copy.Name, StringComparison.OrdinalIgnoreCase)));
        copy.Port = 0;
        copy.LocalOnly = true;
        copy.Publish = false;
        copy.ImportKey = "";
        foreach (var app in copy.Applications)
        {
            app.ProductId = null;
            app.Backend = app.Standby = 0;
            app.CredentialId = "";
        }
        return copy;
    }
    public ObservableCollection<ExpressApp> Applications { get; set; } = new() { new ExpressApp() };
}
