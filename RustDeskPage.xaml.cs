using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace MCPanel;

public partial class RustDeskPage : UserControl, INotifyPropertyChanged, IDisposable
{
    private const string DialogTitle = "RustDesk 远程协助";
    private readonly RustDeskService _service = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(5) };
    // Clears a finished operation's message from the header line, so it returns to the status hint.
    private readonly DispatcherTimer _feedbackTimer = new() { Interval = TimeSpan.FromSeconds(8) };
    private CancellationTokenSource? _operationCancellation;
    private RustDeskSnapshot? _snapshot;
    private bool _isBusy;
    private bool _isRefreshing;
    private bool _disposed;
    private string _password = string.Empty;
    private string _operationStatusText = string.Empty;
    private string _operationHintText = string.Empty;
    private string _errorText = string.Empty;
    private int _progressValue;
    private bool _progressVisible;
    private RustDeskRemoteLink? _link;
    private ImageSource? _linkQr;
    private int _preferredValidity = RustDeskService.DefaultLinkValidityHours;

    public RustDeskPage()
    {
        InitializeComponent();
        DataContext = this;
        _timer.Tick += async (_, _) => await RefreshPageAsync();
        _feedbackTimer.Tick += (_, _) =>
        {
            if (_isBusy) return; // Keep ticking: the operation will write its own result.
            _feedbackTimer.Stop();
            OperationStatusText = string.Empty;
            OperationHintText = string.Empty;
            ErrorText = string.Empty;
        };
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

    // --- 标题下的状态行 ------------------------------------------------------------
    // One line under the title that operations write into, in place of the status
    // hint, so a message never pushes the cards below it down.
    public string HeaderLineText => ErrorText.Length > 0 ? ErrorText
        : OperationStatusText.Length == 0 ? StatusHint
        : OperationHintText.Length > 0 ? OperationStatusText + " · " + OperationHintText
        : OperationStatusText;
    /// <summary>Hint, Busy, Done or Error: picks the line's color and leading mark.</summary>
    public string HeaderLineKind => ErrorText.Length > 0 ? "Error"
        : OperationStatusText.Length == 0 ? "Hint"
        : _isBusy ? "Busy" : "Done";

    public string VersionText => IsInstalled ? "MCPanelRD " + _snapshot!.Version : "MCPanelRD";
    public string IdText => HasId ? FormatId(_snapshot!.Id) : "—";
    public string ShareHint => _snapshot?.ServiceRunning != true ? "服务已停止，当前显示上次读取的连接信息。"
        : !HasId ? "正在等待服务分配设备 ID。"
        : HasPassword ? "用 RustDesk 客户端输入设备 ID 和固定密码即可连接，请仅分享给可信人员。"
        : "尚无可用的本机密码，可点击下方“重置密码”。";

    // Shown as it is: whoever sits at this machine is the one handing it out.
    public string PasswordDisplayText => !HasPassword ? (_snapshot?.HasPassword == true ? "无法读取" : "未设置")
        : FormatPassword(_password);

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
    public bool WebUrlConfigured => _previewLink || RustDeskService.WebUrl().Length > 0;
    private bool _previewLink;
    public bool CanEditLink => CanManage && WebUrlConfigured && _snapshot?.ServiceRunning == true;
    private bool LinkExpired => _link?.IsExpired(DateTime.UtcNow) == true;
    /// <summary>Active, Expired or None.</summary>
    public string LinkState => _link is null ? "None" : LinkExpired ? "Expired" : "Active";
    public string LinkStateText => LinkState switch { "Active" => "生效中", "Expired" => "已过期", _ => "未启用" };
    public Visibility LinkCardVisibility => Show(IsInstalled && WebUrlConfigured);
    public Visibility LinkShownVisibility => Show(_link != null);
    public Visibility LinkEmptyVisibility => Show(_link == null);
    public Visibility LinkActiveVisibility => Show(LinkState == "Active");
    public Visibility LinkExpiredVisibility => Show(LinkState == "Expired");
    public string LinkUrl => _link?.Url ?? string.Empty;
    public ImageSource? LinkQrImage => _linkQr;
    public string LinkExpiryText => _link is null ? string.Empty : FormatLinkExpiry(_link.ExpiresAtUtc, DateTime.UtcNow);
    public int SelectedValidity => _link?.ValidityHours ?? _preferredValidity;
    public bool IsValidity1 => SelectedValidity == 1;
    public bool IsValidity24 => SelectedValidity == 24;
    public bool IsValidity168 => SelectedValidity == 168;
    public bool IsValidity720 => SelectedValidity == 720;
    public string RenewText => "续期 " + FormatValidity(SelectedValidity);
    public string EnableText => "启用链接（" + FormatValidity(SelectedValidity) + "）";
    public string LinkHint => _snapshot?.ServiceRunning != true
        ? "服务未运行，启动服务后链接才能使用。"
        : LinkState switch
        {
            "Active" => "对方用手机扫码，或在浏览器打开链接，即可直接远程本机，无需安装软件或输入密码。请只发给信任的人。",
            "Expired" => "链接已过期，对方暂时无法打开。续期后二维码和链接保持不变，可以继续使用。",
            _ => "启用后生成链接和二维码，对方打开即可在浏览器里远程本机。"
        };

    public string OperationStatusText { get => _operationStatusText; private set => SetProperty(ref _operationStatusText, value); }
    public string OperationHintText { get => _operationHintText; private set => SetProperty(ref _operationHintText, value); }
    public string ErrorText { get => _errorText; private set => SetProperty(ref _errorText, value); }
    public int ProgressValue { get => _progressValue; private set => SetProperty(ref _progressValue, value); }
    public Visibility ProgressVisibility => _progressVisible ? Visibility.Visible : Visibility.Hidden;

    public async Task ActivateAsync()
    {
        if (_disposed) return;
        _timer.Start();
        await RefreshPageAsync(forceIdRead: true);
    }

    public void Deactivate() => _timer.Stop();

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
            ShowFeedback(error: "读取 RustDesk 状态失败：" + error.Message);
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
        if (snapshot.Installed)
        {
            SetLink(_service.ReadLink());
            _preferredValidity = _service.PreferredLinkValidity();
        }
        else
        {
            SetLink(null);
        }
        OnPropertyChanged(string.Empty);
    }

    /// <summary>Tests: shows a link without a configured web remote address or a saved link.</summary>
    internal void PreviewLink(RustDeskRemoteLink? link)
    {
        _previewLink = true;
        SetLink(link);
        OnPropertyChanged(string.Empty);
    }

    internal void SetLink(RustDeskRemoteLink? link)
    {
        if (link?.Url != _link?.Url) _linkQr = link is null ? null : QrCodeRenderer.Create(link.Url);
        _link = link;
    }

    /// <summary>"12-20 07:23 到期 · 剩余 6 天 23 小时", or when it is over "已于 12-20 07:23 过期".</summary>
    internal static string FormatLinkExpiry(DateTime expiresAtUtc, DateTime nowUtc)
    {
        var at = expiresAtUtc.ToLocalTime().ToString("MM-dd HH:mm");
        var left = expiresAtUtc - nowUtc;
        if (left <= TimeSpan.Zero) return $"已于 {at} 过期";
        var remaining = left.TotalDays >= 1 ? $"{(int)left.TotalDays} 天 {left.Hours} 小时"
            : left.TotalHours >= 1 ? $"{(int)left.TotalHours} 小时 {left.Minutes} 分"
            : $"{Math.Max(1, (int)Math.Ceiling(left.TotalMinutes))} 分钟";
        return $"{at} 到期 · 剩余 {remaining}";
    }

    internal static string FormatValidity(int hours) => hours % 24 == 0 ? $"{hours / 24} 天" : $"{hours} 小时";

    /// <summary>
    /// A validity segment: switching keeps the same link and QR code and only moves its
    /// expiry to now + the new validity. The segment already in force does nothing
    /// unless the link has expired, so a stray click never asks for elevation.
    /// </summary>
    private async void LinkValidity_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { Tag: string tag } || !int.TryParse(tag, out var hours)) return;
        if (_link != null && !LinkExpired && hours == _link.ValidityHours)
        {
            OnPropertyChanged(string.Empty);
            return;
        }

        var verb = _link is null ? "启用" : LinkExpired ? "续期" : "改为";
        await SetLinkAsync(hours, newKey: false, $"正在{verb}链接…",
            _link is null ? "链接已启用" : $"有效期已改为 {FormatValidity(hours)}");
        OnPropertyChanged(string.Empty);
    }

    private async void EnableLink_Click(object sender, RoutedEventArgs e) =>
        await SetLinkAsync(SelectedValidity, newKey: false, "正在启用链接…", "链接已启用");

    private async void RenewLink_Click(object sender, RoutedEventArgs e) =>
        await SetLinkAsync(SelectedValidity, newKey: false, "正在续期链接…", $"链接已续期 {FormatValidity(SelectedValidity)}");

    private async void ReplaceLink_Click(object sender, RoutedEventArgs e)
    {
        if (!PanelDialogService.Confirm(Window.GetWindow(this), DialogTitle,
                "将生成新的链接和二维码，旧链接立即失效，通过旧链接进行的远程会断开。是否继续？")) return;
        await SetLinkAsync(SelectedValidity, newKey: true, "正在更换链接…", "已更换新链接");
    }

    private Task SetLinkAsync(int hours, bool newKey, string status, string successText) =>
        RunOperationAsync(status, async token => SetLink(await _service.SetLinkAsync(hours, newKey, token)),
            successText, "二维码和链接可直接发给对方。");

    private async void EndLink_Click(object sender, RoutedEventArgs e)
    {
        if (!PanelDialogService.Confirm(Window.GetWindow(this), DialogTitle,
                "停用后链接和二维码立即失效，通过链接进行的远程会断开。再次启用时会生成新的链接。是否继续？")) return;
        await RunOperationAsync("正在停用链接…", async token =>
            {
                await _service.EndLinkAsync(token);
                SetLink(null);
            },
            "链接已停用", "需要时可以重新启用。");
    }

    private void CopyLink_Click(object sender, RoutedEventArgs e)
    {
        if (_link is null) return;
        TryCopy(() => Clipboard.SetDataObject(_link.Url, true), "链接已复制", _link.Url);
    }

    private void CopyQr_Click(object sender, RoutedEventArgs e)
    {
        if (_link is null) return;
        var image = QrCodeRenderer.CreateBitmap(_link.Url, 480);
        TryCopy(() => Clipboard.SetImage(image), "二维码图片已复制", sensitiveText: null,
            hint: "可直接粘贴到微信、QQ 等聊天窗口。");
    }

    private async Task RunOperationAsync(string status, Func<CancellationToken, Task> action, string successText, string successHint)
    {
        if (_disposed || _isBusy) return;
        _isBusy = true;
        _feedbackTimer.Stop();
        _operationCancellation?.Dispose();
        _operationCancellation = new CancellationTokenSource();
        ErrorText = string.Empty;
        OperationStatusText = status;
        OperationHintText = "请在管理员授权窗口中确认";
        OnPropertyChanged(string.Empty);
        try
        {
            await action(_operationCancellation.Token);
            ShowFeedback(successText, successHint);
        }
        catch (OperationCanceledException)
        {
            ShowFeedback("操作已取消");
        }
        catch (Exception error)
        {
            PanelLog.Write(_service.LogPath, status + " failed", error);
            ShowFeedback(error: error.Message);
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

    /// <summary>Writes the header line, then lets it return to the status hint after a few seconds.</summary>
    private void ShowFeedback(string status = "", string hint = "", string error = "")
    {
        OperationStatusText = status;
        OperationHintText = hint;
        ErrorText = error;
        _feedbackTimer.Stop();
        _feedbackTimer.Start();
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
            WebUrlConfigured ? "设备 ID、固定密码和远程链接已就绪" : "请核对设备 ID 和在线状态");
        if (_snapshot?.PublicFallback == true && OperationStatusText == "MCPanelRD 已安装") OperationHintText = RoutingHint;
    }

    private async void Uninstall_Click(object sender, RoutedEventArgs e)
    {
        if (!PanelDialogService.Confirm(Window.GetWindow(this), DialogTitle,
                "卸载后将无法再通过 RustDesk 远程连接这台机器。如果你正在通过 RustDesk 远程操作本机，连接会立即断开。是否继续？"))
        {
            return;
        }

        await RunOperationAsync("正在卸载 MCPanelRD…", _service.UninstallAsync, "MCPanelRD 已卸载", "需要时可随时重新安装");
    }

    private async void RetryServer_Click(object sender, RoutedEventArgs e)
    {
        if (_snapshot == null || RetryVisibility != Visibility.Visible) return;
        var server = _snapshot.Server;
        if (_snapshot.SessionCount > 0 && !PanelDialogService.Confirm(Window.GetWindow(this), DialogTitle,
            "切换服务器可能中断正在进行的远程协助，是否继续？")) return;
        await RunOperationAsync("正在重试自建服务器…", token => _service.ApplyServerAsync(server, token),
            "已重新应用本机配置", "请核对在线状态");
    }

    private async void StartService_Click(object sender, RoutedEventArgs e) =>
        await RunOperationAsync("正在启动 MCPanelRD 服务…", _service.StartServiceAsync, "MCPanelRD 服务已启动", "现在可以远程连接本机");

    private async void StopService_Click(object sender, RoutedEventArgs e)
    {
        if (!PanelDialogService.Confirm(Window.GetWindow(this), DialogTitle,
                "停止服务后将无法远程连接这台机器，正在进行的远程会话也会断开。是否继续？"))
        {
            return;
        }

        await RunOperationAsync("正在停止 MCPanelRD 服务…", _service.StopServiceAsync, "MCPanelRD 服务已停止", "重启电脑后会自动恢复运行");
    }

    private async void ResetPassword_Click(object sender, RoutedEventArgs e)
    {
        if (!PanelDialogService.Confirm(Window.GetWindow(this), DialogTitle,
                "将生成新的 6 位数字固定密码，旧密码立即失效。是否继续？"))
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
        RunOperationAsync("正在设置固定密码…", token => _service.SetPasswordAsync(password, token),
            "固定密码已更新", "旧密码已失效");

    private void CopyId_Click(object sender, RoutedEventArgs e)
    {
        if (!HasId) return;
        var id = _snapshot!.Id;
        TryCopy(() => Clipboard.SetDataObject(id, true), "设备 ID 已复制", sensitiveText: null);
    }

    private void CopyPassword_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_password))
        {
            ShowFeedback(error: "无法读取本机保存的固定密码，请点击“重置密码”重新设置。");
            return;
        }

        var password = _password;
        TryCopy(() => Clipboard.SetDataObject(password, true), "固定密码已复制", password);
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
        if (_link != null && !LinkExpired) lines.Add("网页远程：" + _link.Url);
        var text = string.Join(Environment.NewLine, lines);
        TryCopy(() => Clipboard.SetDataObject(text, true), "连接信息已复制",
            !string.IsNullOrEmpty(_password) || _link != null ? text : null);
    }

    /// <summary>
    /// Copies, retrying while another program holds the clipboard open
    /// (CLIPBRD_E_CANT_OPEN): remote sessions sync the clipboard and often hold
    /// it for a moment, which made a single attempt fail.
    /// </summary>
    private void TryCopy(Action copy, string status, string? sensitiveText, string hint = "")
    {
        try
        {
            CopyWithRetry(copy);
            if (sensitiveText != null) ClipboardSafety.ScheduleClear(sensitiveText);
            ShowFeedback(status, sensitiveText != null && hint.Length == 0 ? "剪贴板会在一段时间后自动清除" : hint);
        }
        catch (Exception error)
        {
            ShowFeedback(error: "复制失败：剪贴板正被其他程序占用，请稍后再试。");
            PanelLog.Write(_service.LogPath, "Clipboard copy failed", error);
        }
    }

    internal static void CopyWithRetry(Action copy, int attempts = 10, int delayMilliseconds = 60)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                copy();
                return;
            }
            catch (COMException) when (attempt < attempts)
            {
                Thread.Sleep(delayMilliseconds);
            }
            catch (ExternalException) when (attempt < attempts)
            {
                Thread.Sleep(delayMilliseconds);
            }
        }
    }

    private void OpenClient_Click(object sender, RoutedEventArgs e) => RunUiAction(_service.OpenClient);
    private void OpenLogs_Click(object sender, RoutedEventArgs e) => RunUiAction(_service.OpenLogDirectory);

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        ShowFeedback();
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
            ShowFeedback(error: error.Message);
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

    /// <summary>A six-digit password reads as "482 913"; any other password as it is.</summary>
    internal static string FormatPassword(string password) =>
        password.Length == 6 && password.All(char.IsDigit) ? password.Substring(0, 3) + " " + password.Substring(3) : password;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    private bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(propertyName);
        if (propertyName is nameof(OperationStatusText) or nameof(ErrorText) or nameof(OperationHintText))
        {
            OnPropertyChanged(nameof(HeaderLineText));
            OnPropertyChanged(nameof(HeaderLineKind));
        }
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Stop();
        _feedbackTimer.Stop();
        _operationCancellation?.Cancel();
        _operationCancellation?.Dispose();
        _service.Dispose();
    }
}
