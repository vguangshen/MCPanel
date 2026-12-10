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
}
