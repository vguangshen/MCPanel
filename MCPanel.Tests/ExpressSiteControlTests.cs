using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MCPanel.Tests;

public sealed partial class ReliabilityTests
{
    [TestMethod]
    public void ExpressCopiesAndIsolatesPolicyAndProtectsCredentials()
    {
        var original = new ExpressSite { Name = "school", Port = 18182, Publish = true, WarmupPath = "/home" };
        var app = original.Applications[0];
        app.ProductId = "school";
        app.Folder = @"D:\web\school";
        app.Directories.Add(new ExpressMount { Folder = @"D:\web\media", Path = "/media" });
        var config = new ExpressConfiguration { Sites = { original } };
        var copy = original.Copy(config.Sites);
        Assert.IsTrue(copy.LocalOnly && !copy.Publish && copy.Port == 0);
        Assert.IsNull(copy.Applications[0].ProductId);
        Assert.AreNotSame(copy.Applications[0].Directories[0], app.Directories[0]);
        config.Sites.Add(copy);
        config.ValidateAndAssign(new(), _ => true, false);
        Assert.AreEqual(app.Key, copy.Applications[0].Key);
        copy.Dedicated = true;
        Assert.AreNotEqual(app.Key, copy.Applications[0].Key);
        copy.Dedicated = false;
        copy.MemoryMb = 512;
        copy.RecycleMinutes = 0;
        Assert.AreNotEqual(app.Key, copy.Applications[0].Key);
        copy.TimeoutSeconds = 0;
        Assert.ThrowsException<InvalidDataException>(() => config.ValidateAndAssign(new(), _ => true, false));
        copy.TimeoutSeconds = 30;
        copy.WarmupPath = "//other.test/start";
        Assert.ThrowsException<InvalidDataException>(() => config.ValidateAndAssign(new(), _ => true, false));
        copy.WarmupPath = "/ready?p=1";
        app.Account = "appuser";
        ExpressIdentity.Stage(app, "private-test-value");
        var json = config.Serialize();
        Assert.IsFalse(json.Contains("private-test-value"));
        Assert.IsFalse(json.Contains(Convert.ToBase64String(app.Pending!)));
        Assert.IsNull(ExpressConfiguration.Parse(json).Apps.First().Pending);
        CollectionAssert.AreEqual(app.Pending!, config.CloneDraft().Apps.First().Pending!);
        Assert.AreEqual(0, original.Copy(config.Sites).Applications[0].CredentialId.Length);
    }

    [TestMethod]
    public void ExpressManualImportConvertsBindingsAndKeepsPoolAndMounts()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var file = Path.Combine(root, "applicationhost.config");
            var upload = Directory.CreateDirectory(Path.Combine(root, "Uploads")).FullName;
            File.WriteAllText(file, $"""
                <configuration><system.applicationHost>
                <applicationPools><add name="pool" managedRuntimeVersion="v4.0" enable32BitAppOnWin64="true">
                    <recycling><periodicRestart privateMemory="524288" time="00:45:00"/></recycling></add></applicationPools>
                <sites><site name="school" id="1">
                    <application path="/"><virtualDirectory path="/" physicalPath="{root}"/></application>
                    <application path="/api" applicationPool="pool"><virtualDirectory path="/" physicalPath="{root}"/>
                    <virtualDirectory path="/media" physicalPath="{root}"/></application>
                    <bindings><binding protocol="https" bindingInformation="*:443:site.test"/></bindings>
                    <limits connectionTimeout="00:00:45"/>
                </site></sites></system.applicationHost></configuration>
                """);
            var scan = ExpressSiteDiscovery.Scan(new[] { file }, new(), new(), true);
            var site = scan.Candidates.Single().Site;
            Assert.AreEqual(0, site.Port);
            Assert.IsTrue(site.LocalOnly);
            Assert.AreEqual(45, site.TimeoutSeconds);
            Assert.AreEqual(512, site.MemoryMb);
            Assert.AreEqual(45, site.RecycleMinutes);
            var app = site.Applications.Last();
            Assert.AreEqual(32, app.Bits);
            Assert.AreEqual("pool", app.PoolName);
            Assert.AreEqual("/media", app.Directories.Single().Path);
            app.Writable = "Uploads";
            Assert.AreEqual(upload, app.WritePaths(true).Single());
            foreach (var invalid in new[] { "../outside", "bin", @"C:\data", "x/../../data", @"..\data" })
            {
                app.Writable = invalid;
                Assert.ThrowsException<InvalidDataException>(() => app.WritePaths(false).ToArray());
            }
        }
        finally { DeleteTemporaryTree(root); }
    }

    [TestMethod]
    public async Task ExpressSnapshotRemainsReadableDuringReplacement()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var path = Path.Combine(root, "status.json");
            var first = new string('a', 8192);
            var second = new string('b', 8192);
            AtomicFile.WriteAllText(path, first);
            var writer = Task.Run(() =>
            {
                for (int i = 0; i < 100; i++) AtomicFile.WriteAllText(path, i % 2 == 0 ? first : second);
            });
            try
            {
                for (int i = 0; i < 500; i++)
                {
                    var snapshot = ExpressConfiguration.ReadSnapshot(path);
                    Assert.IsTrue(snapshot == first || snapshot == second);
                }
            }
            finally { await writer; }
        }
        finally { DeleteTemporaryTree(root); }
    }

    [TestMethod, Timeout(15000)]
    public async Task ExpressTimeoutIsScopedToOneSite()
    {
        var site = new ExpressSite { Name = "short", TimeoutSeconds = 1 };
        site.Applications[0].Folder = @"D:\web\test";
        var config = new ExpressConfiguration { Sites = { site } };
        config.ValidateAndAssign(SystemProbe.GetActiveTcpPorts(), SystemProbe.IsPortAvailable, false);
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://localhost:{site.Applications[0].Backend}/");
        listener.Start();
        using var service = new ExpressService();
        service.StartListener(config, "localhost");
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
        var request = client.GetAsync($"http://localhost:{site.Port}/");
        var slow = await listener.GetContextAsync();
        using var reply = await request;
        Assert.AreEqual(HttpStatusCode.GatewayTimeout, reply.StatusCode);
        slow.Response.Abort();
    }
}
