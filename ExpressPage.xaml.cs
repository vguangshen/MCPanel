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

    private void UpdateOverview()
    {
        SiteCount.Text = $"网站  ·  {_settings.Sites.Count}";
        Empty.Visibility = _settings.Sites.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Sites.ItemsSource = _settings.Sites.Select(s => new SiteRow(s, s.Name,
            $"{(s.Port == 0 ? "自动分配端口" : "端口 " + s.Port)}   ·   {(s.LocalOnly ? "仅本机" : s.Publish ? "全局域名 /" + s.Name + "/" : "允许外部访问")}   ·   {s.Applications.Count} 个应用",
            s.Applications.FirstOrDefault(a => a.Path == "/")?.Folder ?? "未设置根目录")).ToArray();
        var recycle = _settings.RecycleMinutes == 0 ? "未启用定时回收" : $"每 {_settings.RecycleMinutes} 分钟回收";
        Policy.Text = $"单进程上限 {_settings.MemoryMb} MB   ·   每 {_settings.HealthSeconds} 秒探测   ·   {recycle}";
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
            var samples = JsonSerializer.Deserialize<ExpressSample[]>(File.ReadAllText(Status))!;
            DisplaySamples(samples);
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
    }

    internal void DisplaySamples(ExpressSample[] samples)
    {
        var values = new double[] { samples.Count(s => s.Pid != 0), samples.Sum(s => s.Cpu),
            samples.Sum(s => s.Memory), samples.Sum(s => s.Requests) };
        Summary.Text = "全部工作进程合计，每 2 秒刷新一次。";
        Workers.Text = values[0].ToString("0");
        Cpu.Text = $"{values[1]:F1}%";
        Memory.Text = $"{values[2]:0} MB";
        Requests.Text = values[3].ToString("0");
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
            charts[column].Visibility = Visibility.Visible;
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
            var synced = await NginxProductProxyService.TrySyncAsync();
            Feedback.Text = synced ? action == "remove" ? "已卸载。" : "配置已生效。" : "服务已更新，Nginx 同步失败，请查看日志。";
        }
        catch (Exception error) { Feedback.Text = error.Message; }
        finally { _busy = false; IsEnabled = true; Refresh(); }
    }
}
