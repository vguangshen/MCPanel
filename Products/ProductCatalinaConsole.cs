using System.Diagnostics;
using System.IO;

namespace MCPanel;

/// <summary>Owns the diagnostic CMD for one website, separate from its Java process.</summary>
internal static class ProductCatalinaConsole
{
    private static string CommandInterpreter => Path.Combine(Environment.SystemDirectory, "cmd.exe");

    internal static ProcessStartInfo CreateStartInfo(ProcessStartInfo java, string instanceRoot, string productId)
    {
        // Keep all dynamic text out of cmd syntax. Delayed expansion happens after
        // metacharacter parsing; CALL would parse the expanded JVM options again.
        var start = new ProcessStartInfo
        {
            FileName = CommandInterpreter,
            Arguments = ConsoleArguments(instanceRoot),
            WorkingDirectory = java.WorkingDirectory,
            UseShellExecute = false,
            CreateNoWindow = false,
            WindowStyle = ProcessWindowStyle.Normal
        };
        if (java.FileName.Length + java.Arguments.Length + 3 > 8191)
            throw new InvalidOperationException("Catalina 命令行超过 CMD 的长度限制，请缩短 Tomcat 路径或 JVM 参数。");

        start.EnvironmentVariables["MCP_CATALINA_PRODUCT"] = PathUtil.SafeProductName(productId);
        start.EnvironmentVariables["MCP_CATALINA_JAVA"] = java.FileName;
        start.EnvironmentVariables["MCP_CATALINA_ARGS"] = java.Arguments;
        start.EnvironmentVariables.Remove("ERRORLEVEL");
        return start;
    }

    private static string ConsoleArguments(string instanceRoot)
    {
        var key = FileUtil.Sha256Hex(Path.GetFullPath(instanceRoot).TrimEnd('\\').ToUpperInvariant());
        return "/d /q /v:on /s /c \"" +
               $"set \"MCP_CATALINA_INSTANCE={key}\" & " +
               "title MCPanel Catalina - !MCP_CATALINA_PRODUCT! & " +
               "\"!MCP_CATALINA_JAVA!\" !MCP_CATALINA_ARGS! & " +
               "set \"mcExit=!errorlevel!\" & " +
               "echo. & echo Tomcat exited with code !mcExit!. Review the Catalina output above. & " +
               "echo Press any key to close this window. & pause >nul & exit /b !mcExit!\"";
    }

    // Only called after an explicit stop/restart, once the instance has stopped.
    // A shared server console or a different site's window must never be closed.
    internal static void CloseForInstance(string instanceRoot)
    {
        var expected = $"\"{CommandInterpreter}\" {ConsoleArguments(instanceRoot)}";
        foreach (var process in Process.GetProcessesByName("cmd"))
        {
            using (process)
            {
                try
                {
                    // Keep the original process handle open across the WMI query.
                    _ = process.Handle;
                    var command = TomcatConsoleWindowManager.TryReadCommandLine(process.Id);
                    if (string.Equals(command, expected, StringComparison.OrdinalIgnoreCase) && !process.HasExited)
                    {
                        process.Kill();
                        process.WaitForExit(1200);
                    }
                }
                catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
                {
                    // An inaccessible or already-closed console is not a stop failure.
                }
            }
        }
    }
}
