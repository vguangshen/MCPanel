using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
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
    private bool _inputsLoaded;
    private bool _passwordVisible;
    private string _password = string.Empty;
    private string _idServerInput = string.Empty;
    private string _relayServerInput = string.Empty;
    private string _apiServerInput = string.Empty;
    private string _keyInput = string.Empty;
    private string _operationStatusText = "等待检查";
    private string _operationHintText = "安装、改配置和启停服务都需要一次管理员授权（UAC）。";
    private string _errorText = string.Empty;
    private int _progressValue;
    private bool _progressVisible;

    public RustDeskPage()
    {
        InitializeComponent();
        DataContext = this;
        _timer.Tick += async (_, _) => await RefreshPageAsync();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public bool IsInstalled => _snapshot?.Installed == true;
    public bool IsBusy => _isBusy;
    public bool CanInteract => !_isBusy;
    public bool CanInstall => !_isBusy && _inputsLoaded;
    public bool CanManage => !_isBusy && IsInstalled;
    public bool CanStart => CanManage && _snapshot?.ServiceRunning != true;
    public bool CanStop => CanManage && _snapshot?.ServiceRunning == true;
    public bool HasId => !string.IsNullOrWhiteSpace(_snapshot?.Id) && IsInstalled;
    public bool HasPassword => IsInstalled && _snapshot?.HasPassword == true;

    public string InstallButtonText => IsInstalled ? "重新安装" : "安装";
    public string ApplyButtonText => _snapshot?.PublicFallback == true && !string.IsNullOrWhiteSpace(IdServerInput) ? "重试自建服务器" : IsInstalled ? "保存并应用到客户端" : "保存配置";

    public Visibility ActiveSessionVisibility => _snapshot?.SessionCount > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string ActiveSessionText => $"远程协助进行中  ·  {_snapshot?.SessionCount ?? 0} 个会话";

    public string StatusKind => _snapshot is null ? "Checking"
        : !_snapshot.Installed ? "Missing"
        : !_snapshot.ServiceRunning ? "Stopped"
        : _snapshot.SessionCount > 0 ? "Controlled" : "Running";

    public string StatusText => _snapshot is null ? "检查中"
        : !_snapshot.Installed ? "未安装"
        : !_snapshot.ServiceExists ? "服务未注册"
        : !_snapshot.ServiceRunning ? "服务已停止"
        : _snapshot.SessionCount > 0 ? $"{_snapshot.SessionCount} 个远程会话"
        : "服务运行中";

    public string VersionText
    {
        get
        {
            if (_snapshot is not { Installed: true }) return "点击“安装”部署客户端";
            var version = "MCPanelRD " + (string.IsNullOrWhiteSpace(_snapshot.Version) ? "版本未知" : _snapshot.Version);
            if (!_snapshot.ServiceRunning) return version;
            var online = _snapshot.Online switch
            {
                true => "已连接 ID 服务器",
                false => "未连接 ID 服务器",
                null => "连接状态未知"
            };
            return online + " · " + version;
        }
    }

    public Visibility LegacyClientHintVisibility => _snapshot?.LegacyClientInstalled == true ? Visibility.Visible : Visibility.Collapsed;

    public string IdText => HasId ? FormatId(_snapshot!.Id) : "—";

    public string IdHintText => !IsInstalled ? "安装后自动读取"
        : HasId ? (_snapshot!.ServiceRunning ? "在 RustDesk 中输入此 ID 连接" : "上次读取的 ID，服务未运行")
        : _snapshot!.ServiceRunning ? "正在等待服务分配 ID" : "启动服务后读取";

    public string PasswordToggleText => _passwordVisible ? "隐藏" : "显示";

    public string PasswordDisplayText => !HasPassword ? "未设置"
        : _passwordVisible && _password.Length > 0 ? _password
        : new string('•', 12);

    public string ServerSummaryText => _snapshot is null ? "—"
        : _snapshot.PublicFallback || _snapshot.Server.UsesPublicServer ? "RustDesk 公共服务器" : _snapshot.Server.IdServer;

    public string ServerSourceText => _snapshot is null ? string.Empty
        : _snapshot.PublicFallback ? "已回退 · 保留自建配置"
        : _snapshot.ServerFromDeploymentDefaults
            ? (_snapshot.Server.UsesPublicServer ? "尚未配置自建服务器" : "来自 MCPanel.exe.config 预置")
            : _snapshot.LastAppliedAtUtc is { } applied
                ? "已应用 " + applied.ToLocalTime().ToString("yyyy-MM-dd HH:mm")
                : "已保存，尚未应用到客户端";

    public string RoutingHint => _snapshot?.PublicFallback == true
        ? "自建配置无效或注册持续失败，已切换到公共服务器。下方保留原配置，可修改后重试。"
        : "安装时优先使用本机配置。自建配置无效或持续离线时，自动切换至 RustDesk 公共服务器。";

    public string CheckedAtText => _snapshot is null ? string.Empty : "检查时间 " + _snapshot.CheckedAt.ToString("HH:mm:ss");

    public string IdServerInput { get => _idServerInput; set => SetProperty(ref _idServerInput, value ?? string.Empty); }
    public string RelayServerInput { get => _relayServerInput; set => SetProperty(ref _relayServerInput, value ?? string.Empty); }
    public string ApiServerInput { get => _apiServerInput; set => SetProperty(ref _apiServerInput, value ?? string.Empty); }
    public string KeyInput { get => _keyInput; set => SetProperty(ref _keyInput, value ?? string.Empty); }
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

    public void Deactivate() => _timer.Stop();

    private RustDeskServerSettings CurrentInputs() =>
        new(IdServerInput.Trim(), RelayServerInput.Trim(), ApiServerInput.Trim(), KeyInput.Trim());

    private async Task RefreshPageAsync(bool forceIdRead = false)
    {
        if (_disposed || _isRefreshing || _isBusy) return;
        _isRefreshing = true;
        try
        {
            var snapshot = await _service.RefreshAsync(forceIdRead);
            if (_disposed || _isBusy) return;
            ApplySnapshot(snapshot);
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

    internal void ApplySnapshot(RustDeskSnapshot snapshot)
    {
        _snapshot = snapshot;
        if (!_inputsLoaded)
        {
            LoadInputs(snapshot.Server);
        }

        if (snapshot.HasPassword)
        {
            try
            {
                _password = _service.ReadPassword();
            }
            catch (LocalSecretUnavailableException)
            {
                _password = string.Empty;
            }
        }
        else
        {
            _password = string.Empty;
            _passwordVisible = false;
        }

        if (!_isBusy && _operationStatusText == "等待检查")
        {
            OperationStatusText = snapshot.Installed ? "MCPanelRD 已安装" : "MCPanelRD 尚未安装";
        }

        OnPropertyChanged(string.Empty);
    }

    private void LoadInputs(RustDeskServerSettings server)
    {
        _inputsLoaded = true;
        IdServerInput = server.IdServer;
        RelayServerInput = server.RelayServer;
        ApiServerInput = server.ApiServer;
        KeyInput = server.Key;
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
        var server = CurrentInputs();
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

    private async void ApplyServer_Click(object sender, RoutedEventArgs e)
    {
        var server = CurrentInputs();
        try
        {
            RustDeskService.ValidateServer(server);
        }
        catch (ArgumentException error)
        {
            PanelDialogService.ShowWarning(Window.GetWindow(this), DialogTitle, error.Message);
            return;
        }

        if (!RustDeskService.IsValidForInstallation(server))
        {
            PanelDialogService.ShowWarning(Window.GetWindow(this), DialogTitle, "请检查服务器地址、端口和 32 字节 Base64 公钥。");
            return;
        }

        if (!IsInstalled)
        {
            try
            {
                _service.SaveServer(server);
                OperationStatusText = "服务器配置已保存";
                OperationHintText = "安装 MCPanelRD 时会自动写入这些配置。";
                await RefreshPageAsync();
            }
            catch (Exception error)
            {
                ErrorText = error.Message;
                OnPropertyChanged(nameof(ErrorVisibility));
            }

            return;
        }

        await RunOperationAsync("正在应用服务器配置…", token => _service.ApplyServerAsync(server, token),
            "服务器配置已应用", "客户端会重新连接到新的 ID 服务器，设备 ID 一般保持不变。");
    }

    private void UsePreset_Click(object sender, RoutedEventArgs e) => LoadInputs(RustDeskService.DeploymentServer());

    private void UsePublic_Click(object sender, RoutedEventArgs e) => LoadInputs(RustDeskServerSettings.Empty);

    private void ResetInputs_Click(object sender, RoutedEventArgs e)
    {
        if (_snapshot is not null) LoadInputs(_snapshot.Server);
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
            OperationHintText = sensitive ? "剪贴板中的密码会在一段时间后自动清除。" : string.Empty;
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

    private void PageScroll_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var width = Math.Max(0d, e.NewSize.Width - SystemParameters.VerticalScrollBarWidth);
        ArrangeCards(MetricsGrid, width < 600d ? 1 : width < 960d ? 2 : 4);
        ArrangeCards(DetailsGrid, width < 860d ? 1 : 2);
    }

    private static void ArrangeCards(Grid grid, int columns)
    {
        var rows = (grid.Children.Count + columns - 1) / columns;
        if (grid.ColumnDefinitions.Count == columns && grid.RowDefinitions.Count == rows) return;
        grid.ColumnDefinitions.Clear();
        grid.RowDefinitions.Clear();
        for (var column = 0; column < columns; column++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1d, GridUnitType.Star) });
        for (var row = 0; row < rows; row++)
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (var index = 0; index < grid.Children.Count; index++)
        {
            var card = (FrameworkElement)grid.Children[index];
            Grid.SetRow(card, index / columns);
            Grid.SetColumn(card, index % columns);
            card.Margin = new Thickness(0d, 0d, index % columns < columns - 1 ? 8d : 0d,
                index / columns < rows - 1 ? 8d : 0d);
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
        if (propertyName == nameof(IdServerInput)) OnPropertyChanged(nameof(ApplyButtonText));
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
