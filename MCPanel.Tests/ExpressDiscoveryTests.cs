using System;
using System.IO;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MCPanel.Tests;

public sealed partial class ReliabilityTests
{
    [TestMethod]
    public void ExpressDiscoveryReadsSitesWithoutChangingTheOriginal()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var docs = Directory.CreateDirectory(Path.Combine(root, "Documents")).FullName;
            Directory.CreateDirectory(Path.Combine(docs, "My Web Sites", "demo"));
            var home = Directory.CreateDirectory(Path.Combine(docs, "IISExpress")).FullName;
            Directory.CreateDirectory(Path.Combine(home, "files"));
            var file = Path.Combine(Directory.CreateDirectory(Path.Combine(home, "config")).FullName, "applicationhost.config");
            const string xml = """
                <configuration><system.applicationHost>
                  <applicationPools>
                    <add name="old" managedRuntimeVersion="v2.0" managedPipelineMode="Classic" enable32BitAppOnWin64="true"/>
                    <add name="native" managedRuntimeVersion=""/>
                  </applicationPools>
                  <sites>
                    <applicationDefaults applicationPool="old"/>
                    <site name="原网站 1" id="1">
                      <application path="/">
                        <virtualDirectory path="/" physicalPath="%IIS_SITES_HOME%\demo"/>
                        <virtualDirectory path="/assets" physicalPath="%IIS_USER_HOME%\files"/>
                      </application>
                      <application path="/api" applicationPool="native">
                        <virtualDirectory path="/" physicalPath="%IIS_USER_HOME%\files"/>
                      </application>
                      <bindings><binding protocol="http" bindingInformation="*:18181:localhost"/></bindings>
                    </site>
                    <site name="Secure" id="2">
                      <bindings><binding protocol="https" bindingInformation="*:443:localhost"/></bindings>
                    </site>
                  </sites>
                </system.applicationHost></configuration>
                """;
            File.WriteAllText(file, xml);
            var paths = ExpressSiteDiscovery.Locations(root, docs).Concat(new[] { file }).ToArray();
            var result = ExpressSiteDiscovery.Scan(paths, new(), new());
            Assert.AreEqual(1, result.Candidates.Count, string.Join("\n", result.Warnings));
            StringAssert.Contains(result.Warnings.Single(), "Secure");
            var site = result.Candidates.Single().Site;
            Assert.AreEqual(18181, site.Port);
            Assert.AreEqual("原网站 1", site.Name);
            Assert.IsTrue(site.LocalOnly);
            Assert.IsFalse(site.Publish);
            var app = site.Applications.First();
            Assert.AreEqual(32, app.Bits);
            Assert.AreEqual("v2.0", app.Clr);
            Assert.AreEqual("Classic", app.Pipeline);
            Assert.AreEqual(Path.Combine(docs, "My Web Sites", "demo"), app.Folder);
            Assert.AreEqual("/assets", app.Directories.Single().Path);
            Assert.AreEqual(Path.Combine(home, "files"), app.Directories.Single().Folder);
            Assert.AreEqual("None", site.Applications.Last().Clr);
            Assert.AreEqual("/api", site.Applications.Last().Path);
            Assert.AreEqual(0, ExpressSiteDiscovery.Scan(paths, new(), new() { 18181 }).Candidates.Single().Site.Port);
            var managed = new ExpressConfiguration { Sites = { site } };
            managed.ValidateAndAssign(new(), _ => true);
            site.Name = "renamed";
            var stored = ExpressConfiguration.Parse(managed.Serialize());
            Assert.AreEqual(0, ExpressSiteDiscovery.Scan(paths, stored, new()).Candidates.Count);
            site.Publish = true;
            Assert.ThrowsException<InvalidDataException>(() => managed.ValidateAndAssign(new(), _ => true));
            Assert.AreEqual(xml, File.ReadAllText(file));
        }
        finally { DeleteTemporaryTree(root); }
    }

    [TestMethod]
    public void ExpressDiscoveryRejectsDtdAndDoesNotReadManagedTemplates()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var config = Path.Combine(root, "applicationhost.config");
            File.WriteAllText(config, "<!DOCTYPE configuration><configuration/>");
            var paths = ExpressSiteDiscovery.Locations(root, "").ToArray();
            Assert.IsFalse(paths.Any(p => p.Contains("Plus") || p.Contains("templates")));
            var scan = ExpressSiteDiscovery.Scan(paths, new(), new());
            Assert.AreEqual(0, scan.Candidates.Count);
            Assert.AreEqual(1, scan.Warnings.Count);
        }
        finally { DeleteTemporaryTree(root); }
    }
}
