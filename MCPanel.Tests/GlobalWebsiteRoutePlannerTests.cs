using System;
using System.IO;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MCPanel.Tests;

[TestClass]
public sealed class GlobalWebsiteRoutePlannerTests
{
    private static GlobalWebsiteAccessSettings Settings(GlobalWebsiteIngressMode mode,
        int http = 72, int https = 443, string domain = "itmc.example.com") =>
        new(domain, mode, http, https, Path.Combine(Path.GetTempPath(), "cert.pem"),
            Path.Combine(Path.GetTempPath(), "key.pem"));

    private static NginxProductProxyService.ProductRoute Route(string id, int port, string? path = null) =>
        new(id, path ?? "/" + id, port);

    private static NginxProxyRule Existing(string id) => new()
    {
        Name = id, ManagedProductId = id, ListenPort = 72, ServerName = "localhost",
        LocationPath = "/" + id, ProxyTarget = "http://127.0.0.1:9287/" + id
    };

    [TestMethod]
    public void ExpressUsesGlobalCertificateAndForwardsToSiteRoot()
    {
        var plan = GlobalWebsiteRoutePlanner.Build(Settings(GlobalWebsiteIngressMode.PublicNginx),
            Array.Empty<NginxProxyRule>(), new[] {
                new NginxProductProxyService.ProductRoute("express-demo", "/demo/", 18080, StripPrefix: true),
                Route("express-product", 9287)
            });
        var site = plan.Rules.Single(r => r.LocationPath == "/demo/");
        Assert.IsTrue(site.SslEnabled);
        Assert.AreEqual("http://127.0.0.1:18080/", site.ProxyTarget);
        var config = NginxRuntimeManager.BuildManagedConfig(new NginxRuntimeOptions { Rules = plan.Rules.ToList() });
        StringAssert.Contains(config, "proxy_pass http://127.0.0.1:18080/;");
        StringAssert.Contains(config, "proxy_redirect / /demo/;");
        StringAssert.Contains(config, "proxy_cookie_path / /demo/;");
        Assert.AreEqual("http://127.0.0.1:9287/express-product/", plan.Rules.Single(r => r.LocationPath == "/express-product/").ProxyTarget);
    }

    [TestMethod]
    public void PublicModePreservesIpRoutesAndSharesCertificate()
    {
        var original = Existing("YX030105");
        var plan = GlobalWebsiteRoutePlanner.Build(Settings(GlobalWebsiteIngressMode.PublicNginx),
            new[] { original }, new[] { Route("YX030105", 9287), Route("YT00127", 8080) });
        Assert.AreEqual(3, plan.Rules.Count);
        Assert.AreSame(original, plan.Rules[0]);
        Assert.IsFalse(original.SslEnabled);
        var managed = plan.Rules.Where(GlobalWebsiteRoutePlanner.IsManagedRule).ToArray();
        Assert.AreEqual(2, managed.Length, "Both product routes must be managed independently of the existing IP rule.");
        Assert.IsTrue(managed.All(r =>
            r.SslEnabled && r.HttpsPort == 443 && r.SslCertificatePath == plan.Settings.CertificatePath));
        Assert.AreEqual("https://itmc.example.com/YT00127/", plan.PublishedRoutes.Single(r => r.ProductId == "YT00127").Url);
        Assert.IsNull(plan.FrpProxyToml);
    }

    [TestMethod]
    public void PublicModeKeepsLegacyServerAsDefaultOnSharedPorts()
    {
        // "itmc" sorts before "localhost": the global server must still be
        // emitted after the legacy server so IP/other-Host requests keep
        // reaching the original site (Nginx picks the first server per port).
        var plan = GlobalWebsiteRoutePlanner.Build(Settings(GlobalWebsiteIngressMode.PublicNginx) with { RedirectHttpToHttps = true },
            new[] { Existing("YX030105") }, new[] { Route("YX030105", 9287) });
        var config = NginxRuntimeManager.BuildManagedConfig(new NginxRuntimeOptions { Rules = plan.Rules.ToList() });
        var legacy = config.IndexOf("server_name  localhost;", StringComparison.Ordinal);
        var global = config.IndexOf("server_name  itmc.example.com;", StringComparison.Ordinal);
        Assert.IsTrue(legacy >= 0 && global > legacy, "global server must follow the legacy default server");
        Assert.IsFalse(config.Contains("$server_name;"));
        StringAssert.Contains(config, "map $scheme:$server_port $mcpanel_global_port");
        StringAssert.Contains(config, "proxy_set_header Host $host$mcpanel_global_port;");
        StringAssert.Contains(config, "proxy_set_header X-Forwarded-Port $server_port;");
        StringAssert.Contains(config, "proxy_redirect http://$host/ $scheme://$host$mcpanel_global_port/;");
        StringAssert.Contains(config, "add_header Content-Security-Policy \"upgrade-insecure-requests\" always;");
        // The legacy route keeps its historical headers.
        StringAssert.Contains(config, "proxy_set_header Host $host;");
    }

    [TestMethod]
    public void LegacyConfigurationGetsNoGlobalDirectives()
    {
        var config = NginxRuntimeManager.BuildManagedConfig(new NginxRuntimeOptions { Rules = { Existing("YX030105") } });
        Assert.IsFalse(config.Contains("mcpanel_global_port"));
        Assert.IsFalse(config.Contains("upgrade-insecure-requests"));
        Assert.IsFalse(config.Contains("X-Forwarded-Host"));
        Assert.IsFalse(config.Contains("proxy_redirect"));
    }

    [TestMethod]
    public void FrpForwardsThePublicAuthorityIncludingNonDefaultPort()
    {
        var plan = GlobalWebsiteRoutePlanner.Build(Settings(GlobalWebsiteIngressMode.FrpHttpsToHttp, 17443, 8443),
            Array.Empty<NginxProxyRule>(), new[] { Route("YT00127", 8080) });
        var config = NginxRuntimeManager.BuildManagedConfig(new NginxRuntimeOptions { Rules = plan.Rules.ToList() });
        StringAssert.Contains(config, "proxy_set_header Host itmc.example.com:8443;");
        StringAssert.Contains(config, "proxy_set_header X-Forwarded-Host itmc.example.com:8443;");
        StringAssert.Contains(config, "proxy_set_header X-Forwarded-Port 8443;");
        StringAssert.Contains(config, "proxy_set_header X-Forwarded-Proto https;");
        StringAssert.Contains(config, "proxy_redirect default;");
        StringAssert.Contains(config, "proxy_redirect http://itmc.example.com/ https://itmc.example.com:8443/;");
        StringAssert.Contains(config, "proxy_redirect http://itmc.example.com:8443/ https://itmc.example.com:8443/;");
        StringAssert.Contains(config, "upgrade-insecure-requests");
        Assert.IsFalse(config.Contains("mcpanel_global_port"), "FRP mode uses literal authority only");

        var standard = GlobalWebsiteRoutePlanner.Build(Settings(GlobalWebsiteIngressMode.FrpHttpsToHttp, 17443),
            Array.Empty<NginxProxyRule>(), new[] { Route("YT00127", 8080) });
        var standardConfig = NginxRuntimeManager.BuildManagedConfig(new NginxRuntimeOptions { Rules = standard.Rules.ToList() });
        StringAssert.Contains(standardConfig, "proxy_set_header Host itmc.example.com;");
        StringAssert.Contains(standardConfig, "proxy_redirect http://itmc.example.com/ https://itmc.example.com/;");
    }

    [TestMethod]
    public void FrpUsesOneProxyWithLoopbackIngressAndCorrectForwardedScheme()
    {
        var plan = GlobalWebsiteRoutePlanner.Build(Settings(GlobalWebsiteIngressMode.FrpHttpsToHttp, 17443),
            new[] { Existing("YX030105") }, new[] { Route("YX030105", 9287), Route("YT00127", 8080) });
        Assert.IsNotNull(plan.FrpProxyToml);
        Assert.AreEqual(1, plan.FrpProxyToml!.Split(new[] { "[[proxies]]" }, StringSplitOptions.None).Length - 1);
        StringAssert.Contains(plan.FrpProxyToml, "customDomains = [\"itmc.example.com\"]");
        StringAssert.Contains(plan.FrpProxyToml, "type = \"https2http\"");
        StringAssert.Contains(plan.FrpProxyToml, "localAddr = \"127.0.0.1:17443\"");
        Assert.IsFalse(plan.FrpProxyToml.Contains("remotePort"));
        var options = new NginxRuntimeOptions { Rules = plan.Rules.ToList() };
        NginxRuntimeManager.ValidateOptions(options);
        var config = NginxRuntimeManager.BuildManagedConfig(options);
        StringAssert.Contains(config, "listen       127.0.0.1:17443;");
        StringAssert.Contains(config, "absolute_redirect off;");
        StringAssert.Contains(config, "proxy_set_header X-Forwarded-Proto https;");
        StringAssert.Contains(config, "proxy_set_header X-Forwarded-Proto $scheme;");
        StringAssert.Contains(config, "location /YX030105/");
        StringAssert.Contains(config, "proxy_cookie_path ~^/$ /YX030105/;");
        StringAssert.Contains(config, "proxy_cookie_path ~^/$ /YT00127/;");
        Assert.IsFalse(config.Contains("proxy_cookie_path /YX030105/ /;"));
    }

    [TestMethod]
    public void ReplanRemovesUninstalledAndUpdatesNewProductsAndBackendPorts()
    {
        var existing = Existing("A");
        var initial = GlobalWebsiteRoutePlanner.Build(Settings(GlobalWebsiteIngressMode.FrpHttpsToHttp, 17443),
            new[] { existing }, new[] { Route("A", 9287), Route("Removed", 8080) });
        var next = GlobalWebsiteRoutePlanner.Build(Settings(GlobalWebsiteIngressMode.FrpHttpsToHttp, 17443, domain: "new.example.com"),
            initial.Rules, new[] { Route("A", 9300), Route("New", 8181) });
        Assert.AreSame(existing, next.Rules[0]);
        Assert.AreEqual(3, next.Rules.Count);
        Assert.IsFalse(next.Rules.Any(r => r.ServerName == "itmc.example.com" ||
            r.ManagedWebsiteId == GlobalWebsiteRoutePlanner.ManagedPrefix + "Removed"));
        StringAssert.Contains(next.Rules.Single(r => r.ManagedWebsiteId == GlobalWebsiteRoutePlanner.ManagedPrefix + "A").ProxyTarget, ":9300/");
        Assert.AreEqual("https://new.example.com/New/", next.PublishedRoutes.Single(r => r.ProductId == "New").Url);
    }

    [TestMethod]
    public void PreservesAdminOverridesAndSkipsIndependentAndExcludedProducts()
    {
        var suppressed = Existing("Hidden");
        suppressed.Enabled = false;
        suppressed.ManagedProductId = NginxProductProxyService.CreateSuppressedId("Hidden");
        var overridden = Existing("Override");
        overridden.ManagedProductId = NginxProductProxyService.CreateUserOverrideId("Override");
        var independent = new NginxProxyRule
        {
            ManagedWebsiteId = "product-domain:Independent", ServerName = "individual.example.com",
            ListenPort = 8888, ProxyTarget = "http://127.0.0.1:9287/Independent/"
        };
        var plan = GlobalWebsiteRoutePlanner.Build(Settings(GlobalWebsiteIngressMode.FrpHttpsToHttp, 17443),
            new[] { suppressed, overridden, independent },
            new[] { Route("Hidden", 9287), Route("Override", 9287), Route("Independent", 9287),
                Route("OptOut", 9287), Route("Visible", 9287) }, new[] { "optout" });
        Assert.AreEqual("Visible", plan.PublishedRoutes.Single().ProductId);
        Assert.AreEqual(4, plan.SkippedRoutes.Count);
        Assert.AreSame(independent, plan.Rules[2]);
    }

    [TestMethod]
    public void RejectsOccupiedFrpListenerAndConflictingPublicHost()
    {
        Assert.ThrowsException<InvalidOperationException>(() => GlobalWebsiteRoutePlanner.Build(
            Settings(GlobalWebsiteIngressMode.FrpHttpsToHttp), new[] { Existing("Old") }, new[] { Route("New", 9287) }));
        var other = Existing("Other");
        other.ServerName = "www.example.com itmc.example.com";
        Assert.ThrowsException<InvalidOperationException>(() => GlobalWebsiteRoutePlanner.Build(
            Settings(GlobalWebsiteIngressMode.PublicNginx), new[] { other }, new[] { Route("New", 9287) }));
    }

    [TestMethod]
    public void RejectsLaterPublicRuleSharingLoopbackListener()
    {
        var plan = GlobalWebsiteRoutePlanner.Build(Settings(GlobalWebsiteIngressMode.FrpHttpsToHttp, 17443),
            Array.Empty<NginxProxyRule>(), new[] { Route("New", 9287) });
        var other = Existing("Other");
        other.ListenPort = 17443;
        Assert.ThrowsException<InvalidOperationException>(() => NginxRuntimeManager.ValidateOptions(
            new NginxRuntimeOptions { Rules = plan.Rules.Concat(new[] { other }).ToList() }));
    }

    [TestMethod]
    public void RejectsUnsafeDuplicateAndOverlappingPathsAndProxyLoops()
    {
        var s = Settings(GlobalWebsiteIngressMode.PublicNginx);
        foreach (var path in new[] { "/../private", "/bad;path", "/" })
            Assert.ThrowsException<InvalidOperationException>(() => GlobalWebsiteRoutePlanner.Build(
                s, Array.Empty<NginxProxyRule>(), new[] { Route("A", 9287, path) }));
        Assert.ThrowsException<InvalidOperationException>(() => GlobalWebsiteRoutePlanner.Build(
            s, Array.Empty<NginxProxyRule>(), new[] { Route("A", 9287, "/same"), Route("B", 8080, "/SAME/") }));
        Assert.ThrowsException<InvalidOperationException>(() => GlobalWebsiteRoutePlanner.Build(
            s, Array.Empty<NginxProxyRule>(), new[] { Route("A", 9287, "/same"), Route("B", 8080, "/same/child") }));
        Assert.ThrowsException<InvalidOperationException>(() => GlobalWebsiteRoutePlanner.Build(
            s, Array.Empty<NginxProxyRule>(), new[] { Route("A", 72) }));
    }

    [TestMethod]
    public void ValidatesDomainAndDisallowsRedirectLoop()
    {
        Assert.AreEqual("itmc.example.com", GlobalWebsiteRoutePlanner.NormalizeDomain(" ITMC.Example.COM. "));
        foreach (var bad in new[] { "https://itmc.example.com", "*.example.com", "127.0.0.1", "a.example.com;return", "localhost" })
            Assert.ThrowsException<InvalidOperationException>(() => GlobalWebsiteRoutePlanner.NormalizeDomain(bad));
        Assert.ThrowsException<InvalidOperationException>(() => GlobalWebsiteRoutePlanner.Build(
            Settings(GlobalWebsiteIngressMode.FrpHttpsToHttp, 17443) with { RedirectHttpToHttps = true },
            Array.Empty<NginxProxyRule>(), new[] { Route("A", 9287) }));
    }

    [TestMethod]
    public void EmptyDeploymentDoesNotPublishOrReserveAnFrpProxy()
    {
        var existing = Existing("Old");
        var plan = GlobalWebsiteRoutePlanner.Build(Settings(GlobalWebsiteIngressMode.FrpHttpsToHttp),
            new[] { existing }, Array.Empty<NginxProductProxyService.ProductRoute>());
        Assert.AreSame(existing, plan.Rules.Single());
        Assert.AreEqual(0, plan.PublishedRoutes.Count);
        Assert.IsNull(plan.FrpProxyToml);
    }

    [TestMethod]
    public void PersistedProfileSurvivesNormalizationAndJsonRoundTrip()
    {
        var settings = Settings(GlobalWebsiteIngressMode.FrpHttpsToHttp, 17443);
        var initial = new NginxRuntimeOptions
        {
            Rules = new[] { Existing("A") }.ToList(),
            GlobalWebsiteBinding = new GlobalWebsiteBindingProfile(settings, new[] { "Hidden" })
        };
        var normalized = NginxRuntimeManager.NormalizeOptions(initial);
        Assert.IsNotNull(normalized.GlobalWebsiteBinding);
        var restored = System.Text.Json.JsonSerializer.Deserialize<NginxRuntimeOptions>(
            System.Text.Json.JsonSerializer.Serialize(normalized))!;
        var planned = GlobalWebsiteRoutePlanner.Reconcile(restored, new[]
        {
            Route("A", 9287), Route("New", 8080), Route("Hidden", 8080)
        });
        Assert.AreEqual(2, planned.Rules.Count(GlobalWebsiteRoutePlanner.IsManagedRule));
        Assert.IsFalse(planned.Rules.Any(rule => rule.ManagedWebsiteId == GlobalWebsiteRoutePlanner.ManagedPrefix + "Hidden"));
        var empty = GlobalWebsiteRoutePlanner.Reconcile(planned, Array.Empty<NginxProductProxyService.ProductRoute>());
        Assert.IsNotNull(empty.GlobalWebsiteBinding);
        var placeholder = empty.Rules.Single(GlobalWebsiteRoutePlanner.IsManagedRule);
        Assert.IsTrue(GlobalWebsiteRoutePlanner.IsEmptyIngress(placeholder));
        Assert.AreEqual(17443, placeholder.ListenPort);
        var config = NginxRuntimeManager.BuildManagedConfig(empty);
        StringAssert.Contains(config, "listen       127.0.0.1:17443;");
        StringAssert.Contains(config, "location / { return 404; }");
        Assert.IsFalse(config.Contains("proxy_pass http://127.0.0.1:1;"));
        var reinstalled = GlobalWebsiteRoutePlanner.Reconcile(empty, new[] { Route("New", 8000) });
        Assert.AreEqual(1, reinstalled.Rules.Count(GlobalWebsiteRoutePlanner.IsManagedRule));
    }

    [TestMethod]
    public void LegacyConfigurationWithoutBindingIsNotChanged()
    {
        var existing = new NginxRuntimeOptions { Rules = new[] { Existing("A") }.ToList() };
        Assert.AreSame(existing, GlobalWebsiteRoutePlanner.Reconcile(existing, new[] { Route("New", 8080) }));
    }

    [TestMethod]
    public void ChangingBindingChangesRevisionEvenWithNoPublishedProducts()
    {
        var options = new NginxRuntimeOptions { Rules = new[] { Existing("A") }.ToList() };
        var before = NginxConfigurationCoordinator.Revision(options);
        options.GlobalWebsiteBinding = new GlobalWebsiteBindingProfile(
            Settings(GlobalWebsiteIngressMode.FrpHttpsToHttp, 17443), Array.Empty<string>());
        Assert.AreNotEqual(before, NginxConfigurationCoordinator.Revision(options));
    }

    [TestMethod]
    public void AutomaticReconcileExcludesOnlyConflictingProductsAndPreservesLegacy()
    {
        var original = Existing("A");
        var settings = Settings(GlobalWebsiteIngressMode.FrpHttpsToHttp, 17443);
        var existing = new NginxRuntimeOptions
        {
            Rules = new[] { original }.ToList(),
            GlobalWebsiteBinding = new GlobalWebsiteBindingProfile(settings, Array.Empty<string>(), "itmc_https")
        };
        var routes = new[]
        {
            Route("A", 9287), Route("Conflict1", 8001, "/same"),
            Route("Conflict2", 8002, "/SAME/child"), Route("Unsafe", 8003, "/bad;path"),
            Route("Loop", 17443), Route("Valid", 8004)
        };
        var reconciled = GlobalWebsiteRoutePlanner.Reconcile(existing, routes);
        CollectionAssert.AreEquivalent(new[] { "global-domain:A", "global-domain:Valid" },
            reconciled.Rules.Where(GlobalWebsiteRoutePlanner.IsManagedRule).Select(r => r.ManagedWebsiteId).ToArray());
        Assert.AreEqual("A", reconciled.Rules.First().ManagedProductId);
        Assert.AreEqual("itmc_https", reconciled.GlobalWebsiteBinding!.FrpProxyName);
        Assert.ThrowsException<InvalidOperationException>(() => GlobalWebsiteRoutePlanner.Build(
            settings, existing.Rules, routes));
    }

    [TestMethod]
    public void EmptyPrivateIngressCannotBecomeDefaultLegacyListener()
    {
        var settings = Settings(GlobalWebsiteIngressMode.FrpHttpsToHttp, 17443);
        var options = new NginxRuntimeOptions
        {
            Rules = GlobalWebsiteRoutePlanner.Build(settings, Array.Empty<NginxProxyRule>(),
                Array.Empty<NginxProductProxyService.ProductRoute>(), automatic: true).Rules.ToList(),
            GlobalWebsiteBinding = new GlobalWebsiteBindingProfile(settings, Array.Empty<string>(), "itmc_https")
        };
        var normalized = NginxRuntimeManager.NormalizeOptions(options);
        Assert.AreEqual(17443, normalized.ListenPort);
        Assert.AreEqual(72, NginxProductProxyService.ResolveDefaultPublicPort(normalized));
        var generated = NginxProductProxyService.BuildProductRules(
            NginxProductProxyService.ResolveDefaultPublicPort(normalized), normalized.Rules, new[] { Route("New", 8080) });
        Assert.AreEqual(72, generated.Single().ListenPort);
        var next = GlobalWebsiteRoutePlanner.Reconcile(new NginxRuntimeOptions
        {
            Rules = NginxProductProxyService.MergeProductRules(normalized.Rules, generated),
            GlobalWebsiteBinding = normalized.GlobalWebsiteBinding
        }, new[] { Route("New", 8080) });
        NginxRuntimeManager.ValidateOptions(next);
        Assert.IsFalse(next.Rules.Any(GlobalWebsiteRoutePlanner.IsEmptyIngress));
        Assert.AreEqual(72, next.ListenPort);
    }

    [TestMethod]
    public void UnbindingRemovesOnlyGlobalRulesAndRetainsLegacySettings()
    {
        var settings = Settings(GlobalWebsiteIngressMode.FrpHttpsToHttp, 17443);
        var original = Existing("A");
        var plan = GlobalWebsiteRoutePlanner.Build(settings, new[] { original }, new[] { Route("A", 9287) });
        var current = new NginxRuntimeOptions
        {
            Rules = plan.Rules.ToList(),
            GlobalWebsiteBinding = new GlobalWebsiteBindingProfile(settings, Array.Empty<string>(), "itmc_https")
        };
        var removed = GlobalWebsiteRoutePlanner.WithoutBinding(current);
        Assert.IsNull(removed.GlobalWebsiteBinding);
        Assert.AreEqual(1, removed.Rules.Count);
        Assert.AreEqual("A", removed.Rules.Single().ManagedProductId);
        Assert.AreEqual(72, removed.ListenPort);
        Assert.IsFalse(NginxRuntimeManager.GetEffectiveListenPorts(removed).Contains(17443));
    }

    private static string ServerBlock(string config, string listen)
    {
        var at = config.IndexOf(listen, StringComparison.Ordinal);
        Assert.IsTrue(at >= 0, listen);
        var start = config.LastIndexOf("server {", at, StringComparison.Ordinal);
        var end = config.IndexOf("server {", at, StringComparison.Ordinal);
        return config.Substring(start, (end < 0 ? config.Length : end) - start);
    }

    [TestMethod]
    public void FrpEntranceForwardsOnlyTheRealClientAddress()
    {
        // FRP https2http already sets X-Forwarded-For to the client. Appending
        // 127.0.0.1 made old ASP.NET products (YX030322) fail with "指定了无效的 IP 地址".
        var plan = GlobalWebsiteRoutePlanner.Build(Settings(GlobalWebsiteIngressMode.FrpHttpsToHttp, 17443),
            new[] { Existing("YX030105") }, new[] { Route("YX030322", 9287), Route("YT00127", 8080) });
        var options = new NginxRuntimeOptions { Rules = plan.Rules.ToList() };
        NginxRuntimeManager.ValidateOptions(options);
        var config = NginxRuntimeManager.BuildManagedConfig(options);

        var frp = ServerBlock(config, "listen       127.0.0.1:17443;");
        StringAssert.Contains(frp, "set_real_ip_from 127.0.0.1;");
        StringAssert.Contains(frp, "real_ip_header X-Forwarded-For;");
        StringAssert.Contains(frp, "real_ip_recursive off;");
        StringAssert.Contains(frp, "proxy_set_header X-Real-IP $remote_addr;");
        StringAssert.Contains(frp, "proxy_set_header X-Forwarded-For $remote_addr;");
        Assert.IsFalse(frp.Contains("$proxy_add_x_forwarded_for"), "FRP 入口不能再追加 127.0.0.1。");
        Assert.AreEqual(2, System.Text.RegularExpressions.Regex.Matches(frp, @"X-Forwarded-For \$remote_addr;").Count,
            "每个产品路径都只转发真实客户端 IP。");
        // Real IP must be resolved before the per-location directives use $remote_addr.
        Assert.IsTrue(frp.IndexOf("real_ip_header", StringComparison.Ordinal) < frp.IndexOf("location ", StringComparison.Ordinal));

        // A plain direct rule in the same configuration is unchanged.
        var direct = ServerBlock(config, "listen       72;");
        StringAssert.Contains(direct, "proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;");
        Assert.IsFalse(direct.Contains("real_ip_header"));
    }

    [TestMethod]
    public void PublicNginxAndDirectRulesKeepAppendingForwardedFor()
    {
        var plan = GlobalWebsiteRoutePlanner.Build(Settings(GlobalWebsiteIngressMode.PublicNginx),
            new[] { Existing("YX030105") }, new[] { Route("YX030322", 9287) });
        var config = NginxRuntimeManager.BuildManagedConfig(new NginxRuntimeOptions { Rules = plan.Rules.ToList() });
        Assert.IsFalse(config.Contains("real_ip_header"), "公网直连模式由 Nginx 自己接收客户端连接，不能信任请求头。");
        Assert.IsFalse(config.Contains("X-Forwarded-For $remote_addr;"));
        StringAssert.Contains(config, "proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;");
    }

    [TestMethod]
    public void PanelConfigWithoutFrpRealIpIsRegeneratedOnce()
    {
        var frp = new NginxRuntimeOptions
        {
            Rules = GlobalWebsiteRoutePlanner.Build(Settings(GlobalWebsiteIngressMode.FrpHttpsToHttp, 17443),
                Array.Empty<NginxProxyRule>(), new[] { Route("YX030322", 9287) }).Rules.ToList()
        };
        var current = NginxRuntimeManager.BuildManagedConfig(frp);
        Assert.IsFalse(NginxRuntimeManager.NeedsFrpRealIpUpgrade(current, frp), "已是新配置，不需要再生成。");

        var old = current.Replace(NginxRuntimeManager.FrpRealIpDirectives, string.Empty)
            .Replace("X-Forwarded-For $remote_addr;", "X-Forwarded-For $proxy_add_x_forwarded_for;");
        Assert.IsTrue(NginxRuntimeManager.NeedsFrpRealIpUpgrade(old, frp), "升级前生成的 FRP 配置需要重新生成一次。");
        Assert.IsFalse(NginxRuntimeManager.NeedsFrpRealIpUpgrade("worker_processes 1; # hand written", frp), "不改动非面板生成的配置。");

        var plain = new NginxRuntimeOptions();
        Assert.IsFalse(NginxRuntimeManager.NeedsFrpRealIpUpgrade(old, plain), "没有 FRP 入口时不迁移。");
    }
}
