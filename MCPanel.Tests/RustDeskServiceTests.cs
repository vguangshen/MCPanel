using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MCPanel.Tests;

[TestClass]
public sealed class RustDeskServiceTests
{
    private const string ForkDownload = "https://github.com/vguangshen/rustdesk/releases/download/mcpanelrd-1.5.3-1/";

    [TestMethod]
    public void ParsesOnlyTheMcPanelRdWindowsX64Package()
    {
        var json = $$"""
            {"tag_name":"mcpanelrd-1.5.3-1","prerelease":false,"assets":[
              {"name":"MCPanelRD-1.5.3-aeec4b1-x86_64.zip.sha256","browser_download_url":"{{ForkDownload}}MCPanelRD-1.5.3-aeec4b1-x86_64.zip.sha256"},
              {"name":"MCPanelRD-1.5.3-aeec4b1-x86_64.zip","browser_download_url":"{{ForkDownload}}MCPanelRD-1.5.3-aeec4b1-x86_64.zip",
               "digest":"sha256:0123456789ABCDEF0123456789abcdef0123456789abcdef0123456789abcdef"}]}
            """;
        var release = RustDeskService.ParseRelease(json);

        Assert.AreEqual("1.5.3", release.Version);
        Assert.AreEqual("MCPanelRD-1.5.3-aeec4b1-x86_64.zip", release.FileName);
        Assert.AreEqual("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", release.Sha256);
        Assert.IsNull(release.Sha256Url);
    }

    [TestMethod]
    public void FallsBackToThePublishedSha256FileAndRequiresOne()
    {
        var withFile = $$"""
            {"prerelease":false,"assets":[
              {"name":"MCPanelRD-1.5.3-aeec4b1-x86_64.zip","browser_download_url":"{{ForkDownload}}MCPanelRD-1.5.3-aeec4b1-x86_64.zip"},
              {"name":"MCPanelRD-1.5.3-aeec4b1-x86_64.zip.sha256","browser_download_url":"{{ForkDownload}}MCPanelRD-1.5.3-aeec4b1-x86_64.zip.sha256"}]}
            """;
        var release = RustDeskService.ParseRelease(withFile);
        Assert.IsNull(release.Sha256);
        Assert.AreEqual(ForkDownload + "MCPanelRD-1.5.3-aeec4b1-x86_64.zip.sha256", release.Sha256Url);

        var withoutHash = $$"""
            {"prerelease":false,"assets":[
              {"name":"MCPanelRD-1.5.3-aeec4b1-x86_64.zip","browser_download_url":"{{ForkDownload}}MCPanelRD-1.5.3-aeec4b1-x86_64.zip"}]}
            """;
        Assert.ThrowsException<InvalidDataException>(() => RustDeskService.ParseRelease(withoutHash));

        Assert.AreEqual("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
            RustDeskService.ParseSha256File("0123456789ABCDEF0123456789abcdef0123456789abcdef0123456789abcdef *MCPanelRD.zip\r\n"));
        Assert.IsNull(RustDeskService.ParseSha256File("<html>not found</html>"));
    }

    [TestMethod]
    public void RejectsPrereleaseForeignHostsAndTheOfficialInstaller()
    {
        Assert.ThrowsException<InvalidDataException>(() => RustDeskService.ParseRelease(
            """{"prerelease":true,"assets":[]}"""));
        Assert.ThrowsException<InvalidDataException>(() => RustDeskService.ParseRelease(
            """{"prerelease":false,"assets":[{"name":"MCPanelRD-1.5.3-aeec4b1-x86_64.zip","browser_download_url":"https://evil.example/MCPanelRD.zip","digest":"sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"}]}"""));
        Assert.ThrowsException<InvalidDataException>(() => RustDeskService.ParseRelease(
            """{"prerelease":false,"assets":[{"name":"rustdesk-1.5.3-x86_64.exe","browser_download_url":"https://github.com/rustdesk/rustdesk/releases/download/1.5.3/rustdesk-1.5.3-x86_64.exe"}]}"""));
    }

    [TestMethod]
    public void ReadsLiveStatusFromTheStatusCommand()
    {
        var status = RustDeskService.ParseStatus(
            "log noise\r\n{\"server_running\":true,\"app_name\":\"MCPanelRD\",\"id\":\"123456789\",\"online\":true,\"online_state\":1,\"key_confirmed\":true,\"permanent_password_set\":true,\"controlled_sessions\":2}\r\n");
        Assert.IsNotNull(status);
        Assert.IsTrue(status!.ServerRunning);
        Assert.AreEqual("123456789", status.Id);
        Assert.AreEqual(true, status.Online);
        Assert.AreEqual(2, status.SessionCount);

        var offline = RustDeskService.ParseStatus("{\"server_running\":false,\"error\":\"pipe not found\"}");
        Assert.IsNotNull(offline);
        Assert.IsFalse(offline!.ServerRunning);
        Assert.IsNull(offline.Online);
        Assert.IsNull(offline.SessionCount);

        Assert.IsNull(RustDeskService.ParseStatus(""));
        Assert.IsNull(RustDeskService.ParseStatus("{not json"));
        Assert.AreEqual(string.Empty, RustDeskService.ParseStatus("{\"server_running\":true,\"id\":\"x'; rm\"}")!.Id);
    }

    [TestMethod]
    public void InstallReChecksTheHashFromAnAdminOnlyStagingCopy()
    {
        var commands = RustDeskService.BuildInstallCommands(@"C:\Users\a\Down'loads\MCPanelRD.zip",
            "0123456789ABCDEF0123456789abcdef0123456789abcdef0123456789abcdef");

        StringAssert.Contains(commands, @"$package = 'C:\Users\a\Down''loads\MCPanelRD.zip'");
        StringAssert.Contains(commands, "$expectedHash = '0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef'");
        StringAssert.Contains(commands, "Join-Path $programFiles 'MCPanelRD.setup'");
        var verify = commands.IndexOf("Get-FileHash -LiteralPath $stagedZip -Algorithm SHA256", StringComparison.Ordinal);
        var extract = commands.IndexOf("Expand-Archive -LiteralPath $stagedZip", StringComparison.Ordinal);
        Assert.IsTrue(verify >= 0 && extract > verify, "The staged copy must be verified before it is unpacked.");
        StringAssert.Contains(commands, "'--silent-install'");
        StringAssert.Contains(RustDeskService.BuildInstallCommands("C:\\p.zip", "not-a-hash"), "$expectedHash = ''");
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

        StringAssert.Contains(commands, "Set-RustDeskOption 'custom-rendezvous-server' 'rd.example.com'");
        StringAssert.Contains(commands, "Set-RustDeskOption 'relay-server' ''");
        StringAssert.Contains(commands, "Set-RustDeskOption 'key' 'AbC='");
        Assert.IsFalse(commands.Contains("--password"));
        var wait = commands.IndexOf("if (-not (Wait-RustDeskReady ", StringComparison.Ordinal);
        var apply = commands.IndexOf("Set-RustDeskOption '", StringComparison.Ordinal);
        Assert.IsTrue(wait >= 0 && apply > wait,
            "Options sent before the IPC server listens land in the admin's own profile.");

        var script = RustDeskService.BuildElevatedScript(commands, @"C:\r.json", @"C:\l.txt", readId: false);
        StringAssert.Contains(script, "$argument = if ($value) { $value } else { '\"\"' }");
        StringAssert.Contains(script, "if ($value -and $actual -cne $value) { throw");
    }

    [TestMethod]
    public void PasswordChangeIsConfirmedByTheService()
    {
        var commands = RustDeskService.BuildPasswordCommand("Abc12345");

        StringAssert.Contains(commands, "Invoke-RustDeskOutput @('--password', 'Abc12345')");
        StringAssert.Contains(commands, "-notmatch 'Done!'");
        StringAssert.Contains(commands, "permanent_password_set -ne $true");
    }

    [TestMethod]
    public void InstallWaitsForTheInstallerAndChecksTheInstalledExe()
    {
        var commands = RustDeskService.BuildInstallCommands(@"C:\p.zip", null);

        var waited = commands.IndexOf("$setup.WaitForExit(600000)", StringComparison.Ordinal);
        Assert.IsTrue(waited > 0 && waited < commands.IndexOf("$script:exe = Find-RustDesk", StringComparison.Ordinal),
            "On a reinstall the old exe and service satisfy any polling, so only the installer's exit marks the end.");
        StringAssert.Contains(commands, "Get-FileHash -LiteralPath $script:exe");
        Assert.IsTrue(commands.LastIndexOf("Remove-Item -LiteralPath $staging", StringComparison.Ordinal) > waited);
    }

    [TestMethod]
    public void PowerShellLiteralsEscapeTypographicQuotes()
    {
        Assert.AreEqual("a''b\u2019\u2019c\u2018\u2018", PathUtil.EscapePowerShellLiteral("a'b\u2019c\u2018"));
    }

    [TestMethod]
    public void GeneratedPasswordsSatisfyThePolicyAndDiffer()
    {
        var first = RustDeskService.GeneratePassword();
        var second = RustDeskService.GeneratePassword();
        RustDeskService.ValidatePassword(first);
        Assert.IsTrue(Regex.IsMatch(first, "^[0-9]{6}$"), first);
        RustDeskService.ValidatePassword("482913");
        Assert.AreEqual("482 913", RustDeskPage.FormatPassword("482913"));
        Assert.AreEqual("Custom-pass", RustDeskPage.FormatPassword("Custom-pass"));
        Assert.IsTrue(Enumerable.Range(0, 20).Select(_ => RustDeskService.GeneratePassword()).Concat(new[] { second }).Distinct().Count() > 1);
        Assert.ThrowsException<ArgumentException>(() => RustDeskService.ValidatePassword("12345"));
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

    [TestMethod]
    public void ElevatedScriptPipesMcPanelRdOutputDirectly()
    {
        // MCPanelRD.exe is a GUI-subsystem program: PowerShell only waits for it and
        // captures stdout when the call is piped directly. "((& exe) | Out-String)"
        // returned "" every time, so the installer reported "90 秒内没有响应".
        var script = RustDeskService.BuildElevatedScript(string.Empty, @"C:\r.json", @"C:\r.log", readId: false);

        StringAssert.Contains(script, "(& $script:exe @arguments 2>$null | Out-String).Trim()");
        Assert.IsFalse(Regex.IsMatch(script, @"\(\(&\s*\$script:exe[^)]*\)\s*\|"),
            "MCPanelRD 的输出不能先放进括号再管道，否则 PowerShell 不等待 GUI 程序，读到空字符串。");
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
