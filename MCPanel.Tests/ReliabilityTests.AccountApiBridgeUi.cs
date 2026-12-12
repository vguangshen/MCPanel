using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MCPanel.Tests;

public sealed partial class ReliabilityTests
{
    private static void RunAccountApiUiTest(Action<MainWindow, AccountApiPage, string> test)
    {
        RunWebsiteUiTest(() =>
        {
            var root = CreateTemporaryDirectory();
            MainWindow? window = null;
            try
            {
                File.WriteAllText(Path.Combine(root, "config.ini"), "; UI fixture");
                window = CreateUiTestWindow();
                window.Show();
                RenderAccountUi(window);
                // Navigation would start a real listener probe and overwrite our snapshots.
                var item = FindVisualChildren<RadioButton>(window).Single(b => Equals(b.CommandParameter, "AccountApi"));
                item.CommandParameter = null;
                item.IsChecked = true;
                item.CommandParameter = "AccountApi";
                window.HomePage.Visibility = Visibility.Collapsed;
                window.AccountApiPageControl.Visibility = Visibility.Visible;
                PanelThemeService.ApplyLocal(false, window.Resources);
                test(window, window.AccountApiPageControl, root);
            }
            finally
            {
                window?.Close();
                DeleteTemporaryTree(root);
            }
        });
    }

    private static void RenderAccountUi(Window window)
    {
        window.UpdateLayout();
        window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        window.UpdateLayout();
    }

    private static AccountApiSnapshot AccountUiSnapshot(string root, bool enabled = true, bool reachable = true,
        bool? secondDatabaseHealthy = null, string bind = "192.168.1.28", string effectiveBind = "", int port = 8088)
    {
        var checkedAt = new DateTimeOffset(2026, 10, 5, 14, 30, 0, TimeSpan.Zero);
        return new AccountApiSnapshot
        {
            Configuration = new AccountApiConfiguration
            {
                ConfigPath = Path.Combine(root, "config.ini"), RuntimeDirectory = root,
                BindAddress = bind, Port = port, SigningSecret = new string('x', 32)
            },
            Enabled = enabled, Reachable = enabled && reachable, Healthy = secondDatabaseHealthy == true,
            HealthStatus = !enabled || !reachable ? "" :
                secondDatabaseHealthy switch { true => "ok", false => "degraded", null => "setup_required" },
            ServiceInstalled = true, WindowsServiceStatus = enabled ? "运行中" : "已停止",
            EffectiveBindAddress = effectiveBind, Version = "内置服务", DeviceId = "MCGO-DEMO-01",
            CheckedAt = checkedAt, DatabaseCheckedAt = secondDatabaseHealthy.HasValue ? checkedAt : null,
            LogsText = enabled ? "14:30:00  本地桥接已启动\r\n14:30:01  已完成状态检查" : "14:30:00  已停止监听",
            Providers = secondDatabaseHealthy is bool healthy
                ? new[]
                {
                    new AccountApiProviderStatus { Name = "MySQL", IsHealthy = true, LatencyMs = 12 },
                    new AccountApiProviderStatus { Name = "SQL Server", IsHealthy = healthy,
                        LatencyMs = healthy ? 18 : null, Error = healthy ? "" : "连接超时" }
                }
                : Array.Empty<AccountApiProviderStatus>()
        };
    }

    [TestMethod]
    public void AccountApiBridgeDistinguishesCloudSetupDatabaseFailuresAndDisabledState()
    {
        RunAccountApiUiTest((window, page, root) =>
        {
            window.Width = 1280;
            window.Height = 820;
            page.ApplySnapshot(AccountUiSnapshot(root));
            RenderAccountUi(window);
            Assert.IsTrue(page.RuntimeState.IsVisible);
            Assert.AreEqual("本地桥接在线", page.RuntimeState.Text);
            Assert.AreEqual("云端管理", page.DatabaseSummaryText);
            Assert.AreEqual("Healthy", page.ServiceStatusKind);
            Assert.AreEqual(Visibility.Visible, page.ProviderEmptyVisibility);
            Assert.AreEqual(true, page.ServiceToggle.IsChecked);
            Assert.AreSame(page.ServiceToggle.FindResource("PanelToggleSwitch"), page.ServiceToggle.Style);
            Assert.AreSame(page.DetectButton.FindResource("RoundedRectButton"), page.DetectButton.Style);
            foreach (var button in new[] { page.PortButton, page.SecretToggleButton, page.DetailsButton })
                Assert.AreSame(button.FindResource("RoundedRectTonalButton"), button.Style, button.Name);

            foreach (var healthy in new[] { true, false })
            {
                page.ApplySnapshot(AccountUiSnapshot(root, secondDatabaseHealthy: healthy));
                RenderAccountUi(window);
                Assert.AreEqual("本地桥接在线", page.RuntimeState.Text);
                Assert.AreEqual(healthy ? "Healthy" : "Degraded", page.ServiceStatusKind);
                Assert.AreEqual(healthy ? "2 个连接正常" : "1 正常 / 1 异常", page.DatabaseSummaryText);
                Assert.AreEqual(Visibility.Collapsed, page.ProviderEmptyVisibility);
                Assert.AreEqual(2, page.Providers.Count);
                Assert.IsTrue(page.DetectButton.IsEnabled);
                var labels = FindVisualChildren<TextBlock>(page).Where(t => t.IsVisible).Select(t => t.Text).ToArray();
                CollectionAssert.Contains(labels, "MySQL");
                CollectionAssert.Contains(labels, "SQL Server");
                CollectionAssert.Contains(labels, healthy ? "18 ms" : "连接超时");
                SaveVectorIconPreview(window, 1280, 820, healthy ? "account-light-online" : "account-light-degraded");
            }

            page.ApplySnapshot(AccountUiSnapshot(root, reachable: false));
            RenderAccountUi(window);
            Assert.AreEqual("Offline", page.ServiceStatusKind);
            Assert.AreNotEqual("本地桥接在线", page.RuntimeState.Text);

            window.Width = 600;
            window.Height = 632;
            page.ApplySnapshot(AccountUiSnapshot(root, enabled: false));
            RenderAccountUi(window);
            Assert.AreEqual("未启用", page.RuntimeState.Text);
            Assert.AreEqual(false, page.ServiceToggle.IsChecked);
            Assert.IsFalse(page.DetectButton.IsEnabled);
            Assert.AreEqual(0, page.Providers.Count);
            SaveVectorIconPreview(window, 600, 632, "account-narrow-disabled");
        });
    }

    [TestMethod]
    public void AccountApiDetailsFollowServiceStateAndLeavingHidesTheSecret()
    {
        RunAccountApiUiTest((window, page, root) =>
        {
            window.Width = 1024;
            window.Height = 720;
            var online = AccountUiSnapshot(root);
            page.ApplySnapshot(online);
            RenderAccountUi(window);
            var secret = online.Configuration.SigningSecret;
            var field = FindVisualChildren<TextBox>(page).Single(box =>
                box.GetBindingExpression(TextBox.TextProperty)?.ParentBinding.Path?.Path == nameof(page.SecretDisplayText));
            Assert.IsTrue(field.IsReadOnly);
            Assert.IsFalse(field.Text.Contains(secret));
            page.SecretToggleButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            RenderAccountUi(window);
            Assert.AreEqual(secret, field.Text);
            page.Deactivate();
            RenderAccountUi(window);
            Assert.IsFalse(field.Text.Contains(secret), "离开账号 API 页应重新遮住密钥。");

            var dialog = new AccountApiDetailsDialog(page) { Owner = window };
            try
            {
                PanelThemeService.ApplyLocal(true, dialog.Resources);
                dialog.Show();
                RenderAccountUi(dialog);
                Assert.AreSame(page, dialog.DataContext);
                SaveVectorIconPreview(dialog, (int)dialog.ActualWidth, (int)dialog.ActualHeight, "account-details");
                Assert.IsTrue(dialog.OpenRuntimeButton.IsEnabled);
                Assert.AreSame(dialog.FindResource("BrowseDialogButton"), dialog.OpenRuntimeButton.Style);
                Assert.IsFalse(dialog.ImportButton.IsEnabled, "监听期间不能导入桥接配置。");
                page.ApplySnapshot(AccountUiSnapshot(root, enabled: false));
                RenderAccountUi(dialog);
                Assert.IsTrue(dialog.ImportButton.IsEnabled);
            }
            finally { dialog.Close(); }
        });
    }
}
