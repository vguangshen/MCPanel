using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;

namespace MCPanel;

// Probe the actual HTTP listener and wait for the matching local syslog event.
// A check never reaches an application and is not counted as business traffic.
internal sealed class DirectTrafficCheck
{
    private sealed record Pending(string Id, TaskCompletionSource<bool> Received);
    private readonly ConcurrentDictionary<int, Pending> _pending = new();
    internal readonly ConcurrentDictionary<int, string> Issues = new();
    internal readonly ConcurrentDictionary<int, string> Unavailable = new();
    private readonly Dictionary<int, string> _sites = new();

    internal void Register(ExpressSite site)
    {
        _sites[site.Port] = site.Name;
        Issues[site.Port] = "正在检查直连监控";
    }

    internal string? Message(int port)
    {
        if (!Unavailable.TryGetValue(port, out var issue) && !Issues.TryGetValue(port, out issue)) return null;
        return $"{_sites[port]}（{port}）：{issue}";
    }

    private static NginxProxyRule? Rule(NginxRuntimeOptions options, int port) =>
        options.EnabledRules.FirstOrDefault(r => Uri.TryCreate(r.ProxyTarget, UriKind.Absolute, out var uri)
            && uri.IsLoopback && uri.Scheme == "http" && uri.Port == port);

    private static bool Configured(string config, int port) =>
        config.Contains($"location = /.__mcgo_traffic_{port} ") &&
        config.Contains($"127.0.0.1:{port},tag=mcgo mcgo_probe;") &&
        config.Contains($"127.0.0.1:{port},tag=mcgo mcgo_begin;") &&
        config.Contains($"127.0.0.1:{port},tag=mcgo mcgo_end;");

    private static string Read(string executable) =>
        ExpressConfiguration.ReadSnapshot(Path.Combine(Path.GetDirectoryName(executable)!, "conf", "nginx.conf"));

    internal static bool NeedsUpgrade(string executable, NginxRuntimeOptions options, ExpressConfiguration sites)
    {
        var ports = sites.Sites.Where(s => s.DirectNginx && Rule(options, s.Port) != null).Select(s => s.Port).ToArray();
        if (ports.Length == 0) return false;
        var config = Read(executable);
        // Only migrate panel-generated files. Keep third-party nginx.conf untouched.
        return config.Contains("include custom/http-*.conf;") && config.Contains("if ($uri = /.__mcgo_") &&
            ports.Any(p => !Configured(config, p));
    }

    internal void Receive(int port, string id)
    {
        if (_pending.TryGetValue(port, out var current) && current.Id == id)
            current.Received.TrySetResult(true);
    }

    internal async Task RunAsync(CancellationToken token)
    {
        if (_sites.Count == 0) return;
        while (!token.IsCancellationRequested)
        {
            try
            {
                var executable = new ComponentLocator().FindNginxExecutable();
                if (executable == null)
                {
                    foreach (var port in _sites.Keys) Issues[port] = "未找到 Nginx";
                }
                else await CheckAsync(NginxRuntimeManager.LoadOptions() ?? new(), Read(executable), token);
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                foreach (var port in _sites.Keys) Issues[port] = "无法读取 Nginx 配置，请查看服务日志";
                PanelLog.WriteThrottled(ExpressTelemetry.ServiceLog, "直连监控自检失败", ex);
            }
            await Task.Delay(Issues.IsEmpty ? 30000 : 10000, token);
        }
    }

    internal async Task CheckAsync(NginxRuntimeOptions options, string config, CancellationToken token)
    {
        using var client = new HttpClient(new HttpClientHandler
            { UseProxy = false, AllowAutoRedirect = false, UseCookies = false }) { Timeout = TimeSpan.FromSeconds(3) };
        using var gate = new SemaphoreSlim(8);
        await Task.WhenAll(_sites.Keys.Select(async port =>
        {
            if (Unavailable.ContainsKey(port)) return;
            if (Rule(options, port) is not { } rule)
            {
                Issues[port] = $"没有启用的代理规则，请将目标设为 127.0.0.1:{port}";
                return;
            }
            if (!Configured(config, port))
            {
                Issues[port] = "Nginx 缺少监控配置，请重新保存代理规则";
                return;
            }
            await gate.WaitAsync(token);
            try
            {
                var pending = new Pending(Guid.NewGuid().ToString("N"),
                    new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
                _pending[port] = pending;
                using var request = new HttpRequestMessage(HttpMethod.Head,
                    $"http://127.0.0.1:{rule.ListenPort}/.__mcgo_traffic_{port}");
                request.Headers.Host = rule.ServerName is "" or "_" ? "localhost" : rule.ServerName;
                request.Headers.Add("X-Mcgo-Probe", pending.Id);
                request.Headers.ConnectionClose = true;
                using var reply = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
                if (reply.StatusCode != HttpStatusCode.NoContent)
                    Issues[port] = $"Nginx {rule.ListenPort} 返回 HTTP {(int)reply.StatusCode}，请核对域名并重载配置";
                else if (await Task.WhenAny(pending.Received.Task, Task.Delay(1500, token)) != pending.Received.Task)
                    Issues[port] = $"Nginx 已响应，但本机 UDP {port} 未收到回执";
                else Issues.TryRemove(port, out _);
            }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                Issues[port] = $"无法访问 Nginx 入口 {rule.ListenPort}，请检查监听和域名";
            }
            finally
            {
                _pending.TryRemove(port, out _);
                gate.Release();
            }
        }));
    }
}
