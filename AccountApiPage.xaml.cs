using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using Microsoft.Win32;

namespace MCPanel;

public partial class AccountApiPage : UserControl, INotifyPropertyChanged, IDisposable
{
    private readonly AccountApiManagerService _service = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(4) };
    private CancellationTokenSource? _refreshCancellation;
    private AccountApiSnapshot? _snapshot;
    private string _refreshError = string.Empty;
    private string _manualErrorText = string.Empty;
    private bool _secretVisible;
    private bool _isBusy;
    private bool _disposed;
    private bool _wide;
    private string _operationStatusText = string.Empty;
    private string _operationHintText = string.Empty;

    public AccountApiPage()
    {
        InitializeComponent();
        DataContext = this;
        _timer.Tick += async (_, _) => await RefreshPageAsync();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void PageScroll_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var wide = e.NewSize.Width - SystemParameters.VerticalScrollBarWidth >= 840;
        if (wide == _wide && ConnectionGrid.RowDefinitions.Count != 0) return;
        _wide = wide;
        OnPropertyChanged(nameof(WideVisibility));
        foreach (var grid in new[] { ConnectionGrid, DiagnosticsGrid })
        {
            grid.ColumnDefinitions.Clear();
            grid.RowDefinitions.Clear();
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            if (wide) grid.ColumnDefinitions.Add(new ColumnDefinition());
            else grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var right = (FrameworkElement)grid.Children[1];
            Grid.SetColumn(right, wide ? 1 : 0);
            Grid.SetRow(right, wide ? 0 : 1);
            ((FrameworkElement)grid.Children[0]).Margin = wide ? new Thickness(0, 0, 6, 0) : default;
            right.Margin = wide ? new Thickness(6, 0, 0, 0) : new Thickness(0, 12, 0, 0);
        }
    }

    public Visibility WideVisibility => _wide ? Visibility.Visible : Visibility.Collapsed;
    public string RuntimeDirectoryText => _snapshot?.Configuration.RuntimeDirectory ?? "正在读取…";
    public string VersionText => _snapshot?.Version ?? string.Empty;
    public string EndpointText { get; private set; } = "等待检测";
    public string AccessScopeText { get; private set; } = "等待检测";
    public string AddressLabel => _snapshot is { Enabled: true, Reachable: true } ? "监听地址" : "配置地址";
    public string AddressHint { get; private set; } = "正在检查网络";
    public string AuthModeText => _snapshot?.Configuration.AuthenticationMode is { } mode &&
        !mode.Equals("Hmac", StringComparison.OrdinalIgnoreCase) ? mode : "HMAC 请求签名";
    public string DatabaseSummaryText => _snapshot is null ? "等待检测" : BuildDatabaseSummary(_snapshot);
    public string HealthStatusText => _snapshot is null ? "" : BuildHealthStatus(_snapshot) +
        (_snapshot.DatabaseCheckedAt.HasValue ? " · " + _snapshot.DatabaseCheckedAt.Value.ToLocalTime().ToString("HH:mm:ss") : "");
    public string WindowsServiceText => _snapshot?.WindowsServiceStatus ?? "等待检查";
    public string RuntimeStateText { get; private set; } = "等待检查";
    public string ServiceModeText => _snapshot?.ServiceInstalled == true ? "Windows 开机服务" : "服务未注册";
    public string DeviceIdText => string.IsNullOrWhiteSpace(_snapshot?.DeviceId) ? "未读取" : _snapshot!.DeviceId;
    public string CheckedAtText => _snapshot is null || _snapshot.CheckedAt == default
        ? "尚未检查" : _snapshot.CheckedAt.ToLocalTime().ToString("HH:mm:ss");
    public string LastRefreshText => "上次刷新 " + CheckedAtText;
    public string HeaderHintText => _snapshot is null ? "正在读取运行状态…" : BuildHeaderHint(_snapshot);
    public string ServiceStatusKind { get; private set; } = "Checking";
    public string OperationStatusText
    {
        get => _operationStatusText;
        private set
        {
            if (SetProperty(ref _operationStatusText, value)) OnPropertyChanged(nameof(OperationVisibility));
        }
    }
    public Visibility OperationVisibility => OperationStatusText.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    public string OperationHintText { get => _operationHintText; private set => SetProperty(ref _operationHintText, value); }
    public string LogsText => string.IsNullOrWhiteSpace(_snapshot?.LogsText) ? "暂无运行日志" : _snapshot!.LogsText;
    public string LogHintText => _snapshot?.Configuration.LogDirectory ?? "尚未创建日志目录";
    public bool AccountApiEnabled { get; private set; }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value)) OnPropertyChanged(string.Empty);
        }
    }

    public bool HasSigningSecret => _snapshot?.Configuration.HasSigningSecret == true;
    public string SecretToggleText => _secretVisible ? "隐藏" : "显示";
    public string GenerateActionText => HasSigningSecret ? "更换密钥" : "生成密钥";
    public string SecretDisplayText => !HasSigningSecret ? "尚未生成签名密钥" :
        _secretVisible ? _snapshot!.Configuration.SigningSecret : "••••••••••••••••••••••••";

    public bool CanInteract => !IsBusy;
    public bool CanToggleEnabled => !IsBusy && _snapshot is not null;
    public bool CanGenerateSecret => !IsBusy && _snapshot?.Configuration.ConfigExists == true;
    public bool CanCopySecret => !IsBusy && HasSigningSecret;
    public bool CanImportSettings => CanToggleEnabled && !AccountApiEnabled;
    public bool CanEditEndpoint => !IsBusy && _snapshot?.Configuration.ConfigExists == true;
    public bool CanOpenLogs => _snapshot?.Configuration.ConfigExists == true;
    public bool CanCheckDatabases => !IsBusy && _snapshot is { Enabled: true, Reachable: true };
    public string CheckDatabasesHint => CanCheckDatabases ? "检测云端配置的数据库连接，结果保留一分钟" :
        IsBusy ? "当前操作完成后可检测" : "请先启用账号 API 并等待服务上线";
    public IReadOnlyList<AccountApiProviderViewModel> Providers { get; private set; } = Array.Empty<AccountApiProviderViewModel>();
    public GridLength HealthyWidth => new(Providers.Count(item => item.IsHealthy), GridUnitType.Star);
    public GridLength UnhealthyWidth => new(Providers.Count(item => !item.IsHealthy), GridUnitType.Star);
    public Visibility ProviderSummaryVisibility => Providers.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string ProviderEmptyText => _snapshot switch
    {
        null => "正在检查服务状态…",
        { Enabled: false } => "启用账号 API 后，可检测云端配置的数据库连接。",
        { Reachable: false } => "本地服务未响应，暂时无法检测数据库。",
        { HealthStatus: "not_checked" } => "已收到云端配置。点击“检测连接”查看可用性和响应时间。",
        { HealthStatus: "check_failed" } => "本地桥接仍在线。请检查数据库连接后重试。",
        _ => "本地桥接已在线。请在云端后台添加数据库连接。"
    };
    public Visibility ProviderEmptyVisibility => Providers.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public string ErrorText => _manualErrorText.Length > 0 ? _manualErrorText :
        _refreshError.Length > 0 ? _refreshError : _snapshot?.ErrorText ?? string.Empty;
    public Visibility ErrorVisibility => string.IsNullOrWhiteSpace(ErrorText) ? Visibility.Collapsed : Visibility.Visible;

    public Task ActivateAsync()
    {
        if (_disposed) return Task.CompletedTask;
        _timer.Start();
        return RefreshPageAsync();
    }

    public void Deactivate()
    {
        _timer.Stop();
        _refreshCancellation?.Cancel();
        SetSecretVisible(false);
    }

    private async Task RefreshPageAsync()
    {
        if (_disposed || IsBusy || _refreshCancellation is { IsCancellationRequested: false }) return;
        using var refresh = new CancellationTokenSource();
        _refreshCancellation = refresh;
        try
        {
            var snapshot = await _service.RefreshAsync(refresh.Token);
            if (!_disposed && !refresh.IsCancellationRequested) ApplySnapshot(snapshot);
        }
        catch (OperationCanceledException) when (refresh.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (_disposed || refresh.IsCancellationRequested) return;
            _refreshError = "状态刷新失败。" + error.Message;
            OnPropertyChanged(string.Empty);
        }
        finally
        {
            if (ReferenceEquals(_refreshCancellation, refresh)) _refreshCancellation = null;
        }
    }

    internal void ApplySnapshot(AccountApiSnapshot snapshot)
    {
        if (snapshot.Configuration.SigningSecret != _snapshot?.Configuration.SigningSecret)
            _secretVisible = false;
        _refreshError = string.Empty;
        _snapshot = snapshot;
        AccountApiEnabled = snapshot.Enabled;
        ServiceStatusKind = GetStatusKind(snapshot);
        RuntimeStateText = !snapshot.Enabled ? "未启用" :
            snapshot.Reachable ? "本地桥接在线" :
            !snapshot.Configuration.ConfigExists ? "配置缺失" :
            snapshot.LocalProcessRunning ? "服务运行中，接口未响应" :
            snapshot.ServiceInstalled ? "服务未响应" : "服务未注册";
        UpdateAddress(snapshot);
        Providers = snapshot.Providers.Select(provider => new AccountApiProviderViewModel(provider)).ToArray();
        OnPropertyChanged(string.Empty);
    }

    private void UpdateAddress(AccountApiSnapshot snapshot)
    {
        var configuration = snapshot.Configuration;
        if (!configuration.ConfigExists)
        {
            EndpointText = "未配置";
            AccessScopeText = "未配置";
            AddressHint = "请检查服务配置";
            return;
        }

        var effective = string.IsNullOrWhiteSpace(snapshot.EffectiveBindAddress)
            ? configuration.BindAddress : snapshot.EffectiveBindAddress;
        var address = AccountApiAddress.Resolve(effective);
        EndpointText = AccountApiConfiguration.FormatUriHost(address.Host) + ":" + configuration.Port;
        var local = AccountApiManagerService.IsLoopbackAddress(effective);
        var fallback = local && !AccountApiManagerService.IsLoopbackAddress(configuration.BindAddress);
        var wildcard = AccountApiAddress.IsWildcard(effective);
        var noAdapter = wildcard && AccountApiManagerService.IsLoopbackAddress(address.Host);
        AccessScopeText = fallback ? "权限不足，已回退本机" : local || noAdapter ? "仅本机" :
            address.IsIPv6 ? "本机 IPv6" :
            address.IsPublic ? "公网 IPv4" : "本机 IP";
        AddressHint = !snapshot.Enabled ? "服务未启用" :
            !snapshot.Reachable ? "等待服务响应" :
            fallback ? "请检查监听权限" :
            local ? "仅限本机访问" :
            noAdapter ? "未检测到可用网卡" :
            address.IsIPv6 ? (wildcard ? "未检测到可用 IPv4" : "按配置监听 IPv6") :
            address.IsPublic ? "公网连通性未验证" :
            wildcard ? "未检测到直连公网 IPv4" : "按配置地址监听";
    }

    private static string BuildDatabaseSummary(AccountApiSnapshot snapshot)
    {
        if (!snapshot.Enabled)
        {
            return "未启用";
        }

        if (snapshot.Providers.Count == 0)
        {
            return snapshot.Reachable ? "云端管理" : "未检测";
        }

        var healthy = snapshot.Providers.Count(provider => provider.IsHealthy);
        return healthy == snapshot.Providers.Count
            ? healthy + " 个连接正常"
            : healthy + " 正常 / " + (snapshot.Providers.Count - healthy) + " 异常";
    }

    private static string BuildHealthStatus(AccountApiSnapshot snapshot)
    {
        if (!snapshot.Enabled)
        {
            return "手动启用后检测";
        }

        if (!snapshot.Reachable)
        {
            return "等待服务响应";
        }

        return snapshot.HealthStatus switch
        {
            "ok" => "全部连接正常",
            "setup_required" => "尚无云端连接配置",
            "not_checked" => "点击检测数据库连接",
            "check_failed" => "数据库检测未完成",
            "degraded" => "至少一个连接异常",
            _ => snapshot.HealthStatus
        };
    }

    private static string GetStatusKind(AccountApiSnapshot snapshot)
    {
        if (!snapshot.Enabled)
        {
            return "Disabled";
        }

        if (!snapshot.Configuration.ConfigExists)
        {
            return "Missing";
        }

        if (!snapshot.Reachable)
        {
            return "Offline";
        }

        return snapshot.Healthy || snapshot.HealthStatus == "setup_required"
            ? "Healthy"
            : "Degraded";
    }

    private static string BuildHeaderHint(AccountApiSnapshot snapshot)
    {
        if (!snapshot.Configuration.ConfigExists) return "未找到配置文件，请检查数据目录或导入桥接设置。";
        if (!snapshot.Enabled) return "账号 API 已停用。启用后将按配置监听端口。";
        if (!snapshot.Configuration.HasSigningSecret) return "正在等待生成 HMAC 签名密钥。";
        return snapshot.Reachable
            ? "本地桥接已在线。数据库连接由云端管理，账号请求在本机执行。"
            : "接口尚未响应，请检查监听端口和运行日志。";
    }

    private async Task RunOperationAsync(string label, Func<Task> action, string success)
    {
        if (_disposed || IsBusy) return;
        IsBusy = true;
        _refreshCancellation?.Cancel();
        _manualErrorText = string.Empty;
        OperationStatusText = "正在" + label + "…";
        OperationHintText = string.Empty;
        try
        {
            // SCM and listener configuration can wait synchronously for elevation.
            await Task.Run(action);
            OperationStatusText = success;
        }
        catch (Exception error)
        {
            if (_disposed) return;
            _manualErrorText = error.Message;
            OperationStatusText = label + "失败";
            if (_snapshot is not null) ApplySnapshot(_snapshot);
            MessageBox.Show(error.Message, "账号 API", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            IsBusy = false;
            await RefreshPageAsync();
        }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        _manualErrorText = string.Empty;
        OperationStatusText = string.Empty;
        await RefreshPageAsync();
    }

    private async void DetectDatabases_Click(object sender, RoutedEventArgs e)
    {
        if (!CanCheckDatabases) return;
        _refreshCancellation?.Cancel();
        _manualErrorText = string.Empty;
        OperationStatusText = "正在检测数据库连接…";
        OperationHintText = string.Empty;
        IsBusy = true;
        try
        {
            var snapshot = await _service.RefreshAsync(checkDatabases: true);
            if (_disposed) return;
            ApplySnapshot(snapshot);
            OperationStatusText = snapshot.HealthStatus switch
            {
                "check_failed" => "数据库检测未完成",
                "setup_required" => "尚无云端数据库配置",
                "degraded" => "部分数据库连接异常",
                "ok" when snapshot.Reachable && snapshot.Providers.Count > 0 => "数据库检测完成",
                _ => "当前无法检测数据库"
            };
        }
        catch (Exception error)
        {
            _manualErrorText = error.Message;
            OperationStatusText = "数据库检测失败";
        }
        finally { IsBusy = false; }
    }

    private async void EditEndpoint_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || _snapshot?.Configuration.ConfigExists != true)
        {
            return;
        }

        var currentPort = _snapshot.Configuration.Port;
        var dialog = PanelInputDialog.CreateAccountApiPortEditor(currentPort);
        var owner = Window.GetWindow(this);
        if (owner is not null)
        {
            dialog.Owner = owner;
            if (owner is MainWindow main) PanelThemeService.ApplyLocal(main.IsDarkThemeActive, dialog.Resources);
        }

        if (dialog.ShowDialog() != true ||
            !int.TryParse(dialog.ResultText, out var port) ||
            port == currentPort)
        {
            return;
        }

        await RunOperationAsync("修改监听端口", () => _service.SetPortAsync(port), "监听端口已更新");
    }

    private void CopyAddress_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEditEndpoint) return;
        RunUiAction(() =>
        {
            Clipboard.SetText(EndpointText);
            OperationStatusText = "已复制地址";
            OperationHintText = EndpointText;
        });
    }

    private async void Enabled_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton || !CanToggleEnabled) return;
        var enabled = !AccountApiEnabled;
        AccountApiEnabled = enabled;
        ServiceStatusKind = enabled ? "Starting" : "Disabled";
        RuntimeStateText = enabled ? "正在启动…" : "正在停止…";
        await RunOperationAsync(enabled ? "启用账号 API" : "停用账号 API",
            () => _service.SetEnabledAsync(enabled), enabled ? "账号 API 已启用" : "账号 API 已停用");
    }

    private async void Details_Click(object sender, RoutedEventArgs e)
    {
        var owner = Window.GetWindow(this);
        var details = new AccountApiDetailsDialog(this) { Owner = owner };
        if (owner is MainWindow main) PanelThemeService.ApplyLocal(main.IsDarkThemeActive, details.Resources);
        if (details.ShowDialog() != true) return;
        if (!CanImportSettings) return;
        var dialog = new OpenFileDialog
        {
            Title = "导入 Account API 配置",
            Filter = "Account API 配置|config.ini|配置文件 (*.ini)|*.ini",
            CheckFileExists = true,
            Multiselect = false
        };
        if (Directory.Exists(_service.ConfiguredRuntimeDirectory))
        {
            dialog.InitialDirectory = _service.ConfiguredRuntimeDirectory;
        }

        if (dialog.ShowDialog(owner) != true || !CanImportSettings) return;
        SetSecretVisible(false);
        var fileName = dialog.FileName;
        await RunOperationAsync("导入桥接设置", () =>
        {
            _service.SetRuntimeDirectory(fileName);
            return Task.CompletedTask;
        }, "已导入桥接设置");
    }

    internal void OpenRuntimeDirectory() => RunUiAction(_service.OpenRuntimeDirectory);
    private void OpenLogs_Click(object sender, RoutedEventArgs e) => RunUiAction(_service.OpenLogDirectory);

    private void SetSecretVisible(bool visible)
    {
        _secretVisible = visible;
        OnPropertyChanged(nameof(SecretToggleText));
        OnPropertyChanged(nameof(SecretDisplayText));
    }

    private void ToggleSecret_Click(object sender, RoutedEventArgs e) =>
        SetSecretVisible(CanCopySecret && !_secretVisible);

    private void CopySecret_Click(object sender, RoutedEventArgs e)
    {
        if (!CanCopySecret) return;
        RunUiAction(() =>
        {
            var secret = _snapshot!.Configuration.SigningSecret;
            Clipboard.SetText(secret);
            ClipboardSafety.ScheduleClear(secret);
            OperationStatusText = "已复制签名密钥";
            OperationHintText = "请在云端后台同步设置此密钥。";
        });
    }

    private async void GenerateSecret_Click(object sender, RoutedEventArgs e)
    {
        if (!CanGenerateSecret) return;
        if (HasSigningSecret && MessageBox.Show(
            "生成新密钥后，云端后台保存的旧密钥会立即失效，是否继续？", "更换 HMAC 密钥",
            MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        SetSecretVisible(false);
        await RunOperationAsync("更新签名密钥", async () =>
        {
            _service.GenerateSigningSecret();
            try
            {
                if (_service.IsLocalProcessRunning()) await _service.RestartAsync();
            }
            catch (Exception error)
            {
                throw new InvalidOperationException("新密钥已保存，服务重启失败。" + error.Message, error);
            }
        }, "已更新签名密钥，请复制后同步到云端后台。");
    }

    private void RunUiAction(Action action)
    {
        try
        {
            _manualErrorText = string.Empty;
            action();
            OnPropertyChanged(nameof(ErrorText));
            OnPropertyChanged(nameof(ErrorVisibility));
        }
        catch (Exception error)
        {
            _manualErrorText = error.Message;
            OnPropertyChanged(string.Empty);
            MessageBox.Show(error.Message, "账号管理 API", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnPropertyChanged(string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    private bool SetProperty<T>(
        ref T field,
        T value,
        [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _timer.Stop();
        _refreshCancellation?.Cancel();
        _service.Dispose();
    }
}

public sealed class AccountApiProviderViewModel
{
    public AccountApiProviderViewModel(AccountApiProviderStatus source)
    {
        Name = string.IsNullOrWhiteSpace(source.Name) ? source.Id : source.Name;
        IsHealthy = source.IsHealthy;
        Error = source.Error;
        LatencyText = source.LatencyMs is int latency ? latency + " ms" : string.Empty;
        StatusText = source.IsHealthy
            ? "连接正常"
            : string.IsNullOrWhiteSpace(source.Error) ? "连接失败" : source.Error;
    }

    public string Name { get; }
    public bool IsHealthy { get; }
    public string Error { get; }
    public string LatencyText { get; }
    public string StatusText { get; }
}
