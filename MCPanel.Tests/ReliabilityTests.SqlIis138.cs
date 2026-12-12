using System;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MCPanel.Tests;

public partial class ReliabilityTests
{
    [TestMethod]
    public void SqlServer138_CompatibilityMatrix_FollowsMicrosoftWindowsMatrix()
    {
        Assert.IsTrue(SqlServerOsCompatibility.GetSupport(SqlServerReleaseCatalog.SqlServer2025Id, WindowsSqlCompatibilityFamily.WindowsServer2025).IsSupported);
        Assert.IsTrue(SqlServerOsCompatibility.GetSupport(SqlServerReleaseCatalog.SqlServer2022Id, WindowsSqlCompatibilityFamily.WindowsServer2025).IsSupported);
        Assert.IsFalse(SqlServerOsCompatibility.GetSupport(SqlServerReleaseCatalog.SqlServer2017Id, WindowsSqlCompatibilityFamily.WindowsServer2025).IsSupported);
        Assert.IsTrue(SqlServerOsCompatibility.GetSupport(SqlServerReleaseCatalog.SqlServer2017Id, WindowsSqlCompatibilityFamily.WindowsServer2022).IsSupported);
        Assert.IsFalse(SqlServerOsCompatibility.GetSupport(SqlServerReleaseCatalog.SqlServer2012Id, WindowsSqlCompatibilityFamily.Windows11).IsSupported);
        Assert.IsTrue(SqlServerOsCompatibility.GetSupport(SqlServerReleaseCatalog.SqlServer2012Id, WindowsSqlCompatibilityFamily.Windows10).IsSupported);
        Assert.IsFalse(SqlServerOsCompatibility.GetSupport(SqlServerReleaseCatalog.SqlServer2025Id, WindowsSqlCompatibilityFamily.WindowsServer2016).IsSupported);
        Assert.IsTrue(SqlServerOsCompatibility.GetSupport(SqlServerReleaseCatalog.SqlServer2022Id, WindowsSqlCompatibilityFamily.WindowsServer2016).IsSupported);
        Assert.IsTrue(SqlServerOsCompatibility.GetSupport(SqlServerReleaseCatalog.SqlServer2008Id, WindowsSqlCompatibilityFamily.WindowsServer2012R2).IsSupported);
        Assert.IsFalse(SqlServerOsCompatibility.GetSupport(SqlServerReleaseCatalog.SqlServer2008Id, WindowsSqlCompatibilityFamily.Windows10).IsSupported);
    }

    [TestMethod]
    public void SqlServer138_UnknownWindows_LeavesEveryVersionEnabled()
    {
        foreach (var release in SqlServerReleaseCatalog.Options)
        {
            var support = SqlServerOsCompatibility.GetSupport(release.Id, WindowsSqlCompatibilityFamily.Unknown, "无法识别的 Windows");
            Assert.IsTrue(support.IsSupported, $"{release.DisplayName} should remain selectable when Windows cannot be identified.");
            StringAssert.Contains(support.Message, "未应用 SQL Server 版本限制");
        }
    }

    [TestMethod]
    public void SqlServer138_LegacyWindows_RespectsMicrosoftServicePackRequirements()
    {
        Assert.AreEqual(WindowsSqlCompatibilityFamily.Windows7, SqlServerOsCompatibility.Classify(false, 7600));
        Assert.AreEqual(WindowsSqlCompatibilityFamily.Windows7Sp1, SqlServerOsCompatibility.Classify(false, 7601));
        Assert.AreEqual(WindowsSqlCompatibilityFamily.WindowsServer2008R2, SqlServerOsCompatibility.Classify(true, 7600));
        Assert.AreEqual(WindowsSqlCompatibilityFamily.WindowsServer2008R2Sp1, SqlServerOsCompatibility.Classify(true, 7601));
        Assert.AreEqual(WindowsSqlCompatibilityFamily.WindowsVistaSp2, SqlServerOsCompatibility.Classify(false, 6002));
        Assert.AreEqual(WindowsSqlCompatibilityFamily.WindowsServer2008Sp2, SqlServerOsCompatibility.Classify(true, 6002));

        Assert.IsFalse(SqlServerOsCompatibility.GetSupport(SqlServerReleaseCatalog.SqlServer2012Id, WindowsSqlCompatibilityFamily.Windows7).IsSupported);
        Assert.IsTrue(SqlServerOsCompatibility.GetSupport(SqlServerReleaseCatalog.SqlServer2012Id, WindowsSqlCompatibilityFamily.Windows7Sp1).IsSupported);
        Assert.IsTrue(SqlServerOsCompatibility.GetSupport(SqlServerReleaseCatalog.SqlServer2008Id, WindowsSqlCompatibilityFamily.Windows7).IsSupported);
        Assert.IsFalse(SqlServerOsCompatibility.GetSupport(SqlServerReleaseCatalog.SqlServer2017Id, WindowsSqlCompatibilityFamily.Windows7Sp1).IsSupported);
        Assert.IsFalse(SqlServerOsCompatibility.GetSupport(SqlServerReleaseCatalog.SqlServer2012Id, WindowsSqlCompatibilityFamily.WindowsServer2008Sp1).IsSupported);
        Assert.IsTrue(SqlServerOsCompatibility.GetSupport(SqlServerReleaseCatalog.SqlServer2012Id, WindowsSqlCompatibilityFamily.WindowsServer2008Sp2).IsSupported);
        Assert.IsFalse(SqlServerOsCompatibility.GetSupport(SqlServerReleaseCatalog.SqlServer2012Id, WindowsSqlCompatibilityFamily.WindowsVistaSp1).IsSupported);
        Assert.IsTrue(SqlServerOsCompatibility.GetSupport(SqlServerReleaseCatalog.SqlServer2012Id, WindowsSqlCompatibilityFamily.WindowsVistaSp2).IsSupported);
    }

    [TestMethod]
    public void IisInstallerSelectsLegacyPkgmgrAndModernFeaturesAndValidatesServices()
    {
        var script = EnvironmentInstaller.BuildIisScript(@"C:\Temp\URLRewrite.msi");
        StringAssert.Contains(script, "$legacyIis=$osVersion.Major -eq 6 -and $osVersion.Minor -lt 2");
        var legacyStart = script.IndexOf("if ($legacyIis) {", StringComparison.Ordinal);
        Assert.IsTrue(legacyStart >= 0, "必须保留 IIS 7 兼容安装分支。");
        var modernStart = script.IndexOf(Environment.NewLine + "  } else {", legacyStart, StringComparison.Ordinal);
        Assert.IsTrue(modernStart > legacyStart, "必须单独选择新版 Windows 的安装分支。");
        var legacy = script.Substring(legacyStart, modernStart - legacyStart);
        StringAssert.Contains(legacy, "pkgmgr.exe");
        StringAssert.Contains(legacy, "/iu:IIS-WebServerRole;IIS-WebServer;");
        StringAssert.Contains(legacy, "aspnet_regiis.exe");
        StringAssert.Contains(legacy, "& $aspnetRegiis -ir");
        StringAssert.Contains(legacy, "$framework64=Join-Path $env:windir");
        Assert.IsFalse(script.Contains("[Environment]::Is64BitOperatingSystem", StringComparison.Ordinal));
        var modern = script.Substring(modernStart);
        StringAssert.Contains(modern, "Enable-WindowsOptionalFeature -Online -FeatureName IIS-ASPNET45");
        StringAssert.Contains(modern, "Enable-WindowsOptionalFeature -Online -FeatureName NetFx3");
        StringAssert.Contains(script, "RestartNeeded");
        StringAssert.Contains(script, "RewriteModule");
        StringAssert.Contains(script, "W3SVC");
        StringAssert.Contains(script, "WAS");
        StringAssert.Contains(script, "& $net start W3SVC");
        Assert.IsFalse(script.Substring(0, modernStart).Contains("Enable-WindowsOptionalFeature", StringComparison.Ordinal),
            "Server 2008 的 IIS 7 分支不得执行较新的可选功能 PowerShell 命令。");
    }

    [TestMethod]
    public void IisUninstallAndServiceActionsCheckRealOutcomeOnLegacyWindows()
    {
        var uninstall = EnvironmentRuntimeService.BuildIisUninstallScript("uninstall-iis-test.log", isContinuation: true);
        StringAssert.Contains(uninstall, "$continuingUninstall = $true");
        StringAssert.Contains(uninstall, "/uu:IIS-WebServerRole;WAS-WindowsActivationService;WAS-ProcessModel");
        StringAssert.Contains(uninstall, "if ($legacyIis)");
        StringAssert.Contains(uninstall, "-notcontains $process.ExitCode");
        Assert.IsFalse(uninstall.Contains(" -notin ", StringComparison.Ordinal));
        Assert.IsFalse(uninstall.Contains("RebootPending", StringComparison.Ordinal));
        StringAssert.Contains(uninstall, "if ($process.ExitCode -eq 3010) { $script:restartNeeded = $true }");
        StringAssert.Contains(uninstall, "if (Get-Service W3SVC -ErrorAction SilentlyContinue)");
        StringAssert.Contains(uninstall, "& $net stop WAS /y");
        foreach (var action in new[] { "START", "STOP", "RESTART" })
        {
            var script = EnvironmentRuntimeService.BuildIisServiceActionScript(action);
            StringAssert.Contains(script, "System32\\net.exe");
            StringAssert.Contains(script, action == "STOP" ? "& $net stop W3SVC" : "& $net start W3SVC");
            StringAssert.Contains(script, "$LASTEXITCODE -ne 0");
            StringAssert.Contains(script, "$service.WaitForStatus(");
            if (action == "RESTART")
                StringAssert.Contains(script, "& $net stop W3SVC");
        }
    }

    [TestMethod]
    public void NativePowerShellUsesSysnativeFor32BitAppOn64BitWindows()
    {
        var root = @"C:\Windows";
        Assert.AreEqual(Path.Combine(root, "Sysnative", "WindowsPowerShell", "v1.0", "powershell.exe"),
            ProcessRunner.ResolveWindowsPowerShellPath(root, is64BitOs: true, is64BitProcess: false));
        Assert.AreEqual(Path.Combine(root, "System32", "WindowsPowerShell", "v1.0", "powershell.exe"),
            ProcessRunner.ResolveWindowsPowerShellPath(root, is64BitOs: true, is64BitProcess: true));
        Assert.AreEqual(Path.Combine(root, "System32", "WindowsPowerShell", "v1.0", "powershell.exe"),
            ProcessRunner.ResolveWindowsPowerShellPath(root, is64BitOs: false, is64BitProcess: false));
    }

    [TestMethod]
    public void SqlServer138_2012Express_RequestsDatabaseEngineOnly()
    {
        var script = EnvironmentInstaller.BuildSqlServer2008Script(@"C:\Temp\SQLEXPR_x64_ENU.exe", @"C:\SqlData", "Example!Pass123", "SQL Server 2012 Express SP4");
        StringAssert.Contains(script, "/FEATURES=SQL ");
        Assert.IsFalse(script.Contains("/FEATURES=SQL,Tools", StringComparison.OrdinalIgnoreCase));
    }

    [TestMethod]
    public void SqlServer138_ModernSetup_UsesOfficialUpdateDefault_AndKeepsStorePendingRenameBehavior()
    {
        var downloads = new EnvironmentDownloadSettings(
            "http://example/rewrite.msi", "http://example/nginx.zip", "http://example/mysql.zip",
            "https://example/sql2025.exe", "https://example/sql2025dev.exe", "https://example/sql2022.exe",
            "https://example/sql2017.exe", "https://example/sql2012x64.exe", "https://example/sql2012x86.exe",
            "http://example/sql2008x64.exe", "http://example/sql2008x86.exe",
            "http://example/tomcat.zip", "https://example/frp.zip");
        var plan = EnvironmentInstaller.GetSqlServerInstallPlan(downloads, SqlServerReleaseCatalog.SqlServer2022Id);
        var script = EnvironmentInstaller.BuildModernSqlServerScript(@"C:\Temp\SQL2022-SSEI-Expr.exe", @"C:\SqlData", plan, "Example!Pass123");
        Assert.IsFalse(script.Contains("/UpdateEnabled=False", StringComparison.OrdinalIgnoreCase));
        StringAssert.Contains(script, "Remove-ItemProperty -Path $sessionManagerPath -Name PendingFileRenameOperations");
        Assert.IsFalse(script.Contains("Remove-PathSafe (Join-Path $env:ProgramFiles 'Microsoft SQL Server')", StringComparison.Ordinal));
        var sectorProbe = script.IndexOf("fsutil fsinfo sectorinfo", StringComparison.Ordinal);
        var sectorOverride = script.IndexOf("New-ItemProperty -Path $nvmeKey -Name 'ForcedPhysicalSectorSizeInBytes'", StringComparison.Ordinal);
        Assert.IsTrue(sectorProbe >= 0 && sectorOverride > sectorProbe, "Sector size must be measured before writing the NVMe compatibility override.");
    }
}
