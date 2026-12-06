using System.Collections.Concurrent;
using System.IO;

namespace MCPanel;

/// <summary>
/// Checks that a file is a real Windows program before MCPanel starts it.
/// Starting a file that only has an .exe name (a text file, a truncated
/// download, a test fixture) makes Windows show a modal "unsupported 16-bit
/// application" box, so every discovered mysqld.exe / mysql.exe must pass
/// this check first.
/// </summary>
internal static class ExecutableImage
{
    private const int HeaderBytes = 4096;
    private const int MinimumFileLength = 1024;
    private const ushort MachineI386 = 0x014C;
    private const ushort MachineAmd64 = 0x8664;
    private const ushort MachineArm64 = 0xAA64;
    private const ushort ExecutableImageFlag = 0x0002;
    private const ushort DllFlag = 0x2000;

    private static readonly ConcurrentDictionary<string, (long Length, DateTime WriteTimeUtc, bool Valid)> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// True only for an existing, non-reparse-point file with an MZ + PE
    /// header for an executable (not a DLL) image this OS can run. Never throws.
    /// </summary>
    public static bool IsRunnableWin32Executable(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            var info = new FileInfo(path);
            // Reparse points are not rejected: Data Deduplication and WOF
            // (compact /exe) mark ordinary runnable files that way. The header
            // read below is what decides whether Windows can run the file.
            if (!info.Exists || info.Length < MinimumFileLength)
            {
                return false;
            }

            var key = info.FullName;
            if (Cache.TryGetValue(key, out var cached) &&
                cached.Length == info.Length &&
                cached.WriteTimeUtc == info.LastWriteTimeUtc)
            {
                return cached.Valid;
            }

            bool valid;
            // A running mysqld keeps its image open, so share everything.
            using (var stream = new FileStream(info.FullName, FileMode.Open, FileAccess.Read,
                       FileShare.ReadWrite | FileShare.Delete))
            {
                valid = IsRunnableWin32Image(stream, Environment.Is64BitOperatingSystem);
            }

            Cache[key] = (info.Length, info.LastWriteTimeUtc, valid);
            return valid;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return false;
        }
    }

    /// <summary>Pure header check, separated for tests.</summary>
    internal static bool IsRunnableWin32Image(Stream header, bool is64BitOs)
    {
        var buffer = new byte[HeaderBytes];
        var read = 0;
        while (read < buffer.Length)
        {
            var count = header.Read(buffer, read, buffer.Length - read);
            if (count <= 0) break;
            read += count;
        }

        if (read < 0x40 || buffer[0] != (byte)'M' || buffer[1] != (byte)'Z')
        {
            return false;
        }

        var peOffset = BitConverter.ToInt32(buffer, 0x3C);
        // PE signature (4) + file header (20) + optional header magic (2).
        if (peOffset < 0x40 || peOffset > read - 26)
        {
            return false;
        }

        if (buffer[peOffset] != (byte)'P' || buffer[peOffset + 1] != (byte)'E' ||
            buffer[peOffset + 2] != 0 || buffer[peOffset + 3] != 0)
        {
            return false;
        }

        var machine = BitConverter.ToUInt16(buffer, peOffset + 4);
        var characteristics = BitConverter.ToUInt16(buffer, peOffset + 22);
        var magic = BitConverter.ToUInt16(buffer, peOffset + 24);
        var machineSupported = machine == MachineI386 ||
                               (is64BitOs && (machine == MachineAmd64 || machine == MachineArm64));
        return machineSupported &&
               (characteristics & ExecutableImageFlag) != 0 &&
               (characteristics & DllFlag) == 0 &&
               (magic == 0x10B || magic == 0x20B);
    }

    internal static void ClearCache() => Cache.Clear();
}
