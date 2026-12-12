using System;
using System.IO;
using System.Security.Principal;
using MarchCenter.AccountApi;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MCPanel.Tests;

public sealed partial class ReliabilityTests
{
    [TestMethod]
    public void AccountApiFreshConfigurationRequiresHmacAndUsesAnAllAddressListener()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var path = Path.Combine(root, "config.ini");
            var config = AccountApiManagerService.DefaultConfigurationText;
            File.WriteAllText(path, config);
            Assert.ThrowsException<InvalidDataException>(() => IniConfiguration.LoadOptions(path));
            File.WriteAllText(path, config.Replace("SigningSecret=", "SigningSecret=" + new string('A', 48)));
            var options = IniConfiguration.LoadOptions(path);
            Assert.AreEqual("Hmac", options.Authentication.Mode);
            Assert.AreEqual("0.0.0.0", options.Server.BindAddress);
            Assert.AreEqual("+", AccountApiHost.FormatListenerHost(options.Server.BindAddress));
            Assert.AreEqual(options.Server.BindAddress, new AccountApiConfiguration().BindAddress);
            Assert.AreEqual(options.Server.BindAddress, new ServerOptions().BindAddress);
            Assert.AreEqual("http://127.0.0.1:8088", new AccountApiConfiguration().Endpoint);
        }
        finally { DeleteTemporaryTree(root); }
    }

    [DataTestMethod]
    [DataRow("Hmac", "", "0.0.0.0")]
    [DataRow("hmac", "BindAddress=", "0.0.0.0")]
    [DataRow("Hmac", "BindAddress=127.0.0.1", "127.0.0.1")]
    [DataRow("Hmac", "BindAddress=::1", "::1")]
    [DataRow("Hmac", "BindAddress=192.168.1.100", "192.168.1.100")]
    [DataRow("None", "", "127.0.0.1")]
    [DataRow("none", "BindAddress=0.0.0.0", "127.0.0.1")]
    [DataRow("Unknown", "BindAddress=::", "127.0.0.1")]
    public void AccountApiListenerRespectsExplicitAndLegacySettings(string mode, string binding, string expected)
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var path = Path.Combine(root, "config.ini");
            File.WriteAllText(path, $"[AccountApi:Server]\r\n{binding}\r\n[AccountApi:Authentication]\r\nMode={mode}\r\nSigningSecret=" + new string('B', 48));
            Assert.AreEqual(expected, IniConfiguration.LoadOptions(path).Server.BindAddress);
        }
        finally { DeleteTemporaryTree(root); }
    }

    [TestMethod]
    public void AccountApiListenerSetupUsesServiceSidWithoutReplacingOtherReservations()
    {
        var service = new SecurityIdentifier("S-1-5-80-123-456-789-101-112");
        var remote = PanelBootServices.BuildListenerSetupScript("+", 18088, service, reserved: false);
        StringAssert.Contains(remote, "http add urlacl 'url=http://+:18088/' 'sddl=D:(A;;GX;;;" + service.Value + ")'");
        Assert.IsFalse(remote.Contains("delete urlacl", StringComparison.OrdinalIgnoreCase));
        const string rule = "Set-McPanelFirewallPort 'MCPanel Account API' 'TCP' 18088";
        var check = remote.IndexOf("if ($LASTEXITCODE -ne 0) { exit 2 }", StringComparison.Ordinal);
        Assert.IsTrue(check >= 0 && remote.IndexOf(rule, StringComparison.Ordinal) > check);

        var repair = PanelBootServices.BuildListenerSetupScript("+", 18088, service, reserved: true);
        Assert.IsFalse(repair.Contains("urlacl", StringComparison.OrdinalIgnoreCase));
        StringAssert.Contains(repair, rule);

        foreach (var host in new[] { "127.0.0.1", "[::1]", "localhost" })
        {
            var local = PanelBootServices.BuildListenerSetupScript(host, 18088, service, reserved: false);
            Assert.IsFalse(local.Contains("Firewall", StringComparison.OrdinalIgnoreCase));
            StringAssert.Contains(local, $"url=http://{host}:18088/");
        }
    }
}
