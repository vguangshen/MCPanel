using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;

namespace MCPanel;

internal static class WebPermissionDiagnostic
{
    internal const string Title = "软件目录权限异常";
    private const string PathLabel = "异常路径：";
    internal static string LogPath => PanelLog.WorkLog("web-permissions.log");

    internal static string Describe(string path, SecurityIdentifier? sid, FileSystemRights denied, string reason)
    {
        var account = "未能确认";
        if (sid is not null)
        {
            account = sid.Value;
            try { account = sid.Translate(typeof(NTAccount)).Value + " (" + sid.Value + ")"; }
            catch (SystemException) { }
        }
        var rights = new List<string>();
        if ((denied & (FileSystemRights.ReadData | FileSystemRights.ReadPermissions |
                       FileSystemRights.ReadAttributes | FileSystemRights.ReadExtendedAttributes)) != 0) rights.Add("读取");
        if ((denied & (FileSystemRights.WriteData | FileSystemRights.AppendData |
                       FileSystemRights.WriteAttributes | FileSystemRights.WriteExtendedAttributes)) != 0) rights.Add("写入");
        if ((denied & FileSystemRights.ExecuteFile) != 0) rights.Add("执行或遍历");
        if ((denied & FileSystemRights.Delete) != 0) rights.Add("删除");
        if ((denied & FileSystemRights.DeleteSubdirectoriesAndFiles) != 0) rights.Add("删除子项");
        var product = WebDirectorySecurity.IsManagedProductPath(ComponentPaths.WebRoot, path)
            ? Path.GetFullPath(path).Substring(ComponentPaths.WebRoot.Length + 1).Split('\\')[0] : "Web 根目录";
        var permission = rights.Count > 0 ? "被拒绝的权限：" + string.Join("、", rights) : "缺少权限：未能确认";
        var advice = denied != 0 ? "请检查该路径的“属性 → 安全 → 高级”中的拒绝规则，确认后再调整并重试。"
            : "请检查目录安全设置及面板运行账户的权限，然后重试。";
        return $"{Title}\n软件目录：{product}\n{PathLabel}{path}\n运行账户：{account}\n{permission}\n失败原因：{reason}\n\n{advice}";
    }

    internal static bool IsDiagnostic(string message) =>
        message.Contains(Title + "\n") && message.Contains("\n" + PathLabel);

    internal static string? Folder(string message)
    {
        var line = message.Split('\n').FirstOrDefault(x => x.StartsWith(PathLabel, StringComparison.Ordinal));
        if (line is null) return null;
        var path = Path.GetFullPath(line.Substring(PathLabel.Length).Trim());
        var root = ComponentPaths.WebRoot;
        if (!path.Equals(root, StringComparison.OrdinalIgnoreCase) && !WebDirectorySecurity.IsManagedProductPath(root, path))
            return null;
        while (!Directory.Exists(path))
        {
            if (path.Equals(root, StringComparison.OrdinalIgnoreCase)) return null;
            path = Path.GetDirectoryName(path)!;
        }
        WebDirectorySecurity.RejectReparseAncestors(path);
        return path;
    }

    internal static string Detail(Exception error)
    {
        if (error is AggregateException aggregate)
        {
            foreach (var item in aggregate.Flatten().InnerExceptions)
            {
                var detail = Detail(item);
                if (IsDiagnostic(detail)) return detail;
            }
        }
        if (IsDiagnostic(error.Message)) return error.Message;
        return error.InnerException is null ? error.Message : Detail(error.InnerException);
    }

    internal static Exception ScriptFailure(string script, string fallback)
    {
        var report = script + ".acl-error";
        try
        {
            if (File.Exists(report) && new FileInfo(report).Length <= 65536)
            {
                var lines = File.ReadAllLines(report);
                if (lines.Length >= 4 && WebDirectorySecurity.IsManagedProductPath(ComponentPaths.WebRoot, lines[0])
                    && int.TryParse(lines[2], out var mask))
                {
                    var sid = lines[1].Length == 0 ? null : new SecurityIdentifier(lines[1]);
                    var message = Describe(lines[0], sid, (FileSystemRights)mask, lines[3]);
                    PanelLog.Write(LogPath, fallback + "\n" + message);
                    return new UnauthorizedAccessException(message);
                }
            }
        }
        catch (Exception error) { PanelLog.Write(LogPath, fallback, error); }
        finally { PathUtil.TryDeleteFile(report); }
        return new InvalidOperationException(fallback);
    }
}
