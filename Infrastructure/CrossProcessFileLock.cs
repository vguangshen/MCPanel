using System.IO;

namespace MCPanel;

// FileShare.None works across both interactive panel and service sessions.
// Never delete the lock file: another process may already hold its handle.
internal static class CrossProcessFileLock
{
    internal static async Task<FileStream> AcquireAsync(string path, CancellationToken token = default,
        TimeSpan? timeout = null)
    {
        var parent = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(parent);
        WebDirectorySecurity.RejectReparseAncestors(parent);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var limit = timeout ?? TimeSpan.FromMinutes(3);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("配置锁文件不能是重解析点。");
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (clock.Elapsed < limit)
            {
                await Task.Delay(250, token);
            }
        }
    }
}
