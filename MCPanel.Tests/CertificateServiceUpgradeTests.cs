using System;
using System.ServiceProcess;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MCPanel.Tests;

[TestClass]
public sealed class CertificateServiceUpgradeTests
{
    [TestMethod]
    public void OnlyMatchesExactCertificateServiceForSelectedInstallation()
    {
        const string root = @"C:\MCPanel";
        Assert.IsTrue(CertificateServiceUpgradeScope.MatchesServiceImage(
            @"C:\MCPanel\MCPanel.exe --certificate-service C:\MCPanel", root));
        Assert.IsTrue(CertificateServiceUpgradeScope.MatchesServiceImage(
            "\"C:\\Panel Space\\MCPanel.exe\" --certificate-service \"C:\\Panel Space\\\\\"",
            @"C:\Panel Space"));
        Assert.IsFalse(CertificateServiceUpgradeScope.MatchesServiceImage(
            @"C:\MCPanel\Other.exe --certificate-service C:\MCPanel", root));
        Assert.IsFalse(CertificateServiceUpgradeScope.MatchesServiceImage(
            @"C:\Other\MCPanel.exe --certificate-service C:\MCPanel", root));
        Assert.IsFalse(CertificateServiceUpgradeScope.MatchesServiceImage(
            @"C:\MCPanel\MCPanel.exe --frp-service C:\MCPanel", root));
        Assert.IsFalse(CertificateServiceUpgradeScope.MatchesServiceImage(
            @"C:\MCPanel\MCPanel.exe --certificate-service C:\MCPanel2", root));
    }

    [TestMethod]
    [TestCategory("CertificateServiceIntegration")]
    public void RealUpgradeScopeSuspendsAndResumesOnlyOwnedRunningService()
    {
        var root = Environment.GetEnvironmentVariable("MCPANEL_CERTIFICATE_SERVICE_TEST_ROOT");
        if (string.IsNullOrWhiteSpace(root))
        {
            Assert.Inconclusive("Run Verify-CertificateServiceLifecycle.ps1 on disposable Windows CI.");
            return;
        }
        Assert.AreEqual("true", Environment.GetEnvironmentVariable("GITHUB_ACTIONS"));
        using var service = new ServiceController(CertificateServiceUpgradeScope.ServiceName);
        Assert.AreEqual(ServiceControllerStatus.Running, service.Status);
        var scope = CertificateServiceUpgradeScope.Suspend(root);
        try
        {
            service.Refresh();
            Assert.AreEqual(ServiceControllerStatus.Stopped, service.Status);
            Assert.AreEqual("", scope.Resume());
            service.Refresh();
            Assert.AreEqual(ServiceControllerStatus.Running, service.Status);
            Assert.AreEqual("", scope.Resume());
        }
        finally { scope.Resume(); }
    }

}
