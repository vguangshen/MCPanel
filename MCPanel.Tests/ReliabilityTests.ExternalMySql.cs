using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MCPanel.Tests;

public partial class ReliabilityTests
{
    [TestMethod]
    public void ExecutableImageAcceptsOnlyRealWin32Programs()
    {
        var where = Path.Combine(Environment.SystemDirectory, "where.exe");
        Assert.IsTrue(ExecutableImage.IsRunnableWin32Executable(where), "系统自带的 where.exe 是合法的 PE 程序。");

        var sandbox = Path.Combine(Path.GetTempPath(), "mcpanel-pe-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sandbox);
        try
        {
            var text = Path.Combine(sandbox, "mysqld.exe");
            File.WriteAllText(text, new string('x', 4096));
            Assert.IsFalse(ExecutableImage.IsRunnableWin32Executable(text), "只带 exe 名字的文本文件不能被当作程序执行（否则 Windows 会弹 16 位程序提示）。");

            var mzOnly = Path.Combine(sandbox, "mz.exe");
            var bytes = new byte[4096];
            bytes[0] = (byte)'M';
            bytes[1] = (byte)'Z';
            File.WriteAllBytes(mzOnly, bytes);
            Assert.IsFalse(ExecutableImage.IsRunnableWin32Executable(mzOnly), "只有 MZ 头、没有 PE 头的 DOS 程序同样不能执行。");

            var tiny = Path.Combine(sandbox, "tiny.exe");
            File.WriteAllBytes(tiny, new byte[] { (byte)'M', (byte)'Z' });
            Assert.IsFalse(ExecutableImage.IsRunnableWin32Executable(tiny));

            var dll = Path.Combine(Environment.SystemDirectory, "kernel32.dll");
            Assert.IsFalse(ExecutableImage.IsRunnableWin32Executable(dll), "DLL 不是可执行程序。");
            Assert.IsFalse(ExecutableImage.IsRunnableWin32Executable(Path.Combine(sandbox, "missing.exe")));
            Assert.IsFalse(ExecutableImage.IsRunnableWin32Executable(null));
        }
        finally
        {
            Directory.Delete(sandbox, recursive: true);
        }
    }

    [TestMethod]
    public void ComponentLocatorIgnoresFakeMySqlProgramsAndDotFolders()
    {
        var sandbox = Path.Combine(Path.GetTempPath(), "mcpanel-locator-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var fake = Path.Combine(sandbox, "mysql-fake", "bin");
            Directory.CreateDirectory(fake);
            File.WriteAllText(Path.Combine(fake, "mysql.exe"), new string('x', 4096));

            var hidden = Path.Combine(sandbox, ".staging", "bin");
            Directory.CreateDirectory(hidden);
            File.Copy(Path.Combine(Environment.SystemDirectory, "where.exe"), Path.Combine(hidden, "mysql.exe"));

            Assert.IsNull(new ComponentLocator().FindMySqlExecutable(sandbox),
                "文本冒充的 mysql.exe 与点开头的临时目录都不能被识别为 MySQL 安装。");

            var real = Path.Combine(sandbox, "mysql-8.4", "bin");
            Directory.CreateDirectory(real);
            File.Copy(Path.Combine(Environment.SystemDirectory, "where.exe"), Path.Combine(real, "mysql.exe"));
            Assert.AreEqual(
                Path.Combine(real, "mysql.exe"),
                new ComponentLocator().FindMySqlExecutable(sandbox),
                ignoreCase: true);
        }
        finally
        {
            if (Directory.Exists(sandbox)) Directory.Delete(sandbox, recursive: true);
        }
    }

    [DataTestMethod]
    [DataRow("\"C:\\Program Files\\MySQL\\MySQL Server 8.0\\bin\\mysqld.exe\" --defaults-file=\"C:\\ProgramData\\MySQL\\MySQL Server 8.0\\my.ini\" MySQL80",
        "C:\\Program Files\\MySQL\\MySQL Server 8.0\\bin\\mysqld.exe", "C:\\ProgramData\\MySQL\\MySQL Server 8.0\\my.ini")]
    [DataRow("C:\\xampp\\mysql\\bin\\mysqld.exe --defaults-file=C:\\xampp\\mysql\\bin\\my.ini mysql",
        "C:\\xampp\\mysql\\bin\\mysqld.exe", "C:\\xampp\\mysql\\bin\\my.ini")]
    [DataRow("\\??\\D:\\MariaDB 10.11\\bin\\mysqld.exe \"--defaults-file=D:\\MariaDB 10.11\\data\\my.ini\" MariaDB",
        "D:\\MariaDB 10.11\\bin\\mysqld.exe", "D:\\MariaDB 10.11\\data\\my.ini")]
    [DataRow("\"C:\\mysql\\bin\\mysqld.exe\" MySQL57", "C:\\mysql\\bin\\mysqld.exe", null)]
    [DataRow("", null, null)]
    public void MySqlServiceImagePathIsParsedWithoutRunningAnything(string imagePath, string? exe, string? defaults)
    {
        var parsed = MySqlInstallationDetector.ParseImagePath(imagePath);
        Assert.AreEqual(exe, parsed.Executable);
        Assert.AreEqual(defaults, parsed.DefaultsFile);
    }

    [TestMethod]
    public void MySqlServerImageNamesCoverMySqlAndMariaDb()
    {
        foreach (var name in new[] { "mysqld.exe", "MYSQLD.EXE", "mysqld-nt.exe", "mariadbd.exe", "mysqld-itmc.exe" })
        {
            Assert.IsTrue(MySqlInstallationDetector.IsMySqlServerImageName(name), name);
        }

        foreach (var name in new[] { "mysql.exe", "mysqladmin.exe", "", null })
        {
            Assert.IsFalse(MySqlInstallationDetector.IsMySqlServerImageName(name), name ?? "null");
        }
    }

    [DataTestMethod]
    [DataRow("D:\\Panel\\MySQL\\mysql-8.4\\bin\\mysqld.exe", true)]
    [DataRow("D:\\Panel\\MySQL\\bin\\mysqld.exe", true)]
    [DataRow("D:\\Panel\\Runtime\\mysql-8.0\\bin\\mysqld.exe", true)]
    [DataRow("D:\\Panel\\MySQL\\mysql-8.4\\bin\\mysql.exe", false)]
    [DataRow("C:\\Program Files\\MySQL\\MySQL Server 8.0\\bin\\mysqld.exe", false)]
    [DataRow("D:\\Panel\\MySQL-foreign\\bin\\mysqld.exe", false)]
    [DataRow("D:\\Panel\\Runtime\\tomcat\\bin\\mysqld.exe", false)]
    [DataRow("D:\\Panel\\Runtime\\mysql-8.0\\nested\\bin\\mysqld.exe", false)]
    public void MySqlOwnershipRecognisesOnlyMcPanelInstallations(string executable, bool managed)
    {
        Assert.AreEqual(
            managed,
            MySqlOwnership.IsManagedServerExecutable(
                executable,
                new[] { "D:\\Panel\\MySQL" },
                new[] { "D:\\Panel\\Runtime" }),
            executable);
    }

    [TestMethod]
    public void ExternalMySqlServiceIsReportedReadOnlyWithoutMcPanelCredentials()
    {
        var instance = new MySqlInstanceInfo(
            "MySQL57",
            "C:\\Program Files\\MySQL\\MySQL Server 5.7\\bin\\mysqld.exe",
            "C:\\Program Files\\MySQL\\MySQL Server 5.7",
            null,
            IsMariaDb: false,
            Version: "5.7.44",
            Port: 3306,
            Status: RuntimeStatusKind.Running,
            IsDisabled: false,
            IsManaged: false,
            ExecutableMissing: false);
        var state = EnvironmentRuntimeService.EvaluateExternalMySqlState(instance);

        Assert.IsTrue(state.IsInstalled);
        Assert.IsTrue(state.IsRunning);
        Assert.IsTrue(state.IsExternal);
        Assert.AreEqual("MySQL57", state.ExternalServiceName);
        Assert.AreEqual(3306, state.ExternalPort);
        StringAssert.Contains(state.StatusText, "非 MCGoPanel 安装");
        StringAssert.Contains(state.StatusText, "3306");

        var item = new EnvironmentItem(EnvironmentKind.MySql, "MySQL", "版本", "test");
        item.ApplyRuntimeState(state);
        Assert.IsTrue(item.IsExternalInstallation);
        Assert.IsFalse(item.CanInstall, "已存在外部 MySQL 时不能再次安装。");
        Assert.AreEqual(Visibility.Collapsed, item.InstallButtonVisibility);
        Assert.IsFalse(item.CanStart);
        Assert.IsFalse(item.CanStop);
        Assert.IsFalse(item.CanRestart);
        Assert.IsFalse(item.CanUninstall, "MCPanel 不能卸载别的软件装的 MySQL。");
        Assert.AreEqual(Visibility.Collapsed, item.ServiceControlsVisibility);
        StringAssert.Contains(item.OptionLabel, "（外部）");
        Assert.IsTrue(item.CredentialFields.All(field => !field.CanEdit), "外部实例的端口、密码不可在 MCPanel 修改。");
        Assert.IsFalse(item.CredentialFields.Any(field => field.Value == MySqlCredentialStore.Load().Password && field.Label == "密码"),
            "外部实例不能显示 MCPanel 保存的密码。");
        StringAssert.Contains(item.CredentialSubtitle, "外部实例");

        // Once the external instance is gone, the card is a normal MCPanel card again.
        item.ApplyRuntimeState(new EnvironmentRuntimeState(false, false, "未安装", RuntimeStatusKind.NotInstalled));
        Assert.IsFalse(item.IsExternalInstallation);
        Assert.IsTrue(item.CanInstall);
    }

    [TestMethod]
    public void ExternalMySqlServiceWithMissingProgramStaysBlocked()
    {
        var instance = new MySqlInstanceInfo(
            "MySQL80", "C:\\gone\\bin\\mysqld.exe", "C:\\gone", null, false, null, 3306,
            RuntimeStatusKind.Stopped, false, false, ExecutableMissing: true);
        var state = EnvironmentRuntimeService.EvaluateExternalMySqlState(instance);
        Assert.IsTrue(state.IsExternal);
        Assert.IsTrue(state.IsInstalled);
        Assert.IsFalse(state.IsRunning);
        StringAssert.Contains(state.StatusText, "手动清理");
    }

    [TestMethod]
    public void MySqlInstallChecksForExternalInstancesBeforeDownloading()
    {
        var installer = ReadRepositoryFile(Path.Combine("Environment", "EnvironmentInstaller.MySql.cs"));
        var start = installer.IndexOf("private async Task InstallMySqlAsync", StringComparison.Ordinal);
        var guard = installer.IndexOf("ThrowIfExternalMySqlPresent();", start, StringComparison.Ordinal);
        var download = installer.IndexOf("DownloadAbsoluteFileAsync(", start, StringComparison.Ordinal);
        Assert.IsTrue(start >= 0 && guard > start && download > guard, "必须先检测服务器已有 MySQL，再下载安装包。");

        var window = ReadRepositoryFile("MainWindow.Environment.cs");
        var click = window.IndexOf("internal async void EnvironmentInstall_Click", StringComparison.Ordinal);
        var detect = window.IndexOf("MySqlInstallationDetector.DetectExternal(fresh: true)", click, StringComparison.Ordinal);
        var busy = window.IndexOf("item.SetBusyState(\"安装中\"", click, StringComparison.Ordinal);
        Assert.IsTrue(detect > click && busy > detect, "界面在进入安装状态前就提示已有外部 MySQL。");

        var runtime = ReadRepositoryFile(Path.Combine("Environment", "EnvironmentRuntimeService.cs"));
        Assert.AreEqual(3, CountOccurrences(runtime, "ThrowIfExternalMySql(\"启动与停止\")"), "启动、停止、重启都必须拒绝外部 MySQL。");
        Assert.AreEqual(1, CountOccurrences(runtime, "ThrowIfExternalMySql(\"卸载\")"), "卸载必须拒绝外部 MySQL。");
        var mysql = ReadRepositoryFile(Path.Combine("Environment", "EnvironmentRuntimeService.MySql.cs"));
        StringAssert.Contains(mysql, "ThrowIfExternalMySql(\"端口\")");
        StringAssert.Contains(mysql, "ThrowIfExternalMySql(\"密码\")");
    }

    [TestMethod]
    public void ExternalMySqlInstallMessageNamesTheExistingInstance()
    {
        var message = EnvironmentInstaller.BuildExternalMySqlInstallMessage(new MySqlInstanceInfo(
            null, "C:\\xampp\\mysql\\bin\\mysqld.exe", "C:\\xampp\\mysql", null, true, "10.4.32", 3306,
            RuntimeStatusKind.Running, false, false, false));
        StringAssert.Contains(message, "MariaDB 10.4.32");
        StringAssert.Contains(message, "无 Windows 服务");
        StringAssert.Contains(message, "3306");
        StringAssert.Contains(message, "C:\\xampp\\mysql");
        StringAssert.Contains(message, "未下载或修改任何文件");
    }

    [TestMethod]
    public void ForeignMySql80IsNeverTreatedAsMcPanelBecauseOfLeftoverFiles()
    {
        // MCPanel and Oracle's installer both use the service name MySQL80. Who
        // owns the service decides, not whether MCPanel files remain on disk;
        // otherwise Stop/Restart/port changes would act on the other database.
        var mysql = ReadRepositoryFile(Path.Combine("Environment", "EnvironmentRuntimeService.MySql.cs"));
        StringAssert.Contains(mysql, "var foreignMySql80 = serviceExists && managedServiceExe is null;");
        StringAssert.Contains(mysql, "var mysqlRoot = foreignMySql80 ? null : locator.FindMySqlRoot(managedServiceExe);");
    }

    [TestMethod]
    public void ExecutableImageReadsTheHeaderInsteadOfRejectingReparsePoints()
    {
        // Data Deduplication and WOF compression mark ordinary programs as
        // reparse points; the PE header decides, not the attribute.
        var source = ReadRepositoryFile(Path.Combine("Infrastructure", "ExecutableImage.cs"));
        Assert.IsFalse(source.Contains("FileAttributes.ReparsePoint) != 0"), "不能因为重解析点属性就拒绝真实的程序文件。");
    }

    [TestMethod]
    public void ExternalMariaDbIsLabelledMariaDbOnTheCard()
    {
        var state = EnvironmentRuntimeService.EvaluateExternalMySqlState(new MySqlInstanceInfo(
            null, "C:\\xampp\\mysql\\bin\\mysqld.exe", "C:\\xampp\\mysql", null, true, "10.4.32", 3306,
            RuntimeStatusKind.Running, false, false, false));
        var item = new EnvironmentItem(EnvironmentKind.MySql, "MySQL", "版本", "test");
        item.ApplyRuntimeState(state);
        StringAssert.Contains(item.OptionLabel, "MariaDB 10.4.32");
        StringAssert.Contains(item.OptionLabel, "（外部）");
    }
}
