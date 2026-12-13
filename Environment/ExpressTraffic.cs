using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using static MCPanel.ExpressConfiguration;

namespace MCPanel;

internal sealed record ExpressTrafficSample(int? Connections, int WebSockets, int Streams, int Executing,
    int Queued, double Rate, double? AverageMs, double? P95Ms, long Errors500, long GatewayErrors,
    long UptimeSeconds, DateTime Day, int DirectSites, int SilentSites)
{
    public string? MonitorIssue { get; init; }
    public long? RequestsSinceStart { get; init; }
    public long? DirectRequests { get; init; }
    public DateTime? LastRequest { get; init; }
}

internal sealed class ExpressTraffic : IDisposable
{
    internal static string FilePath => Path.Combine(Logs, "traffic.json");
    private readonly object _gate = new();
    private readonly Stopwatch _uptime = Stopwatch.StartNew();
    private readonly Queue<(long Second, double Ms)> _latency = new();
    private readonly long[] _buckets = new long[10];
    private long _second;
    private DateTime _day = DateTime.Today;
    private long _errors, _gateway;
    private int _webSockets, _streams, _executing, _queued;
    private readonly Dictionary<string, (int Port, string Connection, char Kind, long Since)> _direct = new();
    internal DirectTrafficCheck Check { get; } = new();
    private long _total, _directTotal;
    private DateTime? _lastRequest;
    private readonly List<UdpClient> _receivers = new();
    private readonly HashSet<int> _entrances = new();
    private readonly Dictionary<int, int[]> _backends = new();

    internal void Start(ExpressConfiguration configuration, bool restore)
    {
        if (restore && File.Exists(FilePath))
        {
            try { Restore(JsonSerializer.Deserialize<ExpressTrafficSample>(ReadSnapshot(FilePath))); }
            catch (Exception ex) { PanelLog.Write(ExpressTelemetry.ServiceLog, "无法恢复今日监控计数", ex); }
        }
        foreach (var site in configuration.Sites)
        {
            _entrances.Add(site.Port);
            if (!site.DirectNginx) continue;
            _backends.Add(site.Port, site.Applications.SelectMany(a => new[] { a.Backend, a.Standby }).Where(p => p > 0).ToArray());
            Check.Register(site);
            UdpClient? receiver = null;
            try
            {
                receiver = new UdpClient(AddressFamily.InterNetwork);
                receiver.ExclusiveAddressUse = true;
                receiver.Client.ReceiveBufferSize = 1024 * 1024;
                receiver.Client.Bind(new IPEndPoint(IPAddress.Loopback, site.Port));
                _receivers.Add(receiver);
                _ = ListenAsync(receiver, site.Port);
            }
            catch (SocketException ex)
            {
                receiver?.Dispose();
                Check.Unavailable[site.Port] = $"本机 UDP {site.Port} 绑定失败（{ex.ErrorCode}），请检查端口占用";
                PanelLog.Write(ExpressTelemetry.ServiceLog, $"直连监控 UDP {site.Port} 不可用，网站继续运行", ex);
            }
        }
    }

    private async Task ListenAsync(UdpClient receiver, int port)
    {
        try
        {
            while (true)
            {
                var packet = await receiver.ReceiveAsync().ConfigureAwait(false);
                if (packet.Buffer.Length <= 256 && IPAddress.IsLoopback(packet.RemoteEndPoint.Address))
                    Observe(port, Encoding.ASCII.GetString(packet.Buffer));
            }
        }
        catch (ObjectDisposedException) { }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.OperationAborted or SocketError.Interrupted) { }
        catch (Exception ex)
        {
            Check.Unavailable[port] = $"本机 UDP {port} 监听已停止，请查看服务日志";
            PanelLog.Write(ExpressTelemetry.ServiceLog, $"直连监控 UDP {port} 已停止", ex);
        }
    }

    // The local Nginx log formats deliberately omit URI, query, headers and client IP.
    internal void Observe(int port, string packet)
    {
        var marker = packet.IndexOf("mcstat ", StringComparison.Ordinal);
        if (marker < 0) return;
        var fields = packet.Substring(marker + 7).TrimEnd().Split(' ');
        if (fields.Length == 2 && fields[0] == "P")
        {
            Check.Receive(port, fields[1]);
            return;
        }
        if (fields.Length != 4 || fields[1].Length != 32 || !Guid.TryParseExact(fields[1], "N", out _)) return;
        lock (_gate)
        {
            var now = Advance();
            if (fields[0] == "B" && fields[3] is "h" or "w" or "s")
            {
                if (_direct.Count >= 65536 || _direct.ContainsKey(fields[1])) return;
                _direct.Add(fields[1], (port, fields[2], fields[3][0], now));
                _buckets[now % 10]++;
                _total++;
                _directTotal++;
                _lastRequest = DateTime.Now;
            }
            else if (fields[0] == "E" && int.TryParse(fields[2], out var status) && status is >= 100 and <= 599 &&
                     double.TryParse(fields[3], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var seconds)
                     && seconds is >= 0 and <= 31536000)
            {
                if (_direct.TryGetValue(fields[1], out var request))
                {
                    if (request.Port != port) return;
                    _direct.Remove(fields[1]);
                }
                Finish(status, seconds * 1000, request.Kind is 's' or 'w' || status == 101, now);
            }
            else return;
            Check.Issues.TryRemove(port, out _);
        }
    }

    internal void Restore(ExpressTrafficSample? last)
    {
        if (last?.Day != DateTime.Today) return;
        _errors = last.Errors500;
        _gateway = last.GatewayErrors;
    }

    private long Advance()
    {
        var now = _uptime.ElapsedMilliseconds / 1000;
        if (now - _second >= 10) Array.Clear(_buckets, 0, _buckets.Length);
        else for (var i = _second + 1; i <= now; i++) _buckets[i % 10] = 0;
        _second = now;
        var day = DateTime.Today;
        if (_day != day) { _day = day; _errors = _gateway = 0; }
        while (_latency.Count != 0 && now - _latency.Peek().Second >= 60) _latency.Dequeue();
        return now;
    }

    internal void Enqueue() => Interlocked.Increment(ref _queued);

    internal void Begin()
    {
        Interlocked.Decrement(ref _queued);
        lock (_gate)
        {
            _executing++;
            _total++;
            _lastRequest = DateTime.Now;
            _buckets[Advance() % 10]++;
        }
    }

    internal void Upgrade(char kind)
    {
        lock (_gate)
        {
            _executing--;
            if (kind == 'w') _webSockets++;
            else _streams++;
        }
    }

    internal void End(char kind, int status, double elapsedMs)
    {
        lock (_gate)
        {
            if (kind == 'w') _webSockets--;
            else if (kind == 's') _streams--;
            else _executing--;
            Finish(status, elapsedMs, kind != 'h', Advance());
        }
    }

    private void Finish(int status, double elapsedMs, bool streaming, long now)
    {
        if (status == 500) _errors++;
        if (status is 502 or 504) _gateway++;
        if (streaming) return;
        if (_latency.Count >= 8192) _latency.Dequeue();
        _latency.Enqueue((now, elapsedMs));
    }

    internal ExpressTrafficSample Capture()
    {
        Dictionary<int, int>? established = null;
        try
        {
            established = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections()
                .Where(c => c.State == TcpState.Established).GroupBy(c => c.LocalEndPoint.Port)
                .ToDictionary(g => g.Key, g => g.Count());
        }
        catch (Exception error) when (error is NetworkInformationException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            PanelLog.WriteThrottled(ExpressTelemetry.ServiceLog, "无法读取 TCP 连接数", error);
        }
        lock (_gate)
        {
            var now = Advance();
            // A terminated Nginx worker cannot send closing events. Discard orphaned observations.
            var idle = established == null ? new HashSet<int>() :
                _backends.Where(s => !s.Value.Any(established.ContainsKey)).Select(s => s.Key).ToHashSet();
            foreach (var key in _direct.Where(p => now - p.Value.Since > 5 && idle.Contains(p.Value.Port))
                         .Select(p => p.Key).ToArray()) _direct.Remove(key);
            int? connections = established == null ? null :
                _entrances.Sum(p => established.TryGetValue(p, out var count) ? count : 0)
                + _direct.Values.Select(r => r.Connection).Distinct().Count();
            var issues = _backends.Keys.Select(Check.Message).Where(s => s != null).ToArray();
            var times = _latency.Select(s => s.Ms).ToArray();
            Array.Sort(times);
            return new(connections, _webSockets + _direct.Values.Count(r => r.Kind == 'w'),
                _streams + _direct.Values.Count(r => r.Kind == 's'), _executing + _direct.Values.Count(r => r.Kind == 'h'),
                Volatile.Read(ref _queued), _buckets.Sum() / (double)Math.Min(now + 1, 10),
                times.Length == 0 ? null : times.Average(),
                times.Length == 0 ? null : times[(int)Math.Ceiling(times.Length * .95) - 1],
                _errors, _gateway, now, _day, _backends.Count, issues.Length)
            {
                MonitorIssue = issues.FirstOrDefault(),
                RequestsSinceStart = _total,
                DirectRequests = _directTotal,
                LastRequest = _lastRequest
            };
        }
    }

    internal async Task RunAsync(CancellationToken token)
    {
        // TCP enumeration and JSON I/O must never stall site control or health probes.
        while (!token.IsCancellationRequested)
        {
            Publish();
            await Task.Delay(1500, token).ConfigureAwait(false);
        }
    }

    internal void Publish()
    {
        try { AtomicFile.WriteAllText(FilePath, JsonSerializer.Serialize(Capture())); }
        catch (Exception ex) { PanelLog.WriteThrottled(ExpressTelemetry.ServiceLog, "写入流量快照失败", ex); }
    }

    public void Dispose()
    {
        foreach (var receiver in _receivers) receiver.Dispose();
        _receivers.Clear();
    }
}
