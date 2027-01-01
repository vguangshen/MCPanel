using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace MCPanel;

internal static class NginxUpgrade
{
    internal const string Upgrade = "nginx-upgrade";
    internal const string Rollback = "nginx-rollback";
    internal const string Target = EnvironmentComponentCatalog.NginxVersion;
    private const string ArchiveHash = "1913C83D49159B2624106DA6337095D34D835056CE585B91DD3AA76178F16538";
    private const string BinaryHash = "C83BCBC9B1D22F371DC6A24C0ED2B93386487F3D998419418BC9F39D441FFECE";
    private static readonly object CacheLock = new();
    private static (string path, long length, DateTime modified, string? version) cache;

    internal static string Previous(string exe) => exe + ".before-" + Target;

    internal static string? Detect(string exe)
    {
        try
        {
            var info = new FileInfo(exe);
            lock (CacheLock)
            {
                if (cache.path == exe && cache.length == info.Length && cache.modified == info.LastWriteTimeUtc)
                    return cache.version;
                var version = ReadVersion(exe);
                cache = (exe, info.Length, info.LastWriteTimeUtc, version);
                return version;
            }
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    internal static string? ReadVersion(string exe)
    {
        // Inspect the compiled server banner without launching a process during every refresh.
        if (new FileInfo(exe).Length > 32 * 1024 * 1024) return null;
        var banner = Regex.Match(Encoding.ASCII.GetString(File.ReadAllBytes(exe)), @"nginx/(\d+\.\d+\.\d+(?:\.\d+)?)\b");
        return banner.Success ? banner.Groups[1].Value : null;
    }

    internal static string? ActionFor(string exe, string? version)
    {
        if (!Version.TryParse(version, out var current)) return null;
        if (current < new Version(Target)) return Upgrade;
        return version == Target && File.Exists(Previous(exe)) ? Rollback : null;
    }

    internal static void VerifyArchive(string path) => Verify(path, ArchiveHash);

    private static void Verify(string path, string expected)
    {
        using var stream = File.OpenRead(path);
        using var sha = SHA256.Create();
        if (BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "") != expected)
            throw new InvalidDataException("Nginx SHA-256 校验失败，请重新下载官方 " + Target + " 安装包。");
    }

    internal static void Stage(string archive, string candidate)
    {
        using var stream = File.OpenRead(archive);
        VerifyArchive(archive);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        var entry = zip.GetEntry(EnvironmentComponentCatalog.NginxDirectoryName + "/nginx.exe")
            ?? throw new InvalidDataException("官方包中缺少 nginx.exe。");
        entry.ExtractToFile(candidate);
        Verify(candidate, BinaryHash);
    }

    private static void Snapshot(string source, string destination)
    {
        if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("配置目录含链接，请先单独备份并处理：" + source);
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.GetFiles(source))
        {
            if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("配置文件是链接，请先单独备份并处理：" + file);
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        }
        foreach (var folder in Directory.GetDirectories(source))
            Snapshot(folder, Path.Combine(destination, Path.GetFileName(folder)));
    }

    internal static async Task SwitchAsync(string exe, string candidate, bool rollback,
        Func<string, Task> validate, bool running, Action stop, Func<Task> startAndCheck)
    {
        var root = Path.GetDirectoryName(exe)!;
        // The Windows distribution expects both parent folders even during -t.
        Directory.CreateDirectory(Path.Combine(root, "logs"));
        Directory.CreateDirectory(Path.Combine(root, "temp"));
        await validate(candidate);
        // Neither direction rewrites conf, certificates, logs or the service command line.
        var snapshot = Path.Combine(root, "mcgo-backups", Guid.NewGuid().ToString("N"));
        Snapshot(Path.Combine(root, "conf"), Path.Combine(snapshot, "conf"));
        var backup = rollback ? Path.Combine(snapshot, "current.bak") : Previous(exe);
        var switched = false;
        try
        {
            if (running) stop();
            File.Replace(candidate, exe, backup);
            switched = true;
            if (running) await startAndCheck();
        }
        catch (Exception failure)
        {
            try
            {
                if (switched)
                {
                    if (running) stop();
                    File.Replace(backup, exe, null);
                }
                if (running) await startAndCheck();
            }
            catch (Exception recovery)
            {
                throw new AggregateException($"Nginx 切换失败，恢复未完成，请检查 {exe}、{backup} 和 {snapshot}。", failure, recovery);
            }
            throw new InvalidOperationException("Nginx 切换失败，已恢复原版本及运行状态。" + failure.Message, failure);
        }
    }
}
