using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MCPanel.Tests;

public sealed partial class ReliabilityTests
{
    [TestMethod]
    public void InstalledWebsiteUrlOpeningDoesNotDependOnRuntimeStatus()
    {
        var source = ReadRepositoryFile("MainWindow.Products.cs");
        var start = source.IndexOf("internal void InstalledProductUrl_Click", StringComparison.Ordinal);
        var end = source.IndexOf("internal void InstalledProductManageToggle_Click", start, StringComparison.Ordinal);
        Assert.IsTrue(start >= 0 && end > start);
        var block = source.Substring(start, end - start);

        StringAssert.Contains(block, "!string.IsNullOrWhiteSpace(item.Url)");
        StringAssert.Contains(block, "ShellOpen.TryUrl(item.Url)");
        Assert.IsFalse(block.Contains("item.CanBrowse", StringComparison.Ordinal));
    }

    [TestMethod]
    public void QueueProductIconOpensTheDeployedSystem()
    {
        var source = ReadRepositoryFile("MainWindow.Products.cs");
        var start = source.IndexOf("internal void QueuedProductSite_Click", StringComparison.Ordinal);
        var end = source.IndexOf("internal void RemoveQueuedProduct_Click", start, StringComparison.Ordinal);
        Assert.IsTrue(start >= 0 && end > start);
        var block = source.Substring(start, end - start);
        StringAssert.Contains(block, "FindInstalledProductUrl(_model.InstalledProducts, item.ProductId)");
        StringAssert.Contains(block, "ShellOpen.TryUrl(url)");

        // The address is the one the website row shows, matched by product ID.
        var product = new InstalledProductItem(new ProductItem("QUEUE01", "测试", "", "", ProductSource.Local), @"C:\nowhere\QUEUE01");
        Assert.AreEqual(string.IsNullOrWhiteSpace(product.Url) ? null : product.Url,
            MainWindow.FindInstalledProductUrl(new[] { product }, "queue01"));
        Assert.IsNull(MainWindow.FindInstalledProductUrl(new[] { product }, "OTHER01"));
        Assert.IsNull(MainWindow.FindInstalledProductUrl(Array.Empty<InstalledProductItem>(), "QUEUE01"));
    }
}
