using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace MCPanel;

public partial class RustDeskPage : UserControl, INotifyPropertyChanged, IDisposable
{
    private const string DialogTitle = "RustDesk 远程协助";
    private readonly RustDeskService _service = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(5) };
    private CancellationTokenSource? _operationCancellation;
    private RustDeskSnapshot? _snapshot;
    private bool _isBusy;
    private bool _isRefreshing;
    private bool _disposed;
    private bool _passwordVisible;
    private string _password = string.Empty;
    private string _operationStatusText = string.Empty;
    private string _operationHintText = string.Empty;
    private string _errorText = string.Empty;
    private int _progressValue;
    private bool _progressVisible;
    private RustDeskRemoteLink? _link;
    private ImageSource? _linkQr;

    public RustDeskPage()
    {
        InitializeComponent();
        DataContext = this;
        _timer.Tick += async (_, _) => await RefreshPageAsync();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public bool IsInstalled => _snapshot?.Installed == true;
    public bool CanInteract => !_isBusy;
    public bool CanInstall => !_isBusy && _snapshot != null;
    public bool CanManage => !_isBusy && IsInstalled;
    public bool CanStart => CanManage && _snapshot is { ServiceExists: true, ServiceRunning: false };
    public bool CanStop => CanManage && _snapshot?.ServiceRunning == true;
    public bool HasId => !string.IsNullOrWhiteSpace(_snapshot?.Id) && IsInstalled;
    public bool HasPassword => IsInstalled && _password.Length > 0;

    private static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;
    public Visibility InstalledVisibility => Show(IsInstalled);
    public Visibility MissingVisibility => Show(!IsInstalled);
    public Visibility StartVisibility => Show(IsInstalled && _snapshot is { ServiceExists: true, ServiceRunning: false });
    public Visibility StopVisibility => Show(IsInstalled && _snapshot?.ServiceRunning == true);
    public Visibility RetryVisibility => Show(_snapshot is { Installed: true, PublicFallback: true } &&
        !_snapshot.Server.UsesPublicServer && RustDeskService.IsValidForInstallation(_snapshot.Server));
    public Visibility FeedbackVisibility => Show(OperationStatusText.Length > 0 || ErrorText.Length > 0);
    public Visibility HintVisibility => Show(OperationHintText.Length > 0);
    public Visibility LegacyClientHintVisibility => Show(_snapshot?.LegacyClientInstalled == true);

    public string StatusKind => _snapshot?.SessionCount > 0 ? "Controlled"
        : _snapshot is { ServiceRunning: true, Online: true } ? "Running" : "Idle";
    public string StatusText => _snapshot switch
    {
        null => "检查中",
        { Installed: false } => "未安装",
        { ServiceExists: false } => "服务未注册",
        { ServiceRunning: false } => "已停止",
        { SessionCount: > 0 } => $"正在协助 · {_snapshot.SessionCount} 个会话",
        { Online: true } => "在线",
        { Online: false } => "离线",
        _ => "服务运行中"
    };
    public string StatusHint => _snapshot switch
    {
        null => "正在读取本机服务状态…",
        { Installed: false } => "允许可信人员通过 RustDesk 远程协助这台电脑。",
        { ServiceExists: false } => "请重新安装以恢复服务。",
        { ServiceRunning: false } => "启动服务后可接受远程连接。",
        { SessionCount: > 0 } => "如未授权此次访问，请停止服务以断开所有连接。",
        { Online: false } => "尚未连接到 ID 服务器，请检查网络。",
        { Online: null } => "正在确认服务器连接状态。",
        _ => "等待远程连接。接入和全部断开时会发送 Windows 通知。"
    };

    public string VersionText => IsInstalled ? "MCPanelRD " + _snapshot!.Version : "MCPanelRD";
    public string IdText => HasId ? FormatId(_snapshot!.Id) : "—";
    public string ShareHint => _snapshot?.ServiceRunning != true ? "服务已停止，当前显示上次读取的连接信息。"
        : !HasId ? "正在等待服务分配设备 ID。"
        : HasPassword ? "连接信息包含固定密码，请仅分享给可信人员。"
        : "尚无可用的本机密码，可点击下方“重置密码”。";

    public string PasswordToggleText => _passwordVisible ? "隐藏" : "显示";

    public string PasswordDisplayText => !HasPassword ? (_snapshot?.HasPassword == true ? "无法读取" : "未设置")
        : _passwordVisible && _password.Length > 0 ? _password
        : new string('•', 12);

    public string ServerSummaryText => _snapshot is null ? "—"
        : _snapshot.PublicFallback || _snapshot.Server.UsesPublicServer ? "RustDesk 公共服务器" : _snapshot.Server.IdServer;

    public string RoutingHint => _snapshot switch
    {
        null => string.Empty,
        { PublicFallback: true } => "自建服务器不可用，已自动切换至公共服务器。本机配置已保留。",
        { Server.UsesPublicServer: true } => "当前使用公共服务器。",
        { Installed: false } => "安装时自动读取本机配置，自建服务器不可用时使用公共服务器。",
        { ServerFromDeploymentDefaults: true } => "本机预设 · 安装时自动应用",
        _ => "已使用本机保存的配置"
    };

    public string CheckedAtText => _snapshot is null ? string.Empty : "检查时间 " + _snapshot.CheckedAt.ToString("HH:mm:ss");

    // --- 链接远程 -------------------------------------------------------------
    public bool HasLink => IsInstalled && _link != null;
    public bool WebUrlConfigured => RustDeskService.WebUrl().Length > 0;
    public bool CanCreateLink => CanManage && WebUrlConfigured && _snapshot?.ServiceRunning == true;
    public Visibility LinkVisibility => Show(HasLink);
    public Visibility NoLinkVisibility => Show(!HasLink);
    public string LinkUrl => _link?.Url ?? string.Empty;
    public ImageSource? LinkQrImage => _linkQr;
    public string LinkExpiryText => _link is null ? string.Empty : FormatLinkExpiry(_link.ExpiresAtUtc, DateTime.UtcNow);
    public string LinkHint => !WebUrlConfigured
        ? $"尚未配置网页远程地址（MCPanel.exe.config 中的 {RustDeskService.WebUrlSettingKey}），暂时只能用设备 ID 和固定密码连接。"
        : _snapshot?.ServiceRunning != true
            ? "服务未运行，启动服务后才能生成链接。"
            : HasLink
                ? "链接有效期内，对方打开链接即可直接远程，不需要输入任何信息。"
                : "生成链接后，对方打开链接或扫描二维码即可在浏览器里远程本机，不需要输入账号、密码或密钥。";

    public string OperationStatusText { get => _operationStatusText; private set => SetProperty(ref _operationStatusText, value); }
    public string OperationHintText { get => _operationHintText; private set => SetProperty(ref _operationHintText, value); }
    public string ErrorText { get => _errorText; private set => SetProperty(ref _errorText, value); }
    public Visibility ErrorVisibility => string.IsNullOrWhiteSpace(_errorText) ? Visibility.Collapsed : Visibility.Visible;
    public int ProgressValue { get => _progressValue; private set => SetProperty(ref _progressValue, value); }
    public Visibility ProgressVisibility => _progressVisible ? Visibility.Visible : Visibility.Collapsed;

    public async Task ActivateAsync()
    {
        if (_disposed) return;
        _timer.Start();
        await RefreshPageAsync(forceIdRead: true);
    }

    public void Deactivate()
    {
        _timer.Stop();
        _passwordVisible = false;
        OnPropertyChanged(nameof(PasswordDisplayText));
        OnPropertyChanged(nameof(PasswordToggleText));
    }

    private async Task RefreshPageAsync(bool forceIdRead = false)
    {
        if (_disposed || _isRefreshing || _isBusy) return;
        _isRefreshing = true;
        try
        {
            var snapshot = await _service.RefreshAsync(forceIdRead);
            if (_disposed || _isBusy) return;
            var password = string.Empty;
            if (snapshot.HasPassword)
            {
                try { password = _service.ReadPassword(); }
                catch (LocalSecretUnavailableException) { /* The password belongs to another Windows account. */ }
            }
            ApplySnapshot(snapshot, password);
        }
        catch (Exception error)
        {
            ErrorText = "读取 RustDesk 状态失败：" + error.Message;
            OnPropertyChanged(nameof(ErrorVisibility));
        }
        finally
        {
            _isRefreshing = false;
        }
    }

    internal void ApplySnapshot(RustDeskSnapshot snapshot, string password = "")
    {
        _snapshot = snapshot;
        _password = snapshot.HasPassword ? password : string.Empty;
        if (!HasPassword) _passwordVisible = false;
        SetLink(snapshot.Installed ? _service.ReadActiveLink() : null);
        OnPropertyChanged(string.Empty);
    }

    private void SetLink(RustDeskRemoteLink? link)
    {
        if (link?.Url == _link?.Url && link?.ExpiresAtUtc == _link?.ExpiresAtUtc) return;
        _link = link;
        _linkQr = link is null ? null : QrCodeRenderer.Create(link.Url);
    }

    /// <summary>"有效期至 12-12 18:30（剩余 3 小时 20 分）".</summary>
    internal static string FormatLinkExpiry(DateTime expiresAtUtc, DateTime nowUtc)
    {
        var left = expiresAtUtc - nowUtc;
        if (left <= TimeSpan.Zero) return "已过期";
        var remaining = left.TotalDays >= 1 ? $"{(int)left.TotalDays} 天 {left.Hours} 小时"
            : left.TotalHours >= 1 ? $"{(int)left.TotalHours} 小时 {left.Minutes} 分"
            : $"{Math.Max(1, (int)Math.Ceiling(left.TotalMinutes))} 分钟";
        return $"有效期至 {expiresAtUtc.ToLocalTime():MM-dd HH:mm}（剩余 {remaining}）";
    }

    private TimeSpan SelectedLinkValidity() =>
        LinkValidityBox.SelectedItem is ComboBoxItem { Tag: string tag } && int.TryParse(tag, out var hours)
            ? TimeSpan.FromHours(hours)
            : TimeSpan.FromHours(8);

    private async void CreateLink_Click(object sender, RoutedEventArgs e) => await CreateLinkAsync();

    private async void RecreateLink_Click(object sender, RoutedEventArgs e)
    {
        if (!PanelDialogService.Confirm(Window.GetWindow(this), DialogTitle,
                "将生成新的链接和二维码，旧链接立即失效，通过旧链接进行的远程会断开。是否继续？")) return;
        await CreateLinkAsync();
    }

    private Task CreateLinkAsync()
    {
        var validity = SelectedLinkValidity();
        return RunOperationAsync("正在生成远程链接…", async token =>
            {
                var link = await _service.CreateLinkAsync(validity, token);
                SetLink(link);
            },
            "远程链接已生成", "把二维码给对方扫，或点击“复制链接”发给对方。");
    }

    private async void EndLink_Click(object sender, RoutedEventArgs e)
    {
        if (!PanelDialogService.Confirm(Window.GetWindow(this), DialogTitle,
                "结束后链接和二维码立即失效，通过链接进行的远程会断开。是否继续？")) return;
        await RunOperationAsync("正在结束远程链接…", async token =>
            {
                await _service.EndLinkAsync(token);
                SetLink(null);
            },
            "远程链接已结束", "需要时可以重新生成。");
    }

    private void CopyLink_Click(object sender, RoutedEventArgs e)
    {
        if (_link is null) return;
        TryCopy(_link.Url, "远程链接已复制", sensitive: true);
    }

    private async Task RunOperationAsync(string status, Func<CancellationToken, Task> action, string successText, string successHint)
    {
        if (_disposed || _isBusy) return;
        _isBusy = true;
        _operationCancellation?.Dispose();
        _operationCancellation = new CancellationTokenSource();
        ErrorText = string.Empty;
        OperationStatusText = status;
        OperationHintText = "请在弹出的管理员授权窗口中确认，操作完成前不要关闭面板。";
        OnPropertyChanged(string.Empty);
        try
        {
            await action(_operationCancellation.Token);
            OperationStatusText = successText;
            OperationHintText = successHint;
        }
        catch (OperationCanceledException)
        {
            OperationStatusText = "操作已取消";
            OperationHintText = string.Empty;
        }
        catch (Exception error)
        {
            ErrorText = error.Message;
            OperationStatusText = "操作失败";
            OperationHintText = "请查看错误信息和 RustDesk 操作日志后重试。";
            PanelLog.Write(_service.LogPath, status + " failed", error);
            PanelDialogService.ShowWarning(Window.GetWindow(this), DialogTitle, error.Message);
        }
        finally
        {
            _isBusy = false;
            _progressVisible = false;
            OnPropertyChanged(string.Empty);
            await RefreshPageAsync(forceIdRead: true);
        }
    }

    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        if (_snapshot == null) return;
        var server = _snapshot.Server;
        if (IsInstalled &&
            !PanelDialogService.Confirm(Window.GetWindow(this), DialogTitle,
                "将下载最新版并覆盖安装 MCPanelRD，当前远程连接可能会短暂中断。是否继续？"))
        {
            return;
        }

        _progressVisible = true;
        ProgressValue = 0;
        await RunOperationAsync("正在安装 MCPanelRD…", token => _service.InstallAsync(server,
                (percent, message) => Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!_isBusy) return;
                    ProgressValue = Math.Max(0, Math.Min(100, percent));
                    OperationStatusText = message;
                })),
                token),
            "MCPanelRD 已安装",
            "请核对设备 ID 和在线状态。");
        if (_snapshot?.PublicFallback == true && OperationStatusText == "MCPanelRD 已安装") OperationHintText = RoutingHint;
    }

    private async void Uninstall_Click(object sender, RoutedEventArgs e)
    {
        if (!PanelDialogService.Confirm(Window.GetWindow(this), DialogTitle,
                "卸载后将无法再通过 RustDesk 远程连接这台机器。如果你正在通过 RustDesk 远程操作本机，连接会立即断开。是否继续？"))
        {
            return;
        }

        await RunOperationAsync("正在卸载 MCPanelRD…", _service.UninstallAsync, "MCPanelRD 已卸载", "需要时可随时重新安装。");
    }

    private async void RetryServer_Click(object sender, RoutedEventArgs e)
    {
        if (_snapshot == null || RetryVisibility != Visibility.Visible) return;
        var server = _snapshot.Server;
        if (_snapshot.SessionCount > 0 && !PanelDialogService.Confirm(Window.GetWindow(this), DialogTitle,
            "切换服务器可能中断正在进行的远程协助，是否继续？")) return;
        await RunOperationAsync("正在重试自建服务器…", token => _service.ApplyServerAsync(server, token),
            "已重新应用本机配置", "请核对在线状态。");
    }

    private async void StartService_Click(object sender, RoutedEventArgs e) =>
        await RunOperationAsync("正在启动 MCPanelRD 服务…", _service.StartServiceAsync, "MCPanelRD 服务已启动", "现在可以通过设备 ID 远程连接本机。");

    private async void StopService_Click(object sender, RoutedEventArgs e)
    {
        if (!PanelDialogService.Confirm(Window.GetWindow(this), DialogTitle,
                "停止服务后将无法远程连接这台机器，正在进行的远程会话也会断开。是否继续？"))
        {
            return;
        }

        await RunOperationAsync("正在停止 MCPanelRD 服务…", _service.StopServiceAsync, "MCPanelRD 服务已停止", "服务仍为自动启动，重启电脑后会恢复运行。");
    }

    private async void ResetPassword_Click(object sender, RoutedEventArgs e)
    {
        if (!PanelDialogService.Confirm(Window.GetWindow(this), DialogTitle,
                "将生成新的随机固定密码，旧密码立即失效。是否继续？"))
        {
            return;
        }

        await ChangePasswordAsync(null);
    }

    private async void CustomPassword_Click(object sender, RoutedEventArgs e)
    {
        var dialog = PanelInputDialog.CreateRustDeskPasswordEditor();
        if (Window.GetWindow(this) is { } owner) dialog.Owner = owner;
        if (dialog.ShowDialog() != true || string.IsNullOrEmpty(dialog.ResultText)) return;
        await ChangePasswordAsync(dialog.ResultText);
    }

    private Task ChangePasswordAsync(string? password) =>
        RunOperationAsync("正在设置固定密码…", async token =>
            {
                await _service.SetPasswordAsync(password, token);
                _passwordVisible = true;
            },
            "固定密码已更新", "新密码已加密保存在本机，可点击“复制”使用。");

    private void TogglePassword_Click(object sender, RoutedEventArgs e)
    {
        _passwordVisible = !_passwordVisible;
        OnPropertyChanged(nameof(PasswordToggleText));
        OnPropertyChanged(nameof(PasswordDisplayText));
    }

    private void CopyId_Click(object sender, RoutedEventArgs e)
    {
        if (!HasId) return;
        TryCopy(_snapshot!.Id, "设备 ID 已复制", sensitive: false);
    }

    private void CopyPassword_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_password))
        {
            ErrorText = "无法读取本机保存的固定密码，请点击“重置密码”重新设置。";
            OnPropertyChanged(nameof(ErrorVisibility));
            return;
        }

        TryCopy(_password, "固定密码已复制", sensitive: true);
    }

    private void CopyConnectionInfo_Click(object sender, RoutedEventArgs e)
    {
        if (!HasId) return;
        var lines = new List<string>
        {
            "机器名：" + Environment.MachineName,
            "RustDesk ID：" + _snapshot!.Id
        };
        if (!string.IsNullOrEmpty(_password)) lines.Add("固定密码：" + _password);
        if (!_snapshot.PublicFallback && !_snapshot.Server.UsesPublicServer) lines.Add("ID 服务器：" + _snapshot.Server.IdServer);
        TryCopy(string.Join(Environment.NewLine, lines), "连接信息已复制", sensitive: !string.IsNullOrEmpty(_password));
    }

    private void TryCopy(string text, string status, bool sensitive)
    {
        try
        {
            Clipboard.SetText(text);
            if (sensitive) ClipboardSafety.ScheduleClear(text);
            OperationStatusText = status;
            OperationHintText = sensitive ? "剪贴板中的密码或链接会在一段时间后自动清除。" : string.Empty;
        }
        catch (Exception error)
        {
            ErrorText = "复制失败：" + error.Message;
            OnPropertyChanged(nameof(ErrorVisibility));
        }
    }

    private void OpenClient_Click(object sender, RoutedEventArgs e) => RunUiAction(_service.OpenClient);
    private void OpenLogs_Click(object sender, RoutedEventArgs e) => RunUiAction(_service.OpenLogDirectory);

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        ErrorText = string.Empty;
        OnPropertyChanged(nameof(ErrorVisibility));
        await RefreshPageAsync(forceIdRead: true);
    }

    private void RunUiAction(Action action)
    {
        try
        {
            action();
        }
        catch (Exception error)
        {
            ErrorText = error.Message;
            OnPropertyChanged(nameof(ErrorVisibility));
        }
    }

    /// <summary>Groups a numeric ID as RustDesk shows it (123 456 789).</summary>
    internal static string FormatId(string id)
    {
        if (id.Length < 7 || !id.All(char.IsDigit)) return id;
        var builder = new System.Text.StringBuilder();
        for (var index = 0; index < id.Length; index++)
        {
            if (index > 0 && (id.Length - index) % 3 == 0) builder.Append(' ');
            builder.Append(id[index]);
        }

        return builder.ToString();
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    private bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(propertyName);
        if (propertyName is nameof(OperationStatusText) or nameof(ErrorText)) OnPropertyChanged(nameof(FeedbackVisibility));
        if (propertyName == nameof(OperationHintText)) OnPropertyChanged(nameof(HintVisibility));
        if (propertyName == nameof(ErrorText)) OnPropertyChanged(nameof(ErrorVisibility));
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Stop();
        _operationCancellation?.Cancel();
        _operationCancellation?.Dispose();
        _service.Dispose();
    }
}
