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
        Bits.ItemsSource = new[] { 64, 32 };
        Versions.ItemsSource = new[] { "v4.0", "v2.0", "None" };
        Modes.ItemsSource = new[] { "Integrated", "Classic" };
        Sites.SelectionChanged += (_, _) => Dispatcher.BeginInvoke(new Action(() => Apps.SelectedIndex = 0));
        _timer.Tick += (_, _) => Refresh();
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) { _timer.Stop(); return; }
            if (!_loaded) Reload(this, new RoutedEventArgs());
            Refresh();
            _timer.Start();
        };
    }

    private void ShowSettings(ExpressConfiguration value)
    {
        DataContext = _settings = value;
        Sites.SelectedIndex = 0;
        Apps.SelectedIndex = 0;
        _loaded = true;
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

    private void Refresh()
    {
        if (_busy) return;
        try
        {
            var installed = ExpressInstaller.Installed;
            var running = installed && ExpressInstaller.Running;
            var detected = !installed && ExpressInstaller.Detected;
            Install.Content = installed || detected ? "一键修复" : "一键安装";
            Remove.IsEnabled = ExpressInstaller.Managed;
            State.Text = "IIS Express Plus   ·   " + (running ? "运行中" : installed ? "已停止" : detected ? "待修复" : "未安装");
            Processes.ItemsSource = null;
            if (!running)
            {
                Summary.Text = detected ? "已发现本地 IIS Express。点击一键修复补齐服务，校验通过后无需下载。"
                    : installed ? "一键修复将检查本地文件并重新启动服务。"
                    : "安装时从微软下载 IIS Express 10，使用独立的 Windows 服务账户。";
                return;
            }
            if (!File.Exists(Status) || DateTime.UtcNow - File.GetLastWriteTimeUtc(Status) > TimeSpan.FromSeconds(12))
            {
                Summary.Text = "正在等待进程采样…";
                return;
            }
            var samples = JsonSerializer.Deserialize<ExpressSample[]>(File.ReadAllText(Status))!;
            Summary.Text = $"{samples.Count(s => s.Pid != 0)} 个进程     CPU {samples.Sum(s => s.Cpu):F1}%     内存 {samples.Sum(s => s.Memory)} MB     执行中请求 {samples.Sum(s => s.Requests)}";
            Processes.ItemsSource = samples.Select(s => $"{s.Group}    PID {s.Pid}    CPU {s.Cpu:F1}%    {s.Memory} MB    {s.Requests} 个请求    {s.State}").ToArray();
        }
        catch (Exception error) { Summary.Text = error.Message; }
    }

    private void NewSite(object sender, RoutedEventArgs e)
    {
        var index = 1;
        while (_settings.Sites.Any(s => s.Name == "site" + index)) index++;
        var site = new ExpressSite { Name = "site" + index };
        _settings.Sites.Add(site);
        Sites.SelectedItem = site;
    }

    private void DeleteSite(object sender, RoutedEventArgs e)
    {
        if (Sites.SelectedItem is ExpressSite site) _settings.Sites.Remove(site);
        Sites.SelectedIndex = 0;
    }

    private void NewApp(object sender, RoutedEventArgs e)
    {
        if (Sites.SelectedItem is not ExpressSite site) { Feedback.Text = "请先新增或选择网站。"; return; }
        var app = new ExpressApp { Path = "/app" + site.Applications.Count };
        site.Applications.Add(app);
        Apps.SelectedItem = app;
    }

    private void DeleteApp(object sender, RoutedEventArgs e)
    {
        if (Sites.SelectedItem is ExpressSite site && Apps.SelectedItem is ExpressApp app)
        {
            if (app.Path == "/") { Feedback.Text = "根应用需随网站一起移除。"; return; }
            site.Applications.Remove(app);
            Apps.SelectedIndex = 0;
        }
    }

    private void NewDirectory(object sender, RoutedEventArgs e)
    {
        if (Apps.SelectedItem is ExpressApp app)
            app.Directories.Add(new ExpressMount { Path = "/files" + (app.Directories.Count + 1) });
    }

    private void DeleteDirectory(object sender, RoutedEventArgs e)
    {
        if (Apps.SelectedItem is ExpressApp app && sender is Button { DataContext: ExpressMount mount })
            app.Directories.Remove(mount);
    }

    private void Browse(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ExpressMount mount } button) return;
        using var dialog = new System.Windows.Forms.FolderBrowserDialog { SelectedPath = mount.Folder };
        if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
        mount.Folder = dialog.SelectedPath;
        var row = (DockPanel)button.Parent;
        row.Children.OfType<TextBox>().Last().GetBindingExpression(TextBox.TextProperty)?.UpdateTarget();
    }

    private void CheckInputs()
    {
        bool Invalid(DependencyObject node)
        {
            if (Validation.GetHasError(node)) return true;
            for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(node); i++)
                if (Invalid(System.Windows.Media.VisualTreeHelper.GetChild(node, i))) return true;
            return false;
        }
        if (Invalid(this)) throw new InvalidDataException("请检查端口、内存和时间，须填写整数。");
        Parse(_settings.Serialize()).ValidateAndAssign(new(), _ => true);
    }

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
