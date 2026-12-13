using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.ServiceProcess;
using System.Text.Json;
using static MCPanel.ExpressConfiguration;

namespace MCPanel;

internal sealed record ExpressSample(string Group, int Pid, double Cpu, long Memory, int Requests, string State)
{
    public int LimitMb { get; init; }
    public long PeakMb { get; init; }
    public long WorkingSetMb { get; init; }
    public string RecycleInfo { get; init; } = "";
    public Dictionary<int, int>? Ports { get; init; }
}

internal sealed partial class ExpressService : ServiceBase
{
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<int, ExpressSite> _sites = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Worker> _workers = new();
    private readonly List<Worker> _draining = new();
    private readonly HttpClient _client = new(new HttpClientHandler
    {
        UseProxy = false, AllowAutoRedirect = false, UseCookies = false
    }) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
    private readonly ExpressWorkerJob _job = new();
    private Task? _monitor;
    private Task? _sampling;
    internal ExpressTraffic Traffic { get; } = new();

    public ExpressService()
    {
        ServiceName = ExpressInstaller.Name;
        CanShutdown = true;
    }

    private static void Log(string text, Exception? error = null) =>
        PanelLog.Write(ExpressTelemetry.ServiceLog, ExpressTelemetry.WithoutQuery(text), error);

    protected override void OnStart(string[] args)
    {
        RequestAdditionalTime(120000);
        ServiceMode = true;
        StartWorkers(Parse(Read()), "+");
    }

    internal void StartWorkers(ExpressConfiguration settings, string host)
    {
        try
        {
            if (ServiceMode) AtomicFile.WriteAllText(StoppedFile, "[]");
            StartListener(settings, host);
            _monitor = Task.Run(() => MonitorAsync(settings, _stop.Token));
            _sampling = Task.Run(() => Task.WhenAll(Traffic.RunAsync(_stop.Token),
                ServiceMode ? Traffic.Check.RunAsync(_stop.Token) : Task.CompletedTask));
            Log($"已启动 {_sites.Count} 个网站，{_workers.Count} 个工作进程。");
        }
        catch (Exception error)
        {
            Log("启动失败", error);
            OnStop();
            throw;
        }
    }

    internal void StartListener(ExpressConfiguration settings, string host)
    {
        _settings = settings;
        foreach (var site in settings.Sites.Where(s => s.Rolling))
            ExpressRotation.Select(site.Port, false);
        Traffic.Start(settings, ServiceMode);
        foreach (var site in settings.Sites)
        {
            _listener.Prefixes.Add($"http://{host}:{site.Port}/");
            _sites.Add(site.Port, site);
        }
        // The monitor starts and retries each group independently.
        foreach (var group in settings.Apps.GroupBy(app => app.Key))
        {
            var worker = new Worker(this, _job, group.Key, group.First().Bits, group.ToArray());
            _workers[group.Key] = worker;
        }
        if (_sites.Count > 0)
        {
            _listener.Start();
            _ = AcceptAsync();
        }
    }

    protected override void OnShutdown() => OnStop();

    protected override void Dispose(bool disposing)
    {
        if (disposing) OnStop();
        base.Dispose(disposing);
    }

    protected override void OnStop()
    {
        if (_stop.IsCancellationRequested) return;
        _stop.Cancel();
        _listener.Close();
        _client.Dispose();
        try { Task.WhenAll(_monitor ?? Task.CompletedTask, _sampling ?? Task.CompletedTask).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { }
        catch (Exception error) { Log("停止采样失败", error); }
        try { foreach (var worker in _workers.Values.Concat(_draining)) worker.Stop(); }
        finally
        {
            _job.Dispose();
            Traffic.Dispose();
            if (ServiceMode && _monitor != null) Traffic.Publish();
        }
        if (_monitor != null) Log("服务停止。");
    }

    private async Task MonitorAsync(ExpressConfiguration settings, CancellationToken token)
    {
        var telemetry = new ExpressTelemetry();
        while (!token.IsCancellationRequested)
        {
            try
            {
                await _operations.WaitAsync(token);
                try
                {
                    foreach (var old in DrainedWorkers())
                    {
                        if (old.Sites[0].Rolling) Log($"{old.Key} 旧进程退出，等待 {(DateTime.UtcNow - old.DrainFrom).TotalSeconds + 5:F0} 秒。");
                        old.Stop();
                        _draining.Remove(old);
                    }
                    if (ServiceMode) await ReadOperationAsync(token);
                    await Task.WhenAll(_workers.Values.Select(worker => worker.CheckAsync(settings, token)));
                    await RunPlannedRecycleAsync(token);
                    foreach (var site in settings.Sites) TryWarmup(site);
                    AtomicFile.WriteAllText(Status, JsonSerializer.Serialize(_workers.Values.Select(worker => worker.Sample())
                        .Concat(_draining.Select(worker => worker.Sample() with { State = "等待连接结束", Ports = null }))));
                }
                finally { _operations.Release(); }
                if (ServiceMode) telemetry.Poll(settings);
            }
            catch (Exception error) when (!token.IsCancellationRequested) { Log("采样失败", error); }
            await Task.Delay(1500, token);
        }
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                var context = await _listener.GetContextAsync();
                Traffic.Enqueue();
                _ = Task.Run(() => ForwardAsync(context));
            }
            catch (Exception error)
            {
                if (_stop.IsCancellationRequested) return;
                Log("接收请求失败", error);
                await Task.Delay(500);
            }
        }
    }

    private static readonly HashSet<string> HopHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Connection", "Proxy-Connection", "Transfer-Encoding", "Keep-Alive", "Upgrade",
        "Proxy-Authenticate", "Proxy-Authorization", "TE", "Trailer", "Content-Length"
    };

    internal static ExpressApp Match(ExpressSite site, string path) =>
        site.Applications.Where(app => app.Path == "/" || path.Equals(app.Path, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(app.Path + "/", StringComparison.OrdinalIgnoreCase)).OrderByDescending(app => app.Path.Length).First();

    private async Task ForwardAsync(HttpListenerContext context)
    {
        Traffic.Begin();
        var watch = Stopwatch.StartNew();
        var kind = 'h';
        var status = 200;
        var response = context.Response;
        var request = context.Request;
        Worker? worker = null;
        try
        {
            var site = _sites[request.LocalEndPoint.Port];
            if ((site.LocalOnly || site.DirectNginx) && !IPAddress.IsLoopback(request.RemoteEndPoint.Address))
            {
                response.StatusCode = status = 403;
                return;
            }
            using var session = OpenRequest(site);
            if (session == null) { response.StatusCode = status = 503; return; }
            var url = request.Url!;
            var app = Match(site, url.AbsolutePath);
            lock (_sessions)
            {
                worker = _workers[app.Key];
                Interlocked.Increment(ref worker.Requests);
            }
            var target = new Uri($"http://localhost:{worker.Port(app)}{url.PathAndQuery}");
            // Long-lived SSE and SignalR sessions share this endpoint with normal requests.
            ServicePointManager.FindServicePoint(target, null).ConnectionLimit = 4096;
            using var message = new HttpRequestMessage(new HttpMethod(request.HttpMethod), target);
            if (site.Rolling && !request.IsWebSocketRequest) message.Headers.ConnectionClose = true;
            if (request.HasEntityBody)
            {
                message.Content = new StreamContent(request.InputStream);
                if (request.ContentLength64 >= 0) message.Content.Headers.ContentLength = request.ContentLength64;
                else message.Headers.TransferEncodingChunked = true;
            }
            foreach (string name in request.Headers)
            {
                if (HopHeaders.Contains(name) || name.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase)) continue;
                if (!message.Headers.TryAddWithoutValidation(name, request.Headers.GetValues(name)))
                    message.Content?.Headers.TryAddWithoutValidation(name, request.Headers.GetValues(name));
            }
            var local = IPAddress.IsLoopback(request.RemoteEndPoint.Address);
            if (local && site.Publish && request.Headers["X-Forwarded-Prefix"] == "/" + site.Name + "/")
                message.Headers.TryAddWithoutValidation("X-Forwarded-Prefix", "/" + site.Name);
            message.Headers.TryAddWithoutValidation("X-Forwarded-Host", request.UserHostName);
            message.Headers.TryAddWithoutValidation("X-Forwarded-Proto", local && request.Headers["X-Forwarded-Proto"] == "https" ? "https" : "http");
            message.Headers.TryAddWithoutValidation("X-Forwarded-For", local ? request.Headers["X-Forwarded-For"] ?? "127.0.0.1" : request.RemoteEndPoint.Address.ToString());
            if (request.IsWebSocketRequest)
            {
                await BridgeAsync(context, message, session.Token, site.TimeoutSeconds, () =>
                {
                    status = 101;
                    Traffic.Upgrade(kind = 'w');
                });
                return;
            }
            session.CancelAfter(TimeSpan.FromSeconds(site.TimeoutSeconds));
            using var result = await _client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, session.Token);
            using var cancel = session.Token.Register(() => { try { result.Dispose(); response.Abort(); } catch (ObjectDisposedException) { } });
            response.StatusCode = status = (int)result.StatusCode;
            foreach (var header in result.Headers.Concat(result.Content.Headers))
            {
                if (HopHeaders.Contains(header.Key)) continue;
                foreach (var value in header.Value)
                {
                    var location = header.Key.Equals("Location", StringComparison.OrdinalIgnoreCase) &&
                        value.StartsWith(target.GetLeftPart(UriPartial.Authority) + "/", StringComparison.OrdinalIgnoreCase);
                    response.AppendHeader(header.Key, location ? value.Substring(target.GetLeftPart(UriPartial.Authority).Length) : value);
                }
            }
            if (result.Content.Headers.ContentLength is long length) response.ContentLength64 = length;
            else if (request.ProtocolVersion >= HttpVersion.Version11) response.SendChunked = true;
            else response.KeepAlive = false;
            if (request.HttpMethod == "HEAD") return;
            if (string.Equals(result.Content.Headers.ContentType?.MediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
            {
                Traffic.Upgrade(kind = 's');
                session.CancelAfter(System.Threading.Timeout.Infinite);
                response.AppendHeader("X-Accel-Buffering", "no");
                using var stream = await result.Content.ReadAsStreamAsync();
                var buffer = new byte[16384];
                int count;
                while ((count = await stream.ReadAsync(buffer, 0, buffer.Length, _stop.Token)) > 0)
                {
                    await response.OutputStream.WriteAsync(buffer, 0, count, _stop.Token);
                    await response.OutputStream.FlushAsync(_stop.Token);
                }
            }
            else await result.Content.CopyToAsync(response.OutputStream);
        }
        catch (Exception error)
        {
            if (_monitor != null && !_stop.IsCancellationRequested)
            {
                if (request.IsWebSocketRequest) ExpressTelemetry.Socket(request.LocalEndPoint.Port, "握手或连接中断 " + error.GetType().Name);
                else Log("请求转发失败：" + error.Message);
            }
            if (kind == 'h' && !_stop.IsCancellationRequested && status < 500)
                status = error is OperationCanceledException ? 504 : 502;
            try { if (kind == 'h') response.StatusCode = status; else response.Abort(); } catch { response.Abort(); }
        }
        finally
        {
            Traffic.End(kind, status, watch.Elapsed.TotalMilliseconds);
            if (worker != null) Interlocked.Decrement(ref worker.Requests);
            try { response.Close(); } catch { }
        }
    }

    private sealed class Worker(ExpressService service, ExpressWorkerJob job, string key, int bits, ExpressApp[] apps)
    {
        internal readonly ExpressApp[] Members = apps;
        internal readonly Dictionary<int, int> Bindings = new();
        internal int Port(ExpressApp app) => Bindings.TryGetValue(app.Backend, out var port) ? port : app.Backend;
        private string? _activeConfig;
        internal readonly ExpressSite[] Sites = apps.Select(a => a.Owner!).Distinct().ToArray();
        internal bool Alive => _process is { HasExited: false };
        private Process? _process;
        private DateTime _started;
        private DateTime _nextProbe;
        private ExpressRecovery _recovery = new();
        internal void Resume() { _recovery = new(); Recycles = new(); }
        internal void Pause() => _recovery.Pause();
        internal bool ReadyForTraffic()
        {
            _process?.Refresh();
            return Alive && _process!.PrivateMemorySize64 < Limit * 1048576L;
        }
        private DateTime _lastSample;
        private TimeSpan _cpu;
        private int _failures;
        internal int Requests;
        internal DateTime DrainUntil;
        internal DateTime DrainFrom;
        internal string? Planned;
        internal ExpressMemoryWatch Watch = new();
        internal int Limit => Sites[0].MemoryMb ?? service._settings.MemoryMb;
        internal string Key => key;
        internal string LastRecycle = "";
        internal DateTime NextPlan;
        internal DateTime NextPressure;
        internal double BeforeRecycleMb;
        internal bool Deferred;
        internal WatchdogRecoveryBudget Recycles = new();

        internal void Start()
        {
            var home = Path.Combine(Root, "groups", key);
            var config = Path.Combine(home, "config", "applicationhost.config");
            if (Bindings.Count != 0 || Sites.Length > 1 && Sites.Any(service.IsStopped)) config = _activeConfig = SharedConfig(service, key, this);
            var info = new ProcessStartInfo(Path.Combine(Bin(bits), "iisexpress.exe"),
                $"/config:\"{config}\" /apppool:Plus /userhome:\"{home}\" /systray:false")
            {
                WorkingDirectory = Bin(bits), UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            info.EnvironmentVariables["TEMP"] = info.EnvironmentVariables["TMP"] = Path.Combine(Logs, key);
            Directory.CreateDirectory(Path.Combine(Logs, key));
            using var credential = ExpressIdentity.Configure(info, Members[0]);
            _process = Process.Start(info) ?? throw new InvalidOperationException("无法创建 IIS Express 进程。");
            try { job.Add(_process); }
            catch { Stop(); throw; }
            _process.ErrorDataReceived += (_, line) => { if (line.Data != null) Log(key + " " + line.Data); };
            _process.OutputDataReceived += (_, line) =>
            {
                if (line.Data is { } text && !text.StartsWith("Request started:", StringComparison.OrdinalIgnoreCase)
                    && !text.StartsWith("Response sent:", StringComparison.OrdinalIgnoreCase)
                    && text.IndexOf("error", StringComparison.OrdinalIgnoreCase) >= 0) Log(key + " " + text);
            };
            _process.BeginErrorReadLine();
            _process.BeginOutputReadLine();
            Watch = new();
            BeforeRecycleMb = 0;
            Deferred = false;
            NextPressure = NextPlan = default;
            Planned = null;
            _lastSample = _started = DateTime.UtcNow;
            _cpu = TimeSpan.Zero;
            _nextProbe = _started.AddSeconds(10);
            _failures = 0;
            foreach (var site in Sites) service._cold[site] = true;
            Log($"{key} 启动 PID {_process.Id}。");
        }

        internal void Stop()
        {
            if (_process == null) return;
            if (!_process.HasExited)
            {
                try { _process.Kill(); }
                catch (InvalidOperationException) when (_process.HasExited) { }
                if (!_process.WaitForExit(5000)) throw new System.TimeoutException("进程未退出。");
            }
            _process.Dispose();
            _process = null;
            if (_activeConfig != null) PathUtil.TryDeleteFile(_activeConfig);
        }

        internal async Task CheckAsync(ExpressConfiguration settings, CancellationToken token)
        {
            try
            {
                Planned = null;
                if (Sites.All(service.IsStopped)) return;
                var memory = Sites[0].MemoryMb ?? settings.MemoryMb;
                var recycle = Sites[0].RecycleMinutes ?? settings.RecycleMinutes;
                var now = DateTime.UtcNow;
                if (!_recovery.Ready(now)) return;
                if (_process == null)
                {
                    Start();
                    return;
                }
                _process.Refresh();
                string? cause = null;
                if (_process.HasExited) cause = $"进程退出 {_process.ExitCode}";
                else
                {
                    var pressure = Watch.Observe(_process.PrivateMemorySize64, memory, settings.PressureSeconds, now);
                    Deferred = false;
                    if (pressure == ExpressPressure.Limit) Planned = "内存超限";
                    else if (now >= NextPlan)
                    {
                        if (recycle > 0 && now >= _started.AddMinutes(recycle)) Planned = "定时回收";
                        else if (Sites[0].Rolling && now >= NextPressure)
                        {
                            if (Watch.Trend.Imminent) Planned = "预计两分钟内达到上限";
                            else if (pressure == ExpressPressure.Sustained)
                            {
                                Deferred = now < _started.AddMinutes(30) && Watch.Ineffective(BeforeRecycleMb, memory);
                                if (!Deferred) Planned = "持续高内存";
                            }
                        }
                    }
                }
                if (cause == null && now >= _nextProbe)
                {
                    _nextProbe = now.AddSeconds(settings.HealthSeconds);
                    using var probe = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
                        { Timeout = TimeSpan.FromSeconds(4) };
                    try
                    {
                        var results = await Task.WhenAll(Members.Where(a => !service.IsStopped(a.Owner!)).Select(async app =>
                        {
                            using var request = new HttpRequestMessage(HttpMethod.Head,
                                $"http://localhost:{Port(app)}{app.Path.TrimEnd('/')}/__mcgo_liveness");
                            request.Headers.ConnectionClose = true;
                            using var reply = await probe.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
                            return (int)reply.StatusCode < 500;
                        }));
                        _failures = results.All(ok => ok) ? 0 : _failures + 1;
                    }
                    catch (Exception) when (!token.IsCancellationRequested) { _failures++; }
                    if (_failures >= 3) cause = "连续三次探测失败";
                }
                if (cause == null) return;
                Log($"{key} {cause}。");
                Stop();
                Planned = null;
                ScheduleRecovery(now);
            }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                Planned = null;
                Log(key + " 重启失败", error);
                ScheduleRecovery(DateTime.UtcNow);
            }
        }

        internal void ScheduleRecovery(DateTime now)
        {
            if (!_recovery.Schedule(now))
                Log($"{key} 10 分钟内已尝试恢复 5 次，已暂停自动重启，请排查后手动重启。");
        }

        internal ExpressSample Sample()
        {
            if (_process == null || _process.HasExited) return new(key, 0, 0, 0, Requests, Sites.All(service.IsStopped) ? "已停止" : _recovery.Paused ? "频繁失败，已暂停" : "等待重启")
                { LimitMb = Limit, PeakMb = Watch.PeakMb, RecycleInfo = LastRecycle };
            var now = DateTime.UtcNow;
            var cpu = _process.TotalProcessorTime;
            var usage = (cpu - _cpu).TotalSeconds / Math.Max(0.001, (now - _lastSample).TotalSeconds) / Environment.ProcessorCount;
            _lastSample = now;
            _cpu = cpu;
            return new(key, _process.Id, Math.Round(Math.Min(100, usage * 100), 1),
                _process.PrivateMemorySize64 / 1048576, Requests, _failures > 0 ? "探测异常" : "运行中")
            {
                LimitMb = Limit, PeakMb = Math.Max(Watch.PeakMb, _process.PrivateMemorySize64 / 1048576), WorkingSetMb = _process.WorkingSet64 / 1048576,
                RecycleInfo = (Watch.ChangeMb is long delta ? $"近 5 分钟 {delta:+0;-0;0} MB   " : "") +
                    (Watch.Trend.SecondsLeft is int eta && eta > 0 && eta <= 3600
                        ? $"趋势 +{Watch.Trend.MbPerMinute:F1} MB/分，约 {Math.Ceiling(eta / 60d)} 分钟达限   " : "") +
                    (Deferred ? "上次回收后降幅不足 5%，暂缓重复回收   " : "") +
                    LastRecycle + (Watch.State == ExpressPressure.Normal ? "" : "  ·  已达上限的 90% 或以上"),
                Ports = Members.Where(a => !service.IsStopped(a.Owner!)).ToDictionary(a => a.Backend, Port)
            };
        }
    }
}
