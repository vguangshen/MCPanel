using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MCPanel.Tests;

public sealed partial class ReliabilityTests
{
    [TestMethod]
    public void ExpressProductMigrationPreservesBindingsAndOnlyGrantsDataAccess()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var app = Directory.CreateDirectory(Path.Combine(root, "product")).FullName;
            var data = Directory.CreateDirectory(Path.Combine(app, "App_Data")).FullName;
            var logs = Directory.CreateDirectory(Path.Combine(app, "Logs")).FullName;
            Directory.CreateDirectory(Path.Combine(app, "bin"));
            var source = Path.Combine(root, "applicationhost.config");
            var xml = $"""
                <configuration><system.applicationHost>
                  <applicationPools><add name="pool" enable32BitAppOnWin64="true"/></applicationPools>
                  <sites><site id="1" name="MCPanel">
                    <application path="/"><virtualDirectory path="/" physicalPath="{root}"/></application>
                    <application path="/yx" applicationPool="pool"><virtualDirectory path="/" physicalPath="{app}"/></application>
                    <bindings><binding protocol="http" bindingInformation="*:8088:"/></bindings>
                  </site></sites>
                </system.applicationHost></configuration>
                """;
            File.WriteAllText(source, xml);
            var product = new IisProductDeploymentInfo("YX", "MCPanel", "/yx", "pool", app, 8088, "http://localhost:8088/yx/");
            var draft = new ExpressConfiguration();
            Assert.AreEqual(1, ExpressProductMigration.Prepare(draft, new[] { product }, source));
            Assert.AreEqual(0, ExpressProductMigration.Prepare(draft, new[] { product }, source));
            Assert.IsTrue(draft.Sites.Single().LocalOnly);
            Assert.AreEqual(32, draft.Apps.Single(a => a.ProductId == "YX").Bits);
            draft.ValidateAndAssign(new() { 8088 }, _ => true);
            var mapped = ExpressProductMigration.Resolve(ExpressConfiguration.Parse(draft.Serialize()), product);
            Assert.AreEqual($"http://localhost:{draft.Sites[0].Port}/yx/", mapped.Url);
            Assert.AreEqual(xml, File.ReadAllText(source));
            CollectionAssert.AreEquivalent(new[] { data, logs }, ExpressInstaller.WritableFolders(draft).ToArray());
            draft.Sites.Clear();
            Assert.AreEqual(product, ExpressProductMigration.Resolve(draft, product));
        }
        finally { DeleteTemporaryTree(root); }
    }

    [TestMethod]
    public void ImportedCertificateShowsServiceAndDeploymentState()
    {
        const string domain = "site.example.org";
        var info = new WebsiteCertificateInfo(new[] { domain }, DateTime.UtcNow.AddDays(-2), DateTime.UtcNow.AddDays(50),
            "test", "issuer", "cert", "key");
        var plan = new WebsiteAcmeProfile(domain, "example.org", "user@example.org", "", true, false, CertificatePath: "cert");
        var bound = new GlobalWebsiteAccessSettings(domain, GlobalWebsiteIngressMode.PublicNginx, 80, 443, "cert", "key");
        StringAssert.Contains(CertificateManagerDialog.RenewalStatus(info, new[] { plan }, bound, true), "自动续期并部署");
        StringAssert.Contains(CertificateManagerDialog.RenewalStatus(info, new[] { plan }, bound, false), "服务未运行");
        StringAssert.Contains(CertificateManagerDialog.RenewalStatus(info, new[] { plan }, null, true), "未绑定");
        StringAssert.Contains(CertificateManagerDialog.RenewalStatus(info, Array.Empty<WebsiteAcmeProfile>(), null, true), "未接管");
    }

    [TestMethod, Timeout(15000)]
    public async Task ExpressAccessCheckRejectsRepeatedServerErrors()
    {
        var settings = new ExpressConfiguration { Sites = { new ExpressSite { Name = "probe" } } };
        settings.Sites[0].Applications[0].Folder = @"D:\Web\test";
        settings.ValidateAndAssign(SystemProbe.GetActiveTcpPorts(), SystemProbe.IsPortAvailable, false);
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{settings.Sites[0].Port}/");
        listener.Start();
        var check = ExpressInstaller.VerifyApplicationsAsync(settings);
        for (int i = 0; i < 3; i++)
        {
            var request = await listener.GetContextAsync();
            Assert.AreEqual("HEAD", request.Request.HttpMethod);
            request.Response.StatusCode = 500;
            request.Response.Close();
        }
        await Assert.ThrowsExceptionAsync<IOException>(() => check);
    }
}
