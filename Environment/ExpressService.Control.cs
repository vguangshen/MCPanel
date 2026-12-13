using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Xml.Linq;
using static MCPanel.ExpressConfiguration;

namespace MCPanel;

internal sealed record ExpressOperation(string Id, int Port, string Action, string Revision);

internal sealed partial class ExpressService
{
    private readonly SemaphoreSlim _operations = new(1);
    private readonly ConcurrentDictionary<ExpressSite, bool> _cold = new();
    private readonly Dictionary<ExpressSite, CancellationTokenSource> _sessions = new();
    private readonly HashSet<ExpressSite> _switching = new();
    private bool ServiceMode;
    private string? _lastOperation;
    internal static string CommandFile => Path.Combine(Root, "operation.json");
    internal static string StoppedFile => Path.Combine(Logs, "stopped.json");

    private bool IsStopped(ExpressSite site)
    {
        lock (_sessions) return _sessions.TryGetValue(site, out var current) && current.IsCancellationRequested;
    }

    private CancellationTokenSource? OpenRequest(ExpressSite site)
    {
        lock (_sessions)
        {
            if (_switching.Contains(site)) return null;
            if (!_sessions.TryGetValue(site, out var current)) _sessions.Add(site, current = new());
            return current.IsCancellationRequested ? null : CancellationTokenSource.CreateLinkedTokenSource(current.Token, _stop.Token);
        }
    }

    private static string SharedConfig(ExpressService service, string key, Worker worker)
    {
        var source = Path.Combine(Root, "groups", key, "config", "applicationhost.config");
        var active = Path.Combine(Logs, key, Guid.NewGuid().ToString("N") + ".config");
        Directory.CreateDirectory(Path.GetDirectoryName(active)!);
        var xml = XDocument.Load(source);
        var disabled = worker.Members.Where(a => service.IsStopped(a.Owner!)).Select(a => a.Backend).ToHashSet();
        foreach (var site in xml.Root!.Element("system.applicationHost")!.Element("sites")!.Elements("site").ToArray())
        {
            var id = (int)site.Attribute("id")!;
            if (disabled.Contains(id)) site.Remove();
            else if (worker.Bindings.TryGetValue(id, out var port))
                site.Element("bindings")!.Element("binding")!.SetAttributeValue("bindingInformation", $"*:{port}:localhost");
        }
        AtomicFile.WriteAllText(active, xml.ToString());
        return active;
    }

    private async Task ReadOperationAsync(CancellationToken token)
    {
        if (!File.Exists(CommandFile)) return;
        var command = JsonSerializer.Deserialize<ExpressOperation>(File.ReadAllText(CommandFile))!;
        if (command.Id == _lastOperation || !Guid.TryParseExact(command.Id, "N", out _)) return;
        _lastOperation = command.Id;
        var result = "";
        try
        {
            if (command.Revision != FileUtil.Sha256Hex(Read())) throw new IOException("配置已改变，请重新载入。");
            await ChangeCoreAsync(_sites[command.Port], command.Action, token);
        }
        catch (Exception error) { result = error.Message; Log("网站操作失败", error); }
        AtomicFile.WriteAllText(Path.Combine(Logs, command.Id + ".result"), result);
    }

    internal async Task ChangeSiteAsync(int port, string action, CancellationToken token)
    {
        await _operations.WaitAsync(token);
        try { await ChangeCoreAsync(_sites[port], action, token); }
        finally { _operations.Release(); }
    }

    private async Task ChangeCoreAsync(ExpressSite site, string action, CancellationToken token)
    {
        if (action is not ("start" or "stop" or "restart" or "recycle")) throw new IOException("未知网站操作。");
        var keys = site.Applications.Select(a => a.Key).Distinct().ToArray();
        var stopped = IsStopped(site);
        if (site.Rolling && action == "recycle" && !stopped)
        {
            await RotateAsync(site, "手动回收", token);
            return;
        }
        if (site.Rolling && action is "stop" or "restart")
            foreach (var old in _draining.Where(w => w.Sites.Contains(site)).ToArray())
            {
                old.Stop();
                _draining.Remove(old);
            }
        // Non-rolling direct upstreams use a fixed socket across restarts.
        if (site.DirectNginx && action == "recycle" && !stopped) action = "restart";
        if (action == "recycle" && stopped) throw new IOException("网站已停止，请先启动。");
        var stopping = action == "stop";
        if ((stopping && stopped) || (action == "start" && !stopped && keys.All(k => _workers[k].Alive))) return;

        if (action != "recycle")
        {
            lock (_sessions) _switching.Add(site);
            SetStopped(site, stopping);
        }
        var replacements = new Dictionary<string, Worker>();
        try
        {
            var used = SystemProbe.GetActiveTcpPorts();
            used.UnionWith(_settings.AllocatedPorts);
            foreach (var key in keys)
            {
                var old = _workers[key];
                if (old.Sites.Length == 1 && action != "recycle" || old.Sites.All(IsStopped))
                {
                    old.Stop();
                    if (!stopping)
                    {
                        old.Resume();
                        old.Start();
                        await WaitBindingsAsync(old, token);
                    }
                    continue;
                }
                // IIS Express does not unload one site from a running /apppool process.
                // Start the new group on spare loopback ports and drain the old requests.
                var next = new Worker(this, _job, key, old.Members[0].Bits, old.Members);
                replacements.Add(key, next);
                var spare = 49151;
                foreach (var app in next.Members.Where(a => !IsStopped(a.Owner!)))
                {
                    while (spare >= 18080 && (!used.Add(spare) || !SystemProbe.IsPortAvailable(spare))) spare--;
                    if (spare < 18080) throw new IOException("没有可用的内部端口。");
                    next.Bindings[app.Backend] = spare--;
                }
                next.Start();
                await WaitBindingsAsync(next, token);
            }
        }
        catch
        {
            foreach (var worker in replacements.Values) worker.Stop();
            if (action != "recycle") SetStopped(site, stopped);
            lock (_sessions) _switching.Remove(site);
            throw;
        }
        lock (_sessions)
        {
            _switching.Remove(site);
            foreach (var item in replacements)
            {
                _draining.Add(_workers[item.Key]);
                _workers[item.Key] = item.Value;
            }
        }
        AtomicFile.WriteAllText(StoppedFile, JsonSerializer.Serialize(_sites.Values.Where(IsStopped).Select(s => s.Port)));
        if (!stopping) { _cold[site] = true; TryWarmup(site); }
        Log(site.Name + " " + action);
    }

    private void SetStopped(ExpressSite site, bool stopped)
    {
        CancellationTokenSource? previous;
        lock (_sessions)
        {
            _sessions.TryGetValue(site, out previous);
            var next = new CancellationTokenSource();
            if (stopped) next.Cancel();
            _sessions[site] = next;
        }
        previous?.Cancel();
        previous?.Dispose();
    }

    private async Task WaitBindingsAsync(Worker worker, CancellationToken token)
    {
        var ports = worker.Members.Where(a => !IsStopped(a.Owner!)).Select(worker.Port).ToArray();
        for (var i = 0; i < 80 && worker.Alive; i++)
        {
            var listening = SystemProbe.GetActiveTcpPorts();
            if (ports.All(listening.Contains))
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                limit.CancelAfter(TimeSpan.FromSeconds(8));
                await Task.WhenAll(worker.Members.Where(a => !IsStopped(a.Owner!)).Select(async app =>
                {
                    using var request = new HttpRequestMessage(HttpMethod.Head, $"http://localhost:{worker.Port(app)}{app.Path.TrimEnd('/')}/");
                    request.Headers.ConnectionClose = true;
                    using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);
                    if ((int)response.StatusCode >= 500) throw new IOException($"{app.Owner!.Name} {app.Path} HTTP {(int)response.StatusCode}");
                }));
                return;
            }
            await Task.Delay(125, token);
        }
        throw new IOException("后端启动失败，请检查运行身份、端口和日志。");
    }

    private void TryWarmup(ExpressSite site)
    {
        if (string.IsNullOrWhiteSpace(site.WarmupPath) || IsStopped(site) || !_cold.ContainsKey(site) ||
            !site.Applications.All(a => _workers[a.Key].Alive) || !_cold.TryRemove(site, out _)) return;
        _ = WarmupAsync(site);
    }

    private async Task WarmupAsync(ExpressSite site)
    {
        using var session = OpenRequest(site);
        if (session == null) return;
        session.CancelAfter(TimeSpan.FromSeconds(site.TimeoutSeconds));
        try
        {
            var app = Match(site, site.WarmupPath.Split('?')[0]);
            for (var attempt = 0; attempt < 12; attempt++)
            {
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, $"http://localhost:{_workers[app.Key].Port(app)}{site.WarmupPath}");
                    request.Headers.ConnectionClose = true;
                    using var response = await _client.SendAsync(request,
                        HttpCompletionOption.ResponseHeadersRead, session.Token);
                    if ((int)response.StatusCode < 500 || attempt == 11)
                    {
                        Log($"{site.Name} 预热 HTTP {(int)response.StatusCode}");
                        return;
                    }
                }
                catch (HttpRequestException) when (attempt < 11) { }
                await Task.Delay(500, session.Token);
            }
        }
        catch (Exception error) { if (!_stop.IsCancellationRequested) Log(site.Name + " 预热未完成：" + error.GetType().Name); }
    }
}
