using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;
using static MCPanel.ExpressConfiguration;

namespace MCPanel;

public partial class ExpressPage : UserControl
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private ExpressConfiguration _settings = new();
    private string _revision = "";
    private bool _loaded;
    private bool _busy;

    public ExpressPage()
    {
        InitializeComponent();
        DisplayTraffic(null);
        _timer.Tick += (_, _) => Refresh();
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) { _timer.Stop(); ClearSamples(); return; }
            if (!_loaded) Reload(this, new RoutedEventArgs());
            else Discover();
            Refresh();
            _timer.Start();
        };
    }

    private void ShowSettings(ExpressConfiguration value)
    {
        _settings = value;
        _loaded = true;
        UpdateOverview();
        Discover();
    }

    private sealed record SiteRow(ExpressSite Site, string Name, string Details, string Folder);

    private HashSet<int> _stopped = new();

    private async void SiteAction(object sender, RoutedEventArgs e)
    {
        if (_busy || sender is not Button { Tag: string action, DataContext: SiteRow row } button) return;
        try
        {
            if (action == "copy")
            {
                if (_settings.Sites.Count >= 256) throw new IOException("最多支持 256 个网站。");
                var copy = row.Site.Copy(_settings.Sites);
                _settings.Sites.Add(copy);
                UpdateOverview();
                Feedback.Text = $"已复制为 {copy.Name}，共用网站文件，保存前可编辑目录。";
                return;
            }
            _busy = true;
            IsEnabled = false;
            if (action is "ports" or "access")
            {
                var report = await Task.Run(() => action == "ports" ? ExpressDiagnostics.Ports(row.Site) : ExpressDiagnostics.Access(row.Site));
                MessageBox.Show(report, row.Name + " · " + button.Content);
                return;
            }
            if (!ExpressInstaller.Running || row.Site.Port == 0 || Parse(Read()).Serialize() != _settings.Serialize())
                throw new IOException("请先保存并应用网站配置，确认 Plus 服务正在运行。");
            Feedback.Text = $"正在{button.Content} {row.Name}…";
            if ((action is "restart" or "stop" || action == "recycle" && row.Site.DirectNginx && !row.Site.Rolling) &&
                !PanelDialogService.Confirm(Window.GetWindow(this), $"{button.Content}网站",
                    $"确认{button.Content}“{row.Name}”？该站点当前请求和长连接会中断。"))
            {
                Feedback.Text = "已取消。";
                return;
            }
            await ExpressInstaller.ExecuteAsync(action, _settings, _revision, row.Site.Port);
            Feedback.Text = $"{row.Name} 已{button.Content}。";
        }
        catch (Exception error) { Feedback.Text = error.Message; }
        finally { _busy = false; IsEnabled = true; Refresh(); }
    }

    private void UpdateOverview()
    {
        SiteCount.Text = $"网站  ·  {_settings.Sites.Count}";
        Empty.Visibility = _settings.Sites.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Sites.ItemsSource = _settings.Sites.Select(s => new SiteRow(s, s.Name,
            $"{(_stopped.Contains(s.Port) ? "已停止 · " : "")}{(s.DirectNginx ? "Nginx 直连" : s.Isolated ? "独立" : "共享")} · {(s.Port == 0 ? "自动分配端口" : "端口 " + s.Port)}   ·   {(s.LocalOnly ? "仅本机" : s.Publish ? "全局域名 /" + s.Name + "/" : s.DirectNginx ? "本机入口" : "允许外部访问")}   ·   {s.Applications.Count} 个应用" + (s.Applications.Any(a => a.ProductId != null) ? $" · {s.Applications.Count(a => a.ProductId != null)} 个产品" : ""),
            s.Applications.FirstOrDefault(a => a.Path == "/")?.Folder ?? "未设置根目录")).ToArray();
        var recycle = _settings.RecycleMinutes == 0 ? "未启用定时回收" : $"每 {_settings.RecycleMinutes} 分钟回收";
        Policy.Text = $"默认单进程上限 {_settings.MemoryMb} MB   ·   每 {_settings.HealthSeconds} 秒探测   ·   {recycle}";
    }

    private void Reload(object sender, RoutedEventArgs e)
    {
        try
        {
            var text = Read();
            _revision = FileUtil.Sha256Hex(text);
            ShowSettings(Parse(text));
            Feedback.Text = "应用配置时会重启 IIS Express Plus。";
        }
        catch (Exception error) { Feedback.Text = error.Message; }
    }

    private int _scanVersion;
    private async void Discover()
    {
        var version = ++_scanVersion;
        Import.Content = "导入网站";
        try
        {
            var paths = ExpressSiteDiscovery.Locations(ComponentPaths.ApplicationRoot,
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)).ToArray();
            var snapshot = Parse(_settings.Serialize());
            var result = await Task.Run(() => ExpressSiteDiscovery.Scan(paths, snapshot, SystemProbe.GetActiveTcpPorts()));
            if (version == _scanVersion && result.Candidates.Count > 0)
                Import.Content = $"导入网站 ({result.Candidates.Count})";
        }
        catch (Exception error) { if (version == _scanVersion) Feedback.Text = error.Message; }
    }

    private void Edit(ExpressEditor mode, int index = -1)
    {
        if (_busy) return;
        var owner = (MainWindow)Window.GetWindow(this);
        var dialog = new ExpressSettingsDialog(_settings, mode, index) { Owner = owner };
        PanelThemeService.Apply(owner.IsDarkThemeActive, dialog.Resources);
        if (dialog.ShowDialog() != true) return;
        var count = dialog.Draft.Sites.Count - _settings.Sites.Count;
        ShowSettings(dialog.Draft);
        Feedback.Text = (mode == ExpressEditor.Import ? $"已载入 {count} 个网站。" : "配置已修改。") + "安装或保存并应用后生效。";
    }

    private async void MigrateProducts(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _busy = true;
        IsEnabled = false;
        try
        {
            var draft = _settings.CloneDraft();
            var count = await Task.Run(() => ExpressProductMigration.Prepare(draft,
                ProductDeploymentService.LoadIisDeploymentInfos(),
                Path.Combine(Environment.SystemDirectory, "inetsrv", "config", "applicationHost.config")));
            if (count > 0) ShowSettings(draft);
            Feedback.Text = count == 0 ? "没有待迁移的 IIS 产品。" :
                $"已载入 {count} 个产品。保存并应用后切换入口，原 IIS 绑定保留。";
        }
        catch (Exception error) { Feedback.Text = error.Message; }
        finally { IsEnabled = true; _busy = false; }
    }

    private void NewSite(object sender, RoutedEventArgs e) => Edit(ExpressEditor.Site);
    private void EditPolicy(object sender, RoutedEventArgs e) => Edit(ExpressEditor.Policy);
    private void ImportSites(object sender, RoutedEventArgs e) => Edit(ExpressEditor.Import);
    private void EditSite(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: SiteRow row }) Edit(ExpressEditor.Site, _settings.Sites.IndexOf(row.Site));
    }

    private void DeleteSite(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: SiteRow row } ||
            !PanelDialogService.Confirm(Window.GetWindow(this), "移除网站", $"从配置中移除“{row.Name}”？网站文件将保留。")) return;
        _settings.Sites.Remove(row.Site);
        UpdateOverview();
        Discover();
        Feedback.Text = "已从配置中移除网站，保存并应用后生效。";
    }

    private void Refresh()
    {
        if (_busy) return;
        try
        {
            var installed = ExpressInstaller.Installed;
            var running = installed && ExpressInstaller.Running;
            var detected = !installed && ExpressInstaller.Detected;
            DisplayServiceState(installed, running, detected, ExpressInstaller.Managed);
            var stopped = running && File.Exists(ExpressService.StoppedFile)
                ? JsonSerializer.Deserialize<int[]>(ReadSnapshot(ExpressService.StoppedFile)) ?? [] : Array.Empty<int>();
            if (!_stopped.SetEquals(stopped)) { _stopped = stopped.ToHashSet(); UpdateOverview(); }
            if (!running)
            {
                ClearSamples();
                Summary.Text = detected ? "已发现本地 IIS Express。点击一键修复补齐服务，校验通过后无需下载。"
                    : installed ? "一键修复将检查本地文件并重新启动服务。"
                    : "安装时从微软下载 IIS Express 10，使用独立的 Windows 服务账户。";
                return;
            }
            if (!File.Exists(Status) || DateTime.UtcNow - File.GetLastWriteTimeUtc(Status) > TimeSpan.FromSeconds(12))
            {
                ClearSamples();
                Summary.Text = "正在等待进程采样…";
                return;
            }
            var samples = JsonSerializer.Deserialize<ExpressSample[]>(ReadSnapshot(Status))!;
            ExpressTrafficSample? traffic = null;
            var path = ExpressTraffic.FilePath;
            if (File.Exists(path) && DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < TimeSpan.FromSeconds(12))
            {
                try { traffic = JsonSerializer.Deserialize<ExpressTrafficSample>(ReadSnapshot(path)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
            }
            DisplaySamples(samples, traffic);
        }
        catch (Exception error) { ClearSamples(); Summary.Text = error.Message; }
    }

    internal void DisplayServiceState(bool installed, bool running, bool detected, bool managed)
    {
        Install.Content = installed || detected ? "一键修复" : "一键安装";
        Remove.IsEnabled = managed;
        State.Text = running ? "运行中" : installed ? "已停止" : detected ? "待修复" : "未安装";
        StateDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty,
            running ? "MemoryBrush" : detected ? "WarningTextBrush" : "MutedBrush");
    }

    private readonly Queue<double[]> _history = new();

    private void ClearSamples()
    {
        _history.Clear();
        Workers.Text = Cpu.Text = Memory.Text = Requests.Text = "—";
        WorkersTrend.Visibility = CpuTrend.Visibility = MemoryTrend.Visibility = RequestsTrend.Visibility = Visibility.Collapsed;
        Processes.ItemsSource = null;
        RequestTitle.Text = "执行中请求";
        DisplayTraffic(null);
    }

    internal sealed record Metric(string Label, string Value, string Description, bool Alert = false);

    private void DisplayTraffic(ExpressTrafficSample? sample)
    {
        var incomplete = sample?.SilentSites > 0;
        string Number(long? count) => incomplete && count == 0 ? "—" : count?.ToString("N0") ?? "—";
        static string Milliseconds(double? value) => value.HasValue ? $"{value:0.#} ms" : "—";
        static string Uptime(long? seconds)
        {
            if (!seconds.HasValue) return "—";
            var span = TimeSpan.FromSeconds(seconds.Value);
            if (span.Days > 0) return $"{span.Days} 天 {span.Hours} 小时";
            if (span.Hours > 0) return $"{span.Hours} 小时 {span.Minutes} 分";
            return $"{span.Minutes} 分 {span.Seconds} 秒";
        }
        var today = sample?.Day == DateTime.Today ? sample : null;
        TrafficRows.ItemsSource = new Metric[]
        {
            new("当前在线连接", Number(sample?.Connections), "Plus 入口已建立的 TCP 连接，加上直连活动请求对应的 Nginx 连接。包含长连接，不等于登录人数。"),
            new("排队请求（Plus）", sample?.Queued.ToString("N0") ?? "—", "Plus 已接收、等待调度的请求，不含 HTTP.sys 和 Nginx 内部队列。"),
            new("WebSocket 长连接", Number(sample?.WebSockets), "Plus 握手成功后计数，直连按 Upgrade 请求估算。"),
            new("SSE 长连接", Number(sample?.Streams), "Plus 按响应类型统计，直连按 Accept: text/event-stream 估算。"),
            new("每秒请求量", sample == null || incomplete && sample.Rate == 0 ? "—" : $"{sample.Rate:N1} /s", "最近 10 秒内开始处理的请求数折算为每秒平均值。"),
            new("连续运行时间", Uptime(sample?.UptimeSeconds), "从 Plus 服务本次启动开始计算，单独回收网站不会重置。"),
            new("平均响应时间", Milliseconds(sample?.AverageMs), "最近 60 秒内完成的普通请求，最多保留最新 8192 个样本。"),
            new("P95 响应时间", Milliseconds(sample?.P95Ms), "同一批样本中，至少 95% 的请求耗时不超过此值。"),
            new("今日 500 错误", Number(today?.Errors500), "按服务器本地日期累计 HTTP 500 响应。", today?.Errors500 > 0),
            new("今日 502 / 504 错误", Number(today?.GatewayErrors), "Plus 转发和 Nginx 直连的 HTTP 502、504 合计。", today?.GatewayErrors > 0)
        };
        ResyncMonitor.Visibility = sample?.DirectSites > 0 ? Visibility.Visible : Visibility.Collapsed;
        TrafficState.SetResourceReference(TextBlock.ForegroundProperty, incomplete ? "WarningTextBrush" : "TextBrush");
        TrafficState.Text = sample == null ? "等待流量采样。" :
            incomplete ? (sample.MonitorIssue ?? "直连监控尚未收到事件，请检查 Nginx 配置。") + " · 统计不完整" :
            sample.RequestsSinceStart == null ? "当前服务尚未启用监控自检。" :
            (sample.DirectSites > 0 ? $"直连监控已接通 · 直连 {sample.DirectRequests:N0} 次 · " : "") +
            $"启动以来共 {sample.RequestsSinceStart:N0} 次请求" +
            (sample.LastRequest.HasValue ? $" · 最近 {sample.LastRequest:HH:mm:ss}" : "");
        TrafficHint.Text = sample == null ? "升级后请确认 Plus 服务已更新。" :
            "请求量取近 10 秒，耗时取近 60 秒，长连接不计入耗时。" +
            (sample.DirectSites > 0 ? "直连长连接按请求头估算。" : "") +
            (incomplete ? "“—”表示没有可靠数据。" : "");
    }

    internal void DisplaySamples(ExpressSample[] samples, ExpressTrafficSample? traffic = null)
    {
        var values = new double[] { samples.Count(s => s.Pid != 0), samples.Sum(s => s.Cpu),
            samples.Sum(s => s.Memory), traffic?.Executing ?? samples.Sum(s => s.Requests) };
        RequestTitle.Text = traffic == null ? "Plus 转发中" : "执行中请求";
        RequestTitle.ToolTip = traffic == null ? "旧版采样仅包含经过 Plus 的请求和长连接。" :
            "正在处理的普通请求，不含已识别的 WebSocket 和 SSE 长连接。";
        DisplayTraffic(traffic);
        Summary.Text = "全部工作进程合计，每 2 秒刷新一次。";
        Workers.Text = values[0].ToString("0");
        Cpu.Text = $"{values[1]:F1}%";
        Memory.Text = $"{values[2]:0} MB";
        Requests.Text = traffic?.SilentSites > 0 && values[3] == 0 ? "—" : values[3].ToString("0");
        if (traffic?.SilentSites > 0) Summary.Text = "直连监控数据不完整，请展开“更多实时指标”查看原因。";
        Processes.ItemsSource = samples;
        _history.Enqueue(values);
        if (_history.Count > 30) _history.Dequeue();
        if (_history.Count < 2) return;
        var charts = new[] { WorkersTrend, CpuTrend, MemoryTrend, RequestsTrend };
        for (var column = 0; column < charts.Length; column++)
        {
            var peak = Math.Max(1, _history.Max(row => row[column]));
            charts[column].Points = new System.Windows.Media.PointCollection(_history.Select((row, index) =>
                new Point(1 + index * 82d / (_history.Count - 1), 20 - row[column] * 18 / peak)));
            charts[column].Visibility = column == 3 && Requests.Text == "—" ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    private void CheckInputs() => Parse(_settings.Serialize()).ValidateAndAssign(new(), _ => true);

    private void Backup(object sender, RoutedEventArgs e)
    {
        try
        {
            CheckInputs();
            var dialog = new SaveFileDialog { Filter = "IIS Express Plus 配置|*.json", FileName = $"Express-{DateTime.Now:yyyyMMdd-HHmm}.json" };
            if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
            if (MySqlOwnership.IsSameOrUnder(dialog.FileName, Root)) throw new IOException("请将备份保存到组件目录之外。");
            AtomicFile.WriteAllText(dialog.FileName, _settings.Serialize());
            Feedback.Text = "已备份站点与进程设置，网站文件需单独保存。";
        }
        catch (Exception error) { Feedback.Text = error.Message; }
    }

    private void Restore(object sender, RoutedEventArgs e)
    {
        try
        {
            var dialog = new OpenFileDialog { Filter = "IIS Express Plus 配置|*.json" };
            if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
            var value = Parse(File.ReadAllText(dialog.FileName));
            Parse(value.Serialize()).ValidateAndAssign(new(), _ => true, requireFolders: false);
            ShowSettings(value);
            Feedback.Text = "已载入备份，检查目录和端口后点击保存并应用。";
        }
        catch (Exception error) { Feedback.Text = error.Message; }
    }

    private async void SyncMonitor(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        try
        {
            _busy = true;
            IsEnabled = false;
            Feedback.Text = "正在同步已保存的 Nginx 规则，Plus 继续运行…";
            await ExpressInstaller.ExecuteAsync("monitor", new ExpressConfiguration(), _revision);
            Feedback.Text = "Nginx 入口验证通过，请等待直连监控自检。";
        }
        catch (Exception error)
        {
            Feedback.Text = error.Message;
            MessageBox.Show(Window.GetWindow(this), error.Message + "\n\n详细日志：日志 → IIS Express Plus → express-install.log",
                "监控同步失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { _busy = false; IsEnabled = true; Refresh(); }
    }

    private async void Apply(object sender, RoutedEventArgs e)
    {
        if (_busy || sender is not Button { Tag: string action }) return;
        if (action == "remove" && MessageBox.Show(Window.GetWindow(this),
            "卸载 IIS Express Plus 并清除服务、端口授权、配置和日志？网站文件将保留。", "卸载确认",
            MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        try
        {
            if (action != "remove") CheckInputs();
            _busy = true;
            IsEnabled = false;
            Feedback.Text = action == "install" ? "正在校验本地文件，必要时下载微软安装包并修复服务…" : "正在应用更改…";
            await ExpressInstaller.ExecuteAsync(action, _settings, _revision);
            Reload(this, e);
            var synced = action != "remove" || await NginxProductProxyService.TrySyncAsync(forceRender: true);
            if (Window.GetWindow(this) is MainWindow owner) owner.RefreshProductBindings();
            Feedback.Text = synced ? action == "remove" ? "已卸载。" : "配置已生效。" : "服务已更新，Nginx 同步失败，请查看日志。";
            if (action != "remove" && _settings.Sites.Any(s => s.DirectNginx))
            {
                var routes = NginxRuntimeManager.LoadOptions()?.Rules;
                var missing = _settings.Sites.Where(s => s.DirectNginx && routes?.Any(r => r.Enabled &&
                    Uri.TryCreate(r.ProxyTarget, UriKind.Absolute, out var uri) && uri.IsLoopback &&
                    uri.Scheme == "http" && uri.Port == s.Port) != true).Select(s => s.Name).ToArray();
                if (missing.Length > 0)
                    Feedback.Text = "已保存，以下网站尚无启用的 Nginx 规则，请关联网站入口端口：" + string.Join("、", missing);
            }
        }
        catch (Exception error)
        {
            Feedback.Text = error.Message;
            if (error.Message.Contains("Nginx"))
                MessageBox.Show(Window.GetWindow(this), error.Message + "\n\n详细日志：日志 → IIS Express Plus → express-install.log",
                    "配置未生效", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { _busy = false; IsEnabled = true; Refresh(); }
    }
}
