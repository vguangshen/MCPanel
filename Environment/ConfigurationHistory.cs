using System.IO;
using System.Text.RegularExpressions;

namespace MCPanel;

internal static class ConfigurationHistory
{
    internal static void Save(string root, Action<string> copy)
    {
        var history = Path.Combine(root, "mcgo-backups");
        WebDirectorySecurity.RejectReparseAncestors(root);
        Directory.CreateDirectory(history);
        WebDirectorySecurity.RejectReparseAncestors(history);
        var destination = Path.Combine(history, DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fffffff") + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(destination);
        copy(destination);
        foreach (var dir in Directory.GetDirectories(history)
                     .Where(p => Regex.IsMatch(Path.GetFileName(p), @"^\d{8}-\d{6}-\d{7}-[a-f0-9]{32}$"))
                     .OrderByDescending(p => p, StringComparer.Ordinal).Skip(10))
        {
            if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) continue;
            foreach (var file in Directory.GetFiles(dir))
                if (Path.GetFileName(file) is "sites.json" or "nginx.conf" ||
                    Regex.IsMatch(Path.GetFileName(file), @"^x(32|64)-.+\.config$"))
                    PathUtil.TryDeleteFile(file);
            if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
        }
    }
}
