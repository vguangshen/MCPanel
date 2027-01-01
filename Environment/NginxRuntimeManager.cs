using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MCPanel;

public sealed class NginxRuntimeOptions
{
    public int ListenPort { get; set; } = NginxRuntimeManager.DefaultListenPort;
    public bool ProxyEnabled { get; set; } = true;
    public string ProxyTarget { get; set; } = "http://127.0.0.1:9287";
    public List<NginxProxyRule> Rules { get; set; } = [];
    public GlobalWebsiteBindingProfile? GlobalWebsiteBinding { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;

    public IEnumerable<NginxProxyRule> EnabledRules => Rules.Where(rule => rule.Enabled);

    public string Summary
    {
        get
        {
            var enabled = EnabledRules.ToArray();
            if (enabled.Length == 0)
            {
                return $"监听端口：{ListenPort}，反向代理未启用。";
            }

            var ports = string.Join("、", NginxRuntimeManager.GetEffectiveListenPorts(this));
            return $"已配置 {enabled.Length} 条反向代理规则，监听端口：{ports}。";
        }
    }
}

public sealed class NginxProxyRule
{
    public bool Enabled { get; set; } = true;
    public string Name { get; set; } = "本地服务";
    public int ListenPort { get; set; } = NginxRuntimeManager.DefaultListenPort;
    public string ServerName { get; set; } = "localhost";
    public string LocationPath { get; set; } = "/";
    public string ProxyTarget { get; set; } = "http://127.0.0.1:9287";
    public bool WebSocket { get; set; } = true;
    public string? ManagedProductId { get; set; }
    public string? ManagedWebsiteId { get; set; }
    public bool SslEnabled { get; set; }
    public int HttpsPort { get; set; } = 443;
    public string SslCertificatePath { get; set; } = string.Empty;
    public string SslCertificateKeyPath { get; set; } = string.Empty;
    public bool RedirectHttpToHttps { get; set; }
    public int MaxRateKbps { get; set; }
}

public static class NginxRuntimeManager
{
    public const string VersionDirectoryName = EnvironmentComponentCatalog.NginxDirectoryName;
    public const int DefaultListenPort = 72;

    private static readonly int[] PreferredPorts = [DefaultListenPort, 80, 8088, 8080, 8090, 8099, 18080];
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly Regex ListenDirectiveRegex = new(
        @"(?im)(?:^|[;{}])\s*listen\s+(?:(?:\[[^\]]+\]|[A-Za-z0-9_.-]+|\*)\:)?(?<port>\d+)\b",
        RegexOptions.Compiled);
    private static readonly Regex IncludeDirectiveRegex = new(
        @"(?im)(?:^|[;{}])\s*include\s+(?<path>[^;#]+);",
        RegexOptions.Compiled);

    private static string StateDirectory => ComponentPaths.RuntimeStateRoot;
    internal static string StateFile => Path.Combine(StateDirectory, "nginx-runtime.json");

    public static string? FindNginxExe(string runtimeRoot)
    {
        var preferred = Path.Combine(runtimeRoot, VersionDirectoryName, "nginx.exe");
        if (File.Exists(preferred))
        {
            return preferred;
        }

        if (!Directory.Exists(runtimeRoot))
        {
            return null;
        }

        // Runtime also contains SQL Server data directories. Do not recursively
        // enumerate the whole tree: SQL Server intentionally restricts folders
        // such as MSSQL\Backup, and an unrelated ACL must never break Nginx or
        // environment-state detection.
        try
        {
            var direct = Path.Combine(runtimeRoot, "nginx.exe");
            if (File.Exists(direct))
            {
                return direct;
            }

            foreach (var directory in Directory.EnumerateDirectories(runtimeRoot, "*", SearchOption.TopDirectoryOnly))
            {
                var candidate = Path.Combine(directory, "nginx.exe");
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }
        catch (UnauthorizedAccessException)
        {
            // An inaccessible sibling directory is not evidence that Nginx is absent.
        }
        catch (IOException)
        {
            // A transient filesystem error must not make the panel report an install failure.
        }

        return null;
    }

    public static IReadOnlyList<int> BuildPortCandidates()
    {
        var ports = new List<int>();
        var saved = LoadOptions()?.ListenPort;
        if (saved is > 0)
        {
            ports.Add(saved.Value);
        }

        ports.AddRange(PreferredPorts);
        // Never the Account API port, even while the API is switched off.
        var reserved = AccountApiManagerService.ReservedPort();
        var express = ExpressConfiguration.Reserved();
        return ports.Distinct().Where(port => port is > 0 and <= 65535 && port != reserved && !express.Contains(port)).ToArray();
    }

    public static bool IsPortBindFailure(string text)
    {
        return text.Contains("bind()", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("10013", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("10048", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("forbidden by its access permissions", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("Only one usage of each socket address", StringComparison.OrdinalIgnoreCase);
    }

    public static void CleanConfigFiles(string nginxRoot)
    {
        var confDirectory = Path.Combine(nginxRoot, "conf");
        if (!Directory.Exists(confDirectory))
        {
            return;
        }

        foreach (var file in Directory.GetFiles(confDirectory, "*.conf", SearchOption.AllDirectories))
        {
            var bytes = File.ReadAllBytes(file);
            var hasUtf8Bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
            var text = File.ReadAllText(file, Encoding.UTF8);
            if (!hasUtf8Bom && !text.Contains('\uFEFF'))
            {
                continue;
            }

            AtomicFile.WriteAllText(file, text.Replace("\uFEFF", string.Empty, StringComparison.Ordinal), new UTF8Encoding(false));
        }
    }

    public static void WriteListenPort(string nginxRoot, int port)
    {
        var options = LoadOptions() ?? new NginxRuntimeOptions();
        options.ListenPort = port;
        if (options.Rules.Count == 0)
        {
            options.Rules.Add(CreateDefaultRule(port, options.ProxyTarget, options.ProxyEnabled));
        }
        else if (options.Rules.Count == 1)
        {
            options.Rules[0].ListenPort = port;
        }

        WriteManagedConfig(nginxRoot, options);
    }

    internal static string CustomPrefix(int port, string serverName) =>
        $"server-{port}-{FileUtil.Sha256Hex(serverName.ToLowerInvariant()).Substring(0, 12)}-";

    public static string WriteManagedConfig(string nginxRoot, NginxRuntimeOptions options)
    {
        var normalized = NormalizeOptions(options);
        ValidateOptions(normalized);
        var confDirectory = Path.Combine(nginxRoot, "conf");
        Directory.CreateDirectory(confDirectory);
        Directory.CreateDirectory(Path.Combine(confDirectory, "custom"));
        var confFile = Path.Combine(confDirectory, "nginx.conf");
        var backup = Path.Combine(confDirectory, "nginx.conf.before-custom");
        if (File.Exists(confFile) && !File.Exists(backup) && !File.ReadAllText(confFile).Contains("include custom/http-*.conf"))
            File.Copy(confFile, backup);
        var probe = "/.__mcgo_" + Guid.NewGuid().ToString("N");
        var config = BuildManagedConfig(normalized, probe, NginxUpstreams.From(ExpressConfiguration.Parse(ExpressConfiguration.Read())),
            HasCustomBodyLimit(confDirectory));
        if (File.Exists(confFile))
        {
            WebDirectorySecurity.RejectReparseAncestors(confDirectory);
            if ((File.GetAttributes(confFile) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Nginx 配置文件不能是链接。");
            ConfigurationHistory.Save(nginxRoot, path => File.Copy(confFile, Path.Combine(path, "nginx.conf")));
        }
        AtomicFile.WriteAllText(confFile, config, new UTF8Encoding(false));
        return probe;
    }

    public static NginxRuntimeOptions NormalizeOptions(NginxRuntimeOptions options)
    {
        var rules = options.Rules.Count > 0
            ? options.Rules.Select(NormalizeRule).ToList()
            : [CreateDefaultRule(options.ListenPort, options.ProxyTarget, options.ProxyEnabled)];

        // Keep the legacy summary/listen port independent from generated
        // global-domain routes, particularly the dedicated FRP listener.
        var legacy = rules.Where(rule => !GlobalWebsiteRoutePlanner.IsManagedRule(rule)).ToArray();
        var firstEnabled = legacy.FirstOrDefault(rule => rule.Enabled) ?? legacy.FirstOrDefault()
            ?? rules.FirstOrDefault(rule => rule.Enabled) ?? rules.First();
        return new NginxRuntimeOptions
        {
            ListenPort = firstEnabled.ListenPort,
            ProxyEnabled = rules.Any(rule => rule.Enabled),
            ProxyTarget = firstEnabled.ProxyTarget,
            Rules = rules,
            GlobalWebsiteBinding = options.GlobalWebsiteBinding,
            UpdatedAt = DateTimeOffset.Now
        };
    }

    public static NginxProxyRule CreateDefaultRule(int port = DefaultListenPort, string target = "http://127.0.0.1:9287", bool enabled = true)
    {
        return new NginxProxyRule
        {
            Enabled = enabled,
            Name = "本地服务",
            ListenPort = port is > 0 and <= 65535 ? port : DefaultListenPort,
            ServerName = "localhost",
            LocationPath = "/",
            ProxyTarget = NormalizeProxyTarget(target),
            WebSocket = true
        };
    }

    public static NginxProxyRule NormalizeRule(NginxProxyRule rule)
    {
        var location = string.IsNullOrWhiteSpace(rule.LocationPath) ? "/" : rule.LocationPath.Trim();
        if (!location.StartsWith('/'))
        {
            location = "/" + location;
        }

        return new NginxProxyRule
        {
            Enabled = rule.Enabled,
            Name = NormalizeLabel(rule.Name, "未命名规则"),
            ListenPort = rule.ListenPort,
            ServerName = string.IsNullOrWhiteSpace(rule.ServerName) ? "localhost" : rule.ServerName.Trim(),
            LocationPath = location,
            ProxyTarget = NormalizeProxyTarget(rule.ProxyTarget),
            WebSocket = rule.WebSocket,
            ManagedProductId = string.IsNullOrWhiteSpace(rule.ManagedProductId)
                ? null
                : rule.ManagedProductId!.Trim(),
            ManagedWebsiteId = string.IsNullOrWhiteSpace(rule.ManagedWebsiteId)
                ? null
                : rule.ManagedWebsiteId!.Trim(),
            SslEnabled = rule.SslEnabled,
            HttpsPort = rule.HttpsPort == 0 ? 443 : rule.HttpsPort,
            SslCertificatePath = (rule.SslCertificatePath ?? string.Empty).Trim(),
            SslCertificateKeyPath = (rule.SslCertificateKeyPath ?? string.Empty).Trim(),
            RedirectHttpToHttps = rule.SslEnabled && rule.RedirectHttpToHttps,
            MaxRateKbps = Math.Max(0, rule.MaxRateKbps)
        };
    }

    public static string NormalizeProxyTarget(string target)
    {
        var text = (target ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return "http://127.0.0.1:9287";
        }

        if (!text.Contains("://", StringComparison.Ordinal))
        {
            text = "http://" + text;
        }

        return text;
    }

    public static void ValidateOptions(NginxRuntimeOptions options)
    {
        if (ExpressConfiguration.Reserved().Overlaps(GetEffectiveListenPorts(options)))
            throw new InvalidOperationException("监听端口已分配给 IIS Express Plus。");
        if (options.Rules.Count == 0)
        {
            throw new InvalidOperationException("至少需要保留一条 Nginx 代理规则。");
        }

        var normalizedRules = options.Rules.Select(NormalizeRule).ToArray();
        var enabledRules = normalizedRules.Where(rule => rule.Enabled).ToArray();

        foreach (var rule in normalizedRules)
        {
            if (rule.ListenPort is <= 0 or > 65535)
            {
                throw new InvalidOperationException($"规则“{rule.Name}”的监听端口必须在 1 到 65535 之间。");
            }

            if (!rule.LocationPath.StartsWith('/'))
            {
                throw new InvalidOperationException($"规则“{rule.Name}”的路径必须以 / 开头。");
            }

            if (rule.LocationPath.IndexOfAny([';', '{', '}', '\r', '\n', '\t', ' ']) >= 0)
            {
                throw new InvalidOperationException($"规则“{rule.Name}”的代理路径不能包含空格或 Nginx 配置字符。");
            }

            if (string.IsNullOrWhiteSpace(rule.ServerName) ||
                rule.ServerName.IndexOfAny([';', '{', '}', '\"', '\r', '\n', '\t']) >= 0)
            {
                throw new InvalidOperationException($"规则“{rule.Name}”的域名格式无效。");
            }

            if (rule.Enabled &&
                (!Uri.TryCreate(rule.ProxyTarget, UriKind.Absolute, out var uri) ||
                 uri.Scheme is not ("http" or "https") ||
                 string.IsNullOrWhiteSpace(uri.Host) ||
                 rule.ProxyTarget.IndexOfAny([';', '{', '}', '\r', '\n', '\t', ' ']) >= 0))
            {
                throw new InvalidOperationException($"规则“{rule.Name}”的代理目标必须是完整的 http 或 https 地址。");
            }

            if (rule.MaxRateKbps is < 0 or > 1048576)
            {
                throw new InvalidOperationException($"规则“{rule.Name}”的限速必须在 0 到 1048576 KB/s 之间。");
            }

            if (rule.Enabled && rule.SslEnabled)
            {
                if (rule.HttpsPort is <= 0 or > 65535 || rule.HttpsPort == rule.ListenPort)
                {
                    throw new InvalidOperationException($"规则“{rule.Name}”的 HTTPS 端口无效，且不能与 HTTP 端口相同。");
                }

                if (!File.Exists(rule.SslCertificatePath) || !File.Exists(rule.SslCertificateKeyPath))
                {
                    throw new InvalidOperationException($"规则“{rule.Name}”的 SSL 证书或私钥文件不存在。");
                }
            }
        }

        var duplicated = enabledRules
            .GroupBy(rule => $"{rule.ListenPort}|{rule.ServerName.ToLowerInvariant()}|{rule.LocationPath.ToLowerInvariant()}")
            .FirstOrDefault(group => group.Count() > 1);
        if (duplicated is not null)
        {
            var rule = duplicated.First();
            throw new InvalidOperationException($"存在重复代理规则：端口 {rule.ListenPort} / 主机 {rule.ServerName} / 路径 {rule.LocationPath}。");
        }


        foreach (var ingress in enabledRules.Where(GlobalWebsiteRoutePlanner.IsLoopbackRule).GroupBy(rule => rule.ListenPort))
        {
            if (enabledRules.Any(rule => !GlobalWebsiteRoutePlanner.IsLoopbackRule(rule) &&
                (rule.ListenPort == ingress.Key || (rule.SslEnabled && rule.HttpsPort == ingress.Key))) ||
                ingress.Select(rule => rule.ServerName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 1)
            {
                throw new InvalidOperationException($"FRP 全局网站中转端口 {ingress.Key} 必须独占。");
            }
        }

        var conflictingServer = enabledRules
            .GroupBy(rule => $"{rule.ListenPort}|{rule.ServerName.ToLowerInvariant()}")
            .FirstOrDefault(group => group
                .Select(rule => $"{rule.SslEnabled}|{rule.HttpsPort}|{rule.RedirectHttpToHttps}|{rule.SslCertificatePath}|{rule.SslCertificateKeyPath}")
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count() > 1);
        if (conflictingServer is not null)
        {
            throw new InvalidOperationException($"域名 {conflictingServer.First().ServerName} 的 SSL 配置不一致，请统一后再保存。");
        }

        var duplicatedHttps = enabledRules
            .Where(rule => rule.SslEnabled)
            .GroupBy(rule => $"{rule.HttpsPort}|{rule.ServerName.ToLowerInvariant()}|{rule.LocationPath.ToLowerInvariant()}")
            .FirstOrDefault(group => group.Count() > 1);
        if (duplicatedHttps is not null)
        {
            var rule = duplicatedHttps.First();
            throw new InvalidOperationException($"存在重复 HTTPS 规则：端口 {rule.HttpsPort} / 主机 {rule.ServerName} / 路径 {rule.LocationPath}。");
        }
    }

    public static IReadOnlyList<int> GetEffectiveListenPorts(NginxRuntimeOptions options) =>
        options.EnabledRules
            .SelectMany(rule => rule.SslEnabled ? new[] { rule.ListenPort, rule.HttpsPort } : new[] { rule.ListenPort })
            .Where(port => port is > 0 and <= 65535)
            .Distinct()
            .OrderBy(port => port)
            .ToArray();

    /// <summary>
    /// Reads the ports from the actual nginx.conf tree rather than from
    /// nginx-runtime.json.  The latter is MCPanel's last saved view and can
    /// legitimately be stale after an administrator edits Nginx by hand.
    /// </summary>
    public static IReadOnlyList<int> ReadConfiguredListenPorts(string nginxRoot)
    {
        if (string.IsNullOrWhiteSpace(nginxRoot))
        {
            return [];
        }

        try
        {
            var ports = new HashSet<int>();
            var pending = new Queue<string>();
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var entry = Path.Combine(nginxRoot, "conf", "nginx.conf");
            pending.Enqueue(entry);

            while (pending.Count > 0)
            {
                var file = pending.Dequeue();
                if (!File.Exists(file) || !visited.Add(Path.GetFullPath(file)))
                {
                    continue;
                }

                var text = File.ReadAllText(file, Encoding.UTF8);
                foreach (var port in ParseConfiguredListenPorts(text))
                {
                    ports.Add(port);
                }

                foreach (var include in IncludeDirectiveRegex.Matches(text).Cast<Match>())
                {
                    foreach (var includedFile in ResolveIncludeFiles(nginxRoot, file, include.Groups["path"].Value))
                    {
                        pending.Enqueue(includedFile);
                    }
                }
            }

            return ports.OrderBy(port => port).ToArray();
        }
        catch
        {
            return [];
        }
    }

    internal static IReadOnlyList<int> ParseConfiguredListenPorts(string nginxConfig)
    {
        if (string.IsNullOrWhiteSpace(nginxConfig))
        {
            return [];
        }

        return ListenDirectiveRegex.Matches(nginxConfig)
            .Cast<Match>()
            .Select(match => int.TryParse(match.Groups["port"].Value, out var port) ? port : -1)
            .Where(port => port is > 0 and <= 65535)
            .Distinct()
            .OrderBy(port => port)
            .ToArray();
    }

    public static bool AreConfiguredPortsListening(string nginxRoot, out IReadOnlyList<int> configuredPorts, out IReadOnlyList<int> missingPorts)
    {
        configuredPorts = ReadConfiguredListenPorts(nginxRoot);
        var activePorts = SystemProbe.GetActiveTcpPorts();
        missingPorts = configuredPorts.Where(port => !activePorts.Contains(port)).ToArray();
        return configuredPorts.Count > 0 && missingPorts.Count == 0;
    }

    public static bool IsRunningUnderRoot(string nginxRoot)
    {
        return EnumerateProcessesUnderRoot(nginxRoot).Any(process =>
        {
            try
            {
                return !process.HasExited;
            }
            catch
            {
                return false;
            }
            finally
            {
                process.Dispose();
            }
        });
    }

    public static void KillProcessesUnderRoot(string nginxRoot)
    {
        foreach (var process in EnumerateProcessesUnderRoot(nginxRoot))
        {
            using (process)
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                        process.WaitForExit(5000);
                    }
                }
                catch
                {
                    // Best effort cleanup before reinstall/uninstall.
                }
            }
        }
    }

    public static void EnsureSafeDeleteRoot(string nginxRoot)
    {
        if (string.IsNullOrWhiteSpace(nginxRoot))
        {
            throw new InvalidOperationException("Nginx 卸载目录为空，已取消删除。");
        }

        var fullRoot = Path.GetFullPath(nginxRoot)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var protectedRoots = new[]
        {
            ComponentPaths.ApplicationRoot,
            ComponentPaths.StoreDataRoot,
            ComponentPaths.RuntimeRoot,
            ComponentPaths.LegacyRuntimeRoot
        };

        if (protectedRoots.Any(root => string.Equals(
                fullRoot,
                Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException(
                $"Nginx 卸载目录解析为 MCGoPanel 共享目录，已取消删除：{fullRoot}。请先迁移 Nginx 到独立组件目录。");
        }
    }

    public static string ReadRecentErrorLog(string nginxRoot)
    {
        var errorLog = Path.Combine(nginxRoot, "logs", "error.log");
        if (!File.Exists(errorLog))
        {
            return string.Empty;
        }

        try
        {
            var lines = File.ReadLines(errorLog, Encoding.UTF8).TakeLast(8);
            return string.Join(Environment.NewLine, lines).Trim();
        }
        catch
        {
            return string.Empty;
        }
    }

    public static NginxRuntimeOptions? LoadOptions()
    {
        try
        {
            if (!File.Exists(StateFile))
            {
                return null;
            }

            var options = JsonSerializer.Deserialize<NginxRuntimeOptions>(File.ReadAllText(StateFile, Encoding.UTF8));
            return options is null ? null : NormalizeOptions(options);
        }
        catch (Exception error)
        {
            SuppressedErrorLog.Record("读取 Nginx 运行配置", error, StateFile);
            return null;
        }
    }

    public static void SaveOptions(NginxRuntimeOptions options)
    {
        var normalized = NormalizeOptions(options);
        ValidateOptions(normalized);
        Directory.CreateDirectory(StateDirectory);
        AtomicFile.WriteAllText(StateFile, JsonSerializer.Serialize(normalized, JsonOptions), new UTF8Encoding(false));
    }

    public static void SaveOptions(int port)
    {
        var options = LoadOptions() ?? new NginxRuntimeOptions();
        options.ListenPort = port;
        if (options.Rules.Count == 0)
        {
            options.Rules.Add(CreateDefaultRule(port, options.ProxyTarget, options.ProxyEnabled));
        }
        else if (options.Rules.Count == 1)
        {
            options.Rules[0].ListenPort = port;
        }

        SaveOptions(options);
    }

    internal static bool HasCustomBodyLimit(string confDirectory)
    {
        var custom = Path.Combine(confDirectory, "custom");
        return Directory.Exists(custom) && Directory.EnumerateFiles(custom, "http-*.conf").Any(file =>
            Regex.IsMatch(File.ReadAllText(file), @"(?m)^[^#\r\n]*\bclient_max_body_size\s+"));
    }

    internal static string BuildManagedConfig(NginxRuntimeOptions options, string? probe = null, NginxUpstreams? upstreams = null,
        bool customBodyLimit = false)
    {
        upstreams ??= new NginxUpstreams();
        var check = probe == null ? "" : $"if ($uri = {probe}) {{ return 204; }}";
        var enabledRules = options.EnabledRules.Select(NormalizeRule).ToArray();
        // Nginx uses the first server of a listen port as its default server.
        // Generated global-domain servers are emitted after every existing
        // server, so requests by IP or another Host keep reaching the legacy
        // site on shared ports (both the HTTP and the HTTPS listener). Without
        // a global binding the order is exactly the historical one.
        var servers = enabledRules
            .GroupBy(rule => new { rule.ListenPort, ServerName = rule.ServerName.ToLowerInvariant() })
            .OrderBy(group => group.Any(GlobalWebsiteRoutePlanner.IsManagedRule) ? 1 : 0)
            .ThenBy(group => group.Key.ListenPort)
            .ThenBy(group => group.Key.ServerName)
            .SelectMany(group => BuildServerBlocks(group.Key.ListenPort, group.First().ServerName, group, check, upstreams))
            .ToArray();

        var serverBlocks = servers.Length > 0
            ? string.Join(Environment.NewLine + Environment.NewLine, servers)
            : BuildFallbackServerBlock(options.ListenPort, check);
        if (enabledRules.Any(rule => GlobalWebsiteRoutePlanner.IsManagedRule(rule) && rule.SslEnabled))
            serverBlocks = GlobalPublicPortMap + Environment.NewLine + Environment.NewLine + serverBlocks;

        return $$"""
            worker_processes  1;

            error_log  logs/error.log;
            pid        logs/nginx.pid;

            events {
                worker_connections  1024;
            }

            http {
                include       mime.types;
                map $http_upgrade $mcgo_connection {
                    default upgrade;
                    ''      '';
                }
                map $time_iso8601 $mcgo_day {
                    ~^(....-..-..) $1;
                    default unknown;
                }
                map "$status:$http_upgrade" $mcgo_track {
                    default 0;
                    ~^(502|504): 1;
                    ~*^[0-9]+:websocket 1;
                }
                map $request_id $mcgo_id { default $request_id; }
                map "$http_upgrade:$http_accept" $mcgo_kind {
                    default h;
                    ~*^websocket: w;
                    ~*text/event-stream s;
                }
                log_format mcgo_probe 'mcstat P $http_x_mcgo_probe';
                log_format mcgo_begin 'mcstat B $mcgo_id $pid:$connection $mcgo_kind';
                log_format mcgo_end 'mcstat E $mcgo_id $status $request_time';
                log_format mcgo_gateway '$time_iso8601 $server_port $status upstream=$upstream_addr status=$upstream_status duration=$request_time upgrade=$http_upgrade $uri';
                access_log logs/access.log combined;
                access_log logs/mcgo-gateway-$mcgo_day.log mcgo_gateway if=$mcgo_track;
                # MCGoPanel upload policy v1
                {{(customBodyLimit ? "" : "client_max_body_size 1024m;")}}
                include custom/http-*.conf;
                default_type  application/octet-stream;
                sendfile        on;
                keepalive_timeout  65;

            {{serverBlocks}}
            }
            """;
    }

    private static IEnumerable<string> BuildServerBlocks(int listenPort, string serverName, IEnumerable<NginxProxyRule> rules, string check, NginxUpstreams upstreams)
    {
        var normalizedRules = rules.ToArray();
        var first = normalizedRules[0];
        var routes = normalizedRules
            .OrderByDescending(rule => rule.LocationPath.Length)
            .ThenBy(rule => rule.LocationPath)
            .SelectMany(rule => upstreams.Resolve(rule)
                .Where(route => route.Location == rule.LocationPath || !normalizedRules.Any(r =>
                    r.LocationPath.Length > rule.LocationPath.Length &&
                    route.Location.StartsWith(r.LocationPath, StringComparison.Ordinal)))
                .Select(route => (rule, route))).ToArray();
        // The FRP entrance (loopback listener behind https2http) restores the client
        // address itself, so every location in it forwards exactly that one address.
        var frpEntrance = !first.SslEnabled && GlobalWebsiteRoutePlanner.IsLoopbackRule(first);
        var locations = string.Join(Environment.NewLine, routes.Select(r => BuildLocationBlock(r.rule, r.route, frpEntrance)));
        var monitorChecks = new StringBuilder();
        foreach (var port in routes.Select(r => r.route.MonitorPort).Where(p => p > 0).Distinct())
        {
            if (routes.Any(r => r.route.MonitorPort == port && r.route.Standby > 0))
            {
                monitorChecks.AppendLine($$"""
                        location = /.__mcgo_slot_{{port}} {
                            if ($remote_addr != 127.0.0.1) { return 404; }
                            access_log off;
                            open_file_cache off;
                            if (-f "{{SlotFile(port)}}") { return 200 "{{upstreams.Mapping(port)}}B"; }
                            return 200 "{{upstreams.Mapping(port)}}A";
                        }
                """);
            }
            monitorChecks.AppendLine($$"""
                        location = /.__mcgo_traffic_{{port}} {
                            if ($remote_addr != 127.0.0.1) { return 404; }
                            access_log syslog:server=127.0.0.1:{{port}},tag=mcgo mcgo_probe;
                            return 204;
                        }
                """);
            locations += Environment.NewLine + $$"""
                        location = /.__mcgo_begin_{{port}} {
                            internal;
                            log_subrequest on;
                            access_log syslog:server=127.0.0.1:{{port}},tag=mcgo mcgo_begin;
                            return 204;
                        }
                """;
        }
        locations += Environment.NewLine + monitorChecks;
        if (GlobalWebsiteRoutePlanner.IsManagedRule(first))
        {
            if (!normalizedRules.Any(GlobalWebsiteRoutePlanner.IsEmptyIngress))
                locations += Environment.NewLine + "            location / { return 404; }";
            locations += Environment.NewLine + "            location = " + GlobalWebsiteTlsProbe.HealthPath + " { return 204; }";
        }

        // During a graceful reload old workers must not forward the next generation's
        // validation URL to a business application or report it as customer traffic.
        if (monitorChecks.Length > 0)
            check += " if ($uri ~ \"^/\\.__mcgo_[0-9a-f]{32}$\") { return 404; }";
        locations = "        " + check + Environment.NewLine + locations;
        if (!first.SslEnabled)
        {
            yield return BuildProxyServerBlock(listenPort, serverName, locations, sslDirectives: string.Empty,
                loopbackOnly: GlobalWebsiteRoutePlanner.IsLoopbackRule(first));
            yield break;
        }

        if (first.RedirectHttpToHttps)
        {
            var httpsAuthority = first.HttpsPort == 443 ? "$host" : $"$host:{first.HttpsPort}";
            var redirect = $"return 301 https://{httpsAuthority}$request_uri;";
            if (monitorChecks.Length > 0)
                redirect = monitorChecks + $"            location / {{ {redirect} }}";
            yield return $$"""
                server {
                    listen       {{listenPort}};
                    server_name  {{EscapeNginxToken(serverName)}};

                    {{check}}
                    {{redirect}}
                }
            """;

        }
        else
        {
            yield return BuildProxyServerBlock(listenPort, serverName, locations, sslDirectives: string.Empty);
        }

        var sslDirectives = $$"""
                    ssl_certificate      "{{EscapeNginxQuotedPath(first.SslCertificatePath)}}";
                    ssl_certificate_key  "{{EscapeNginxQuotedPath(first.SslCertificateKeyPath)}}";
                    ssl_protocols        TLSv1.2;
                    ssl_session_cache    shared:MCPanelSSL:10m;
        """;
        if (GlobalWebsiteRoutePlanner.IsManagedRule(first))
            sslDirectives += Environment.NewLine + UpgradeInsecureRequestsDirective;
        yield return BuildProxyServerBlock(first.HttpsPort, serverName, locations, sslDirectives, ssl: true);
    }

    // Shared-domain products are usually unaware of the HTTPS front end and
    // build absolute URLs from the backend scheme (for example the common JSP
    // basePath = scheme://serverName:serverPort/...). Browsers then block
    // those http:// assets as mixed content. Ask the browser to upgrade them;
    // the Host/X-Forwarded-* headers below carry the correct public port.
    private const string UpgradeInsecureRequestsDirective =
        "            add_header Content-Security-Policy \"upgrade-insecure-requests\" always;";

    // Public authority suffix for the public Nginx mode: omit default ports so
    // Origin/Referer checks in products keep matching "https://domain".
    private const string GlobalPublicPortMap = """
                map $scheme:$server_port $mcpanel_global_port {
                    default      ":$server_port";
                    "http:80"    "";
                    "https:443"  "";
                }
            """;

    // FRP entrance: requests reach this loopback listener only through frpc's
    // https2http plugin, which already puts the client address in
    // X-Forwarded-For. Take that address as $remote_addr (only from 127.0.0.1,
    // and only the last entry, which the plugin wrote: anything a client sent
    // itself comes before it) and forward it alone. Appending with
    // $proxy_add_x_forwarded_for sent "client, 127.0.0.1"; older ASP.NET
    // applications parse the header as one address and fail with
    // "指定了无效的 IP 地址". Logs, rate limits and the 127.0.0.1-only probe
    // locations now see the real client as well; the panel's own probes send
    // no X-Forwarded-For and stay 127.0.0.1.
    internal const string FrpRealIpDirectives = """
                    set_real_ip_from 127.0.0.1;
                    real_ip_header X-Forwarded-For;
                    real_ip_recursive off;

        """;

    /// <summary>
    /// A panel-generated nginx.conf written before <see cref="FrpRealIpDirectives"/>
    /// existed still appends 127.0.0.1 to X-Forwarded-For at the FRP entrance.
    /// Regenerate it once after an update instead of waiting for the next edit.
    /// Third-party configurations are left alone.
    /// </summary>
    internal static bool NeedsFrpRealIpUpgrade(string config, NginxRuntimeOptions options) =>
        options.EnabledRules.Any(GlobalWebsiteRoutePlanner.IsLoopbackRule) &&
        config.Contains("include custom/http-*.conf;") &&
        config.Contains("listen       127.0.0.1:") &&
        !config.Contains("real_ip_header X-Forwarded-For;");

    internal static bool NeedsManagedConfigUpgradeOnDisk(string nginxExecutable, NginxRuntimeOptions options)
    {
        var path = Path.Combine(Path.GetDirectoryName(nginxExecutable)!, "conf", "nginx.conf");
        if (!File.Exists(path)) return false;
        var config = ExpressConfiguration.ReadSnapshot(path);
        return NeedsFrpRealIpUpgrade(config, options) ||
            (options.EnabledRules.Any() && config.Contains("include custom/http-*.conf;") &&
             config.Contains("log_format mcgo_gateway ") && !config.Contains("# MCGoPanel upload policy v1") &&
             !config.Contains("client_max_body_size"));
    }

    private static string BuildProxyServerBlock(
        int listenPort,
        string serverName,
        string locations,
        string sslDirectives,
        bool ssl = false, bool loopbackOnly = false)
    {
        var sslSuffix = ssl ? " ssl" : string.Empty;
        var listenAddress = loopbackOnly ? "127.0.0.1:" : string.Empty;
        var localDirectives = loopbackOnly
            ? "            absolute_redirect off;" + Environment.NewLine + UpgradeInsecureRequestsDirective + Environment.NewLine +
              FrpRealIpDirectives
            : string.Empty;
        return $$"""
                server {
                    listen       {{listenAddress}}{{listenPort}}{{sslSuffix}};
                    server_name  {{EscapeNginxToken(serverName)}};
            {{localDirectives}}{{sslDirectives}}

                    include custom/{{CustomPrefix(listenPort, serverName)}}*.conf;
            {{locations}}
                }
            """;
    }

    private static string SlotFile(int port)
    {
        var path = EscapeNginxQuotedPath(ExpressRotation.Marker(port));
        if (path.Contains('$')) throw new InvalidDataException("平滑回收安装路径不能包含 $。");
        return path;
    }

    private static string BuildLocationBlock(NginxProxyRule rule, NginxUpstream route, bool frpEntrance = false)
    {
        if (GlobalWebsiteRoutePlanner.IsEmptyIngress(rule))
            return "            location / { return 404; }";
        var upgradeHeaders = rule.WebSocket
            ? """
                        proxy_set_header Upgrade $http_upgrade;
                        proxy_set_header Connection $mcgo_connection;
                        proxy_read_timeout 3600s;
                        proxy_send_timeout 3600s;
                        proxy_buffering off;
            """
            : """
                        proxy_set_header Connection "";
            """;
        var rateDirective = rule.MaxRateKbps > 0
            ? $"            limit_rate {rule.MaxRateKbps}k;{Environment.NewLine}"
            : string.Empty;
        var cookiePathDirective = string.Empty;
        if (GlobalWebsiteRoutePlanner.IsManagedRule(rule))
        {
            // Keep existing application-scoped cookies intact. Only an
            // explicit root cookie is narrowed to this product's URL subtree.
            // A shared origin is not a security boundary between applications.
            cookiePathDirective = $"            proxy_cookie_path ~^/$ {EscapeNginxLocation(rule.LocationPath)};{Environment.NewLine}";
        }
        else if (!string.IsNullOrWhiteSpace(rule.ManagedWebsiteId) &&
            Uri.TryCreate(rule.ProxyTarget, UriKind.Absolute, out var targetUri) &&
            targetUri.AbsolutePath.Length > 1)
        {
            var upstreamPath = targetUri.AbsolutePath.EndsWith('/')
                ? targetUri.AbsolutePath
                : targetUri.AbsolutePath + "/";
            cookiePathDirective = $"            proxy_cookie_path {EscapeNginxLocation(upstreamPath)} /;{Environment.NewLine}";
        }

        var forwardedProto = GlobalWebsiteRoutePlanner.IsLoopbackRule(rule) ? "https" : "$scheme";
        var forwardedHost = "$host";
        var globalDirectives = string.Empty;
        if (GlobalWebsiteRoutePlanner.IsManagedRule(rule))
        {
            (forwardedHost, globalDirectives) = BuildGlobalForwarding(rule, route.Standby == 0);
            if (rule.LocationPath != "/" && Uri.TryCreate(rule.ProxyTarget, UriKind.Absolute, out var upstream)
                && upstream.AbsolutePath == "/")
            {
                // A root-mounted site is published under the global domain's site prefix.
                var prefix = EscapeNginxLocation(rule.LocationPath);
                globalDirectives += $"            proxy_set_header X-Forwarded-Prefix {prefix};{Environment.NewLine}" +
                    $"            proxy_redirect / {prefix};{Environment.NewLine}";
                cookiePathDirective = $"            proxy_cookie_path / {prefix};{Environment.NewLine}";
            }
        }
        var destination = route.Target;
        if (route.DirectPort is int backend)
        {
            if (!GlobalWebsiteRoutePlanner.IsManagedRule(rule))
                globalDirectives += "            proxy_set_header X-Forwarded-Host $http_host;" + Environment.NewLine;
            forwardedHost = $"localhost:{backend}";
            if (route.Standby > 0)
            {
                // Variable proxy_pass needs explicit location prefix replacement.
                globalDirectives += $$"""
                            open_file_cache off;
                            set $mcgo_backend {{backend}};
                            if (-f "{{SlotFile(route.MonitorPort)}}") { set $mcgo_backend {{route.Standby}}; }
                """ + Environment.NewLine;
                var slash = route.Target.IndexOf('/', "http://".Length);
                if (slash >= 0 && route.Target.Substring(slash) != route.Location)
                {
                    var prefix = route.Location.Replace(".", "[.]");
                    var replacement = route.Target.Substring(slash);
                    if (!System.Text.RegularExpressions.Regex.IsMatch(prefix + replacement, @"\A[A-Za-z0-9_./~\[\]-]+\z"))
                        throw new InvalidDataException("平滑回收需要普通路径形式的代理规则。");
                    globalDirectives += $"            rewrite ^{prefix}(.*)$ {replacement}$1 break;" + Environment.NewLine;
                }
                destination = "http://127.0.0.1:$mcgo_backend";
                forwardedHost = "localhost:$mcgo_backend";
            }
            // A local 204 subrequest emits only metadata, without reading or duplicating the body.
            globalDirectives += $$"""
                        set $mcgo_id $request_id;
                        mirror /.__mcgo_begin_{{route.MonitorPort}};
                        mirror_request_body off;
                        access_log logs/access.log combined;
                        access_log logs/mcgo-gateway-$mcgo_day.log mcgo_gateway if=$mcgo_track;
                        access_log syslog:server=127.0.0.1:{{route.MonitorPort}},tag=mcgo mcgo_end;
            """ + Environment.NewLine;
            globalDirectives += $"            proxy_connect_timeout {route.TimeoutSeconds}s;{Environment.NewLine}";
            if (!rule.WebSocket)
                globalDirectives += $"            proxy_read_timeout {route.TimeoutSeconds}s;{Environment.NewLine}" +
                    $"            proxy_send_timeout {route.TimeoutSeconds}s;{Environment.NewLine}";
            var originalPath = rule.ProxyTarget.IndexOf('/', "http://".Length) < 0
                ? rule.LocationPath.TrimEnd('/') + "/"
                : new Uri(rule.ProxyTarget).AbsolutePath.TrimEnd('/') + "/";
            if (route.Standby > 0)
                globalDirectives += $"            proxy_redirect http://localhost:{route.Standby}{originalPath} {rule.LocationPath.TrimEnd('/')}/;" + Environment.NewLine;
            globalDirectives += $"            proxy_redirect http://localhost:{backend}{originalPath} {rule.LocationPath.TrimEnd('/')}/;" + Environment.NewLine;
        }
        return $$"""
                    location {{EscapeNginxLocation(route.Location)}} {
                        proxy_pass {{destination}};
                        proxy_http_version 1.1;
                        proxy_set_header Host {{forwardedHost}};
                        proxy_set_header X-Real-IP $remote_addr;
                        proxy_set_header X-Forwarded-For {{(frpEntrance ? "$remote_addr" : "$proxy_add_x_forwarded_for")}};
                        proxy_set_header X-Forwarded-Proto {{forwardedProto}};
            {{globalDirectives}}{{rateDirective}}{{cookiePathDirective}}{{upgradeHeaders}}
                    }
            """;
    }

    /// <summary>
    /// The backend must see the public authority (domain plus non-default
    /// port) so generated absolute URLs and redirects stay on the shared HTTPS
    /// entrance. Backend http:// redirects to that authority become https://.
    /// </summary>
    internal static (string Host, string Directives) BuildGlobalForwarding(NginxProxyRule rule, bool staticDestination = true)
    {
        string host, port, scheme, redirects;
        var domain = EscapeNginxToken(rule.ServerName);
        if (GlobalWebsiteRoutePlanner.IsLoopbackRule(rule))
        {
            // FRP: the loopback listener port is private; the public entrance
            // is the FRPS HTTPS vhost port recorded in the rule.
            var publicPort = rule.HttpsPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
            host = rule.HttpsPort == 443 ? domain : domain + ":" + publicPort;
            port = publicPort;
            scheme = "https";
            redirects = $"            proxy_redirect http://{domain}/ https://{host}/;{Environment.NewLine}" +
                (host == domain ? string.Empty : $"            proxy_redirect http://{host}/ https://{host}/;{Environment.NewLine}");
        }
        else
        {
            host = "$host$mcpanel_global_port";
            port = "$server_port";
            scheme = "$scheme";
            redirects = $"            proxy_redirect http://$host$mcpanel_global_port/ {scheme}://{host}/;{Environment.NewLine}" +
                $"            proxy_redirect http://$host/ {scheme}://{host}/;{Environment.NewLine}";
        }

        var directives =
            $"            proxy_set_header X-Forwarded-Host {host};{Environment.NewLine}" +
            $"            proxy_set_header X-Forwarded-Port {port};{Environment.NewLine}" +
            (staticDestination ? $"            proxy_redirect default;{Environment.NewLine}" : "") + redirects;
        return (host, directives);
    }

    private static string BuildFallbackServerBlock(int listenPort, string check)
    {
        var port = listenPort is > 0 and <= 65535 ? listenPort : DefaultListenPort;
        return $$"""
                server {
                    listen       {{port}};
                    server_name  localhost;
                    {{check}}

                    location / {
                        return 200 "MCPanel Nginx is running.\n";
                        add_header Content-Type text/plain;
                    }
                }
            """;
    }

    private static string EscapeNginxToken(string value)
    {
        return value.Replace(";", string.Empty, StringComparison.Ordinal)
            .Replace("{", string.Empty, StringComparison.Ordinal)
            .Replace("}", string.Empty, StringComparison.Ordinal)
            .Trim();
    }

    private static string EscapeNginxLocation(string value)
    {
        return EscapeNginxToken(value).Replace("\\", "/", StringComparison.Ordinal);
    }

    private static string EscapeNginxQuotedPath(string value) =>
        Path.GetFullPath(value)
            .Replace("\\", "/", StringComparison.Ordinal)
            .Replace("\"", string.Empty, StringComparison.Ordinal)
            .Replace("\r", string.Empty, StringComparison.Ordinal)
            .Replace("\n", string.Empty, StringComparison.Ordinal);

    private static string NormalizeLabel(string value, string fallback)
    {
        var text = (value ?? string.Empty).Trim();
        if (text.Length == 0 || TextFiles.LooksLikeMojibake(text))
        {
            return fallback;
        }

        return text;
    }

    private static IEnumerable<Process> EnumerateProcessesUnderRoot(string nginxRoot)
    {
        var root = EnsureTrailingSeparator(Path.GetFullPath(nginxRoot));
        foreach (var process in Process.GetProcessesByName("nginx"))
        {
            string? fileName = null;
            try
            {
                fileName = process.MainModule?.FileName;
            }
            catch
            {
                process.Dispose();
                continue;
            }

            if (fileName is not null && Path.GetFullPath(fileName).StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                yield return process;
            }
            else
            {
                process.Dispose();
            }
        }
    }

    private static IEnumerable<string> ResolveIncludeFiles(string nginxRoot, string includingFile, string includeValue)
    {
        var includePath = includeValue.Trim().Trim('"', '\'');
        if (includePath.Length == 0)
        {
            yield break;
        }

        var path = includePath.Replace('/', Path.DirectorySeparatorChar);
        var fullPath = Path.IsPathRooted(path)
            ? path
            : path.StartsWith("conf" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                ? Path.Combine(nginxRoot, path)
                : Path.Combine(Path.GetDirectoryName(includingFile) ?? nginxRoot, path);

        var wildcard = fullPath.IndexOfAny(['*', '?']);
        if (wildcard < 0)
        {
            yield return fullPath;
            yield break;
        }

        var directory = Path.GetDirectoryName(fullPath);
        var pattern = Path.GetFileName(fullPath);
        if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(pattern) || !Directory.Exists(directory))
        {
            yield break;
        }

        string[] files;
        try
        {
            files = Directory.GetFiles(directory, pattern, SearchOption.TopDirectoryOnly);
        }
        catch
        {
            yield break;
        }

        foreach (var file in files)
        {
            yield return file;
        }
    }

    private static string EnsureTrailingSeparator(string path)
    {
        return path.EndsWith(Path.DirectorySeparatorChar)
            ? path
            : path + Path.DirectorySeparatorChar;
    }
}
