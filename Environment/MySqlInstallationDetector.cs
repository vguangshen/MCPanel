using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace MCPanel;

/// <summary>
/// A MySQL or MariaDB server found on this machine: a Windows service whose
/// image is a MySQL server program, or a running server process without a
/// service (phpStudy, XAMPP, 宝塔 and similar run it that way).
/// </summary>
internal sealed record MySqlInstanceInfo(
    string? ServiceName,
    string ServerExecutable,
    string InstallRoot,
    string? DefaultsFile,
    bool IsMariaDb,
    string? Version,
    int Port,
    RuntimeStatusKind Status,
    bool IsDisabled,
    bool IsManaged,
    bool ExecutableMissing)
{
    public string ProductName => IsMariaDb ? "MariaDB" : "MySQL";

    public string ProductWithVersion => string.IsNullOrWhiteSpace(Version) ? ProductName : $"{ProductName} {Version}";
}

/// <summary>
/// Finds MySQL / MariaDB servers that already exist on the server, including
/// ones MCGoPanel did not install, so the 环境 page can show them and the
/// installer can refuse to put a second database next to them. Detection
/// only reads the registry, the service table and process images: it never
/// starts a discovered program.
/// </summary>
internal static class MySqlInstallationDetector
{
    internal const int DefaultPort = 3306;
    private static readonly TimeSpan DiscoveryTtl = TimeSpan.FromSeconds(30);
    private static readonly string[] ServerImageNames =
        { "mysqld.exe", "mysqld-nt.exe", "mysqld-max-nt.exe", "mysqld-itmc.exe", "mariadbd.exe" };
    private static readonly string[] ServerProcessNames = { "mysqld", "mysqld-nt", "mysqld-max-nt", "mysqld-itmc", "mariadbd" };

    private static readonly object Gate = new();
    private static DateTime _discoveredAtUtc = DateTime.MinValue;
    private static IReadOnlyList<Candidate> _candidates = Array.Empty<Candidate>();

    private sealed record Candidate(
        string? ServiceName,
        string Executable,
        string? DefaultsFile,
        bool IsDisabled,
        bool IsManaged);

    /// <summary>
    /// All MySQL / MariaDB servers on this machine. The registry walk and the
    /// process scan are cached for 30 seconds; service status is read fresh
    /// on every call.
    /// </summary>
    public static IReadOnlyList<MySqlInstanceInfo> Detect(bool fresh = false)
    {
        IReadOnlyList<Candidate> candidates;
        lock (Gate)
        {
            if (fresh || DateTime.UtcNow - _discoveredAtUtc > DiscoveryTtl)
            {
                _candidates = Discover();
                _discoveredAtUtc = DateTime.UtcNow;
            }

            candidates = _candidates;
        }

        var statuses = ReadServiceStatuses(candidates);
        return candidates.Select(candidate => Describe(candidate, statuses)).ToArray();
    }

    /// <summary>Forget the cached discovery after an install, uninstall or service action.</summary>
    public static void Invalidate()
    {
        lock (Gate)
        {
            _discoveredAtUtc = DateTime.MinValue;
        }
    }

    /// <summary>Servers MCPanel did not install (or a foreign service holding the MySQL80 name).</summary>
    public static IReadOnlyList<MySqlInstanceInfo> DetectExternal(bool fresh = false) =>
        Detect(fresh).Where(instance => !instance.IsManaged).ToArray();

    /// <summary>The external instance to show on the card: running first, then a real service, then newest.</summary>
    internal static MySqlInstanceInfo? PickPreferredExternal(IReadOnlyList<MySqlInstanceInfo> instances) =>
        instances
            .Where(instance => !instance.IsManaged)
            .OrderBy(instance => instance.Status == RuntimeStatusKind.Running ? 0 : 1)
            .ThenBy(instance => instance.ExecutableMissing ? 1 : 0)
            .ThenBy(instance => instance.ServiceName is null ? 1 : 0)
            .ThenByDescending(instance => ParseVersion(instance.Version))
            .ThenBy(instance => instance.ServiceName, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();

    internal static bool IsMySqlServerImageName(string? fileName) =>
        !string.IsNullOrWhiteSpace(fileName) &&
        ServerImageNames.Contains(fileName!.Trim(), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Splits a service ImagePath into the server program and the
    /// --defaults-file option, e.g.
    /// "C:\Program Files\MySQL\MySQL Server 8.0\bin\mysqld.exe" --defaults-file="C:\ProgramData\MySQL\MySQL Server 8.0\my.ini" MySQL80
    /// </summary>
    internal static (string? Executable, string? DefaultsFile) ParseImagePath(string? imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath))
        {
            return (null, null);
        }

        var text = Environment.ExpandEnvironmentVariables(imagePath!).Trim();
        if (text.StartsWith(@"\??\", StringComparison.Ordinal))
        {
            text = text.Substring(4);
        }

        string? executable;
        string rest;
        if (text.StartsWith("\"", StringComparison.Ordinal))
        {
            var end = text.IndexOf('"', 1);
            if (end <= 1)
            {
                return (null, null);
            }

            executable = text.Substring(1, end - 1);
            rest = text.Substring(end + 1);
        }
        else
        {
            var exeIndex = text.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            if (exeIndex < 0)
            {
                return (null, null);
            }

            executable = text.Substring(0, exeIndex + 4).Trim();
            rest = text.Substring(exeIndex + 4);
        }

        var match = Regex.Match(
            rest,
            // Installers write either --defaults-file="C:\x y\my.ini" or the
            // whole option quoted: "--defaults-file=C:\x y\my.ini".
            @"""--defaults-file\s*=\s*(?<path>[^""]+)""|--defaults-file\s*=\s*(?:""(?<path>[^""]+)""|(?<path>\S+))",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var defaultsFile = match.Success ? match.Groups["path"].Value.Trim() : null;
        return (executable, string.IsNullOrWhiteSpace(defaultsFile) ? null : defaultsFile);
    }

    internal static string? NormalizeVersion(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var match = Regex.Match(value!, @"\d+\.\d+\.\d+", RegexOptions.CultureInvariant);
        return match.Success ? match.Value : null;
    }

    private static IReadOnlyList<Candidate> Discover()
    {
        var found = new List<Candidate>();
        var seenExecutables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in DiscoverServices())
        {
            found.Add(candidate);
            seenExecutables.Add(NormalizePath(candidate.Executable));
        }

        foreach (var executable in DiscoverServerProcesses())
        {
            if (seenExecutables.Add(NormalizePath(executable)))
            {
                found.Add(new Candidate(null, executable, null, false, MySqlOwnership.IsManagedServerExecutable(executable)));
            }
        }

        return found;
    }

    private static IEnumerable<Candidate> DiscoverServices()
    {
        var result = new List<Candidate>();
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(
                RegistryHive.LocalMachine,
                Environment.Is64BitOperatingSystem ? RegistryView.Registry64 : RegistryView.Default);
            using var services = baseKey.OpenSubKey(@"SYSTEM\CurrentControlSet\Services");
            if (services is null)
            {
                return result;
            }

            foreach (var name in services.GetSubKeyNames())
            {
                try
                {
                    using var service = services.OpenSubKey(name);
                    var imagePath = service?.GetValue("ImagePath", null, RegistryValueOptions.DoNotExpandEnvironmentNames)?.ToString();
                    if (string.IsNullOrWhiteSpace(imagePath) ||
                        imagePath!.IndexOf("mysqld", StringComparison.OrdinalIgnoreCase) < 0 &&
                        imagePath.IndexOf("mariadbd", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        continue;
                    }

                    var (executable, defaultsFile) = ParseImagePath(imagePath);
                    if (executable is null || !IsMySqlServerImageName(Path.GetFileName(executable)))
                    {
                        continue;
                    }

                    var start = service!.GetValue("Start") is int value ? value : -1;
                    result.Add(new Candidate(
                        name,
                        executable,
                        defaultsFile,
                        IsDisabled: start == 4,
                        IsManaged: string.Equals(name, "MySQL80", StringComparison.OrdinalIgnoreCase) &&
                                   MySqlOwnership.IsManagedServerExecutable(executable)));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException)
                {
                    // One unreadable service key must not hide the others.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // Without the service table only the process scan remains.
        }

        return result;
    }

    private static IEnumerable<string> DiscoverServerProcesses()
    {
        var result = new List<string>();
        foreach (var processName in ServerProcessNames)
        {
            Process[] processes;
            try
            {
                processes = Process.GetProcessesByName(processName);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                continue;
            }

            foreach (var process in processes)
            {
                using (process)
                {
                    var path = TryGetProcessImagePath(process.Id);
                    if (!string.IsNullOrWhiteSpace(path))
                    {
                        result.Add(path!);
                    }
                }
            }
        }

        return result;
    }

    private static Dictionary<string, (RuntimeStatusKind Status, bool Exists)> ReadServiceStatuses(IReadOnlyList<Candidate> candidates)
    {
        var statuses = new Dictionary<string, (RuntimeStatusKind, bool)>(StringComparer.OrdinalIgnoreCase);
        if (!candidates.Any(candidate => candidate.ServiceName is not null))
        {
            return statuses;
        }

        ServiceController[] services;
        try
        {
            services = ServiceController.GetServices();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return statuses;
        }

        foreach (var service in services)
        {
            using (service)
            {
                if (!candidates.Any(candidate => string.Equals(candidate.ServiceName, service.ServiceName, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                try
                {
                    statuses[service.ServiceName] = (service.Status switch
                    {
                        ServiceControllerStatus.Running => RuntimeStatusKind.Running,
                        ServiceControllerStatus.StartPending or ServiceControllerStatus.ContinuePending => RuntimeStatusKind.Starting,
                        ServiceControllerStatus.StopPending or ServiceControllerStatus.PausePending => RuntimeStatusKind.Stopping,
                        ServiceControllerStatus.Stopped => RuntimeStatusKind.Stopped,
                        _ => RuntimeStatusKind.Unknown
                    }, true);
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    statuses[service.ServiceName] = (RuntimeStatusKind.Unknown, true);
                }
            }
        }

        return statuses;
    }

    private static MySqlInstanceInfo Describe(
        Candidate candidate,
        IReadOnlyDictionary<string, (RuntimeStatusKind Status, bool Exists)> statuses)
    {
        var executableMissing = !File.Exists(candidate.Executable);
        var binDirectory = Path.GetDirectoryName(candidate.Executable) ?? candidate.Executable;
        var installRoot = string.Equals(Path.GetFileName(binDirectory), "bin", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(binDirectory) ?? binDirectory
            : binDirectory;
        var (version, isMariaDb) = ReadVersion(candidate.Executable, executableMissing);
        var status = candidate.ServiceName is null
            ? RuntimeStatusKind.Running // only running processes are found without a service
            : statuses.TryGetValue(candidate.ServiceName, out var known) ? known.Status : RuntimeStatusKind.Unknown;
        return new MySqlInstanceInfo(
            candidate.ServiceName,
            candidate.Executable,
            installRoot,
            candidate.DefaultsFile,
            isMariaDb,
            version,
            ReadPort(candidate.DefaultsFile, installRoot) ?? DefaultPort,
            status,
            candidate.IsDisabled,
            candidate.IsManaged,
            executableMissing);
    }

    private static (string? Version, bool IsMariaDb) ReadVersion(string executable, bool missing)
    {
        var mariaByName = string.Equals(Path.GetFileName(executable), "mariadbd.exe", StringComparison.OrdinalIgnoreCase) ||
                          executable.IndexOf("mariadb", StringComparison.OrdinalIgnoreCase) >= 0;
        if (missing)
        {
            return (null, mariaByName);
        }

        try
        {
            // The version resource is read from the file; nothing is started.
            var info = FileVersionInfo.GetVersionInfo(executable);
            var isMariaDb = mariaByName ||
                            (info.ProductName?.IndexOf("MariaDB", StringComparison.OrdinalIgnoreCase) ?? -1) >= 0;
            return (NormalizeVersion(info.ProductVersion) ?? NormalizeVersion(info.FileVersion), isMariaDb);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FileNotFoundException or ArgumentException)
        {
            return (null, mariaByName);
        }
    }

    private static int? ReadPort(string? defaultsFile, string installRoot)
    {
        var files = new[]
        {
            defaultsFile,
            Path.Combine(installRoot, "my.ini"),
            Path.Combine(installRoot, "my.cnf")
        };

        foreach (var file in files)
        {
            if (string.IsNullOrWhiteSpace(file))
            {
                continue;
            }

            try
            {
                if (!File.Exists(file))
                {
                    continue;
                }

                var port = EnvironmentRuntimeService.ReadMySqlIniPort(File.ReadAllText(file!, Encoding.UTF8));
                if (port is > 0 and <= 65535)
                {
                    return port;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // Try the next file; a locked or unreadable ini means "default port".
            }
        }

        return null;
    }

    private static Version ParseVersion(string? value) =>
        System.Version.TryParse(NormalizeVersion(value) ?? string.Empty, out var parsed) ? parsed : new Version(0, 0);

    private static string NormalizePath(string path)
    {
        try
        {
            return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path.Trim();
        }
    }

    private const uint ProcessQueryLimitedInformation = 0x1000;

    private static string? TryGetProcessImagePath(int processId)
    {
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (handle == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var buffer = new StringBuilder(1024);
            var size = buffer.Capacity;
            return QueryFullProcessImageName(handle, 0, buffer, ref size) ? buffer.ToString(0, size) : null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder name, ref int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
