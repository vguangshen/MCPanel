using System;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MCPanel.Tests;

public sealed partial class ReliabilityTests
{
    [TestMethod]
    public void IisProductFoldersAlsoLetImpersonatingPagesWrite()
    {
        // An ASP.NET page with <identity impersonate="true"/> saves web.config as IUSR.
        var script = ManagedIisPermissionsScript.Functions;
        StringAssert.Contains(script, "'S-1-5-17', 'S-1-5-32-568'");
        StringAssert.Contains(script, "Set-McPanelIisAcl $directory");
        StringAssert.Contains(script, "Set-McPanelIisAcl $item");
        Assert.AreEqual("S-1-5-17", WebDirectorySecurity.AnonymousIisUser.Value);
        var repair = ReadRepositoryFile("Update/WebDirectorySecurity.cs");
        StringAssert.Contains(repair, "EnsureIisProductAccess(physical, sid)");
        StringAssert.Contains(repair, "web-permissions-v4.completed");
        StringAssert.Contains(repair, "iis-permissions-v4.completed");
    }

    [TestMethod]
    public void IisInstalledAfterWebMigrationStillRequiresSitePermissions()
    {
        Assert.IsTrue(WebDirectorySecurity.NeedsMigration(false, false, false));
        Assert.IsFalse(WebDirectorySecurity.NeedsMigration(true, false, false));
        Assert.IsTrue(WebDirectorySecurity.NeedsMigration(true, true, false));
        Assert.IsFalse(WebDirectorySecurity.NeedsMigration(true, true, true));
        var installer = ReadRepositoryFile("Environment/EnvironmentInstaller.Iis.cs");
        var install = installer.IndexOf("await RunElevatedPowerShellAsync", StringComparison.Ordinal);
        var grant = installer.IndexOf("WebDirectorySecurity.RepairPermissions(requireIis: true)", StringComparison.Ordinal);
        var clear = installer.IndexOf("PathUtil.TryDeleteFile(repairMarker)", StringComparison.Ordinal);
        Assert.IsTrue(install >= 0 && grant > install && clear > grant,
            "IIS 安装脚本执行后必须检查网站目录权限，成功后才能清除配置修复标记。");
    }

    [TestMethod]
    public void WebsiteActionsDoNotOfferBindingRepair()
    {
        Assert.IsFalse(ReadRepositoryFile("Resources/MainWindowTemplates.xaml").Contains("修复绑定"));
        Assert.IsFalse(ReadRepositoryFile("MainWindow.Products.cs").Contains("InstalledProductRepair_Click"));
        StringAssert.Contains(ReadRepositoryFile("MainWindow.Products.cs"), "BindLocalPlatformAsync");
    }

    [TestMethod]
    public async System.Threading.Tasks.Task IisBindingScriptAndMigrationGrantMatchingDirectoryRights()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var pool = new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null);
            foreach (var mode in new[] { "binding", "migration" })
            {
                var product = Directory.CreateDirectory(Path.Combine(root, mode)).FullName;
                var child = Directory.CreateDirectory(Path.Combine(product, "data")).FullName;
                var acl = Directory.GetAccessControl(child);
                acl.SetAccessRuleProtection(true, true);
                Directory.SetAccessControl(child, acl);
                var config = Path.Combine(child, "web.config");
                File.WriteAllText(config, "test");
                if (mode == "binding")
                {
                    var script = Path.Combine(root, "grant.ps1");
                    File.WriteAllText(script, "$ErrorActionPreference='Stop'\r\n" + ManagedIisPermissionsScript.Functions + """

                        function Get-TestPool { $global:LASTEXITCODE=0; 'LocalService' }
                        Grant-McPanelIisProductAccess $PSScriptRoot (Join-Path $PSScriptRoot 'binding') 'test' 'Get-TestPool'
                        """, new System.Text.UTF8Encoding(true));
                    var result = await ProcessRunner.RunPowerShellFileAsync(script, elevated: false,
                        cancellationToken: System.Threading.CancellationToken.None, captureOutput: true);
                    Assert.AreEqual(0, result.ExitCode, result.CombinedOutput);
                }
                else WebDirectorySecurity.EnsureIisProductAccess(product, pool);
                foreach (var sid in new[] { pool, WebDirectorySecurity.AnonymousIisUser, InstallDirectorySecurity.IisUsers })
                {
                    foreach (var path in new[] { product, child })
                    {
                        var required = FileSystemRights.Modify | FileSystemRights.DeleteSubdirectoriesAndFiles;
                        Assert.IsTrue(Directory.GetAccessControl(path).GetAccessRules(true, true, typeof(SecurityIdentifier))
                            .Cast<FileSystemAccessRule>().Any(r => r.IdentityReference.Equals(sid) &&
                                r.AccessControlType == AccessControlType.Allow && (r.FileSystemRights & required) == required),
                            path + " " + sid);
                    }
                    Assert.IsTrue(HasWebModify(File.GetAccessControl(config), sid));
                }
            }
        }
        finally { DeleteTemporaryTree(root); }
    }

    [TestMethod]
    public void WebPermissionDialogShowsAccountRightsAndActions()
    {
        var message = WebPermissionDiagnostic.Describe(Path.Combine(ComponentPaths.WebRoot, "YX030211", "upload"),
            WebDirectorySecurity.AnonymousIisUser, FileSystemRights.WriteData | FileSystemRights.Delete, "拒绝");
        StringAssert.Contains(message, "YX030211");
        StringAssert.Contains(message, "S-1-5-17");
        StringAssert.Contains(message, "写入、删除");
        Assert.IsNull(WebPermissionDiagnostic.Folder(WebPermissionDiagnostic.Describe(
            ComponentPaths.ApplicationRoot, null, 0, "test")));
        RunWebsiteUiTest(() =>
        {
            var dialog = new PanelMessageDialog(message, "安装", System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Warning);
            try
            {
                var buttons = (System.Windows.Controls.StackPanel)dialog.FindName("ButtonsPanel");
                CollectionAssert.AreEqual(new[] { "打开目录", "查看日志", "关闭" },
                    buttons.Children.Cast<System.Windows.Controls.Button>().Select(b => b.Content.ToString()).ToArray());
            }
            finally { dialog.Close(); }
        });
    }

    [TestMethod]
    public async System.Threading.Tasks.Task IisScriptReportsDeniedInheritedChildToParent()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var child = Directory.CreateDirectory(Path.Combine(root, "site", "uploads")).FullName;
            var acl = Directory.GetAccessControl(child);
            acl.AddAccessRule(new FileSystemAccessRule(WebDirectorySecurity.AnonymousIisUser,
                FileSystemRights.WriteData, AccessControlType.Deny));
            Directory.SetAccessControl(child, acl);
            var script = Path.Combine(root, "deny.ps1");
            File.WriteAllText(script, "$ErrorActionPreference='Stop'\r\n" + ManagedIisPermissionsScript.Functions + """

                function Get-TestPool { $global:LASTEXITCODE=0; 'LocalService' }
                Grant-McPanelIisProductAccess $PSScriptRoot (Join-Path $PSScriptRoot 'site') 'test' 'Get-TestPool'
                """, new System.Text.UTF8Encoding(true));
            var result = await ProcessRunner.RunPowerShellFileAsync(script, elevated: false,
                cancellationToken: System.Threading.CancellationToken.None, captureOutput: true);
            Assert.AreNotEqual(0, result.ExitCode);
            Assert.IsTrue(File.Exists(script + ".acl-error"), result.CombinedOutput);
            var report = File.ReadAllLines(script + ".acl-error");
            Assert.AreEqual(child, report[0]);
            Assert.AreEqual("S-1-5-17", report[1]);
            Assert.AreEqual((int)FileSystemRights.WriteData, int.Parse(report[2]));
        }
        finally { DeleteTemporaryTree(root); }
    }

    [TestMethod]
    public void IisMigrationReportsDeniedWritesOnInheritingChildren()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var child = Directory.CreateDirectory(Path.Combine(root, "uploads")).FullName;
            var acl = Directory.GetAccessControl(child);
            Assert.IsFalse(acl.AreAccessRulesProtected);
            acl.AddAccessRule(new FileSystemAccessRule(WebDirectorySecurity.AnonymousIisUser,
                FileSystemRights.WriteData, AccessControlType.Deny));
            Directory.SetAccessControl(child, acl);
            var error = Assert.ThrowsException<AggregateException>(() =>
                WebDirectorySecurity.EnsureIisProductAccess(root, InstallDirectorySecurity.IisUsers));
            StringAssert.Contains(error.ToString(), child);
            StringAssert.Contains(error.ToString(), WebDirectorySecurity.AnonymousIisUser.Value);
        }
        finally { DeleteTemporaryTree(root); }
    }

    [TestMethod]
    public void IusrGrantMakesNewFilesWritableInTheProductFolder()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var product = Path.Combine(root, "web", "YX030211");
            Directory.CreateDirectory(product);
            File.WriteAllText(Path.Combine(product, "web.config"), "<configuration />");

            WebDirectorySecurity.EnsureTreeAccess(product, new[] { WebDirectorySecurity.AnonymousIisUser }, repairProtectedChildren: true);

            var rules = Directory.GetAccessControl(product).GetAccessRules(true, true, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>().ToArray();
            Assert.IsTrue(rules.Any(rule => rule.AccessControlType == AccessControlType.Allow &&
                WebDirectorySecurity.AnonymousIisUser.Equals(rule.IdentityReference) &&
                (rule.FileSystemRights & FileSystemRights.Modify) == FileSystemRights.Modify &&
                (rule.InheritanceFlags & (InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit)) ==
                    (InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit)),
                "IUSR must be able to create the temporary file next to web.config, and new files inherit it.");
        }
        finally { DeleteTemporaryTree(root); }
    }
}
