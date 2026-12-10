using System;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Tomlyn;
using Tomlyn.Model;

namespace MCPanel.Tests;

[TestClass]
public sealed class FrpGlobalHttpsConfigPlannerTests
{
    private const string Original = """
        serverAddr = "frps.example.com"
        serverPort = 7000
        loginFailExit = false
        auth.method = "token"
        auth.token = "test-only"
        webServer.addr = "127.0.0.1"
        webServer.port = 7400
        webServer.user = "admin"
        webServer.password = "test-only"
        [transport]
        protocol = "quic"
        [transport.tls]
        enable = true
        [[proxies]]
        name = "nginx"
        type = "tcp"
        localIP = "127.0.0.1"
        localPort = 72
        remotePort = 8872
        [[proxies]]
        name = "database"
        type = "tcp"
        localPort = 1433
        remotePort = 1433
        """;

    private static GlobalWebsiteAccessSettings Settings(string domain = "itmc.example.com") => new(
        domain, GlobalWebsiteIngressMode.FrpHttpsToHttp, 17443, 443,
        Path.Combine(Path.GetTempPath(), "fullchain.pem"), Path.Combine(Path.GetTempPath(), "privkey.pem"));

    [TestMethod]
    public void AddsOneHttpsProxyAndRetainsTransportAuthAndTcpMappings()
    {
        var plan = FrpGlobalHttpsConfigPlanner.Build(Original, Settings());
        Assert.AreEqual(GlobalWebsiteRoutePlanner.FrpProxyName, plan.ProxyName);
        Assert.IsFalse(plan.RequiresAdminListener);
        var result = Toml.ToModel(plan.Toml);
        var proxies = (TomlTableArray)result["proxies"];
        Assert.AreEqual(3, proxies.Count);
        Assert.AreEqual("nginx", proxies[0]["name"]);
        Assert.AreEqual(8872L, proxies[0]["remotePort"]);
        Assert.AreEqual("database", proxies[1]["name"]);
        Assert.AreEqual(1433L, proxies[1]["remotePort"]);
        Assert.AreEqual("quic", ((TomlTable)result["transport"])["protocol"]);
        Assert.AreEqual("test-only", ((TomlTable)result["auth"])["token"]);
        Assert.AreEqual("127.0.0.1:17443", ((TomlTable)proxies[2]["plugin"])["localAddr"]);
    }

    [TestMethod]
    public void ExistingHttpsCanOnlyBeAdoptedExplicitlyAndRetainsName()
    {
        var input = Original + Environment.NewLine + """
            [[proxies]]
            name = "itmc_https"
            type = "https"
            customDomains = ["itmc.example.com"]
            [proxies.plugin]
            type = "https2http"
            localAddr = "127.0.0.1:72"
            crtPath = "old.cer"
            keyPath = "old.key"
            """;
        Assert.ThrowsException<InvalidOperationException>(() => FrpGlobalHttpsConfigPlanner.Build(input, Settings()));
        var plan = FrpGlobalHttpsConfigPlanner.Build(input, Settings(), allowAdoptExisting: true);
        Assert.IsTrue(plan.AdoptedExistingProxy);
        Assert.AreEqual("itmc_https", plan.ProxyName);
        var updated = FrpGlobalHttpsConfigPlanner.Build(plan.Toml, Settings("new.example.com"),
            previouslyOwnedProxy: plan.ProxyName, previouslyOwnedDomain: "itmc.example.com");
        var proxies = (TomlTableArray)Toml.ToModel(updated.Toml)["proxies"];
        Assert.AreEqual(3, proxies.Count);
        Assert.AreEqual("itmc_https", proxies[2]["name"]);
        Assert.AreEqual("new.example.com", ((TomlArray)proxies[2]["customDomains"])[0]);
    }

    [TestMethod]
    public void RejectsIncludedFilesAndIncompatibleDomainProxy()
    {
        Assert.ThrowsException<InvalidOperationException>(() =>
            FrpGlobalHttpsConfigPlanner.Build("includes = [\"others.toml\"]\n" + Original, Settings()));
        var input = Original + Environment.NewLine + """
            [[proxies]]
            name = "other"
            type = "https"
            customDomains = ["itmc.example.com", "other.example.com"]
            """;
        Assert.ThrowsException<InvalidOperationException>(() =>
            FrpGlobalHttpsConfigPlanner.Build(input, Settings(), allowAdoptExisting: true));
    }

    [TestMethod]
    public void DoesNotSilentlyEnableOrExposeAdminInterface()
    {
        var input = Original.Replace("127.0.0.1\"\nwebServer.port", "0.0.0.0\"\nwebServer.port");
        if (input == Original) input = Original.Replace("webServer.addr = \"127.0.0.1\"", "webServer.addr = \"0.0.0.0\"");
        var result = FrpGlobalHttpsConfigPlanner.Build(input, Settings());
        Assert.IsTrue(result.RequiresAdminListener);
        Assert.AreEqual("0.0.0.0", ((TomlTable)Toml.ToModel(result.Toml)["webServer"])["addr"]);
    }

    [TestMethod]
    public void RemoveBindingPreservesOtherMappingsAndRejectsChangedManagedProxy()
    {
        var settings = Settings();
        var plan = FrpGlobalHttpsConfigPlanner.Build(Original, settings);
        var binding = new GlobalWebsiteBindingProfile(settings, Array.Empty<string>(), plan.ProxyName);
        var removed = Toml.ToModel(FrpGlobalHttpsConfigPlanner.BuildRemoval(plan.Toml, binding));
        var proxies = (TomlTableArray)removed["proxies"];
        Assert.AreEqual(2, proxies.Count);
        Assert.AreEqual("nginx", proxies[0]["name"]);
        Assert.AreEqual(1433L, proxies[1]["remotePort"]);
        Assert.AreEqual("quic", ((TomlTable)removed["transport"])["protocol"]);
        Assert.ThrowsException<InvalidOperationException>(() =>
            FrpGlobalHttpsConfigPlanner.BuildRemoval(plan.Toml.Replace("127.0.0.1:17443", "127.0.0.1:7777"), binding));
        var allowlist = "start = [\"" + plan.ProxyName + "\"]\n" + plan.Toml;
        Assert.ThrowsException<InvalidOperationException>(() =>
            FrpGlobalHttpsConfigPlanner.BuildRemoval(allowlist, binding));
    }

    [TestMethod]
    public void RemoveOnlyProxyDoesNotLeaveAnInvalidEmptyTableArray()
    {
        var settings = Settings();
        var plan = FrpGlobalHttpsConfigPlanner.Build("serverAddr = \"127.0.0.1\"\nserverPort = 7000\n", settings);
        var binding = new GlobalWebsiteBindingProfile(settings, Array.Empty<string>(), plan.ProxyName);
        var removed = Toml.ToModel(FrpGlobalHttpsConfigPlanner.BuildRemoval(plan.Toml, binding));
        Assert.IsFalse(removed.ContainsKey("proxies"));
        Assert.AreEqual(7000L, removed["serverPort"]);
    }

    [TestMethod]
    public void ManualEditorRejectsStalePagesAndProtectsOwnedHttpsWithoutBlockingOtherChanges()
    {
        var settings = Settings();
        var plan = FrpGlobalHttpsConfigPlanner.Build(Original, settings);
        var binding = new GlobalWebsiteBindingProfile(settings, Array.Empty<string>(), plan.ProxyName);
        var revision = FrpManager.ComputeConfigRevision(plan.Toml);
        FrpManager.EnsureConfigRevision(revision, plan.Toml);
        var otherPort = plan.Toml.Replace("8872", "8873");
        Assert.ThrowsException<InvalidOperationException>(() => FrpManager.EnsureConfigRevision(revision, otherPort));
        FrpGlobalHttpsConfigPlanner.EnsureManualEditPreservesBinding(otherPort, binding);
        var changed = plan.Toml.Replace("127.0.0.1:17443", "127.0.0.1:9999");
        Assert.ThrowsException<InvalidOperationException>(() =>
            FrpGlobalHttpsConfigPlanner.EnsureManualEditPreservesBinding(changed, binding));
        Assert.ThrowsException<InvalidOperationException>(() =>
            FrpGlobalHttpsConfigPlanner.Build(changed, settings, previouslyOwnedProxy: plan.ProxyName,
                previouslyOwnedDomain: settings.Domain, expectedPreviousSettings: settings));
        FrpGlobalHttpsConfigPlanner.EnsureManualEditPreservesBinding("arbitrary legacy config", null);
    }
}
