using System.IO;

namespace MCPanel;

/// <summary>
/// The panel's diagnostic logs: one format for every log file, size-bounded
/// through <see cref="RollingLogWriter"/>, and never throwing, so writing a
/// diagnostic can never change the outcome of the operation it describes.
/// </summary>
internal static class PanelLog
{
    private static readonly object ThrottleGate = new();
    private static readonly Dictionary<(string Path, string Message, string Error), DateTime> RecentDiagnostics = new();
    private static readonly TimeSpan DiagnosticInterval = TimeSpan.FromMinutes(5);

    // Only opt-in periodic diagnostics are throttled; ordinary logs are unchanged.
    // Retain the first occurrence and a reminder every five minutes.
    public static void WriteThrottled(string path, string message, Exception? error = null)
        => WriteThrottledAt(path, message, error, DateTime.UtcNow);

    internal static void WriteThrottledAt(string path, string message, Exception? error, DateTime now)
    {
        try
        {
            var key = (path, message, error?.ToString() ?? string.Empty);
            lock (ThrottleGate)
            {
                foreach (var expired in RecentDiagnostics.Where(item => now - item.Value >= DiagnosticInterval).Select(item => item.Key).ToArray())
                    RecentDiagnostics.Remove(expired);
                if (RecentDiagnostics.ContainsKey(key))
                    return;
                // Bound memory even if a failing external component returns unique errors.
                if (RecentDiagnostics.Count >= 2048)
                    RecentDiagnostics.Remove(RecentDiagnostics.OrderBy(item => item.Value).First().Key);
                RecentDiagnostics[key] = now;
            }
            Write(path, message, error);
        }
        catch
        {
            // Diagnostic throttling must never interrupt panel work.
        }
    }

    /// <summary>A log file in StoreData\Work.</summary>
    public static string WorkLog(string fileName) => Path.Combine(ComponentPaths.WorkRoot, fileName);

    /// <summary>
    /// Appends <c>[yyyy-MM-dd HH:mm:ss] message</c>. An exception follows on
    /// the next lines, and its entry ends with a blank line so stack traces
    /// stay readable.
    /// </summary>
    public static void Write(string path, string message, Exception? error = null)
    {
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var entry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}";
            if (error is not null)
            {
                entry += error + Environment.NewLine + Environment.NewLine;
            }

            RollingLogWriter.Append(path, entry);
        }
        catch
        {
            // Diagnostics must never interrupt the operation being logged.
        }
    }
}
