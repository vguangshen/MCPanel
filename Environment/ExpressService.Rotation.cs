using System.IO;
using System.Net.Http;
using System.Net.NetworkInformation;

namespace MCPanel;

internal sealed partial class ExpressService
{
    private ExpressConfiguration _settings = new();
    internal Func<NginxRuntimeOptions?> ReadRoutes = NginxRuntimeManager.LoadOptions;

    private Worker[] DrainedWorkers()
    {
        var now = DateTime.UtcNow;
        HashSet<int>? connected = null;
        if (_draining.Any(w => w.Sites[0].Rolling))
        {
            try
            {
                connected = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections()
                    .Where(c => c.State == TcpState.Established).Select(c => c.LocalEndPoint.Port).ToHashSet();
            }
            catch (Exception error) { PanelLog.WriteThrottled(ExpressTelemetry.ServiceLog, "等待旧连接时无法读取 TCP 状态", error); }
        }
        var critical = _draining.Count != 0 && SystemMemory.AvailableMb() is > 0 and < 256;
        return _draining.Where(w => !w.Alive || (w.Sites[0].Rolling
            ? critical || now >= w.DrainUntil || now >= w.DrainFrom && w.Requests == 0 && connected != null &&
                w.Members.All(a => !connected.Contains(w.Port(a)))
            : w.Requests == 0)).ToArray();
    }

    private async Task RunPlannedRecycleAsync(CancellationToken token)
    {
        // Serialize replacements. CheckAsync runs concurrently and never mutates
        // the routing table. Re-evaluate deferred groups on the next sample.
        var worker = _workers.Values.Where(w => w.Planned != null &&
            (w.Planned == "内存超限" || !w.Sites[0].Rolling || !_draining.Any(d => d.Sites.Contains(w.Sites[0]))))
            .OrderByDescending(w => w.Planned == "内存超限").FirstOrDefault();
        if (worker == null) return;
        var reason = worker.Planned!;
        var site = worker.Sites[0];
        var now = DateTime.UtcNow;
        var hard = reason == "内存超限";
        var detail = $"{worker.Key} {reason}，峰值 {worker.Watch.PeakMb} MB，上限 {worker.Limit} MB";
        Log(detail);
        var exhausted = hard && WatchdogRecoveryBudget.ShouldEscalate(worker.Recycles.AttemptsInWindow(now));
        if (hard && !exhausted) worker.Recycles.Record(now);
        if (site.Rolling && !exhausted && !_draining.Any(w => w.Sites.Contains(site)))
        {
            try
            {
                await RotateAsync(site, reason, token);
                return;
            }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                foreach (var member in _workers.Values.Where(w => w.Sites.Contains(site)))
                    member.NextPlan = DateTime.UtcNow.AddMinutes(5);
                worker.LastRecycle = "平滑回收失败，" + (hard ? "已达上限" : "保留原进程");
                Log(detail + "，" + worker.LastRecycle, error);
            }
        }
        if (site.Rolling && !hard) return;
        token.ThrowIfCancellationRequested();
        try
        {
            worker.Stop();
            if (exhausted)
            {
                worker.LastRecycle = "频繁超限，已暂停自动回收";
                worker.Pause();
                Log(detail + "，" + worker.LastRecycle);
                return;
            }
            worker.Start();
            worker.LastRecycle = $"{DateTime.Now:HH:mm:ss} {reason} · 原端口重启";
        }
        catch (Exception error)
        {
            Log(detail + "，重启失败", error);
            worker.ScheduleRecovery(now);
        }
    }

    private async Task RotateAsync(ExpressSite site, string reason, CancellationToken token)
    {
        if (_draining.Any(w => w.Sites.Contains(site))) throw new IOException("旧进程仍在等待连接结束。");
        var current = site.Applications.Select(a => _workers[a.Key]).Distinct().ToArray();
        var standby = current[0].Bindings.Count == 0;
        if (current.Any(w => !w.Alive || (w.Bindings.Count == 0) != standby))
            throw new IOException("网站进程尚未全部就绪。");
        if (SystemMemory.AvailableMb() < 512L + current.Sum(w => Math.Max(128L, w.Watch.PeakMb)))
            throw new IOException("可用内存不足，无法安全并行启动新进程。");
        var options = ReadRoutes() ?? throw new IOException("无法读取 Nginx 规则。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(26));
        var ct = timeout.Token;
        await ExpressRotation.VerifyAsync(_client, options, site, !standby, ct);
        var next = new Dictionary<string, Worker>();
        try
        {
            foreach (var old in current)
            {
                var replacement = new Worker(this, _job, old.Key, old.Members[0].Bits, old.Members);
                next.Add(old.Key, replacement);
                foreach (var app in old.Members)
                {
                    var port = standby ? app.Standby : app.Backend;
                    if (port is < 18080 or >= 49152 || !SystemProbe.IsPortAvailable(port))
                        throw new IOException($"备用端口 {port} 无效或已占用。");
                    if (standby) replacement.Bindings.Add(app.Backend, port);
                }
                replacement.Start();
            }
            await Task.WhenAll(next.Values.Select(w => WaitBindingsAsync(w, ct)));
            if (!string.IsNullOrWhiteSpace(site.WarmupPath))
            {
                var app = Match(site, site.WarmupPath.Split('?')[0]);
                using var request = new HttpRequestMessage(HttpMethod.Get, $"http://localhost:{next[app.Key].Port(app)}{site.WarmupPath}");
                request.Headers.ConnectionClose = true;
                using var reply = await _client.SendAsync(request, ct);
                if ((int)reply.StatusCode >= 400) throw new IOException($"预热失败 HTTP {(int)reply.StatusCode}");
            }
            if (next.Values.Any(w => !w.ReadyForTraffic()) || SystemMemory.AvailableMb() < 256)
                throw new IOException("新进程退出、超限或系统内存不足。");
            ExpressRotation.Select(site.Port, standby);
            try
            {
                await ExpressRotation.VerifyAsync(_client, options, site, standby, ct);
                if (next.Values.Any(w => !w.ReadyForTraffic())) throw new IOException("新进程未能保持就绪。");
            }
            catch
            {
                ExpressRotation.Select(site.Port, !standby);
                throw;
            }
        }
        catch
        {
            foreach (var candidate in next.Values) candidate.Stop();
            _cold.TryRemove(site, out _);
            throw;
        }
        var now = DateTime.UtcNow;
        lock (_sessions)
        {
            foreach (var old in current)
            {
                old.DrainFrom = now.AddSeconds(5);
                old.DrainUntil = now.AddSeconds(_settings.DrainSeconds);
                _draining.Add(old);
                var active = next[old.Key];
                active.LastRecycle = $"{DateTime.Now:HH:mm:ss} {reason} · 平滑切换";
                active.Recycles = old.Recycles;
                if (reason is "持续高内存" or "预计两分钟内达到上限")
                    active.BeforeRecycleMb = old.Watch.CurrentMb;
                active.NextPressure = now.AddMinutes(5);
                _workers[old.Key] = active;
            }
        }
        _cold.TryRemove(site, out _);
        Log($"{site.Name} {reason}，已切换至 {(standby ? "B" : "A")}，旧连接最多等待 {_settings.DrainSeconds} 秒。");
    }
}
