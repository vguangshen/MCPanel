using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.ServiceProcess;
using System.Text.Json;
using static MCPanel.ExpressConfiguration;

namespace MCPanel;

internal sealed record ExpressSample(string Group, int Pid, double Cpu, long Memory, int Requests, string State);

internal sealed class ExpressService : ServiceBase
{
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<int, ExpressSite> _sites = new();
    private readonly Dictionary<string, Worker> _workers = new();
    private readonly HttpClient _client = new(new HttpClientHandler
    {
        UseProxy = false, AllowAutoRedirect = false, UseCookies = false
    }) { Timeout = TimeSpan.FromMinutes(10) };
    private readonly ExpressWorkerJob _job = new();
    private Task? _monitor;

    public ExpressService()
    {
        ServiceName = ExpressInstaller.Name;
        CanShutdown = true;
    }

    private static void Log(string text, Exception? error = null) =>
        PanelLog.Write(Path.Combine(Logs, "service.log"), text, error);

    protected override void OnStart(string[] args)
    {
        RequestAdditionalTime(120000);
        StartWorkers(Parse(Read()), "+");
    }

    internal void StartWorkers(ExpressConfiguration settings, string host)
    {
        try
        {
            foreach (var site in settings.Sites)
            {
                _listener.Prefixes.Add($"http://{host}:{site.Port}/");
                _sites.Add(site.Port, site);
            }
            // The monitor starts and retries each group independently.
            foreach (var group in settings.Apps.GroupBy(app => app.Key))
            {
                var worker = new Worker(_job, group.Key, group.First().Bits, group.Select(app => app.Backend).ToArray());
                _workers.Add(group.Key, worker);
            }
            if (_sites.Count > 0)
            {
                _listener.Start();
                _ = AcceptAsync();
            }
            _monitor = Task.Run(() => MonitorAsync(settings, _stop.Token));
            Log($"已启动 {_sites.Count} 个网站，{_workers.Count} 个共享进程。");
        }
        catch (Exception error)
        {
            Log("启动失败", error);
            OnStop();
            throw;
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
        try { _monitor?.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
        catch (Exception error) { Log("停止采样失败", error); }
        try { foreach (var worker in _workers.Values) worker.Stop(); }
        finally { _job.Dispose(); }
        Log("服务停止。");
    }

    private async Task MonitorAsync(ExpressConfiguration settings, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                await Task.WhenAll(_workers.Values.Select(worker => worker.CheckAsync(settings, token)));
                AtomicFile.WriteAllText(Status, JsonSerializer.Serialize(_workers.Values.Select(worker => worker.Sample())));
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
                _ = ForwardAsync(context);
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
        var response = context.Response;
        var request = context.Request;
        Worker? worker = null;
        try
        {
            var site = _sites[request.LocalEndPoint.Port];
            if (site.LocalOnly && !IPAddress.IsLoopback(request.RemoteEndPoint.Address))
            {
                response.StatusCode = 403;
                return;
            }
            var url = request.Url!;
            var app = Match(site, url.AbsolutePath);
            worker = _workers[app.Key];
            Interlocked.Increment(ref worker.Requests);
            var target = new Uri($"http://localhost:{app.Backend}{url.PathAndQuery}");
            ServicePointManager.FindServicePoint(target, null).ConnectionLimit = 256;
            using var message = new HttpRequestMessage(new HttpMethod(request.HttpMethod), target);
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
            using var result = await _client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, _stop.Token);
            response.StatusCode = (int)result.StatusCode;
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
            if (request.HttpMethod != "HEAD") await result.Content.CopyToAsync(response.OutputStream);
        }
        catch (Exception error)
        {
            if (!_stop.IsCancellationRequested) Log("请求转发失败：" + error.Message);
            try { response.StatusCode = 502; } catch { response.Abort(); }
        }
        finally
        {
            if (worker != null) Interlocked.Decrement(ref worker.Requests);
            try { response.Close(); } catch { }
        }
    }

    private sealed class Worker(ExpressWorkerJob job, string key, int bits, int[] ports)
    {
        private Process? _process;
        private DateTime _started;
        private DateTime _nextProbe;
        private DateTime _retry;
        private DateTime _lastSample;
        private TimeSpan _cpu;
        private int _failures;
        private int _attempts;
        internal int Requests;

        private void Start()
        {
            var home = Path.Combine(Root, "groups", key);
            var config = Path.Combine(home, "config", "applicationhost.config");
            var info = new ProcessStartInfo(Path.Combine(Bin(bits), "iisexpress.exe"),
                $"/config:\"{config}\" /apppool:Plus /userhome:\"{home}\" /systray:false")
            {
                WorkingDirectory = Bin(bits), UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            info.EnvironmentVariables["TEMP"] = info.EnvironmentVariables["TMP"] = Path.Combine(Logs, key);
            Directory.CreateDirectory(Path.Combine(Logs, key));
            _process = Process.Start(info) ?? throw new InvalidOperationException("无法创建 IIS Express 进程。");
            try { job.Add(_process); }
            catch { Stop(); throw; }
            _process.ErrorDataReceived += (_, line) => { if (line.Data != null) Log(key + " " + line.Data); };
            _process.OutputDataReceived += (_, line) =>
            {
                if (line.Data?.IndexOf("error", StringComparison.OrdinalIgnoreCase) >= 0) Log(key + " " + line.Data);
            };
            _process.BeginErrorReadLine();
            _process.BeginOutputReadLine();
            _lastSample = _started = DateTime.UtcNow;
            _cpu = TimeSpan.Zero;
            _nextProbe = _started.AddSeconds(10);
            _failures = 0;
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
        }

        internal async Task CheckAsync(ExpressConfiguration settings, CancellationToken token)
        {
            try
            {
                var now = DateTime.UtcNow;
                if (_process == null)
                {
                    if (now >= _retry) Start();
                    return;
                }
                _process.Refresh();
                string? cause = null;
                if (_process.HasExited) cause = $"进程退出 {_process.ExitCode}";
                else if (_process.PrivateMemorySize64 > settings.MemoryMb * 1048576L) cause = "内存超限";
                else if (settings.RecycleMinutes > 0 && now >= _started.AddMinutes(settings.RecycleMinutes)) cause = "定时回收";
                else if (now >= _nextProbe)
                {
                    _nextProbe = now.AddSeconds(settings.HealthSeconds);
                    using var probe = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
                        { Timeout = TimeSpan.FromSeconds(4) };
                    try
                    {
                        using var reply = await probe.SendAsync(new HttpRequestMessage(HttpMethod.Head,
                            $"http://localhost:{ports[0]}/__mcgo_liveness"), HttpCompletionOption.ResponseHeadersRead, token);
                        _failures = reply.StatusCode == HttpStatusCode.ServiceUnavailable ? _failures + 1 : 0;
                    }
                    catch (Exception) when (!token.IsCancellationRequested) { _failures++; }
                    if (_failures >= 3) cause = "连续三次探测失败";
                }
                if (cause == null)
                {
                    if (now >= _started.AddMinutes(1)) _attempts = 0;
                    return;
                }
                Log($"{key} {cause}，正在重启。");
                Stop();
                if (cause == "定时回收") { _attempts = 0; Start(); }
                else _retry = now + WatchdogRecoveryBudget.GetDelay(_attempts++);
            }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                Log(key + " 重启失败", error);
                _retry = DateTime.UtcNow + WatchdogRecoveryBudget.GetDelay(_attempts++);
            }
        }

        internal ExpressSample Sample()
        {
            if (_process == null || _process.HasExited) return new(key, 0, 0, 0, Requests, "等待重启");
            var now = DateTime.UtcNow;
            var cpu = _process.TotalProcessorTime;
            var usage = (cpu - _cpu).TotalSeconds / Math.Max(0.001, (now - _lastSample).TotalSeconds) / Environment.ProcessorCount;
            _lastSample = now;
            _cpu = cpu;
            return new(key, _process.Id, Math.Round(Math.Min(100, usage * 100), 1),
                _process.PrivateMemorySize64 / 1048576, Requests, _failures > 0 ? "探测异常" : "运行中");
        }
    }
}
