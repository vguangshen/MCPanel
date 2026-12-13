using System.IO;
using System.Net.Http;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using static MCPanel.ExpressConfiguration;
using Sc = MCPanel.ManagedWindowsServiceController;

namespace MCPanel;

internal static class ExpressInstaller
{
    internal const string Name = "MCGoPanelExpress";
    internal const string Argument = "--express-service";
    internal const string Command = "--express-manage";
    private const string Title = "IIS Express Plus";
    private const string Package = "https://download.microsoft.com/download/c/e/8/ce8d18f5-d4c0-45b5-b531-adecd637a1aa/iisexpress_amd64_en-US.msi";
    private const string Digest = "18304fe8a65e397c65fe77c6e73b0acb1556e8ed7ec9c94678dd42fa7ac1671f";
    private static string AppRoot => ComponentPaths.ApplicationRoot.TrimEnd('\\');
    private static string Executable => Path.Combine(AppRoot, "MCPanel.exe");
    private static string Marker => Path.Combine(Root, ".mcgopanel-express");
    internal static bool Managed => File.Exists(Marker) && File.ReadAllText(Marker) == Name;
    internal static bool Detected => Managed || File.Exists(Config) || ExpressLocalRuntime.Detected(AppRoot);
    internal static bool Installed => PanelServiceUpgradeScope.Owns(AppRoot, Name);
    internal static bool Running => Installed && Sc.IsRunning(Name);
    internal static bool IsRequest(string[] args) => args.Length > 0 && (args[0] == Argument || args[0] == Command);

    internal static int Run(string[] args)
    {
        if (args[0] == Argument)
            return ServiceHostArguments.Run(args, Argument, root => PathUtil.PathsEqual(root, AppRoot)
                ? new ExpressService() : throw new InvalidOperationException("安装路径不匹配。"));
        if (!ProcessRunner.IsAdministrator() || args.Length != 3 || !Guid.TryParseExact(args[2], "N", out _)) return 2;
        var path = Path.Combine(ComponentPaths.WorkRoot, "express-" + args[2]);
        try
        {
            using var gate = new Mutex(false, @"Global\MCGoPanel.Express.Maintenance");
            try { if (!gate.WaitOne(0)) throw new InvalidOperationException("另一项 IIS Express 操作正在运行。"); }
            catch (AbandonedMutexException) { }
            try
            {
                if (args[1] == "remove") Remove();
                else if (args[1] is "start" or "stop" or "restart" or "recycle")
                {
                    var command = JsonSerializer.Deserialize<Change>(File.ReadAllText(path))!;
                    if (!Running || command.Revision != FileUtil.Sha256Hex(Read()))
                        throw new IOException("请确认服务运行中并重新载入网站。");
                    var reply = Path.Combine(Logs, args[2] + ".result");
                    try
                    {
                        AtomicFile.WriteAllText(ExpressService.CommandFile, JsonSerializer.Serialize(
                            new ExpressOperation(args[2], command.Port, args[1], command.Revision)));
                        for (int i = 0; i < 350 && !File.Exists(reply); i++) Thread.Sleep(100);
                        if (!File.Exists(reply)) throw new IOException("网站操作超时，请检查服务版本和运行日志。");
                        var error = File.ReadAllText(reply);
                        if (error.Length > 0) throw new IOException(error);
                    }
                    finally { PathUtil.TryDeleteFile(ExpressService.CommandFile); PathUtil.TryDeleteFile(reply); }
                }
                else if (args[1] == "monitor")
                {
                    var request = JsonSerializer.Deserialize<Change>(File.ReadAllText(path))!;
                    if (!Running || request.Revision != FileUtil.Sha256Hex(Read()))
                        throw new IOException("请确认 Plus 正在运行，并重新载入网站。");
                    NginxConfigurationCoordinator.RunAsync(async () =>
                    {
                        var exe = new ComponentLocator().FindNginxExecutable();
                        if (exe == null || !NginxConfigurator.IsProcessOrServiceRunning(Path.GetDirectoryName(exe)!))
                            throw new IOException("请确认 Nginx 已安装并正在运行。");
                        var options = NginxRuntimeManager.LoadOptions() ?? throw new IOException("未读取到 Nginx 托管规则。");
                        var map = NginxUpstreams.From(Parse(Read()));
                        if (!options.EnabledRules.SelectMany(map.Resolve).Any(r => r.DirectPort.HasValue))
                            throw new IOException("没有关联直连网站的 Nginx 规则，请检查目标端口。");
                        await new EnvironmentRuntimeService().SaveNginxOptionsAsync(options);
                    }).GetAwaiter().GetResult();
                }
                else if (args[1] is "install" or "save")
                {
                    var request = JsonSerializer.Deserialize<Change>(File.ReadAllText(path))!;
                    if (request.Revision != FileUtil.Sha256Hex(Read()))
                        throw new InvalidOperationException("配置已在其他窗口更改，请重新载入。");
                    // A periodic product refresh must not publish tentative ports before the probes finish.
                    NginxConfigurationCoordinator.RunAsync(() => Task.Run(() => Apply(request.Settings, args[1] == "install", request.Secrets)))
                        .GetAwaiter().GetResult();
                }
                else return 2;
                return 0;
            }
            finally { gate.ReleaseMutex(); }
        }
        catch (Exception error)
        {
            PanelLog.Write(PanelLog.WorkLog("express-install.log"), "IIS Express Plus", error);
            AtomicFile.WriteAllText(path + ".error", error.Message);
            return 1;
        }
    }

    private sealed record Change(string Revision, ExpressConfiguration Settings, int Port, Dictionary<string, byte[]> Secrets);

    internal static async Task ExecuteAsync(string action, ExpressConfiguration settings, string revision, int port = 0)
    {
        var id = Guid.NewGuid().ToString("N");
        var path = Path.Combine(ComponentPaths.WorkRoot, "express-" + id);
        var secrets = settings.Apps.Where(a => a.Pending != null).ToDictionary(a => a.CredentialId, a => a.Pending!);
        AtomicFile.WriteAllText(path, JsonSerializer.Serialize(new Change(revision, settings, port, secrets)));
        try
        {
            var result = await ProcessRunner.RunAsync(Executable, $"{Command} {action} {id}", AppRoot,
                true, CancellationToken.None, timeout: TimeSpan.FromMinutes(12));
            if (result.ExitCode != 0) throw new InvalidOperationException(File.Exists(path + ".error")
                ? File.ReadAllText(path + ".error") : "操作失败，请查看面板安装日志。");
        }
        finally
        {
            PathUtil.TryDeleteFile(path);
            PathUtil.TryDeleteFile(path + ".error");
        }
    }

    private static void Apply(ExpressConfiguration next, bool repair, Dictionary<string, byte[]> secrets)
    {
        if (!Environment.Is64BitOperatingSystem) throw new PlatformNotSupportedException("需要 64 位 Windows。");
        if (Sc.IsInstalled(Name) && !Installed) throw new InvalidOperationException("服务已属于其他安装目录。");
        if (!repair && !Installed) throw new InvalidOperationException("请先安装 IIS Express Plus。");
        if (!InstallDirectorySecurity.IsHardened(AppRoot))
        {
            using var identity = WindowsIdentity.GetCurrent();
            InstallDirectorySecurity.Harden(AppRoot, identity.User);
        }
        var hadService = Installed;
        var hadRoot = Directory.Exists(Root);
        if (hadRoot && !Managed) throw new InvalidOperationException("Plus 目录中存在非托管文件。");
        Directory.CreateDirectory(Root);
        WebDirectorySecurity.RejectReparseAncestors(Root);
        AtomicFile.WriteAllText(Marker, Name);
        var old = Parse(Read());
        old.ValidateAndAssign(new(), _ => true, requireFolders: false);
        var wasRunning = Running;
        var stage = Path.Combine(Root, Guid.NewGuid().ToString("N"));
        var previous = Path.Combine(Root, "runtime.previous");
        if (Directory.Exists(previous) && !Directory.Exists(Engine)) Directory.Move(previous, Engine);
        var swapped = false;
        var changed = false;
        try
        {
            var replace = ExpressLocalRuntime.Prepare(AppRoot, stage, next.Apps.Select(app => app.Bits), Extract);
            if (next.Sites.Any(s => s.DirectNginx) && new ComponentLocator().FindNginxExecutable() == null)
                throw new InvalidOperationException("请先安装 Nginx，再启用直连。");
            if (File.Exists(Config))
            {
                if (repair) BackupConfiguration(Root, old);
                ConfigurationHistory.Save(Root, path => BackupConfiguration(Root, old, path));
            }
            if (hadService) Sc.Stop(Name, Title, elevated: false);
            var used = OtherPorts();
            ReserveHttpPorts(used, old);
            next.ValidateAndAssign(used, SystemProbe.IsPortAvailable);
            if (repair)
                Sc.EnsureRegistered(Name, Title, "MCGoPanel IIS Express 共享应用服务", Executable,
                    Argument, AppRoot, elevated: false, virtualAccount: true);
            ExpressRecovery.ConfigureService(Name);
            if (replace)
            {
                DeletePrivate(previous);
                if (Directory.Exists(Engine)) Directory.Move(Engine, previous);
                swapped = true;
                Directory.Move(stage, Engine);
            }
            foreach (var app in next.Apps)
                ExpressIdentity.Save(app, secrets.TryGetValue(app.CredentialId, out var secret) ? secret : null);
            changed = true;
            Configure(old, next);
            Sc.Start(Name, Title, elevated: false);
            WaitReady(next);
            // Keep the original runtime available until the reverse proxy accepts the new routes.
            NginxProductProxyService.SyncAsync(forceRender: old.Sites.Concat(next.Sites).Any(s => s.DirectNginx))
                .GetAwaiter().GetResult();
        }
        catch
        {
            if (changed) Sc.Stop(Name, Title, elevated: false);
            if (swapped)
            {
                DeletePrivate(Engine);
                if (Directory.Exists(previous)) Directory.Move(previous, Engine);
            }
            if (changed) Configure(next, old);
            if (!hadService && Installed) Sc.Delete(Name, Title, elevated: false);
            if (!hadRoot) DeletePrivate(Root);
            if (wasRunning && !Running) Sc.Start(Name, Title, elevated: false);
            throw;
        }
        finally
        {
            DeletePrivate(stage);
            if (Directory.Exists(Root))
            {
                var keep = Parse(Read()).Apps.Select(a => a.CredentialId).ToHashSet();
                foreach (var file in Directory.EnumerateFiles(Root, "*.credential"))
                    if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out _) &&
                        !keep.Contains(Path.GetFileNameWithoutExtension(file))) PathUtil.TryDeleteFile(file);
            }
        }
        DeletePrivate(previous);
    }

    internal static void BackupConfiguration(string root, ExpressConfiguration current, string? destination = null)
    {
        // Preserve the original bytes, including settings not represented by the editor.
        var backup = destination ?? Path.Combine(root, "before-repair");
        Directory.CreateDirectory(backup);
        WebDirectorySecurity.RejectReparseAncestors(backup);
        void Save(string source, string file)
        {
            if (!File.Exists(source)) return;
            WebDirectorySecurity.RejectReparseAncestors(Path.GetDirectoryName(source)!);
            if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("配置文件不能是链接。");
            AtomicFile.WriteAllBytes(Path.Combine(backup, file), File.ReadAllBytes(source));
        }
        Save(Path.Combine(root, "sites.json"), "sites.json");
        foreach (var key in current.Apps.Select(app => app.Key).Distinct())
            Save(Path.Combine(root, "groups", key, "config", "applicationhost.config"), key + ".config");
    }

    private static void Extract(string stage)
    {
        var msi = Path.Combine(Root, Guid.NewGuid().ToString("N") + ".msi");
        try
        {
            PanelLog.Write(PanelLog.WorkLog("express-install.log"), "缺少可验证的本地运行文件，正在下载微软 IIS Express 10。");
            System.Net.ServicePointManager.SecurityProtocol |= System.Net.SecurityProtocolType.Tls12;
            using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            File.WriteAllBytes(msi, client.GetByteArrayAsync(Package).GetAwaiter().GetResult());
            if (FileUtil.ComputeSha256(msi) != Digest) throw new InvalidDataException("微软 IIS Express 10 安装包校验失败。");
            var result = ProcessRunner.RunSynchronously(Path.Combine(Environment.SystemDirectory, "msiexec.exe"),
                $"/a \"{msi}\" /qn /norestart TARGETDIR=\"{stage}\"", Root, timeout: TimeSpan.FromMinutes(4));
            if (result.ExitCode != 0 || new[] { "WowOnly", "IIS Express" }.Any(dir =>
                    !File.Exists(Path.Combine(stage, dir, "iisexpress.exe"))))
                throw new InvalidOperationException($"微软 MSI 管理安装失败，退出码 {result.ExitCode}。");
        }
        catch { DeletePrivate(stage); throw; }
        finally { PathUtil.TryDeleteFile(msi); }
    }

    private static void WaitReady(ExpressConfiguration settings)
    {
        var pending = settings.Ports.ToHashSet();
        var end = DateTime.UtcNow.AddSeconds(25);
        while (pending.Count > 0 && DateTime.UtcNow < end && Running)
        {
            pending.ExceptWith(SystemProbe.GetActiveTcpPorts());
            if (pending.Count > 0) Thread.Sleep(250);
        }
        if (!Running || pending.Count != 0)
            throw new InvalidOperationException("IIS Express 未完成监听，请检查日志和 .NET Framework 安装情况。");
        VerifyApplicationsAsync(settings).GetAwaiter().GetResult();
    }

    internal static async Task VerifyApplicationsAsync(ExpressConfiguration settings)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false });
        using var gate = new SemaphoreSlim(8);
        await Task.WhenAll(settings.Sites.SelectMany(site => site.Applications.Select(async app =>
        {
            await gate.WaitAsync(timeout.Token);
            try
            {
                var uri = $"http://127.0.0.1:{site.Port}{app.Path.TrimEnd('/')}/";
                for (int attempt = 1; ; attempt++)
                {
                    using var request = new HttpRequestMessage(HttpMethod.Head, uri);
                    using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                    // Authentication, disabled directory browsing and apps without HEAD support are valid.
                    if ((int)response.StatusCode < 500) return;
                    if (attempt == 3) throw new IOException($"{site.Name} {uri} 访问验证失败，HTTP {(int)response.StatusCode}。");
                    await Task.Delay(600, timeout.Token);
                }
            }
            finally { gate.Release(); }
        })));
    }

    private static IEnumerable<string> Folders(ExpressConfiguration settings) => settings.Apps.Where(a => a.Account == "")
        .SelectMany(app => new ExpressMount[] { app }.Concat(app.Directories)).Select(mount => mount.Folder).Distinct(StringComparer.OrdinalIgnoreCase);

    internal static IEnumerable<string> WritableFolders(ExpressConfiguration settings)
    {
        foreach (var app in settings.Apps.Where(a => a.Account == ""))
            foreach (var path in app.WritePaths(false))
                if (Directory.Exists(path)) yield return path;
        foreach (var root in Folders(settings))
        {
            foreach (var name in new[] { "App_Data", "Data", "Log", "Logs" })
            {
                var folder = Path.Combine(root, name);
                if (!Directory.Exists(folder)) continue;
                WebDirectorySecurity.RejectReparseAncestors(folder);
                yield return folder;
            }
        }
    }

    private static void ApplyAccess(ExpressConfiguration old, ExpressConfiguration next, SecurityIdentifier sid)
    {
        ExpressIdentity.ApplyGrants(next);
        var roots = Folders(next).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var writable = WritableFolders(next).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var previous = Folders(old).Concat(WritableFolders(old));
        foreach (var folder in previous.Except(roots.Concat(writable), StringComparer.OrdinalIgnoreCase))
            Access(folder, sid, false);
        foreach (var folder in roots) Access(folder, sid, true);
        foreach (var folder in writable)
            if (!roots.Contains(folder)) Access(folder, sid, true, FileSystemRights.Modify);
    }

    private static void Configure(ExpressConfiguration old, ExpressConfiguration next)
    {
        Directory.CreateDirectory(Logs);
        PathUtil.TryDeleteFile(ExpressService.CommandFile);
        var sid = PanelBootServices.ServiceSid(Name);
        WebDirectorySecurity.EnsureTreeAccess(Logs, new[] { sid }, false);
        foreach (var group in next.Apps.GroupBy(app => app.Key))
            Generate(Path.Combine(Root, "groups", group.Key), group, Bin(group.First().Bits), Logs);
        ApplyAccess(old, next, sid);
        var desired = next.Sites.Select(site => site.Port).ToArray();
        foreach (var port in old.Sites.Select(site => site.Port).Except(desired)) Bind(port, sid, false);
        foreach (var site in next.Sites) Bind(site.Port, sid, true, site.LocalOnly || site.DirectNginx);
        foreach (var key in old.Apps.Select(a => a.Key).Except(next.Apps.Select(a => a.Key)))
            DeletePrivate(Path.Combine(Root, "groups", key));
        if (!File.Exists(Config) || Parse(Read()).Serialize() != next.Serialize())
            AtomicFile.WriteAllText(Config, next.Serialize());
    }

    private static void Access(string folder, SecurityIdentifier sid, bool grant, FileSystemRights rights = FileSystemRights.ReadAndExecute)
    {
        if (!Directory.Exists(folder)) return;
        WebDirectorySecurity.RejectReparseAncestors(folder);
        var acl = Directory.GetAccessControl(folder);
        acl.PurgeAccessRules(sid);
        if (grant) acl.AddAccessRule(new FileSystemAccessRule(sid, rights,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        Directory.SetAccessControl(folder, acl);
    }

    private static void ReserveHttpPorts(HashSet<int> used, ExpressConfiguration old)
    {
        var result = ProcessRunner.RunSynchronously(Path.Combine(Environment.SystemDirectory, "netsh.exe"),
            "http show urlacl", Root, captureOutput: true);
        if (result.ExitCode != 0) throw new IOException("无法读取 HTTP 监听授权。");
        var own = old.Sites.Select(site => $"http://+:{site.Port}/").ToHashSet();
        foreach (System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(
                     result.StandardOutput, @"(?i)https?://[^/\s]+:(\d+)/\S*"))
            if (!own.Contains(match.Value) && int.TryParse(match.Groups[1].Value, out var port)) used.Add(port);
    }

    private static void Bind(int port, SecurityIdentifier sid, bool enable, bool localOnly = false)
    {
        if (port is < 1024 or > 65535) throw new InvalidDataException("端口无效。");
        var url = $"url=http://+:{port}/";
        var acl = $"D:(A;;GX;;;{sid.Value})";
        var netsh = Path.Combine(Environment.SystemDirectory, "netsh.exe");
        var info = ProcessRunner.RunSynchronously(netsh, "http show urlacl " + url, Root, captureOutput: true);
        var owns = info.StandardOutput.Contains(acl, StringComparison.OrdinalIgnoreCase);
        if (enable != owns)
        {
            var command = enable ? $"http add urlacl {url} sddl={acl}" : $"http delete urlacl {url}";
            if (ProcessRunner.RunSynchronously(netsh, command, Root).ExitCode != 0)
                throw new InvalidOperationException($"端口 {port} 的 HTTP 监听授权失败，请检查端口占用。");
        }
        dynamic policy = Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FwPolicy2", true)!);
        var ruleName = $"{Name} TCP {port}";
        policy.Rules.Remove(ruleName);
        if (!enable || localOnly) return;
        dynamic rule = Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FWRule", true)!);
        rule.Name = ruleName;
        rule.Protocol = 6;
        rule.LocalPorts = port.ToString();
        rule.Direction = 1;
        rule.Action = 1;
        rule.Enabled = true;
        policy.Rules.Add(rule);
    }

    internal static void Remove()
    {
        if (!File.Exists(Marker)) return;
        WebDirectorySecurity.RejectReparseAncestors(Root);
        if (File.ReadAllText(Marker) != Name) throw new InvalidDataException("IIS Express Plus 目录标记不匹配。");
        if (Installed)
        {
            Sc.Stop(Name, Title, elevated: false);
            var current = Parse(Read());
            var sid = PanelBootServices.ServiceSid(Name);
            foreach (var site in current.Sites) Bind(site.Port, sid, false);
            ApplyAccess(current, new ExpressConfiguration(), sid);
            Sc.Delete(Name, Title, elevated: false);
        }
        DeletePrivate(Root);
    }

    private static void DeletePrivate(string path)
    {
        if (!Directory.Exists(path)) return;
        if (!MySqlOwnership.IsSameOrUnder(path, Root)) throw new IOException("目录越界。");
        WebDirectorySecurity.RejectReparseAncestors(path);
        Directory.Delete(path, recursive: true);
    }
}
