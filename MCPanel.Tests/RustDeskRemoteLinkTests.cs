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
    public void ExpiryTextShowsTheEndAndWhatIsLeft()
    {
        var now = new DateTime(2026, 12, 12, 1, 0, 0, DateTimeKind.Utc);
        StringAssert.Contains(RustDeskPage.FormatLinkExpiry(now.AddHours(3).AddMinutes(20), now), "剩余 3 小时 20 分");
        StringAssert.Contains(RustDeskPage.FormatLinkExpiry(now.AddDays(2).AddHours(1), now), "剩余 2 天 1 小时");
        StringAssert.Contains(RustDeskPage.FormatLinkExpiry(now.AddSeconds(30), now), "剩余 1 分钟");
        Assert.AreEqual("已过期", RustDeskPage.FormatLinkExpiry(now, now));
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
