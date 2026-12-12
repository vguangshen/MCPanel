using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MCPanel.Tests;

public sealed partial class ReliabilityTests
{
    [TestMethod]
    public void AccountApiPortEditorIsWiredToTransactionalRuntimeRestart()
    {
        var service = ReadRepositoryFile("AccountApiManagerService.cs");
        StringAssert.Contains(service, "public async Task SetPortAsync(int port");
        Assert.AreEqual(1024, MarchCenter.AccountApi.ServerOptions.MinimumPort);
        StringAssert.Contains(service, "\"AccountApi:Server\"");
        StringAssert.Contains(service, "var previousPort = configuration.Port;");
        StringAssert.Contains(service, "var wasRunning = PanelBootServices.ApiRunning;");
        StringAssert.Contains(service, "StartConfiguredService(updatedConfiguration);");
        StringAssert.Contains(service, "previousPort.ToString(System.Globalization.CultureInfo.InvariantCulture)");
        StringAssert.Contains(service, "已恢复原端口");

        StringAssert.Contains(ReadRepositoryFile("AccountApiPage.xaml.cs"), "_service.SetPortAsync(port)");

        RunAccountApiUiTest((window, page, root) =>
        {
            page.ApplySnapshot(new AccountApiSnapshot());
            RenderAccountUi(window);
            Assert.IsFalse(page.PortButton.IsEnabled);
            page.ApplySnapshot(AccountUiSnapshot(root, bind: "127.0.0.1", port: 18088));
            RenderAccountUi(window);
            Assert.IsTrue(page.PortButton.IsVisible && page.PortButton.IsEnabled);
            Assert.AreEqual("127.0.0.1:18088", page.AddressText.Text);

            // Inspect the real modal and cancel it, leaving the machine's listener untouched.
            Exception? failure = null;
            var inspected = false;
            window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                var dialog = window.OwnedWindows.OfType<PanelInputDialog>().FirstOrDefault();
                if (dialog is null) return;
                try
                {
                    Assert.AreEqual("Account API", dialog.ContextBadgeText.Text);
                    Assert.AreEqual("18088", dialog.ValueTextBox.Text);
                    StringAssert.Contains(dialog.TextHint.Text, "1024–65535");
                    foreach (var invalid in new[] { "0", "1023", "65536", "abc" })
                    {
                        dialog.ValueTextBox.Text = invalid;
                        dialog.ConfirmButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                        Assert.IsTrue(dialog.IsVisible);
                        Assert.IsNull(dialog.ResultText);
                        StringAssert.Contains(dialog.StatusText.Text, "65535");
                    }
                    inspected = true;
                }
                catch (Exception ex) { failure = ex; }
                finally { dialog.Close(); }
            }));
            page.PortButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            if (failure is not null) Assert.Fail(failure.ToString());
            Assert.IsTrue(inspected, "修改端口按钮必须打开账号 API 的端口编辑器。");
            Assert.AreEqual("127.0.0.1:18088", page.AddressText.Text);
        });
    }
}
