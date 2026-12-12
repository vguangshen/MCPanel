using System.Windows.Threading;

namespace MCPanel;

internal sealed record RemoteNotice(string Title, string Message, bool Active);

internal sealed class RemoteSessionTracker
{
    private int _sessions;

    internal RemoteNotice? Observe(int? count, DateTime now)
    {
        if (count is null or < 0 || count == _sessions) return null;
        var previous = _sessions;
        _sessions = count.Value;
        if (_sessions > previous)
            return new("远程协助已接入", $"{now:HH:mm}  ·  当前有 {_sessions} 个远程会话。\n若非本人授权，点击此处进入远程协助并停止服务。", true);
        return _sessions == 0 ? new("远程协助已结束", $"{now:HH:mm}  ·  所有远程会话均已断开。", false) : null;
    }
}

// Owned by the interactive tray, independent of the lifetime of MainWindow.
internal sealed class RemoteSessionMonitor : IDisposable
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(4) };
    private readonly CancellationTokenSource _stop = new();
    private readonly RemoteSessionTracker _tracker = new();
    private readonly Action<RemoteNotice> _show;
    private bool _busy;

    internal RemoteSessionMonitor(Action<RemoteNotice> show)
    {
        _show = show;
        _timer.Tick += Tick;
        _timer.Start();
    }

    private async void Tick(object? sender, EventArgs args)
    {
        if (_busy || _stop.IsCancellationRequested) return;
        _busy = true;
        var token = _stop.Token;
        try
        {
            var count = await Task.Run(() => RustDeskService.ReadSessionCountAsync(token), token);
            if (!token.IsCancellationRequested && _tracker.Observe(count, DateTime.Now) is { } notice)
                _show(notice);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { System.Diagnostics.Trace.TraceWarning("远程协助状态读取失败：" + error.Message); }
        finally { _busy = false; }
    }

    public void Dispose()
    {
        _timer.Stop();
        _timer.Tick -= Tick;
        _stop.Cancel();
        _stop.Dispose();
    }
}
