using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MCPanel.Tests;

public sealed partial class ReliabilityTests
{
    private const long Gb = 1L << 30;

    [TestMethod]
    public void DriveRowsShowCompactSizesFreeSpaceAndUsageLevel()
    {
        // 1,025 GB used to be shown as "1,025 GB" and was cut off; large disks use TB.
        var large = new DriveItem(@"D:\", 155 * Gb, 1025 * Gb);
        Assert.AreEqual("D:", large.Label);
        Assert.AreEqual("155 GB / 1 TB", large.SizeText);
        Assert.AreEqual("870 GB", large.FreeText);
        Assert.AreEqual("Normal", large.UsageLevel);

        var small = new DriveItem(@"C:\", (long)(50.5 * Gb), 64 * Gb);
        Assert.AreEqual("50.5 GB / 64 GB", small.SizeText);
        Assert.AreEqual("13.5 GB", small.FreeText);

        Assert.AreEqual("High", new DriveItem(@"E:\", 85 * Gb, 100 * Gb).UsageLevel);
        Assert.AreEqual("Critical", new DriveItem(@"F:\", 95 * Gb, 100 * Gb).UsageLevel);
        Assert.AreEqual("0 GB / 2 TB", new DriveItem(@"G:\", 0, 2048 * Gb).SizeText);

        // A drive that changes size updates every text and the level.
        var growing = new DriveItem(@"H:\", 10 * Gb, 100 * Gb);
        growing.UpdateTarget(96 * Gb, 100 * Gb);
        Assert.AreEqual("Critical", growing.UsageLevel);
        Assert.AreEqual("4 GB", growing.FreeText);
        Assert.AreEqual("96 GB / 100 GB", growing.SizeText);

        // Empty or unreadable drives never show negative free space.
        var empty = new DriveItem(@"I:\", 5 * Gb, 0);
        Assert.AreEqual("0 GB", empty.FreeText);
        Assert.AreEqual(0d, empty.PercentUsed);
    }
}
