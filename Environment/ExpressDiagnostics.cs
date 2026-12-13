using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using static MCPanel.ExpressConfiguration;

namespace MCPanel;

internal static class ExpressDiagnostics
{
    internal static string Ports(ExpressSite site)
    {
        var active = SystemProbe.GetActiveTcpPorts(throwOnError: true);
        var samples = ExpressInstaller.Running && File.Exists(Status) &&
            DateTime.UtcNow - File.GetLastWriteTimeUtc(Status) < TimeSpan.FromSeconds(12)
            ? JsonSerializer.Deserialize<ExpressSample[]>(ReadSnapshot(Status)) ?? [] : Array.Empty<ExpressSample>();
        string State(int port) => port == 0 ? "待分配" : port + (active.Contains(port) ? " · 监听中" : " · 未监听");
        var rows = new List<string> { $"网站入口  {State(site.Port)} · {(site.LocalOnly || site.DirectNginx ? "仅本机" : "允许外部访问")}" };
        var ports = new HashSet<int> { site.Port };
        foreach (var app in site.Applications)
        {
            var worker = samples.FirstOrDefault(s => s.Ports?.ContainsKey(app.Backend) == true);
            int port = worker?.Ports?[app.Backend] ?? app.Backend;
            ports.Add(port);
            if (site.Rolling && app.Standby > 0)
                rows.Add($"备用 {app.Path}  {State(port == app.Backend ? app.Standby : app.Backend)}");
            rows.Add($"内部 {app.Path}  {State(port)}" + (worker == null ? " · 无运行记录" : $" · PID {worker.Pid}"));
        }
        rows.Add("");
        var rules = NginxRuntimeManager.LoadOptions()?.Rules.Where(rule =>
            Uri.TryCreate(rule.ProxyTarget, UriKind.Absolute, out var uri) && uri.IsLoopback && ports.Contains(uri.Port)).ToArray() ?? [];
        rows.Add($"关联 Nginx 规则 · {rules.Length}");
        var map = NginxUpstreams.From(new ExpressConfiguration { Sites = { site } });
        foreach (var rule in rules)
            foreach (var route in map.Resolve(rule))
            rows.Add($"{(rule.Enabled ? "启用" : "禁用")}  {rule.ServerName}:{rule.ListenPort}" +
                (rule.SslEnabled ? $" / HTTPS {rule.HttpsPort}" : "") + $" {route.Location} → {(route.Standby > 0 ? $"本机 {route.DirectPort} / {route.Standby} · 平滑直连" : route.Target + (route.DirectPort != null ? " · 直连" : ""))}");
        return string.Join(Environment.NewLine, rows);
    }

    internal static string Access(ExpressSite site)
    {
        var config = new ExpressConfiguration { Sites = { site } }.CloneDraft();
        var deployed = site.Applications.Where(a => a.Backend > 0).Select(a => a.Backend).ToHashSet();
        config.ValidateAndAssign(new(), _ => true);
        var result = new List<string>();
        foreach (var app in config.Apps)
        {
            var account = app.Account == "" ? @"NT SERVICE\MCGoPanelExpress" : app.Account;
            var sid = ExpressIdentity.Sid(app.Account);
            result.Add($"{app.Path} · {account}");
            var single = new ExpressConfiguration { Sites = { new ExpressSite { Applications = new() { new ExpressApp
                { Folder = app.Folder, Writable = app.Writable, Directories = app.Directories } } } } };
            foreach (var folder in new[] { app.Folder }.Concat(app.Directories.Select(d => d.Folder)))
                result.Add(Check(folder, sid, FileSystemRights.ReadAndExecute));
            foreach (var folder in ExpressInstaller.WritableFolders(single).Distinct(StringComparer.OrdinalIgnoreCase))
                result.Add(Check(folder, sid, FileSystemRights.Modify));
            if (deployed.Contains(app.Backend))
            {
                result.Add(Check(Path.Combine(Logs, app.Key), sid, FileSystemRights.Modify));
                if (app.Clr != "None")
                    result.Add(Check(Path.Combine(Logs, app.Key, "aspnet", app.Backend.ToString()), sid, FileSystemRights.Modify));
            }
        }
        result.Add("检查目录 ACL 中的账户及通用授权。组策略、子文件独立权限和文件锁需另行核实。");
        return string.Join(Environment.NewLine, result);
    }

    internal static string Check(string folder, SecurityIdentifier sid, FileSystemRights required)
    {
        var label = required == FileSystemRights.Modify ? "修改" : "读取执行";
        if (!Directory.Exists(folder)) return "目录不存在 · " + folder;
        WebDirectorySecurity.RejectReparseAncestors(folder);
        var allow = (FileSystemRights)0;
        var deny = (FileSystemRights)0;
        foreach (FileSystemAccessRule rule in Directory.GetAccessControl(folder)
                     .GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if ((rule.PropagationFlags & PropagationFlags.InheritOnly) != 0) continue;
            var id = (SecurityIdentifier)rule.IdentityReference;
            if (!sid.Equals(id) && !id.IsWellKnown(WellKnownSidType.WorldSid) &&
                !id.IsWellKnown(WellKnownSidType.AuthenticatedUserSid)) continue;
            if (rule.AccessControlType == AccessControlType.Deny) deny |= rule.FileSystemRights;
            else allow |= rule.FileSystemRights;
        }
        var state = (deny & required) != 0 ? "拒绝" : (allow & required) == required ? "通过" : "未发现完整授权";
        return $"{state} · {label} · {folder}";
    }
}
