using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Tomlyn;

namespace MCPanel.Tests;

[TestClass]
public sealed class FrpLocalStatusClientTests
{
    private const string Healthy = """
        {"tcp":[{"name":"db","type":"tcp","status":"running","err":"","local_addr":"127.0.0.1:1433","remote_addr":"127.0.0.1:1433","source":"config"}],
         "https":[{"name":"itmc_https","type":"https","status":"running","err":"","plugin":"https2http","source":"config"}],
         "udp":null}
        """;

    [TestMethod]
    public void DetectsReloadErrorsAndPreservesActualEndpoints()
    {
        var before = FrpLocalStatusClient.Parse(Healthy);
        var preserve = before.Values.Where(p => p.Name != "itmc_https");
        Assert.IsTrue(FrpLocalStatusClient.Matches(before, preserve, "itmc_https"));
        var error = Healthy.Replace("\"plugin\":\"https2http\"", "\"plugin\":\"https2http\",\"err\":\"reload plugin https2http failed\"")
            .Replace("\"err\":\"\",\"plugin\":\"https2http\",", "\"plugin\":\"https2http\",");
        Assert.IsFalse(FrpLocalStatusClient.Matches(FrpLocalStatusClient.Parse(error), preserve, "itmc_https"));
        var changed = Healthy.Replace("127.0.0.1:1433\",\"source", "127.0.0.1:1444\",\"source");
        Assert.IsFalse(FrpLocalStatusClient.Matches(FrpLocalStatusClient.Parse(changed), preserve, "itmc_https"));
        var stopped = Healthy.Replace("\"status\":\"running\"", "\"status\":\"start error\"");
        Assert.IsFalse(FrpLocalStatusClient.Matches(FrpLocalStatusClient.Parse(stopped), preserve, "itmc_https"));
        var store = Healthy.Replace("\"plugin\":\"https2http\",\"source\":\"config\"", "\"plugin\":\"https2http\",\"source\":\"store\"");
        Assert.IsFalse(FrpLocalStatusClient.Matches(FrpLocalStatusClient.Parse(store), preserve, "itmc_https"));
    }

    [TestMethod]
    public void RejectsMalformedOrAmbiguousStatus()
    {
        Assert.ThrowsException<InvalidOperationException>(() => FrpLocalStatusClient.Parse("[]"));
        Assert.ThrowsException<InvalidOperationException>(() => FrpLocalStatusClient.Parse("{\"tcp\":[{\"name\":\"a\"}]}"));
        Assert.ThrowsException<InvalidOperationException>(() => FrpLocalStatusClient.Parse(
            "{\"tcp\":[{\"name\":\"a\",\"type\":\"tcp\",\"status\":\"running\",\"err\":\"\"},{\"name\":\"a\",\"type\":\"tcp\",\"status\":\"running\",\"err\":\"\"}]}"));
    }

    [TestMethod]
    public async Task UsesAuthenticatedLoopbackStatusOnly()
    {
        var config = Toml.ToModel("""
            webServer.addr = "127.0.0.1"
            webServer.port = 7400
            webServer.user = "admin"
            webServer.password = "unit-test"
            """);
        using var client = new FrpLocalStatusClient(config, new Handler());
        var result = await client.QueryAsync(CancellationToken.None);
        Assert.AreEqual(2, result.Count);
        Assert.IsTrue(result["itmc_https"].Healthy);
    }

    private sealed class Handler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.AreEqual("http://127.0.0.1:7400/api/status", request.RequestUri!.AbsoluteUri);
            Assert.AreEqual("Basic", request.Headers.Authorization!.Scheme);
            Assert.AreEqual(Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:unit-test")), request.Headers.Authorization.Parameter);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Healthy) });
        }
    }
}
