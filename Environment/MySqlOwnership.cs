using System.IO;

namespace MCPanel;

/// <summary>
/// Decides whether a MySQL server executable belongs to an installation that
/// MCPanel manages. Mirrors the PowerShell guard in the MySQL install and
/// uninstall scripts (EnvironmentRuntimeService.Uninstall.cs): the image is
/// bin\mysqld.exe or bin\mysqld-itmc.exe under one of MCPanel's MySQL roots,
/// or a legacy Runtime\mysql* folder.
/// </summary>
internal static class MySqlOwnership
{
    private static readonly string[] ServerImageNames = { "mysqld.exe", "mysqld-itmc.exe" };

    internal static bool IsManagedServerExecutable(string? executable) =>
        IsManagedServerExecutable(
            executable,
            ComponentPaths.MySqlInstallationRoots,
            new[] { ComponentPaths.RuntimeRoot, ComponentPaths.LegacyRuntimeRoot });

    internal static bool IsManagedServerExecutable(
        string? executable,
        IReadOnlyList<string> installationRoots,
        IReadOnlyList<string> legacyParents)
    {
        if (string.IsNullOrWhiteSpace(executable))
        {
            return false;
        }

        try
        {
            var fullPath = Path.GetFullPath(executable);
            var name = Path.GetFileName(fullPath);
            if (!ServerImageNames.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                return false;
            }

            var binDirectory = Path.GetDirectoryName(fullPath);
            if (string.IsNullOrWhiteSpace(binDirectory) ||
                !string.Equals(Path.GetFileName(binDirectory), "bin", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var root = Path.GetDirectoryName(binDirectory);
            if (string.IsNullOrWhiteSpace(root))
            {
                return false;
            }

            root = Trim(root);
            if (installationRoots.Any(allowed => IsSameOrUnder(root, allowed)))
            {
                return true;
            }

            var parent = Path.GetDirectoryName(root);
            return Path.GetFileName(root).StartsWith("mysql", StringComparison.OrdinalIgnoreCase) &&
                   !string.IsNullOrWhiteSpace(parent) &&
                   legacyParents.Any(legacy => string.Equals(Trim(parent!), Trim(legacy), StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
        {
            return false;
        }
    }

    internal static bool IsSameOrUnder(string path, string root)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(root))
        {
            return false;
        }

        try
        {
            var candidate = Trim(path);
            var directory = Trim(root);
            return string.Equals(candidate, directory, StringComparison.OrdinalIgnoreCase) ||
                   candidate.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static string Trim(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
}
