using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MCPanel.Tests;

public sealed partial class ReliabilityTests
{
    [DataTestMethod]
    [DataRow(42, false)]
    [DataRow(42, true)]
    [DataRow(0, true)]
    public void ProductCatalinaConsoleKeepsOutputUntilAcknowledged(int exitCode, bool delayed)
    {
        RunProductCatalinaProbe(exitCode, delayed, "probe", "Tomcat", "product");
    }

    [TestMethod]
    public void ProductCatalinaConsolePreservesLiteralArgumentsAndDirectories()
    {
        RunProductCatalinaProbe(42, false, "price 100% & !MC_TEST! (literal)",
            "Tomcat & !MC_TEST! %MC_TEST%", "product & echo UNEXPECTED_COMMAND & rem");
    }

    [TestMethod]
    public void ProductCatalinaConsoleStopClosesOnlyTheMatchingInstance()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            Process Start(string name)
            {
                var java = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /c exit /b 42")
                {
                    WorkingDirectory = root
                };
                var start = ProductCatalinaConsole.CreateStartInfo(java, Path.Combine(root, name), name);
                start.CreateNoWindow = true;
                start.RedirectStandardInput = start.RedirectStandardOutput = start.RedirectStandardError = true;
                return Process.Start(start) ?? throw new InvalidOperationException("Cannot start test console.");
            }

            using var first = Start("site");
            try
            {
                using var second = Start("site copy");
                try
                {
                    foreach (var console in new[] { first, second })
                    {
                        var prompt = ReadCatalinaPromptAsync(console.StandardOutput);
                        Assert.IsTrue(prompt.Wait(10000));
                        StringAssert.Contains(prompt.Result, "Press any key");
                    }

                    ProductCatalinaConsole.CloseForInstance(Path.Combine(root, "site"));
                    Assert.IsTrue(first.WaitForExit(3000), "Managed console was not closed.");
                    Assert.IsFalse(second.HasExited, "Unrelated diagnostic console was closed.");
                    second.StandardInput.WriteLine("x");
                    Assert.IsTrue(second.WaitForExit(3000));
                    Assert.AreEqual(42, second.ExitCode);
                }
                finally
                {
                    if (!second.HasExited) second.Kill();
                }
            }
            finally
            {
                if (!first.HasExited) first.Kill();
            }
        }
        finally { DeleteTemporaryTree(root); }
    }

    private static void RunProductCatalinaProbe(int exitCode, bool delayed, string argument, string folder, string productId)
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var bin = Directory.CreateDirectory(Path.Combine(root, folder, "bin")).FullName;
            var instance = Directory.CreateDirectory(Path.Combine(root, folder, "instance")).FullName;
            // The child simulates java.exe without binding a port, installing a JRE or touching a real site.
            // Keep %1 quoted so the probe itself does not interpret metacharacters as commands.
            File.WriteAllText(Path.Combine(bin, "probe.cmd"),
                "@echo off\r\n" +
                "cd\r\n" +
                "echo PROBE_ARG=%1\r\n" +
                (delayed ? "for /l %%i in (1,1,25000) do rem wait\r\n" : "") +
                "echo PROBE_ERROR 1>&2\r\n" +
                $"exit /b {exitCode}\r\n", Encoding.ASCII);
            var java = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                $"/d /v:off /c probe.cmd \"{argument}\"") { WorkingDirectory = bin };
            var start = ProductCatalinaConsole.CreateStartInfo(java, instance, productId);
            Assert.IsTrue(string.Equals("cmd.exe", Path.GetFileName(start.FileName), StringComparison.OrdinalIgnoreCase));
            start.UseShellExecute = false;
            start.CreateNoWindow = true;
            start.RedirectStandardInput = true;
            start.RedirectStandardOutput = true;
            start.RedirectStandardError = true;
            start.EnvironmentVariables["MC_TEST"] = "EXPANDED";

            using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start test console.");
            try
            {
                var errors = process.StandardError.ReadToEndAsync();
                var prompt = ReadCatalinaPromptAsync(process.StandardOutput);
                Assert.IsTrue(prompt.Wait(15000), "Timed out waiting for the Catalina exit prompt.");
                var output = prompt.Result;
                StringAssert.Contains(output, "Press any key", output);
                StringAssert.Contains(output, $"exited with code {exitCode}.", output);
                StringAssert.Contains(output, $"PROBE_ARG=\"{argument}\"", output);
                StringAssert.Contains(output, Path.Combine(folder, "bin"), output);
                Assert.IsFalse(output.Split('\n').Any(line => line.Trim() == "UNEXPECTED_COMMAND"), output);
                Assert.IsFalse(process.WaitForExit(200), "The diagnostic console closed before acknowledgement.");

                process.StandardInput.WriteLine("x");
                process.StandardInput.Flush();
                Assert.IsTrue(process.WaitForExit(5000), "The diagnostic console did not close after acknowledgement.");
                Assert.IsTrue(errors.Wait(3000), "The child still holds the stderr pipe.");
                StringAssert.Contains(output + errors.Result, "PROBE_ERROR");
                Assert.AreEqual(exitCode, process.ExitCode, output);
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill();
                    process.WaitForExit(5000);
                }
            }
        }
        finally { DeleteTemporaryTree(root); }
    }

    private static async Task<string> ReadCatalinaPromptAsync(StreamReader reader)
    {
        var output = new StringBuilder();
        while (await reader.ReadLineAsync().ConfigureAwait(false) is string line)
        {
            output.AppendLine(line);
            if (line.Contains("Press any key")) break;
        }
        return output.ToString();
    }
}
