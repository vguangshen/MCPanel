using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;

namespace MCPanel;

/// <summary>
/// Keep runtime and panel-operator write access within the managed web tree.
/// Preserve other ACL entries and inheritance settings.
/// </summary>
internal static class WebDirectorySecurity
{
    internal const string RepairArgument = "--repair-managed-web-permissions";
    private const string MigrationFile = "web-permissions-v4.completed";
    private static string IisMarkerPath => Path.Combine(ComponentPaths.StoreDataRoot, "iis-permissions-v4.completed");
    private static string AppCmd => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
        "System32", "inetsrv", "appcmd.exe");

    /// <summary>IIS's anonymous user, which impersonating ASP.NET pages run file access as.</summary>
    internal static readonly SecurityIdentifier AnonymousIisUser = new("S-1-5-17");
    private static string MarkerPath => Path.Combine(ComponentPaths.StoreDataRoot, MigrationFile);
    private static string LogPath => PanelLog.WorkLog("web-permissions.log");
    private const InheritanceFlags DirectoryInheritance =
        InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;

    internal static bool IsManagedProductPath(string webRoot, string path)
    {
        var root = Path.GetFullPath(webRoot).TrimEnd('\\', '/');
        var full = Path.GetFullPath(path).TrimEnd('\\', '/');
        if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return false;
        var downloads = Path.Combine(root, ".downloads");
        return !full.Equals(downloads, StringComparison.OrdinalIgnoreCase) &&
            !full.StartsWith(downloads + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    internal static void RejectReparseAncestors(string path)
    {
        for (DirectoryInfo? directory = new DirectoryInfo(Path.GetFullPath(path)); directory is not null; directory = directory.Parent)
        {
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("拒绝通过重解析点修改网站目录权限：" + directory.FullName);
        }
    }

    internal static IReadOnlyList<SecurityIdentifier> IncludePanelOperators(
        string installRoot, IEnumerable<SecurityIdentifier> accounts)
    {
        // Tomcat launches under the Windows panel operator, not necessarily
        // the elevated worker that installed the product.
        var operators = Directory.GetAccessControl(installRoot, AccessControlSections.Access)
            .GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .Where(rule => rule.AccessControlType == AccessControlType.Allow &&
                (rule.FileSystemRights & FileSystemRights.Modify) == FileSystemRights.Modify &&
                (rule.InheritanceFlags & DirectoryInheritance) == DirectoryInheritance &&
                rule.PropagationFlags == PropagationFlags.None &&
                InstallDirectorySecurity.IsAcceptableOwner((SecurityIdentifier)rule.IdentityReference))
            .Select(rule => (SecurityIdentifier)rule.IdentityReference);
        return accounts.Concat(operators)
            .Concat(new[] { InstallDirectorySecurity.Administrators, InstallDirectorySecurity.LocalSystem })
            .Distinct().ToArray();
    }

    internal static void EnsureTreeAccess(string root, IEnumerable<SecurityIdentifier> accounts,
        bool repairProtectedChildren, bool iisProduct = false)
    {
        RejectReparseAncestors(root);
        var identities = accounts.Distinct().ToArray();
        var rootDirectory = new DirectoryInfo(root);
        try { EnsureAcl(rootDirectory, identities, iisProduct); }
        catch (UnauthorizedAccessException error) when (!WebPermissionDiagnostic.IsDiagnostic(error.Message))
        {
            throw new UnauthorizedAccessException(WebPermissionDiagnostic.Describe(root, null, 0, error.Message), error);
        }
        if (!repairProtectedChildren) return;

        var pending = new Stack<DirectoryInfo>();
        pending.Push(rootDirectory);
        var failures = new List<Exception>();
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            try
            {
                // Recheck before enumerating an existing directory.
                if ((File.GetAttributes(directory.FullName) & FileAttributes.ReparsePoint) != 0)
                    continue;
                foreach (var item in directory.EnumerateFileSystemInfos())
                {
                    try
                    {
                        if ((File.GetAttributes(item.FullName) & FileAttributes.ReparsePoint) != 0)
                            continue;
                        if (directory.FullName.Equals(rootDirectory.FullName, StringComparison.OrdinalIgnoreCase) &&
                            item.Name.Equals(".downloads", StringComparison.OrdinalIgnoreCase))
                            continue;
                        EnsureAcl(item, identities, iisProduct);
                        if (item is DirectoryInfo child) pending.Push(child);
                    }
                    catch (Exception error)
                    {
                        failures.Add(AccessFailure(item.FullName, error));
                    }
                }
            }
            catch (Exception error)
            {
                failures.Add(AccessFailure(directory.FullName, error));
            }
        }
        if (failures.Count != 0)
            throw new AggregateException("部分网站目录权限未能修复。", failures);
    }

    private static IOException AccessFailure(string path, Exception error) =>
        new(error is UnauthorizedAccessException && !WebPermissionDiagnostic.IsDiagnostic(error.Message)
            ? WebPermissionDiagnostic.Describe(path, null, 0, error.Message)
            : "网站权限检查失败：" + path, error);

    private static void EnsureAcl(FileSystemInfo item, SecurityIdentifier[] accounts, bool iisProduct)
    {
        var directory = item as DirectoryInfo;
        FileSystemSecurity security = directory is not null
            ? (FileSystemSecurity)Directory.GetAccessControl(item.FullName, AccessControlSections.Access)
            : File.GetAccessControl(item.FullName, AccessControlSections.Access);
        var inheritance = directory is not null ? DirectoryInheritance : InheritanceFlags.None;
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();

        // An inherited grant cannot override a direct deny on a child.
        var required = FileSystemRights.Modify;
        if (iisProduct && directory is not null) required |= FileSystemRights.DeleteSubdirectoriesAndFiles;
        foreach (var rule in rules)
        {
            if (rule.AccessControlType == AccessControlType.Deny &&
                accounts.Contains((SecurityIdentifier)rule.IdentityReference) &&
                (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0 &&
                (rule.FileSystemRights & required) != 0)
                throw new UnauthorizedAccessException(WebPermissionDiagnostic.Describe(item.FullName,
                    (SecurityIdentifier)rule.IdentityReference, rule.FileSystemRights & required,
                    "Windows 访问控制规则明确拒绝了该账户的权限。"));
        }
        var changed = false;
        foreach (var account in accounts)
        {
            var present = rules.Any(rule => rule.AccessControlType == AccessControlType.Allow &&
                account.Equals(rule.IdentityReference) &&
                (rule.FileSystemRights & required) == required &&
                (rule.InheritanceFlags & inheritance) == inheritance &&
                rule.PropagationFlags == PropagationFlags.None);
            if (present) continue;

            security.AddAccessRule(new FileSystemAccessRule(account,
                required | FileSystemRights.Synchronize, inheritance,
                PropagationFlags.None, AccessControlType.Allow));
            changed = true;
        }
        if (!changed) return;
        // Recheck the path before changing ACLs; do not traverse junctions.
        if ((File.GetAttributes(item.FullName) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("拒绝修改重解析点权限：" + item.FullName);
        if (directory is not null)
            Directory.SetAccessControl(item.FullName, (DirectorySecurity)security);
        else
            File.SetAccessControl(item.FullName, (FileSecurity)security);
    }

    internal static bool NeedsMigration(bool webComplete, bool hasIis, bool iisComplete) =>
        !webComplete || (hasIis && !iisComplete);

    internal static bool MigrationNeeded =>
        NeedsMigration(File.Exists(MarkerPath), File.Exists(AppCmd), File.Exists(IisMarkerPath));

    internal static int RunRepair(string? request = null)
    {
        if (!ProcessRunner.IsAdministrator()) return 5;
        try
        {
            RepairPermissions(requireIis: false);
            return 0;
        }
        catch (Exception error)
        {
            if (Guid.TryParseExact(request, "N", out var id))
            {
                try { AtomicFile.WriteAllText(ReportPath(id), error.Message); }
                catch (Exception writeError) { PanelLog.Write(LogPath, "保存权限诊断失败", writeError); }
            }
            return 1;
        }
    }

    private static string ReportPath(Guid id) => PanelLog.WorkLog($"web-permissions-{id:N}.error");

    internal static void RepairPermissions(bool requireIis)
    {
        try
        {
            if (!ProcessRunner.IsAdministrator())
                throw new UnauthorizedAccessException("网站目录授权需要管理员权限。");
            if (File.Exists(MarkerPath)) File.Delete(MarkerPath);
            if (File.Exists(IisMarkerPath)) File.Delete(IisMarkerPath);
            var failures = new List<Exception>();
            try
            {
                InstallDirectorySecurity.EnsureWebAccess(ComponentPaths.ApplicationRoot,
                    InstallDirectorySecurity.WebServiceAccounts(), repairProtectedChildren: true);
                AtomicFile.WriteAllText(MarkerPath, "4");
            }
            catch (AggregateException error)
            {
                // A broken descendant must not prevent the other pools receiving their grants.
                failures.Add(error);
            }

            var hasIis = File.Exists(AppCmd);
            if (hasIis)
            {
                try
                {
                    RepairExistingIisApplications(AppCmd);
                    AtomicFile.WriteAllText(IisMarkerPath, "4");
                }
                catch (Exception error) { failures.Add(error); }
            }
            else if (requireIis) failures.Add(new FileNotFoundException("未找到 IIS 配置工具。", AppCmd));
            if (failures.Count > 0) throw new AggregateException(failures);
            if (!hasIis)
            {
                PanelLog.Write(LogPath, "Web 目录已授权，检测到 IIS 后再检查站点权限。");
                return;
            }
            PanelLog.Write(LogPath, "已检查 web 目录及 IIS 应用程序池、IIS_IUSRS 和 IUSR 权限。");
        }
        catch (Exception error)
        {
            PanelLog.Write(LogPath, "修复 web 目录权限失败", error);
            var detail = WebPermissionDiagnostic.Detail(error);
            throw new IOException($"网站目录授权失败：{detail} 请查看 StoreData\\Work\\web-permissions.log。", error);
        }
    }

    internal static void EnsureIisProductAccess(string physical, SecurityIdentifier sid) =>
        EnsureTreeAccess(physical, new[] { sid, AnonymousIisUser, InstallDirectorySecurity.IisUsers },
            repairProtectedChildren: true, iisProduct: true);

    private static void RepairExistingIisApplications(string appcmd)
    {
        string Read(string arguments)
        {
            var result = ProcessRunner.RunSynchronously(appcmd, arguments, Path.GetDirectoryName(appcmd),
                captureOutput: true, timeout: TimeSpan.FromSeconds(30));
            if (result.ExitCode != 0)
                throw new IOException("读取 IIS 配置失败：" + arguments + "；" + result.CombinedOutput);
            return result.StandardOutput.Trim();
        }

        var failures = new List<Exception>();
        foreach (var app in Read("list app /text:APP.NAME").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var name = app.Trim();
                var vdir = Compat.QuoteCommandLineArgument(name.TrimEnd('/') + "/");
                var physical = Environment.ExpandEnvironmentVariables(Read("list vdir " + vdir + " /text:physicalPath"));
                if (string.IsNullOrWhiteSpace(physical) || !Path.IsPathRooted(physical) ||
                    !IsManagedProductPath(ComponentPaths.WebRoot, physical) || !Directory.Exists(physical))
                    continue;
                var pool = Read("list app " + Compat.QuoteCommandLineArgument(name) + " /text:applicationPool");
                var poolArg = Compat.QuoteCommandLineArgument(pool);
                var type = Read("list apppool " + poolArg + " /text:processModel.identityType");
                var account = type.Equals("ApplicationPoolIdentity", StringComparison.OrdinalIgnoreCase)
                    ? @"IIS AppPool\" + pool
                    : type.Equals("SpecificUser", StringComparison.OrdinalIgnoreCase)
                        ? Read("list apppool " + poolArg + " /text:processModel.userName")
                        : type;
                var sid = InstallDirectorySecurity.ResolveServiceAccount(account)
                    ?? throw new IOException("无法识别 IIS 应用程序池账户：" + pool);
                // The pool identity runs the site; IUSR is who an impersonating page writes as.
                EnsureIisProductAccess(physical, sid);
            }
            catch (Exception error)
            {
                failures.Add(new IOException("IIS 应用目录授权失败：" + app, error));
            }
        }
        if (failures.Count != 0)
            throw new AggregateException("部分 IIS 应用目录未能修复。", failures);
    }

    internal static async Task RepairAsync(CancellationToken cancellationToken = default)
    {
        if (ProcessRunner.IsAdministrator())
        {
            await Task.Run(() => RepairPermissions(requireIis: false), cancellationToken);
            return;
        }
        var id = Guid.NewGuid();
        var report = ReportPath(id);
        try
        {
            var result = await ProcessRunner.RunAsync(Path.Combine(ComponentPaths.ApplicationRoot, "MCPanel.exe"),
                $"{RepairArgument} {id:N}", ComponentPaths.ApplicationRoot, elevated: true, cancellationToken: cancellationToken);
            if (result.ExitCode == 0) return;
            if (File.Exists(report)) throw new UnauthorizedAccessException(File.ReadAllText(report));
        }
        finally { PathUtil.TryDeleteFile(report); }
        throw new UnauthorizedAccessException("修复网站目录权限失败，请查看 StoreData\\Work\\web-permissions.log。");
    }

    internal static async Task EnsureManagedProductAccessAsync(string path, CancellationToken cancellationToken)
    {
        if (!IsManagedProductPath(ComponentPaths.WebRoot, path))
            return; // External directories are not automatically re-permissioned.

        var root = InstallDirectorySecurity.ValidateInstallRoot(ComponentPaths.ApplicationRoot);
        var accounts = IncludePanelOperators(root, InstallDirectorySecurity.WebServiceAccounts());
        try
        {
            await Task.Run(() => EnsureTreeAccess(path, accounts, repairProtectedChildren: true), cancellationToken);
        }
        catch (Exception error) when (!ProcessRunner.IsAdministrator() &&
            (error is UnauthorizedAccessException || error is AggregateException))
        {
            // Only the fixed, validated web root is passed to the elevated helper.
            await RepairAsync(cancellationToken);
            await Task.Run(() => EnsureTreeAccess(path, accounts, repairProtectedChildren: true), cancellationToken);
        }
        catch (Exception error)
        {
            PanelLog.Write(LogPath, "修复产品目录权限失败：" + path, error);
            var detail = WebPermissionDiagnostic.Detail(error);
            if (WebPermissionDiagnostic.IsDiagnostic(detail)) throw new UnauthorizedAccessException(detail, error);
            throw;
        }
    }
}
