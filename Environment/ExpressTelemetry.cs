using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.Text.RegularExpressions;
using static MCPanel.ExpressConfiguration;

namespace MCPanel;

internal static class DailyLogs
{
    internal static void Clean(string folder, string pattern, DateTime now)
    {
        if (!Directory.Exists(folder)) return;
        try
        {
            WebDirectorySecurity.RejectReparseAncestors(folder);
            foreach (var file in Directory.EnumerateFiles(folder))
                if (Regex.IsMatch(Path.GetFileName(file), pattern) &&
                    (File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0 &&
                    File.GetLastWriteTimeUtc(file) < now.AddDays(-30))
                    PathUtil.TryDeleteFile(file);
        }
        catch (Exception error)
        {
            PanelLog.WriteThrottled(PanelLog.WorkLog("log-cleanup.log"), "清理过期日志失败", error);
        }
    }

    internal static void Gateway(string root) =>
        Clean(Path.Combine(root, "logs"), @"^mcgo-gateway-\d{4}-\d\d-\d\d\.log$", DateTime.UtcNow);
}

internal sealed class ExpressTelemetry
{
    private static string FileFor(string category) => Path.Combine(Logs, $"{category}-{DateTime.Now:yyyyMMdd}.log");
    internal static string ServiceLog => FileFor("service");
    internal static string WithoutQuery(string message) =>
        Regex.Replace(message, @"\?[^\s""']*", "?[redacted]");
    internal static void Socket(int port, string reason) =>
        PanelLog.Write(FileFor("websocket"), $"WebSocket 端口 {port} {reason}");

    private readonly Dictionary<string, long> _cursor = new();
    private DateTime _next;
    private DateTime _clean;

    internal void Poll(ExpressConfiguration configuration)
    {
        var now = DateTime.UtcNow;
        if (now < _next) return;
        _next = now.AddMinutes(1);
        if (now >= _clean)
        {
            _clean = now.AddDays(1);
            DailyLogs.Clean(Logs, @"^(service|events|websocket)-\d{8}\.log(\.[1-3])?$", now);
            foreach (var app in configuration.Apps)
                DailyLogs.Clean(Path.Combine(Logs, app.Key, "W3SVC" + app.Backend), @"^u_ex\d{6}(_\d+)?\.log$", now);
        }
        Collect("System", "(EventID=7031 or EventID=7034)");
        Collect("Application", "(EventID=1309 or EventID=1000 or EventID=1026 or EventID=1301)");
    }

    private void Collect(string channel, string filter)
    {
        try
        {
            var checkpoint = Path.Combine(Logs, channel + ".cursor");
            if (!_cursor.TryGetValue(channel, out var last) && File.Exists(checkpoint))
                long.TryParse(File.ReadAllText(checkpoint), out last);
            var query = new EventLogQuery(channel, PathType.LogName,
                $"*[System[{filter} and TimeCreated[timediff(@SystemTime) <= 86400000]]]") { ReverseDirection = true };
            using var reader = new EventLogReader(query);
            long newest = 0;
            for (int i = 0; i < 256; i++)
            {
                using var entry = reader.ReadEvent();
                if (entry == null) break;
                var id = entry.RecordId ?? 0;
                if (i == 0) newest = id;
                if (id <= last && newest >= last) break;
                var fields = entry.Properties.Select(p => p.Value as string ?? "").ToArray();
                bool Has(string value) => fields.Any(v => v.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0);
                if (channel == "System" ? !Has(ExpressInstaller.Name) && !Has("IIS Express Plus") : !Has("iisexpress.exe")) continue;
                // Event data can include credentials and request URLs. Keep only the type and lookup key.
                var exception = fields.FirstOrDefault(s => Regex.IsMatch(s, @"^[\w.]{1,120}Exception$"));
                PanelLog.Write(FileFor("events"), $"{entry.TimeCreated:O} {channel} #{id} {entry.ProviderName} {entry.Id} " +
                    (channel == "System" ? "服务异常退出" : $"IIS Express 应用异常 {exception}"));
            }
            if (newest > 0 && newest != last)
            {
                AtomicFile.WriteAllText(checkpoint, newest.ToString());
                _cursor[channel] = newest;
            }
        }
        catch (Exception error)
        {
            PanelLog.WriteThrottled(ServiceLog, "无法采集 Windows " + channel + " 事件", error);
        }
    }
}
