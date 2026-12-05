using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MCPanel.Tests;

[TestClass]
public sealed class RustDeskServiceTests
{
    [TestMethod]
    public void ParsesOnlyTheOfficialWindowsX64Installer()
    {
        const string json = """
            {"tag_name":"1.5.0","prerelease":false,"assets":[
              {"name":"rustdesk-1.5.0-x86_64.msi","browser_download_url":"https://github.com/rustdesk/rustdesk/releases/download/1.5.0/rustdesk-1.5.0-x86_64.msi"},
              {"name":"rustdesk-1.5.0-x86_64.exe","browser_download_url":"https://github.com/rustdesk/rustdesk/releases/download/1.5.0/rustdesk-1.5.0-x86_64.exe",
               "digest":"sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"}]}
            """;
        var release = RustDeskService.ParseRelease(json);

        Assert.AreEqual("1.5.0", release.Version);
        Assert.AreEqual("rustdesk-1.5.0-x86_64.exe", release.FileName);
        Assert.AreEqual("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", release.Sha256);
    }

    [TestMethod]
    public void RejectsPrereleaseAndForeignDownloadHosts()
    {
        Assert.ThrowsException<InvalidDataException>(() => RustDeskService.ParseRelease(
            """{"prerelease":true,"assets":[]}"""));
        Assert.ThrowsException<InvalidDataException>(() => RustDeskService.ParseRelease(
            """{"prerelease":false,"assets":[{"name":"rustdesk-1.5.0-x86_64.exe","browser_download_url":"https://evil.example/rustdesk.exe"}]}"""));
    }

    [TestMethod]
    public void ValidatesServerInputBeforeItReachesTheElevatedScript()
    {
        RustDeskService.ValidateServer(new RustDeskServerSettings("rd.example.com", "", "", "AbC+/123="));
        RustDeskService.ValidateServer(new RustDeskServerSettings("10.0.0.5:21116", "10.0.0.5:21117", "https://rd.example.com", ""));
        RustDeskService.ValidateServer(RustDeskServerSettings.Empty);

        foreach (var invalid in new[]
                 {
                     new RustDeskServerSettings("rd.example.com'; Remove-Item C:\\", "", "", ""),
                     new RustDeskServerSettings("rd example.com", "", "", ""),
                     new RustDeskServerSettings("rd.example.com", "", "ftp://x", ""),
                     new RustDeskServerSettings("rd.example.com", "", "", "key with space"),
                     new RustDeskServerSettings("", "relay.example.com", "", "")
                 })
        {
            Assert.ThrowsException<ArgumentException>(() => RustDeskService.ValidateServer(invalid), invalid.ToString());
        }
    }

    [TestMethod]
    public void EmptyOptionsAreClearedWithAnExplicitEmptyArgument()
    {
        var commands = RustDeskService.BuildApplyCommands(
            new RustDeskServerSettings("rd.example.com", "", "", "AbC="), password: null);

        StringAssert.Contains(commands, "@('--option', 'custom-rendezvous-server', 'rd.example.com')");
        StringAssert.Contains(commands, "@('--option', 'relay-server', '\"\"')");
        StringAssert.Contains(commands, "@('--option', 'key', 'AbC=')");
        Assert.IsFalse(commands.Contains("--password"));
    }

    [TestMethod]
    public void GeneratedPasswordsSatisfyThePolicyAndDiffer()
    {
        var first = RustDeskService.GeneratePassword();
        var second = RustDeskService.GeneratePassword();
        RustDeskService.ValidatePassword(first);
        Assert.AreEqual(12, first.Length);
        Assert.AreNotEqual(first, second);
        Assert.ThrowsException<ArgumentException>(() => RustDeskService.ValidatePassword("short"));
        Assert.ThrowsException<ArgumentException>(() => RustDeskService.ValidatePassword("has space 123"));
    }

    [TestMethod]
    public void ElevatedScriptAlwaysWritesAResultAndNeverLogsTheBody()
    {
        var script = RustDeskService.BuildElevatedScript("Write-Log 'x'", @"C:\r'esult.json", @"C:\log.txt", readId: true);

        StringAssert.Contains(script, @"$resultPath = 'C:\r''esult.json'");
        StringAssert.Contains(script, "if ($true -and $script:exe)");
        Assert.IsFalse(script.Contains("Start-Transcript"), "A transcript would record the permanent password.");
        Assert.IsTrue(Regex.IsMatch(script, @"WriteAllText\(\$resultPath"));
    }

    [TestMethod]
    public void FormatsNumericIdsInGroupsOfThree()
    {
        Assert.AreEqual("123 456 789", RustDeskPage.FormatId("123456789"));
        Assert.AreEqual("1 234 567 890", RustDeskPage.FormatId("1234567890"));
        Assert.AreEqual("custom-id", RustDeskPage.FormatId("custom-id"));
    }

    [TestMethod]
    public void RustDeskSettingsArePreservedAcrossUpdates()
    {
        var layout = File.ReadAllText(Path.Combine(RepositoryRoot(), "deployment-layout.json"));
        foreach (var key in new[] { "RustDesk.IdServer", "RustDesk.RelayServer", "RustDesk.ApiServer", "RustDesk.Key", "RustDesk.PackageUrl" })
        {
            StringAssert.Contains(layout, "\"" + key + "\"");
        }
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "MCPanel.csproj")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new DirectoryNotFoundException("MCPanel.csproj not found.");
    }
}
