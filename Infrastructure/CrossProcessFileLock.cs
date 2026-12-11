using System.IO;

namespace MCPanel;

// FileShare.None works across both interactive panel and service sessions.
// Never delete the lock file: another process may already hold its handle.
internal static class CrossProcessFileLock
{
    // Longer than the bounded worst case of one automatic certificate
    // deployment (FRP status and TLS probe budgets plus rollback), so an
    // interactive operation waits for it instead of failing mid-way.
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(6);

    internal static async Task<FileStream> AcquireAsync(string path, CancellationToken token = default,
        TimeSpan? timeout = null)
    {
        var parent = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(parent);
        WebDirectorySecurity.RejectReparseAncestors(parent);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var limit = timeout ?? DefaultTimeout;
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
            catch (IOException error)
            {
                throw new System.TimeoutException(
                    "配置正被其他操作（例如 SSL 证书自动续期或另一个 MCGoPanel 窗口）占用，等待超时，请稍后重试。", error);
            }
        }
    }
}
