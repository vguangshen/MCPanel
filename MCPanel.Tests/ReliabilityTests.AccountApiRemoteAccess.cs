using System;
using System.Linq;
using System.Net;
using System.Windows.Controls.Primitives;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MCPanel.Tests;

public sealed partial class ReliabilityTests
{
    [DataTestMethod]
    [DataRow("127.0.0.1", true)]
    [DataRow("localhost", true)]
    [DataRow("::1", true)]
    [DataRow("[::1]", true)]
    [DataRow("", true)]
    [DataRow("0.0.0.0", false)]
    [DataRow("192.168.1.20", false)]
    public void AccountApiKnowsWhenItOnlyListensLocally(string address, bool loopback) =>
        Assert.AreEqual(loopback, AccountApiManagerService.IsLoopbackAddress(address));

    [TestMethod]
    public void AccountApiPageShowsEffectiveAddressWithoutARemoteAccessSwitch()
    {
        RunAccountApiUiTest((window, page, root) =>
        {
            window.Width = 1024;
            window.Height = 720;
            page.ApplySnapshot(new AccountApiSnapshot());
            RenderAccountUi(window);
            Assert.AreEqual("未配置", page.AccessScope.Text);

            page.ApplySnapshot(AccountUiSnapshot(root, bind: "127.0.0.1"));
            RenderAccountUi(window);
            Assert.AreEqual("127.0.0.1:8088", page.AddressText.Text);
            Assert.AreEqual("仅本机", page.AccessScope.Text);

            window.Width = 800;
            window.Height = 632;
            page.ApplySnapshot(AccountUiSnapshot(root, bind: "0.0.0.0", port: 18888));
            RenderAccountUi(window);
            Assert.IsNull(page.FindName("RemoteAccessButton"));
            Assert.IsFalse(FindVisualChildren<ButtonBase>(page).Any(b => b.Content is "允许远程" or "仅本机"));
            var endpoint = new Uri("http://" + page.AddressText.Text);
            Assert.AreEqual(18888, endpoint.Port);
            Assert.AreEqual(page.AddressText.Text, page.EndpointText);
            if (endpoint.Host == "localhost")
            {
                Assert.AreEqual("localhost:18888", page.AddressText.Text);
                Assert.AreEqual("本机地址", page.AccessScope.Text);
                Assert.AreEqual("可用于本机端口映射", page.AddressHint);
            }
            else
            {
                Assert.IsTrue(IPAddress.TryParse(endpoint.Host, out var host));
                Assert.AreEqual(System.Net.Sockets.AddressFamily.InterNetwork, host.AddressFamily);
                Assert.AreNotEqual(IPAddress.Any, host);
                Assert.IsTrue(AccountApiAddress.Resolve(endpoint.Host).IsPublic);
                Assert.AreEqual("公网 IPv4", page.AccessScope.Text);
            }
            SaveVectorIconPreview(window, 800, 632, "account-auto-address");
            window.Width = 1024;
            window.Height = 720;

            page.ApplySnapshot(AccountUiSnapshot(root, bind: "2409:1234:5678::1", port: 18888));
            RenderAccountUi(window);
            Assert.AreEqual("[2409:1234:5678::1]:18888", page.AddressText.Text);
            Assert.AreEqual("本机 IPv6", page.AccessScope.Text);
            Assert.AreEqual("按配置监听 IPv6", page.AddressHint);

            page.ApplySnapshot(AccountUiSnapshot(root, bind: "10.1.2.3", port: 18888));
            RenderAccountUi(window);
            Assert.AreEqual("10.1.2.3:18888", page.AddressText.Text);
            Assert.AreEqual("本机 IP", page.AccessScope.Text);

            PanelThemeService.ApplyLocal(true, window.Resources);
            page.ApplySnapshot(AccountUiSnapshot(root, bind: "0.0.0.0", effectiveBind: "127.0.0.1"));
            RenderAccountUi(window);
            Assert.IsTrue(page.AddressText.IsVisible && page.AccessScope.IsVisible);
            Assert.AreEqual("127.0.0.1:8088", page.AddressText.Text);
            Assert.AreEqual("权限不足，已回退本机", page.AccessScope.Text);
            SaveVectorIconPreview(window, 1024, 720, "account-dark-fallback");
        });
    }

    [TestMethod]
    public void AccountApiLogsListenerLifecycleAndActualAddress()
    {
        var host = ReadRepositoryFile("EmbeddedAccountApi/AccountApiHost.cs");
        StringAssert.Contains(host, "ServiceLog.Write(\"信息\", \"start\"", "Every start records the address it really listens on.");
        StringAssert.Contains(host, "实际地址 \" + _effectiveBindAddress");
        StringAssert.Contains(host, "（仅本机可访问）");
        StringAssert.Contains(host, "ServiceLog.Write(\"信息\", \"stop\"");
    }
}
