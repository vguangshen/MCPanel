using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MCPanel.Tests;

public sealed partial class ReliabilityTests
{
    [TestMethod]
    public void ProductTomcatStartAndCatalinaSuccessStayNonModal()
    {
        var source = ReadRepositoryFile("MainWindow.Products.cs");
        var start = source.IndexOf("internal async void InstalledProductTomcatAction_Click", StringComparison.Ordinal);
        var end = source.IndexOf("internal void InstalledProductIis_Click", start, StringComparison.Ordinal);
        Assert.IsTrue(start >= 0 && end > start);
        var handler = source.Substring(start, end - start);

        StringAssert.Contains(handler, "catalinaMode: false");
        StringAssert.Contains(handler, "catalinaMode: true");
        StringAssert.Contains(handler, "界面操作完成：{message}");
        Assert.IsFalse(handler.Contains("MessageBox.Show(message, \"Tomcat 应用\"", StringComparison.Ordinal));
        Assert.IsFalse(handler.Contains("MessageBoxImage.Information", StringComparison.Ordinal));
        StringAssert.Contains(handler, "MessageBoxImage.Warning");
    }

    [TestMethod]
    public void EnvironmentRuntimeStartStopRestartAndCatalinaDoNotShowSuccessDialog()
    {
        var source = ReadRepositoryFile("MainWindow.Environment.cs");
        var start = source.IndexOf("internal async void EnvironmentRuntime_Click", StringComparison.Ordinal);
        var end = source.IndexOf("private async Task<string> ExecuteFrpRuntimeActionAsync", start, StringComparison.Ordinal);
        Assert.IsTrue(start >= 0 && end > start);
        var handler = source.Substring(start, end - start);

        StringAssert.Contains(handler, "RunComponentRuntimeActionAsync(item.Kind, action)");
        var actions = ReadRepositoryFile("MainWindow.ComponentActions.cs");
        StringAssert.Contains(actions, "\"Start\" => _runtimeService.StartAsync(kind)");
        StringAssert.Contains(actions, "\"Stop\" => _runtimeService.StopAsync(kind)");
        StringAssert.Contains(actions, "\"Restart\" => _runtimeService.RestartAsync(kind)");
        StringAssert.Contains(actions, "\"CatalinaRun\" => _runtimeService.StartTomcatInCatalinaConsoleAsync()");

        // No success pop-up at all: the uninstall result is shown on the card.
        Assert.AreEqual(0, CountOccurrences(handler, "MessageBox.Show("),
            "环境运行操作不应弹窗，结果显示在卡片上。");
        const string cardResult = "item.ShowResult(UninstallResultKind(item.Kind), message);";
        var uninstallGuard = handler.IndexOf("if (action == \"Uninstall\")", StringComparison.Ordinal);
        var result = handler.IndexOf(cardResult, StringComparison.Ordinal);
        Assert.IsTrue(uninstallGuard >= 0 && result > uninstallGuard,
            "只有卸载结果显示在卡片的结果栏，启动/停止/重启/Catalina 只更新状态文字。");
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }
        return count;
    }
}
