using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Interop;
using System.Windows.Shell;
using System.Windows.Threading;
using System.Xml.Linq;
using Microsoft.Win32;

namespace MCPanel;

public partial class MainWindow : Window
{
    private const int DwmWindowCornerPreferenceAttribute = 33;
    private const int DwmCornerPreferenceDoNotRound = 1;
    private const int DwmCornerPreferenceRound = 2;
    private static readonly TimeSpan EnvironmentRuntimeRefreshInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan BackgroundRuntimeRefreshInterval = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ProductRouteForegroundSyncInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ProductRouteBackgroundSyncInterval = TimeSpan.FromSeconds(30);

    [DllImport("dwmapi.dll", EntryPoint = "DwmSetWindowAttribute")]
    private static extern int DwmSetWindowAttribute(
        IntPtr hwnd,
        int attribute,
        ref int value,
        int valueSize);

    private readonly MainViewModel _model;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly McPanelStoreClient _storeClient = new();
    private readonly EnvironmentInstaller _environmentInstaller = new();
    private readonly EnvironmentRuntimeService _runtimeService = new();
    private readonly ProductWebsiteService _productWebsiteService;
    private readonly CustomWebsiteService _customWebsiteService = new();
    private readonly FrpManager _frpManager = new();
    private readonly ProductDeploymentService _deploymentService = new();
    private readonly ProductInstallQueueService _productInstallQueue;
    private readonly TomcatProductInstanceManager _tomcatInstanceManager = new();
    private readonly PanelSettingsService _settingsService = new();
    private readonly ApplicationUpdateService _applicationUpdateService = new();
    private bool _isDarkThemeActive;
    private bool _monitoringStarted;
    private readonly bool _monitorAwareScaling;
    private bool _runtimeRefreshInFlight;
    private DateTime _nextRuntimeRefreshUtc = DateTime.MinValue;
    private bool _productRouteSyncInFlight;
    private DateTime _nextProductRouteSyncUtc = DateTime.MinValue;
    private readonly RuntimeRefreshCoordinator _runtimeRefresh = new();
    private bool _isClosed;
    private bool _closeAfterActivationFailure;
    private int _panelMemoryCleanupInProgress;
    private bool _productUninstallInProgress;
    private CancellationTokenSource? _productUninstallCancellation;
    private CancellationTokenSource? _databaseToolCancellation;

    internal bool IsDarkThemeActive => _isDarkThemeActive;

    public MainWindow() : this(true, null) { }

    internal MainWindow(bool initializeRuntime, string? queueDataRoot)
    {
        // Tests build windows at fixed sizes; only the real panel follows the monitor.
        _monitorAwareScaling = initializeRuntime;
        _model = new MainViewModel(initializeRuntime);
        _model.ComponentOperations.BusyChanged += (_, _) =>
        {
            _runtimeRefresh.Invalidate();
            // Installs, removals and service actions change which MySQL
            // instances exist; rediscover instead of reusing the short cache.
            MySqlInstallationDetector.Invalidate();
            _nextRuntimeRefreshUtc = DateTime.MinValue;
        };
        InitializeComponent();
        InitializeApplicationUpdateIndicator();
        InitializeAdminGate(initializeRuntime);
        _productWebsiteService = new ProductWebsiteService(_runtimeService);
        _productInstallQueue = new ProductInstallQueueService(_model.InstallationProgress, queueDataRoot, initializeRuntime);
        _productInstallQueue.ItemChanged += ProductInstallQueue_ItemChanged;
        _productInstallQueue.ProgressChanged += ProductInstallQueue_ProgressChanged;
        _productInstallQueue.ItemFinished += ProductInstallQueue_ItemFinished;
        _model.ThemeMode = _settingsService.GetThemeMode();
        LoadQueueTomcatRestartSetting();
        ApplySelectedTheme();
        SystemEvents.UserPreferenceChanged += SystemEvents_UserPreferenceChanged;
        SystemEvents.DisplaySettingsChanged += SystemEvents_DisplaySettingsChanged;
        SourceInitialized += (_, _) =>
        {
            HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(ResponsiveWindowSizing.LimitMaximizedToWorkArea);
            FitWindowToMonitor();
            ApplyWindowCornerPreference();
        };
        StateChanged += (_, _) => UpdateWindowStateChrome();
        DpiChanged += (_, _) => UpdateUiScaleForMonitor();
        LocationChanged += (_, _) => UpdateUiScaleForMonitor();
        Closing += MainWindow_Closing;
        ContentRendered += (_, _) =>
        {
            HomeNavButton.IsChecked = true;
            Dispatcher.BeginInvoke(
                new Action(FocusActiveNavigationItem),
                DispatcherPriority.ApplicationIdle);
        };
        Activated += (_, _) =>
        {
            _nextRuntimeRefreshUtc = DateTime.MinValue;
            _nextProductRouteSyncUtc = DateTime.MinValue;
            Dispatcher.BeginInvoke(
                new Action(FocusActiveNavigationItem),
                DispatcherPriority.ApplicationIdle);
        };
        UpdateWindowStateChrome();
        Closed += (_, _) =>
        {
            _isClosed = true;
            SystemEvents.UserPreferenceChanged -= SystemEvents_UserPreferenceChanged;
            SystemEvents.DisplaySettingsChanged -= SystemEvents_DisplaySettingsChanged;
            _timer.Stop();
            CloseDownloadQueueFlyout();
            _productInstallQueue.Dispose();
            _productUninstallCancellation?.Cancel();
            _productUninstallCancellation?.Dispose();
            _databaseToolCancellation?.Cancel();
            _databaseToolCancellation?.Dispose();
            AccountApiPageControl.Dispose();
            RustDeskPageControl.Dispose();
            LogViewerPageControl.Dispose();
            _model.Dispose();
            _frpManager.Dispose();
            _storeClient.Dispose();
            _environmentInstaller.Dispose();
        };
        DataContext = _model;
        RefreshPanelMemoryUsage();
        _timer.Tick += async (_, _) =>
        {
            // Keep queue supervision alive even when the window is hidden; it only
            // reads tiny progress/heartbeat files and owns durable install recovery.
            _productInstallQueue.Tick();
            _model.InstallationProgress.Tick();

            if (!_monitoringStarted) return;

            var now = DateTime.UtcNow;
            if (!_productRouteSyncInFlight && now >= _nextProductRouteSyncUtc)
            {
                await RefreshProductRuntimeBindingsAsync(force: true);
            }

            if (IsVisible && WindowState != WindowState.Minimized && HomePage.IsVisible)
            {
                _model.TickSystemState();
            }

            if (_runtimeRefreshInFlight || !IsVisible || WindowState == WindowState.Minimized)
            {
                return;
            }

            now = DateTime.UtcNow;
            if (now < _nextRuntimeRefreshUtc)
            {
                return;
            }

            var refreshInterval = EnvironmentPage.IsVisible
                ? EnvironmentRuntimeRefreshInterval
                : BackgroundRuntimeRefreshInterval;
            _nextRuntimeRefreshUtc = now + refreshInterval;

            _runtimeRefreshInFlight = true;
            try
            {
                await RefreshEnvironmentStatesAsync(preserveBusy: true);
            }
            catch (Exception ex)
            {
                WriteRuntimeRefreshError(ex);
            }
            finally
            {
                _runtimeRefreshInFlight = false;
            }
        };
        if (!initializeRuntime) return;
        _model.RefreshSystemState();
        _deploymentService.PruneStaleDeploymentState();
        TomcatProductStartupManager.RefreshRegistration();
        _model.RefreshInstalledProducts();
        _model.RefreshCustomWebsites(_customWebsiteService.LoadAll());
        _model.StoreDataRoot = _settingsService.StoreDataRoot;
        _model.IsStartupEnabled = _settingsService.IsStartupEnabled();
        RefreshDatabaseToolState();
        var updateResult = UpdaterProgress.DescribeRunningUpdate(ComponentPaths.ApplicationRoot) ??
            _applicationUpdateService.ConsumeLastUpdateResult();
        if (!string.IsNullOrWhiteSpace(updateResult))
        {
            _model.SettingsStatus = updateResult;
        }
        Loaded += async (_, _) =>
        {
            if (_monitoringStarted)
            {
                return;
            }

            _monitoringStarted = true;
            FitWindowToMonitor();
            _runtimeRefreshInFlight = true;
            _timer.Start();
            try
            {
                _productInstallQueue.ResumePending();
                await RefreshProductRuntimeBindingsAsync(force: true);
                await RefreshEnvironmentStatesAsync();
                _nextRuntimeRefreshUtc = DateTime.UtcNow + BackgroundRuntimeRefreshInterval;
                RefreshPanelMemoryUsage();
            }
            catch (Exception ex)
            {
                WriteRuntimeRefreshError(ex);
            }
            finally
            {
                _runtimeRefreshInFlight = false;
            }
        };
    }

    private static void WriteRuntimeRefreshError(Exception exception)
    {
        PanelLog.WriteThrottled(PanelLog.WorkLog("runtime-refresh-error.log"), "运行状态刷新失败", exception);
    }

    private void SystemEvents_UserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (_model.ThemeMode == PanelThemeMode.System &&
            e.Category is (UserPreferenceCategory.General or UserPreferenceCategory.VisualStyle))
        {
            Dispatcher.Invoke(ApplySelectedTheme);
        }
    }

    private void SystemEvents_DisplaySettingsChanged(object? sender, EventArgs e)
    {
        if (!Dispatcher.HasShutdownStarted)
        {
            Dispatcher.BeginInvoke(FitWindowToMonitor, DispatcherPriority.Loaded);
        }
    }

    private void FitWindowToMonitor()
    {
        var scale = _monitorAwareScaling ? ResponsiveWindowSizing.UiScaleForCurrentMonitor(this) : 1d;
        ResponsiveWindowSizing.FitToCurrentMonitor(this, scale);
        ApplyUiScale(scale);
    }

    private void ApplySelectedTheme()
    {
        var dark = _model.ThemeMode switch
        {
            PanelThemeMode.Dark => true,
            PanelThemeMode.Light => false,
            _ => IsSystemDarkTheme()
        };

        ApplyTheme(dark);
    }

    private void ApplyTheme(bool dark)
    {
        _isDarkThemeActive = dark;
        PanelThemeService.Apply(dark, Resources);
    }

    internal void ThemeMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton button || button.Tag is not string value ||
            !Enum.TryParse<PanelThemeMode>(value, ignoreCase: true, out var mode))
        {
            return;
        }

        var previousMode = _model.ThemeMode;
        _model.ThemeMode = mode;
        ApplySelectedTheme();
        try
        {
            _settingsService.SetThemeMode(mode);
            _model.SettingsStatus = mode switch
            {
                PanelThemeMode.Light => "已切换为浅色模式。",
                PanelThemeMode.Dark => "已切换为夜间模式。",
                _ => "已切换为跟随系统主题。"
            };
        }
        catch (Exception ex)
        {
            _model.ThemeMode = previousMode;
            ApplySelectedTheme();
            _model.SettingsStatus = $"主题配置保存失败：{ex.Message}";
            MessageBox.Show(_model.SettingsStatus, "面板设置", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private static bool IsSystemDarkTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int value && value == 0;
        }
        catch
        {
            return false;
        }
    }

    private sealed record RuntimeSample(EnvironmentRuntimeSnapshot Snapshot, EnvironmentRuntimeState? FrpState,
        IReadOnlyDictionary<EnvironmentKind, string> Errors);

    private Task RefreshEnvironmentStatesAsync(bool preserveBusy = false) =>
        _runtimeRefresh.RefreshAsync(CaptureRuntimeSampleAsync, sample =>
        {
            if (_isClosed) return;
            _model.ApplyRuntimeStates(sample.Snapshot.States, sample.FrpState,
                sample.Snapshot.InstallDirectories, preserveBusy, sample.Errors);
        });

    private async Task<RuntimeSample> CaptureRuntimeSampleAsync()
    {
        var snapshotTask = Task.Run(_runtimeService.GetSnapshot);
        var frpTask = Task.Run(() => CaptureComponentState(_frpManager.GetState));
        await Task.WhenAll(snapshotTask, frpTask);
        var snapshot = await snapshotTask;
        var frp = await frpTask;
        var errors = snapshot.ProbeErrors is null
            ? new Dictionary<EnvironmentKind, string>()
            : snapshot.ProbeErrors.ToDictionary(pair => pair.Key, pair => pair.Value);
        if (frp.Value is not null) errors[EnvironmentKind.FrpTunnel] = frp.Value;
        return new RuntimeSample(snapshot, frp.Key, errors);
    }

    private async Task RefreshRuntimeStatesAfterOperationAsync()
    {
        // Invalidate a refresh that may have started before the failed operation
        // finished. Otherwise an older snapshot can overwrite the real state.
        _runtimeRefresh.Invalidate();
        try
        {
            await RefreshEnvironmentStatesAsync(preserveBusy: true);
        }
        catch (Exception refreshError)
        {
            WriteRuntimeRefreshError(refreshError);
        }
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        if (e.ClickCount == 2)
        {
            ToggleWindowState();
            return;
        }

        if (WindowState != WindowState.Maximized)
        {
            DragMove();
        }
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e) => ToggleWindowState();

    private void ToggleWindowState() => WindowState = WindowState == WindowState.Maximized
        ? WindowState.Normal
        : WindowState.Maximized;

    private void UpdateWindowStateChrome()
    {
        if (MaximizeButton is null)
        {
            return;
        }

        var maximized = WindowState == WindowState.Maximized;
        MaximizeButton.Content = maximized ? "\uE923" : "\uE922";
        MaximizeButton.ToolTip = maximized ? "还原" : "最大化";
        AutomationProperties.SetName(MaximizeButton, maximized ? "还原" : "最大化");
        var chrome = WindowChrome.GetWindowChrome(this);
        if (chrome is not null)
        {
            chrome.CornerRadius = maximized ? new CornerRadius(0) : new CornerRadius(12);
        }
        ApplyWindowCornerPreference();
    }

    private void ApplyWindowCornerPreference()
    {
        if (Environment.OSVersion.Platform != PlatformID.Win32NT ||
            Environment.OSVersion.Version.Build < 22000)
        {
            return;
        }

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        try
        {
            var preference = WindowState == WindowState.Maximized
                ? DwmCornerPreferenceDoNotRound
                : DwmCornerPreferenceRound;
            _ = DwmSetWindowAttribute(
                hwnd,
                DwmWindowCornerPreferenceAttribute,
                ref preference,
                sizeof(int));
        }
        catch (DllNotFoundException)
        {
        }
        catch (EntryPointNotFoundException)
        {
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        if (Application.Current is App app && !app.HasTrayIcon)
        {
            Close();
            return;
        }

        // Closing the main window means "go to tray" in MCPanel. Keep the
        // queue worker and durable state alive; the tray icon can restore the
        // window and the queue button can reopen the progress panel later.
        _model.InstallationProgress.Hide();
        CloseDownloadQueueFlyout();
        Hide();
    }

    internal void CloseAfterActivationFailure()
    {
        _closeAfterActivationFailure = true;
        // Remove a partially displayed shell even if resource cleanup fails.
        try { Hide(); }
        finally { Close(); }
    }

    private void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (_closeAfterActivationFailure || Dispatcher.HasShutdownStarted ||
            Application.Current is not App app ||
            app.IsExiting ||
            !app.HasTrayIcon)
        {
            return;
        }

        // Alt+F4 and the shell close gesture follow the same close-to-tray
        // contract as the custom title-bar button. Only the tray's explicit
        // "退出 MCGoPanel" path is allowed to close this window.
        e.Cancel = true;
        _model.InstallationProgress.Hide();
        CloseDownloadQueueFlyout();
        Hide();
    }

    internal void OpenRemoteAssistance()
    {
        foreach (var child in NavItemsPanel.Children)
            if (child is RadioButton { CommandParameter: "RustDesk" } button)
            {
                if (button.IsChecked == true) _ = RustDeskPageControl.ActivateAsync();
                else button.IsChecked = true;
                RustDeskPageControl.PageScroll.ScrollToTop();
                break;
            }
    }

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton button || button.CommandParameter is not string page)
        {
            return;
        }

        ActivatePage(page, button);
    }

    /// <summary>
    /// 产品管理 has no tab of its own: it opens from the 网站 toolbar and keeps
    /// the 网站 tab highlighted while it is shown.
    /// </summary>
    internal void ShowProductsPage()
    {
        if (SitesNavButton.IsChecked != true)
        {
            SitesNavButton.IsChecked = true;
        }

        ActivatePage("Products", SitesNavButton);
    }

    private void ShowSitesPage() => ActivatePage("Sites", SitesNavButton);

    private void OpenProducts_Click(object sender, RoutedEventArgs e) => ShowProductsPage();

    private void ProductsBack_Click(object sender, RoutedEventArgs e) => ShowSitesPage();

    // Checked does not fire again for an already selected tab, so a click on
    // 网站 while 产品管理 is shown returns to the site list here.
    private void SitesNav_Click(object sender, RoutedEventArgs e)
    {
        if (ProductsPage.Visibility == Visibility.Visible)
        {
            ShowSitesPage();
        }
    }

    private void ActivatePage(string page, RadioButton button)
    {
        FrameworkElement activePage = page switch
        {
            "Home" => HomePage,
            "Sites" => SitesPage,
            "Products" => ProductsPage,
            "Environment" => EnvironmentPage,
            "Express" => ExpressPageControl,
            "AccountApi" => AccountApiPageControl,
            "RustDesk" => RustDeskPageControl,
            "Logs" => LogViewerPageControl,
            _ => HomePage
        };

        SetPageVisibility(HomePage, activePage == HomePage);
        SetPageVisibility(SitesPage, activePage == SitesPage);
        SetPageVisibility(ProductsPage, activePage == ProductsPage);
        SetPageVisibility(ExpressPageControl, activePage == ExpressPageControl);
        SetPageVisibility(EnvironmentPage, activePage == EnvironmentPage);
        SetPageVisibility(AccountApiPageControl, activePage == AccountApiPageControl);
        SetPageVisibility(RustDeskPageControl, activePage == RustDeskPageControl);
        SetPageVisibility(LogViewerPageControl, activePage == LogViewerPageControl);
        SearchBox.Focusable = page == "Products";
        SearchBox.IsTabStop = page == "Products";
        SearchBox.IsEnabled = page == "Products";
        SearchBox.Visibility = page == "Products" ? Visibility.Visible : Visibility.Collapsed;
        if (page != "Products")
        {
            CloseDownloadQueueFlyout();
        }
        FocusNavigationItem(button);
        Dispatcher.BeginInvoke(
            new Action(() => FocusNavigationItem(button)),
            DispatcherPriority.ApplicationIdle);
        if (page == "AccountApi")
        {
            _ = AccountApiPageControl.ActivateAsync();
        }
        else
        {
            AccountApiPageControl.Deactivate();
        }

        if (page == "RustDesk")
        {
            _ = RustDeskPageControl.ActivateAsync();
        }
        else
        {
            RustDeskPageControl.Deactivate();
        }

        if (page == "Logs")
        {
            LogViewerPageControl.Activate();
        }

        if (page == "Home")
        {
            _model.RefreshSystemState();
        }
        else if (page == "Environment")
        {
            // The next one-second scheduler pulse performs an immediate snapshot,
            // then switches to the 5-second Environment-page cadence.
            _nextRuntimeRefreshUtc = DateTime.MinValue;
        }
        else if (page == "Sites")
        {
            _model.RefreshInstalledProducts();
            _model.RefreshCustomWebsites(_customWebsiteService.LoadAll());
            _nextProductRouteSyncUtc = DateTime.MinValue;
        }

    }

    private static void SetPageVisibility(UIElement element, bool visible)
    {
        element.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private void FocusNavigationItem(RadioButton button)
    {
        Keyboard.ClearFocus();
        FocusManager.SetFocusedElement(DesignSurface, button);
        Keyboard.Focus(PageFocusSentinel);
    }

    private void FocusActiveNavigationItem()
    {
        foreach (var child in NavItemsPanel.Children)
        {
            if (child is RadioButton { IsChecked: true } button)
            {
                FocusNavigationItem(button);
                return;
            }
        }
    }
}
