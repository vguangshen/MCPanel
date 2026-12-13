using System;
using System.IO;
using System.Windows;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MCPanel.Tests;

public partial class ReliabilityTests
{
    [TestMethod]
    public void EnvironmentInstallReportsItsResultOnTheCardInsteadOfAPopup()
    {
        var source = ReadRepositoryFile("MainWindow.Environment.cs");
        var start = source.IndexOf("internal async void EnvironmentInstall_Click", StringComparison.Ordinal);
        var end = source.IndexOf("private async Task ContinueIisUninstallAsync", start, StringComparison.Ordinal);
        Assert.IsTrue(start >= 0 && end > start);
        var install = source.Substring(start, end - start);

        Assert.IsFalse(install.Contains("MessageBox.Show(", StringComparison.Ordinal),
            "安装完成、需重启或失败都不应再弹窗，结果显示在环境卡片上。");
        StringAssert.Contains(install, "item.ShowResult(EnvironmentResultKind.Success");
        StringAssert.Contains(install, "item.ShowResult(EnvironmentResultKind.Warning, ex.Message)");
        StringAssert.Contains(install, "ShowEnvironmentOperationFailure(item, \"安装\", ex);");

        // Failures open a dialog (offering the log) instead of a line on the card.
        StringAssert.Contains(source, "string? dialogTitle = null)");
        StringAssert.Contains(source, "ShowOperationFailureDialog(fullMessage, logPath, dialogTitle ?? item.Title + operation);");
        Assert.IsFalse(source.Contains("ShowResult(EnvironmentResultKind.Failure", StringComparison.Ordinal),
            "失败信息改为弹窗，不再挤在环境卡片里。");
        StringAssert.Contains(source, "ShowOperationFailureDialog(item.StatusText, null, \"连接 SQL Server\");");
        // Copying the connection details is a convenience: a busy clipboard must not fail the connect.
        StringAssert.Contains(source, "ClipboardSafety.TrySetText(sqlClipboard, sensitive: true)");
        StringAssert.Contains(source, "ClipboardSafety.TrySetText(mysqlClipboard, sensitive: true)");
        Assert.IsFalse(System.Text.RegularExpressions.Regex.IsMatch(source, @"(?<!ClipboardSafety\.)\bClipboard\.SetText\("),
            "复制统一走 ClipboardSafety，剪贴板被占用时会自动重试。");

        var template = ReadRepositoryFile(Path.Combine("Resources", "MainWindowTemplates.xaml"));
        StringAssert.Contains(template, "x:Name=\"EnvironmentResultLine\"");
        StringAssert.Contains(template, "Visibility=\"{Binding ResultVisibility}\"");
        StringAssert.Contains(template, "Click=\"EnvironmentResultLog_Click\"");
        StringAssert.Contains(template, "Click=\"EnvironmentResultDismiss_Click\"");
    }

    [TestMethod]
    public void EnvironmentResultSurvivesStatusRefreshAndClearsOnNextOperation()
    {
        var item = new EnvironmentItem(EnvironmentKind.Nginx, "Nginx", "版本", "说明");
        Assert.AreEqual(Visibility.Collapsed, item.ResultVisibility);

        item.ShowResult(EnvironmentResultKind.Failure, "Nginx安装失败：网络错误", @"C:\missing\install.log");
        Assert.AreEqual(Visibility.Visible, item.ResultVisibility);
        Assert.AreEqual(Visibility.Visible, item.ResultLogVisibility);
        Assert.AreEqual("\uEA39", item.ResultIcon);

        // The runtime refresh after an operation rewrites the status but keeps the result.
        item.StatusText = "未安装";
        Assert.AreEqual("Nginx安装失败：网络错误", item.ResultText);

        item.SetBusyState("安装中", "正在准备安装...", 5);
        Assert.AreEqual(Visibility.Collapsed, item.ResultVisibility);
        Assert.AreEqual(Visibility.Collapsed, item.ResultLogVisibility);
        Assert.IsNull(item.ResultLogPath);

        item.ShowResult(EnvironmentResultKind.Success, "Nginx 安装完成。");
        Assert.AreEqual(Visibility.Collapsed, item.ResultLogVisibility);
        Assert.AreEqual("\uE73E", item.ResultIcon);
        item.ClearResult();
        Assert.AreEqual(Visibility.Collapsed, item.ResultVisibility);
    }
}
