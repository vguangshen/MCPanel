using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MCPanel.Tests;

[TestClass]
public sealed class WebsiteAcmeTests
{
    [TestMethod]
    public async Task CloudflareOnlyCreatesAndDeletesItsExactTxtRecord()
    {
        var requests = new List<(string Method, string Path, string Body)>();
        const string zone = "0123456789abcdef0123456789abcdef";
        const string record = "abcdef0123456789abcdef0123456789";
        using var handler = new StubHandler(async request =>
        {
            Assert.AreEqual("api.cloudflare.com", request.RequestUri!.Host);
            Assert.AreEqual("Bearer", request.Headers.Authorization!.Scheme);
            Assert.AreEqual("test-token", request.Headers.Authorization.Parameter);
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync();
            requests.Add((request.Method.Method, request.RequestUri.PathAndQuery, body));
            var result = request.Method == HttpMethod.Get ? "[{\"id\":\"" + zone + "\",\"name\":\"example.com\"}]"
                : "{\"id\":\"" + record + "\"}";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"success\":true,\"result\":" + result + "}", Encoding.UTF8, "application/json")
            };
        });
        using var http = new HttpClient(handler);
        using var client = new CloudflareDnsChallengeClient("test-token", http);
        var id = await client.FindZoneIdAsync("example.com", "itmc.example.com", CancellationToken.None);
        var lease = await client.CreateAsync(id, "itmc.example.com", "test_txt", CancellationToken.None);
        await client.DeleteAsync(lease, CancellationToken.None);
        Assert.AreEqual(3, requests.Count);
        Assert.AreEqual("POST", requests[1].Method);
        StringAssert.Contains(requests[1].Body, "\"type\":\"TXT\"");
        StringAssert.Contains(requests[1].Body, "_acme-challenge.itmc.example.com");
        Assert.AreEqual("DELETE", requests[2].Method);
        Assert.IsTrue(requests[2].Path.EndsWith("/" + record, StringComparison.Ordinal));
        Assert.IsFalse(requests[0].Path.Contains("test-token"));
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() =>
            client.FindZoneIdAsync("example.com", "unrelated.test", CancellationToken.None));
    }

    [TestMethod]
    public void RenewalWindowScalesWithCertificateLifetime()
    {
        var now = new DateTime(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc);
        var cert = new WebsiteCertificateInfo(new[] { "itmc.example.com" }, now, now.AddDays(90), "test", "test", "", "");
        Assert.IsFalse(WebsiteAcmeIssuance.IsDue(cert, now.AddDays(59)));
        Assert.IsTrue(WebsiteAcmeIssuance.IsDue(cert, now.AddDays(60)));
        var shortLife = cert with { NotAfterUtc = now.AddDays(6) };
        Assert.IsFalse(WebsiteAcmeIssuance.IsDue(shortLife, now.AddDays(3)));
        Assert.IsTrue(WebsiteAcmeIssuance.IsDue(shortLife, now.AddDays(4)));
        var profile = new WebsiteAcmeProfile("itmc.example.com", "example.com", "admin@example.com", "", true, false,
            LastAttemptUtc: now);
        Assert.IsFalse(WebsiteAcmeIssuance.RetryAllowed(profile, now.AddHours(5)));
        Assert.IsTrue(WebsiteAcmeIssuance.RetryAllowed(profile, now.AddHours(6)));
    }

    [TestMethod]
    public async Task CrossProcessFileLockSerializesAndReleasesHandles()
    {
        var directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mcpanel-lock-" + Guid.NewGuid().ToString("N"));
        var path = System.IO.Path.Combine(directory, "test.lock");
        try
        {
            using (var first = await CrossProcessFileLock.AcquireAsync(path))
            {
                using var cancel = new CancellationTokenSource(100);
                try
                {
                    using var unexpected = await CrossProcessFileLock.AcquireAsync(path, cancel.Token);
                    Assert.Fail("A second writer acquired the same configuration lock.");
                }
                catch (OperationCanceledException) { }
            }
            using var next = await CrossProcessFileLock.AcquireAsync(path);
            Assert.IsTrue(next.CanWrite);
        }
        finally { System.IO.Directory.Delete(directory, true); }
    }

    [TestMethod]
    public void MachineProtectedTokenRoundTripsWithoutPlaintext()
    {
        const string sample = "test-only-cloudflare-token";
        var encrypted = WebsiteAcmeProfileStore.Protect(sample);
        Assert.AreNotEqual(sample, encrypted);
        Assert.AreEqual(sample, WebsiteAcmeProfileStore.Unprotect(encrypted));
    }

    [TestMethod]
    public void RenewalDoesNotOverwriteAConcurrentManualCertificateChange()
    {
        var now = new DateTime(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc);
        var original = new WebsiteCertificateInfo(new[] { "itmc.example.com" },
            now.AddDays(-80), now.AddDays(10), "original", "test", "", "");
        var issued = original with { Thumbprint = "issued", NotAfterUtc = now.AddDays(90) };
        var manual = original with { Thumbprint = "manual", NotAfterUtc = now.AddDays(60) };
        Assert.IsFalse(WebsiteCertificateRenewal.ShouldRetainActive(original, original, issued, now));
        Assert.IsTrue(WebsiteCertificateRenewal.ShouldRetainActive(original, manual, issued, now));
        Assert.IsTrue(WebsiteCertificateRenewal.ShouldRetainActive(original, original with
            { NotAfterUtc = now.AddDays(120) }, issued, now));
        Assert.IsTrue(WebsiteCertificateRenewal.ShouldRetainActive(original, issued, issued, now));
        Assert.IsFalse(WebsiteCertificateRenewal.ShouldRetainActive(original, manual with
            { NotAfterUtc = now.AddDays(-1) }, issued, now));
    }

    [TestMethod]
    public void RenewalNeverReplacesABoundCertificateOutsideItsRenewalWindow()
    {
        var now = new DateTime(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc);
        var acme = new WebsiteCertificateInfo(new[] { "itmc.example.com" },
            now.AddDays(-1), now.AddDays(89), "acme", "test", "", "");
        // Operator binds a valid certificate that expires sooner than the ACME one.
        var manual = acme with { Thumbprint = "manual", NotBeforeUtc = now.AddDays(-100), NotAfterUtc = now.AddDays(80) };
        Assert.AreSame(manual, WebsiteCertificateRenewal.SelectCurrent(manual, acme, now));
        Assert.IsTrue(WebsiteCertificateRenewal.ShouldRetainActive(manual, manual, acme, now));

        // A due bound certificate with a newer, undeployed ACME certificate:
        // redeploy the existing one instead of ordering another certificate.
        var due = manual with { NotAfterUtc = now.AddDays(5) };
        Assert.AreSame(acme, WebsiteCertificateRenewal.SelectCurrent(due, acme, now));
        Assert.IsFalse(WebsiteCertificateRenewal.ShouldRetainActive(due, due, acme, now));

        // Expired or missing binding falls back to the profile certificate.
        Assert.AreSame(acme, WebsiteCertificateRenewal.SelectCurrent(due with { NotAfterUtc = now.AddDays(-1) }, acme, now));
        Assert.AreSame(acme, WebsiteCertificateRenewal.SelectCurrent(null, acme, now));
        Assert.AreSame(manual, WebsiteCertificateRenewal.SelectCurrent(manual, null, now));
    }

    [TestMethod]
    public void FailedDeploymentsBackOffButRetryHourlyNearExpiry()
    {
        var now = new DateTime(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc);
        var profile = new WebsiteAcmeProfile("itmc.example.com", "example.com", "ops@example.com", "", true, false);
        var bound = new WebsiteCertificateInfo(new[] { "itmc.example.com" }, now.AddDays(-80), now.AddDays(10), "b", "t", "", "");
        Assert.IsTrue(WebsiteCertificateRenewal.DeployRetryAllowed(profile, bound, now));
        var failedThrice = profile with { DeployFailures = 3, LastDeployAttemptUtc = now.AddHours(-3) };
        Assert.IsFalse(WebsiteCertificateRenewal.DeployRetryAllowed(failedThrice, bound, now));
        Assert.IsTrue(WebsiteCertificateRenewal.DeployRetryAllowed(failedThrice, bound, now.AddHours(1)));
        var many = profile with { DeployFailures = 16, LastDeployAttemptUtc = now.AddHours(-11) };
        Assert.IsFalse(WebsiteCertificateRenewal.DeployRetryAllowed(many, bound, now));
        Assert.IsTrue(WebsiteCertificateRenewal.DeployRetryAllowed(many, bound, now.AddHours(1)));
        var nearExpiry = bound with { NotAfterUtc = now.AddDays(2) };
        Assert.IsTrue(WebsiteCertificateRenewal.DeployRetryAllowed(many with { LastDeployAttemptUtc = now.AddHours(-1) }, nearExpiry, now));
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> _send;
        public StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) { _send = send; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => _send(request);
    }
}
