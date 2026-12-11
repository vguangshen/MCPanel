using System;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MCPanel.Tests;

public sealed partial class ReliabilityTests
{
    [TestMethod]
    public void ItemTemplatesNeverAnimateTransformsFromAnElementStyle()
    {
        // A DataTrigger in an element's own Style runs while the item template
        // is still being built (re-realized virtualized cards whose management
        // panel is already expanded). RenderTransform then still holds the
        // frozen Transform.Identity and WPF throws "无法对不可变对象实例上的
        // “(0).(1)”进行动画处理". Template triggers with TargetName run after
        // the element and its RotateTransform exist.
        var xaml = ReadRepositoryFile("Resources/MainWindowTemplates.xaml");
        var styleBlocks = Regex.Matches(xaml, @"<local:PanelIcon\.Style>.*?</local:PanelIcon\.Style>", RegexOptions.Singleline)
            .Cast<Match>().Select(m => m.Value);
        Assert.IsFalse(styleBlocks.Any(block => block.Contains("RenderTransform")),
            "Animate an item template's transform from DataTemplate.Triggers with Storyboard.TargetName.");
        StringAssert.Contains(xaml, "x:Name=\"ManageChevron\"");
        Assert.AreEqual(2, Regex.Matches(xaml, "Storyboard.TargetName=\"ManageChevron\"").Count);
    }

    [TestMethod]
    public void AccountApiErrorRepliesAreBestEffortAfterAFailedResponse()
    {
        // When the platform times out and drops the connection while a reply
        // is being written, the error reply used to throw again
        // (ProtocolViolationException / "提交响应后无法执行此操作") as an
        // unobserved task exception in the panel log.
        var code = ReadRepositoryFile("EmbeddedAccountApi/AccountApiHost.cs");
        var process = code.Substring(code.IndexOf("private void Process(HttpListenerContext http)", StringComparison.Ordinal));
        process = process.Substring(0, process.IndexOf("finally", StringComparison.Ordinal));
        var catches = process.Substring(process.IndexOf("catch (", StringComparison.Ordinal));
        Assert.IsFalse(catches.Contains("WriteJson(", StringComparison.Ordinal));
        Assert.AreEqual(4, Regex.Matches(catches, @"WriteError\(http\.Response,").Count);
        StringAssert.Contains(code, "catch (Exception) { try { response.Abort(); } catch { } }");
    }
}
