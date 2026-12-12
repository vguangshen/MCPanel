using System;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Media;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MCPanel.Tests;

[TestClass]
public sealed class RustDeskRemoteLinkTests
{
    [TestMethod]
    public void LinkKeysAreLongRandomAndUrlSafe()
    {
        var keys = Enumerable.Range(0, 20).Select(_ => RustDeskService.GenerateLinkKey()).ToList();
        Assert.AreEqual(keys.Count, keys.Distinct().Count());
        foreach (var key in keys)
            Assert.IsTrue(Regex.IsMatch(key, "^[A-Za-z0-9_-]{32}$"), key);
    }

    [TestMethod]
    public void LinkUrlKeepsTheKeyInTheFragment()
    {
        var url = RustDeskService.BuildLinkUrl("https://remote.example.com/", "123456789", "AbCdEfGhIjKlMnOpQrStUvWxYz012345");
        Assert.AreEqual("https://remote.example.com/?id=123456789#k=AbCdEfGhIjKlMnOpQrStUvWxYz012345", url);
        // The browser sends neither the fragment nor the key to the web server.
        Assert.IsFalse(new Uri(url).PathAndQuery.Contains("AbCd"));
    }

    [TestMethod]
    public void LinkCommandWritesKeyAndExpiryAndRequiresALinkAwareBuild()
    {
        var expires = new DateTime(2026, 12, 12, 10, 0, 0, DateTimeKind.Utc);
        var set = RustDeskService.BuildLinkCommand("AbCdEfGhIjKlMnOpQrStUvWxYz012345", expires);
        StringAssert.Contains(set, "Set-RustDeskOption 'mcpanel-link' 'AbCdEfGhIjKlMnOpQrStUvWxYz012345:1797069600'");
        StringAssert.Contains(set, "$status.remote_link -ne $true");

        var clear = RustDeskService.BuildLinkCommand(string.Empty, null);
        StringAssert.Contains(clear, "Set-RustDeskOption 'mcpanel-link' ''");
        Assert.IsFalse(clear.Contains("remote_link -ne"), "Ending a link must work on any build.");
    }

    [TestMethod]
    public void InstallLinkStepIsSkippedOnBuildsWithoutLinkSupport()
    {
        var expires = new DateTime(2026, 12, 12, 10, 0, 0, DateTimeKind.Utc);
        var step = RustDeskService.BuildLinkCommand("AbCdEfGhIjKlMnOpQrStUvWxYz012345", expires, required: false);
        Assert.IsFalse(step.Contains("throw"), "An old MCPanelRD must not fail the install.");
        StringAssert.Contains(step, "if ($status -and $status.remote_link -eq $true)");
        StringAssert.Contains(step, "$result.link = $true");
        var script = RustDeskService.BuildElevatedScript(step, @"C:\r.json", @"C:\l.txt", readId: true);
        StringAssert.Contains(script, "link = $false");
    }

    [TestMethod]
    public void InstallKeepsTheCurrentLinkAndStartsAWeekLongOneOtherwise()
    {
        var now = new DateTime(2026, 12, 12, 1, 0, 0, DateTimeKind.Utc);
        var fresh = RustDeskService.PlanInstallLink(new RustDeskSettingsFile(), now);
        Assert.AreEqual(32, fresh.Key.Length);
        Assert.AreEqual(168, fresh.ValidityHours);
        Assert.AreEqual(now.AddDays(7), fresh.ExpiresAtUtc);

        const string key = "AbCdEfGhIjKlMnOpQrStUvWxYz012345";
        var live = new RustDeskSettingsFile { ProtectedLinkKey = LocalSecretProtector.Protect(key), LinkExpiresAtUtc = now.AddHours(5), LinkValidityHours = 24 };
        var kept = RustDeskService.PlanInstallLink(live, now);
        Assert.AreEqual(key, kept.Key, "A reinstall must not change a QR code already handed out.");
        Assert.AreEqual(now.AddHours(5), kept.ExpiresAtUtc);

        live.LinkExpiresAtUtc = now.AddHours(-1);
        var renewed = RustDeskService.PlanInstallLink(live, now);
        Assert.AreEqual(key, renewed.Key);
        Assert.AreEqual(now.AddHours(24), renewed.ExpiresAtUtc, "An expired link comes back with its own validity.");
    }

    [TestMethod]
    public void ValidityChoicesFallBackToSevenDays()
    {
        CollectionAssert.AreEqual(new[] { 1, 24, 168, 720 }, RustDeskService.LinkValidityChoices.ToArray());
        Assert.AreEqual(168, RustDeskService.NormalizeLinkValidity(0));
        Assert.AreEqual(168, RustDeskService.NormalizeLinkValidity(8));
        Assert.AreEqual(720, RustDeskService.NormalizeLinkValidity(720));
        Assert.AreEqual("1 小时", RustDeskPage.FormatValidity(1));
        Assert.AreEqual("30 天", RustDeskPage.FormatValidity(720));
    }

    [TestMethod]
    public void ClipboardCopyRetriesWhileAnotherProgramHoldsIt()
    {
        var calls = 0;
        RustDeskPage.CopyWithRetry(() => { if (++calls < 3) throw new System.Runtime.InteropServices.COMException("busy", unchecked((int)0x800401D0)); }, delayMilliseconds: 1);
        Assert.AreEqual(3, calls);
        Assert.ThrowsException<System.Runtime.InteropServices.COMException>(() =>
            RustDeskPage.CopyWithRetry(() => throw new System.Runtime.InteropServices.COMException("busy"), attempts: 2, delayMilliseconds: 1));
    }

    [TestMethod]
    public void ExpiryTextShowsTheEndAndWhatIsLeft()
    {
        var now = new DateTime(2026, 12, 12, 1, 0, 0, DateTimeKind.Utc);
        StringAssert.Contains(RustDeskPage.FormatLinkExpiry(now.AddHours(3).AddMinutes(20), now), "剩余 3 小时 20 分");
        StringAssert.Contains(RustDeskPage.FormatLinkExpiry(now.AddDays(2).AddHours(1), now), "剩余 2 天 1 小时");
        StringAssert.Contains(RustDeskPage.FormatLinkExpiry(now.AddSeconds(30), now), "剩余 1 分钟");
        StringAssert.Contains(RustDeskPage.FormatLinkExpiry(now.AddHours(3), now), "到期");
        StringAssert.StartsWith(RustDeskPage.FormatLinkExpiry(now, now), "已于 ");
        StringAssert.EndsWith(RustDeskPage.FormatLinkExpiry(now.AddMinutes(-5), now), " 过期");
    }

    [TestMethod]
    public void QrCodeIsAFrozenSquareImage()
    {
        var image = QrCodeRenderer.Create("https://remote.example.com/?id=123456789#k=AbCdEfGhIjKlMnOpQrStUvWxYz012345");
        Assert.IsTrue(image.IsFrozen);
        Assert.IsInstanceOfType(image, typeof(DrawingImage));
        Assert.AreEqual(image.Width, image.Height, 0.001);
        Assert.IsTrue(image.Width >= 29, "Version 3 or larger QR code with quiet zone.");
    }
}
