using System.IO;
using System.Net.Http;

namespace MCPanel;

internal enum ExpressPressure { Normal, Watching, Sustained, Limit }

internal sealed class ExpressMemoryWatch
{
    private DateTime? _since;
    private readonly Queue<(DateTime At, long Mb)> _history = new();
    internal long? ChangeMb { get; private set; }
    internal ExpressMemoryTrend Trend { get; } = new();
    internal double CurrentMb { get; private set; }
    internal long PeakMb { get; private set; }
    internal ExpressPressure State { get; private set; }
    internal bool Ineffective(double previousMb, int limitMb) =>
        previousMb > 0 && CurrentMb >= previousMb * .95 && CurrentMb >= limitMb * .9 &&
        CurrentMb < limitMb * .97 && !Trend.Imminent;

    internal ExpressPressure Observe(long bytes, int limitMb, int seconds, DateTime now)
    {
        CurrentMb = bytes / 1048576d;
        Trend.Observe(now, CurrentMb, limitMb);
        var mb = bytes / 1048576;
        PeakMb = Math.Max(PeakMb, mb);
        if (_history.Count != 0 && now < _history.Peek().At) _history.Clear();
        while (_history.Count > 0 && now - _history.Peek().At > TimeSpan.FromMinutes(5))
            _history.Dequeue();
        ChangeMb = _history.Count > 0 && now - _history.Peek().At >= TimeSpan.FromSeconds(290)
            ? mb - _history.Peek().Mb : null;
        if (_history.Count == 0 || now - _history.Last().At >= TimeSpan.FromSeconds(5))
            _history.Enqueue((now, mb));
        var limit = limitMb * 1048576L;
        if (bytes < limit * 9 / 10)
        {
            _since = null;
            return State = ExpressPressure.Normal;
        }
        _since ??= now;
        return State = bytes >= limit ? ExpressPressure.Limit :
            now - _since.Value >= TimeSpan.FromSeconds(seconds) ? ExpressPressure.Sustained : ExpressPressure.Watching;
    }
}

// Only a presence bit is shared with Nginx. Neither process reads executable
// configuration or a port number from the other's writable directory.
internal static class ExpressRotation
{
    internal static string MappingId(ExpressSite site) => FileUtil.Sha256Hex(string.Join("|",
        site.Applications.OrderBy(a => a.Backend).Select(a => $"{a.Path}:{a.Backend}:{a.Standby}"))).Substring(0, 16);

    internal static string Marker(int port) =>
        Path.Combine(ExpressConfiguration.Logs, $"active-b-{port}.flag");

    internal static void Select(int port, bool standby)
    {
        if (standby) AtomicFile.WriteAllText(Marker(port), "B");
        else File.Delete(Marker(port));
    }

    internal static async Task VerifyAsync(HttpClient client, NginxRuntimeOptions options, ExpressSite site,
        bool standby, CancellationToken token)
    {
        var port = site.Port;
        var expected = MappingId(site) + (standby ? "B" : "A");
        var rules = options.EnabledRules.Where(r => Uri.TryCreate(r.ProxyTarget, UriKind.Absolute, out var uri)
            && uri.IsLoopback && uri.Scheme == "http" && uri.Port == port)
            .GroupBy(r => (r.ListenPort, r.ServerName)).Select(g => g.First()).ToArray();
        if (rules.Length == 0) throw new IOException("未找到网站的 Nginx 直连规则。");
        await Task.WhenAll(rules.Select(async rule =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"http://127.0.0.1:{rule.ListenPort}/.__mcgo_slot_{port}");
            request.Headers.Host = rule.ServerName is "" or "_" ? "localhost" : rule.ServerName;
            request.Headers.ConnectionClose = true;
            using var response = await client.SendAsync(request, token);
            if (!response.IsSuccessStatusCode || await response.Content.ReadAsStringAsync() != expected)
                throw new IOException($"Nginx {rule.ListenPort} 未确认工作进程，请重新同步 Nginx。");
        }));
    }
}
