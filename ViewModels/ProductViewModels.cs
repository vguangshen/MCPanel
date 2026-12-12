using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Windows;
using System.Windows.Media;
using System.Xml.Linq;

namespace MCPanel;

public enum ProductSource
{
    Local,
    Online
}

public sealed class CustomWebsiteItem
{
    public CustomWebsiteItem(CustomWebsiteDefinition definition)
    {
        Definition = definition;
        Url = CustomWebsiteService.BuildUrl(definition);
    }

    public CustomWebsiteDefinition Definition { get; }
    public string Name => Definition.Name;
    public string PhysicalPath => Definition.PhysicalPath;
    public string Url { get; }

    public string DomainSummary => Definition.Domains.Count == 0
        ? $"所有主机 · HTTP :{Definition.HttpPort}"
        : $"{string.Join("、", Definition.Domains)} · HTTP :{Definition.HttpPort}";
    public string SecuritySummary => Definition.SslEnabled
        ? $"HTTPS :{Definition.HttpsPort}{(Definition.RedirectHttpToHttps ? " · 强制跳转" : string.Empty)}"
        : "未启用 HTTPS";
    public string PoolSummary => $"应用程序池：{Definition.ApplicationPoolName} · {(Definition.ManagedRuntimeVersion.Length == 0 ? "无托管代码" : Definition.ManagedRuntimeVersion)}";
}

public sealed class InstalledProductItem : ObservableObject
{
    private string _siteDisplayText = "尚未绑定 IIS";
    private string _poolDisplayText = "应用程序池：未创建";
    private string _url = string.Empty;
    private string _domainDisplayText = "独立域名：未配置";
    private bool _isTomcatDeployment;
    private bool _isManagementExpanded;
    private TomcatProductRuntimeMode _tomcatRuntimeMode = TomcatProductRuntimeMode.Stopped;
    private int _tomcatPort;

    public InstalledProductItem(ProductItem product, string installPath)
    {
        Product = product;
        InstallPath = installPath;
        RefreshRuntime();
    }

    public ProductItem Product { get; }
    public string ProductId => Product.ProductId;
    public string DisplayName => Product.DisplayName;
    public string IconPath => Product.IconPath;
    public string EnvironmentSummary => Product.EnvironmentSummary;
    public string InstallPath { get; }
    public string RemoveActionText => Product.IsExternalPlatform ? "解除绑定" : "卸载";
    public string SiteDisplayText { get => _siteDisplayText; private set => SetProperty(ref _siteDisplayText, value); }
    public string PoolDisplayText { get => _poolDisplayText; private set => SetProperty(ref _poolDisplayText, value); }
    public string Url { get => _url; private set => SetProperty(ref _url, value); }
    public string DomainDisplayText { get => _domainDisplayText; private set => SetProperty(ref _domainDisplayText, value); }
    public bool IsManagementExpanded
    {
        get => _isManagementExpanded;
        set => SetProperty(ref _isManagementExpanded, value);
    }
    public bool IsTomcatDeployment
    {
        get => _isTomcatDeployment;
        private set
        {
            if (SetProperty(ref _isTomcatDeployment, value))
            {
                OnPropertyChanged(nameof(IsIisDeployment));
                OnPropertyChanged(nameof(DeploymentLabel));
                OnPropertyChanged(nameof(CanStartTomcatProduct));
            }
        }
    }
    public bool IsIisDeployment => !IsTomcatDeployment;
    public TomcatProductRuntimeMode TomcatRuntimeMode
    {
        get => _tomcatRuntimeMode;
        private set
        {
            if (SetProperty(ref _tomcatRuntimeMode, value))
            {
                OnPropertyChanged(nameof(CanStartTomcatProduct));
            }
        }
    }
    public bool CanStartTomcatProduct => IsTomcatDeployment && TomcatRuntimeMode is TomcatProductRuntimeMode.Stopped or TomcatProductRuntimeMode.Shared;
    public string DeploymentLabel
    {
        get
        {
            if (!IsTomcatDeployment)
            {
                return "IIS 部署";
            }

            var port = _tomcatPort;
            return port is > 0 and <= 65535
                ? $"Tomcat 独立端口 :{port}"
                : "Tomcat 端口待自动修复";
        }
    }
    internal void ApplyTomcatRuntime(TomcatProductRuntimeInfo runtime) => TomcatRuntimeMode = runtime.Mode;

    public void RefreshRuntime()
    {
        try
        {
            var domain = new ProductWebsiteService(new EnvironmentRuntimeService()).Load(ProductId);
            DomainDisplayText = domain.Enabled
                ? $"独立域名：{domain.Domains}{(domain.SslEnabled ? $" · HTTPS :{domain.HttpsPort}" : $" · HTTP :{domain.HttpPort}")}"
                : ResolveGlobalDomainDisplay(ProductId);
        }
        catch
        {
            DomainDisplayText = "独立域名：配置状态不可读";
        }

        var iisInfo = ProductDeploymentService.LoadIisDeploymentInfo(ProductId);
        var tomcatDeployment = iisInfo is null || Product.RunEnvironment?.IndexOf("Tomcat", StringComparison.OrdinalIgnoreCase) >= 0
            ? FindTomcatDeployment() : null;
        if (tomcatDeployment is not null)
        {
            IsTomcatDeployment = true;
            _tomcatPort = tomcatDeployment.Value.Port;
            if (tomcatDeployment.Value.Port is <= 0 or > 65535)
            {
                SiteDisplayText = $"Tomcat / {ProductId}";
                PoolDisplayText = $"应用上下文：/{ProductId}";
                Url = string.Empty;
                return;
            }

            SiteDisplayText = $"Tomcat / {ProductId}";
            PoolDisplayText = $"应用上下文：/{ProductId}";
            Url = $"http://localhost:{tomcatDeployment.Value.Port}/{ProductId}/";

            TomcatRuntimeMode = TomcatProductRuntimeMode.Stopped;
            return;
        }

        IsTomcatDeployment = Product.IsExternalPlatform && Product.RunEnvironment == "Tomcat";
        if (IsTomcatDeployment)
        {
            SiteDisplayText = $"Tomcat / {ProductId}";
            PoolDisplayText = "未找到 Tomcat 部署信息";
            Url = string.Empty;
            return;
        }
        TomcatRuntimeMode = TomcatProductRuntimeMode.Stopped;
        var info = iisInfo;
        if (info is null)
        {
            SiteDisplayText = $"MCPanel / {ProductId}";
            PoolDisplayText = $"应用程序池：{ProductId}（未创建）";
            Url = $"http://localhost:8088/{ProductId}/";
            return;
        }

        SiteDisplayText = $"{info.SiteName} {info.ApplicationPath}";
        PoolDisplayText = $"应用程序池：{info.ApplicationPool}";
        Url = info.Url;

    }

    private static string ResolveGlobalDomainDisplay(string productId)
    {
        var options = NginxRuntimeManager.LoadOptions();
        var profile = options?.GlobalWebsiteBinding;
        if (profile is null) return "独立域名：未配置";
        var rule = options!.Rules.FirstOrDefault(candidate => candidate.Enabled &&
            string.Equals(candidate.ManagedWebsiteId, GlobalWebsiteRoutePlanner.ManagedPrefix + productId, StringComparison.OrdinalIgnoreCase));
        if (rule is null) return "全局域名：未纳入";
        var settings = profile.Settings;
        var authority = settings.Domain + (settings.HttpsPort == 443 ? "" : ":" + settings.HttpsPort.ToString(CultureInfo.InvariantCulture));
        return "全局域名：https://" + authority + rule.LocationPath;
    }

    public string? GetTomcatDeploymentPath() => FindTomcatDeployment()?.Path;

    private (string Path, int Port)? FindTomcatDeployment()
    {
        var managed = ProductDeploymentService.LoadTomcatDeploymentInfo(ProductId);
        if (managed is not null &&
            (Directory.Exists(managed.PhysicalPath) || File.Exists(managed.PhysicalPath)))
        {
            return (managed.PhysicalPath, managed.Port);
        }

        foreach (var runtimeRoot in ComponentPaths.TomcatSearchRoots)
        {
            if (!Directory.Exists(runtimeRoot))
            {
                continue;
            }

            try
            {
                foreach (var tomcatRoot in Directory.EnumerateDirectories(runtimeRoot, "apache-tomcat-*", SearchOption.TopDirectoryOnly))
                {
                    var contextFile = Path.Combine(tomcatRoot, "conf", "Catalina", "localhost", $"{ProductId}.xml");
                    if (File.Exists(contextFile))
                    {
                        try
                        {
                            var context = XDocument.Load(contextFile).Root;
                            var docBase = context?.Attribute("docBase")?.Value;
                            if (!string.IsNullOrWhiteSpace(docBase) &&
                                (Directory.Exists(docBase) || File.Exists(docBase)))
                            {
                                return (docBase!, ReadTomcatPort(tomcatRoot));
                            }
                        }
                        catch
                        {
                        }
                    }

                    try
                    {
                        var serverXml = XDocument.Load(Path.Combine(tomcatRoot, "conf", "server.xml"));
                        foreach (var service in serverXml.Root?.Elements("Service") ?? [])
                        {
                            var context = service.Descendants("Context").FirstOrDefault(element =>
                                string.Equals(element.Attribute("path")?.Value?.Trim('/'), ProductId, StringComparison.OrdinalIgnoreCase));
                            if (context is null)
                            {
                                continue;
                            }

                            var connector = service.Elements("Connector").FirstOrDefault();
                            var docBase = context.Attribute("docBase")?.Value;
                            if (int.TryParse(connector?.Attribute("port")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var servicePort) &&
                                servicePort is > 0 and <= 65535 &&
                                !string.IsNullOrWhiteSpace(docBase) &&
                                (Directory.Exists(docBase) || File.Exists(docBase)))
                            {
                                return (docBase!, servicePort);
                            }
                        }
                    }
                    catch
                    {
                    }

                    // Compatibility with products deployed by earlier builds.
                    var deployedPath = Path.Combine(tomcatRoot, "webapps", ProductId);
                    var deployedWar = Path.Combine(tomcatRoot, "webapps", $"{ProductId}.war");
                    if (!Directory.Exists(deployedPath) && !File.Exists(deployedWar))
                    {
                        continue;
                    }

                    return (Directory.Exists(deployedPath) ? deployedPath : deployedWar, ReadTomcatPort(tomcatRoot));
                }
            }
            catch
            {
            }
        }

        return null;
    }

    private static int ReadTomcatPort(string tomcatRoot)
    {
        try
        {
            var serverXml = XDocument.Load(Path.Combine(tomcatRoot, "conf", "server.xml"));
            var connector = serverXml.Descendants("Connector")
                .FirstOrDefault(element =>
                    int.TryParse(element.Attribute("port")?.Value, out _) &&
                    !string.Equals(element.Attribute("protocol")?.Value, "AJP/1.3", StringComparison.OrdinalIgnoreCase));
            if (int.TryParse(connector?.Attribute("port")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var port) &&
                port is > 0 and <= 65535)
            {
                return port;
            }
        }
        catch
        {
        }

        return 8080;
    }
}

public sealed class InstallationProgressViewModel : ObservableObject
{
    private bool _isVisible;
    private bool _restartTomcatAfterQueue;
    private string _tomcatRestartStatusText = string.Empty;
    private bool _isTomcatRestartStatusWarning;
    private string _operationTitle = "正在安装产品";
    private string _productName = string.Empty;
    private string _productId = string.Empty;
    private string _iconPath = "/Assets/defaultimg.png";
    private string _stageText = "准备安装";
    private string _detailText = "正在准备产品信息...";
    private string _elapsedText = "已用时 00:00";
    private double _progress;
    private DateTime _startedAt;
    private bool _showCompletedQueue;
    private readonly HashSet<ProductInstallQueueItemViewModel> _subscribedQueueItems = new();
    private IReadOnlyList<ProductInstallQueueItemViewModel> _activeQueueItems = Array.Empty<ProductInstallQueueItemViewModel>();
    private IReadOnlyList<ProductInstallQueueItemViewModel> _completedQueueItems = Array.Empty<ProductInstallQueueItemViewModel>();

    public InstallationProgressViewModel()
    {
        QueueItems.CollectionChanged += (_, args) =>
        {
            foreach (var item in _subscribedQueueItems.Where(item => !QueueItems.Contains(item)).ToArray())
            {
                item.PropertyChanged -= QueueItem_PropertyChanged;
                _subscribedQueueItems.Remove(item);
            }
            foreach (var item in QueueItems)
            {
                if (_subscribedQueueItems.Add(item))
                    item.PropertyChanged += QueueItem_PropertyChanged;
            }
            RefreshQueueLists();
            NotifyQueueProperties();
        };
    }

    public ObservableCollection<string> RecentEvents { get; } = [];
    public ObservableCollection<ProductInstallQueueItemViewModel> QueueItems { get; } = [];
    public bool IsVisible { get => _isVisible; private set => SetProperty(ref _isVisible, value); }
    public bool HasQueueItems => QueueItems.Count > 0;
    public bool HasActiveQueue => QueueItems.Any(item => !item.IsTerminal);
    public int ActiveQueueCount => QueueItems.Count(item => !item.IsTerminal);
    public int CompletedQueueCount => QueueItems.Count(item => item.IsTerminal);
    public IReadOnlyList<ProductInstallQueueItemViewModel> ActiveQueueItems => _activeQueueItems;
    public IReadOnlyList<ProductInstallQueueItemViewModel> CompletedQueueItems => _completedQueueItems;
    public bool ShowActiveQueue
    {
        get => !ShowCompletedQueue;
        set
        {
            if (value)
            {
                ShowCompletedQueue = false;
            }
        }
    }
    public bool ShowCompletedQueue
    {
        get => _showCompletedQueue;
        set
        {
            if (!SetProperty(ref _showCompletedQueue, value))
            {
                return;
            }

            OnPropertyChanged(nameof(ShowActiveQueue));
            OnPropertyChanged(nameof(QueuePanelSummaryText));
        }
    }
    public Visibility ActiveQueueEmptyVisibility => ActiveQueueCount == 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ActiveQueueItemsVisibility => ActiveQueueCount == 0 ? Visibility.Collapsed : Visibility.Visible;
    public Visibility CompletedQueueEmptyVisibility => CompletedQueueCount == 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CompletedQueueItemsVisibility => CompletedQueueCount == 0 ? Visibility.Collapsed : Visibility.Visible;
    public Visibility QueueEmptyVisibility => HasQueueItems ? Visibility.Collapsed : Visibility.Visible;
    public Visibility QueueItemsVisibility => HasQueueItems ? Visibility.Visible : Visibility.Collapsed;
    public string QueueSummaryText
    {
        get
        {
            var active = ActiveQueueItems;
            if (active.Count == 0)
            {
                return "当前没有下载或安装任务";
            }

            var running = active.FirstOrDefault(item => item.State == ProductInstallQueueStatus.Running);
            return running is null
                ? $"安装队列：等待 {active.Count} 个产品"
                : $"安装队列：正在处理第 {running.QueuePosition} 项，共 {active.Count} 项";
        }
    }
    /// <summary>Restart Tomcat once the queue finishes a batch with Tomcat products.</summary>
    public bool RestartTomcatAfterQueue
    {
        get => _restartTomcatAfterQueue;
        set
        {
            if (SetProperty(ref _restartTomcatAfterQueue, value))
            {
                RestartTomcatAfterQueueChanged?.Invoke(value);
            }
        }
    }

    /// <summary>Raised when the user flips the switch, so the setting can be saved.</summary>
    public event Action<bool>? RestartTomcatAfterQueueChanged;

    /// <summary>Loads the saved switch state without raising <see cref="RestartTomcatAfterQueueChanged"/>.</summary>
    internal void LoadRestartTomcatAfterQueue(bool enabled)
    {
        if (_restartTomcatAfterQueue != enabled)
        {
            _restartTomcatAfterQueue = enabled;
            OnPropertyChanged(nameof(RestartTomcatAfterQueue));
        }
    }

    /// <summary>Outcome of the last automatic restart, shown under the queue summary.</summary>
    public string TomcatRestartStatusText
    {
        get => _tomcatRestartStatusText;
        set
        {
            if (SetProperty(ref _tomcatRestartStatusText, value))
            {
                OnPropertyChanged(nameof(TomcatRestartStatusVisibility));
            }
        }
    }

    public Visibility TomcatRestartStatusVisibility =>
        string.IsNullOrEmpty(TomcatRestartStatusText) ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>The automatic restart outcome is a problem the user should notice.</summary>
    public bool IsTomcatRestartStatusWarning
    {
        get => _isTomcatRestartStatusWarning;
        set => SetProperty(ref _isTomcatRestartStatusWarning, value);
    }

    public string QueuePanelSummaryText => ShowCompletedQueue
        ? CompletedQueueCount == 0
            ? "暂无已结束任务记录"
            : $"最近保留 {CompletedQueueCount} 条任务记录"
        : QueueSummaryText;

    public string OperationTitle { get => _operationTitle; private set => SetProperty(ref _operationTitle, value); }
    public string ProductName { get => _productName; private set => SetProperty(ref _productName, value); }
    public string ProductId { get => _productId; private set => SetProperty(ref _productId, value); }
    public string IconPath { get => _iconPath; private set => SetProperty(ref _iconPath, value); }
    public string StageText
    {
        get => _stageText;
        private set
        {
            if (SetProperty(ref _stageText, value))
            {
                OnPropertyChanged(nameof(ProgressText));
                OnPropertyChanged(nameof(IsProgressIndeterminate));
                OnPropertyChanged(nameof(DisplayDownloadProgress));
            }
        }
    }
    public string DetailText { get => _detailText; private set => SetProperty(ref _detailText, value); }
    public string ElapsedText { get => _elapsedText; private set => SetProperty(ref _elapsedText, value); }
    public double Progress
    {
        get => _progress;
        private set
        {
            if (SetProperty(ref _progress, value))
            {
                OnPropertyChanged(nameof(ProgressText));
                OnPropertyChanged(nameof(IsProgressIndeterminate));
                OnPropertyChanged(nameof(DisplayDownloadProgress));
            }
        }
    }

    public double OverallDownloadProgress
    {
        get
        {
            var firstActive = QueueItems
                .Where(item => !item.IsTerminal)
                .OrderBy(item => item.Sequence)
                .FirstOrDefault();
            if (firstActive is null)
            {
                return 0d;
            }

            // Queue history is retained for the progress panel. Only include
            // terminal items from the current batch (those at or after the
            // first active item), otherwise an old completed install would
            // dilute the progress of a newly started batch.
            var currentBatch = QueueItems
                .Where(item =>
                    item.Sequence >= firstActive.Sequence &&
                    item.State is not ProductInstallQueueStatus.Failed and
                        not ProductInstallQueueStatus.Cancelled)
                .ToArray();
            if (currentBatch.Length == 0)
            {
                return 0d;
            }

            var completed = currentBatch
                .Where(item => item.IsTerminal)
                .Sum(_ => 100d);
            var active = currentBatch
                .Where(item => !item.IsTerminal)
                .Sum(item => item.IsDownloading ? item.DownloadProgress : 0d);
            return Compat.Clamp((completed + active) / currentBatch.Length, 0, 100);
        }
    }

    public double DisplayDownloadProgress => StageText == "处理完成" ? 100d : Progress;
    public string ProgressText => StageText == "处理完成" ? "完成" : $"{Progress:0}%";
    public bool IsProgressIndeterminate => false;
    public bool IsQueueActivityAnimating
    {
        get
        {
            var firstActive = QueueItems
                .Where(item => !item.IsTerminal)
                .OrderBy(item => item.Sequence)
                .FirstOrDefault();
            return firstActive is not null && !firstActive.IsPaused;
        }
    }

    public void BeginUninstall(ProductItem product)
    {
        _startedAt = DateTime.Now;
        OperationTitle = "正在卸载产品";
        ProductName = product.DisplayName;
        ProductId = product.ProductId;
        IconPath = product.IconPath;
        StageText = "准备卸载";
        DetailText = "正在读取产品绑定和运行状态...";
        Progress = 0;
        RecentEvents.Clear();
        AddEvent(DetailText);
        // Uninstall changes IIS/Tomcat/Nginx state and is intentionally not
        // interruptible from this panel.  The button remains hidden instead of
        // exposing a cancellation path that could leave a half-removed binding.
        IsVisible = true;
        Tick();
    }

    public void ReportStatus(string status)
    {
        if (string.IsNullOrWhiteSpace(status))
        {
            return;
        }

        var normalized = status.Trim();
        DetailText = normalized;
        StageText = ResolveUninstallStage(DetailText);
        AddEvent(DetailText);
        Tick();
    }

    public void ReportUninstallProgress(ProductUninstallProgress update)
    {
        if (update is null || string.IsNullOrWhiteSpace(update.Status))
        {
            return;
        }

        var status = update.Status.Trim();
        Progress = Math.Max(Progress, Compat.Clamp(update.Percent, 0, 100));
        DetailText = status;
        StageText = ResolveUninstallStage(status);
        AddEvent(status);
        Tick();
    }

    public void Complete()
    {
        StageText = "处理完成";
        DetailText = "产品卸载已完成。";
        Progress = 100;
        AddEvent(DetailText);
        Tick();
    }

    public void Hide()
    {
        IsVisible = false;
        OnPropertyChanged(nameof(IsProgressIndeterminate));
    }

    public void Tick()
    {
        if (!IsVisible)
        {
            return;
        }

        var elapsed = DateTime.Now - _startedAt;
        ElapsedText = elapsed.TotalHours >= 1
            ? $"已用时 {(int)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}"
            : $"已用时 {elapsed.Minutes:00}:{elapsed.Seconds:00}";
    }

    private void AddEvent(string message)
    {
        if (RecentEvents.FirstOrDefault()?.Equals(message, StringComparison.Ordinal) == true)
        {
            return;
        }

        RecentEvents.Insert(0, message);
        while (RecentEvents.Count > 6)
        {
            RecentEvents.RemoveAt(RecentEvents.Count - 1);
        }
    }

    private void QueueItem_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(ProductInstallQueueItemViewModel.State))
        {
            RefreshQueueLists();
            NotifyQueueProperties();
        }
        else if (e.PropertyName == nameof(ProductInstallQueueItemViewModel.QueuePosition))
        {
            OnPropertyChanged(nameof(QueueSummaryText));
            OnPropertyChanged(nameof(QueuePanelSummaryText));
        }
        else if (e.PropertyName == nameof(ProductInstallQueueItemViewModel.IsDownloading))
        {
            OnPropertyChanged(nameof(IsQueueActivityAnimating));
            OnPropertyChanged(nameof(OverallDownloadProgress));
        }
        else if (e.PropertyName == nameof(ProductInstallQueueItemViewModel.Progress) ||
                 e.PropertyName == nameof(ProductInstallQueueItemViewModel.DownloadProgress))
        {
            OnPropertyChanged(nameof(OverallDownloadProgress));
        }
        else if (e.PropertyName == nameof(ProductInstallQueueItemViewModel.IsPaused))
        {
            OnPropertyChanged(nameof(IsQueueActivityAnimating));
        }
    }

    private void RefreshQueueLists()
    {
        var active = QueueItems.Where(item => !item.IsTerminal).OrderBy(item => item.Sequence).ToArray();
        var completed = QueueItems.Where(item => item.IsTerminal).OrderByDescending(item => item.Sequence).ToArray();
        if (!_activeQueueItems.SequenceEqual(active))
        {
            _activeQueueItems = active;
            OnPropertyChanged(nameof(ActiveQueueItems));
        }
        if (!_completedQueueItems.SequenceEqual(completed))
        {
            _completedQueueItems = completed;
            OnPropertyChanged(nameof(CompletedQueueItems));
        }
    }

    private void NotifyQueueProperties()
    {
        OnPropertyChanged(nameof(HasQueueItems));
        OnPropertyChanged(nameof(HasActiveQueue));
        OnPropertyChanged(nameof(ActiveQueueCount));
        OnPropertyChanged(nameof(CompletedQueueCount));
        OnPropertyChanged(nameof(ActiveQueueEmptyVisibility));
        OnPropertyChanged(nameof(ActiveQueueItemsVisibility));
        OnPropertyChanged(nameof(CompletedQueueEmptyVisibility));
        OnPropertyChanged(nameof(CompletedQueueItemsVisibility));
        OnPropertyChanged(nameof(QueueEmptyVisibility));
        OnPropertyChanged(nameof(QueueItemsVisibility));
        OnPropertyChanged(nameof(QueueSummaryText));
        OnPropertyChanged(nameof(QueuePanelSummaryText));
        OnPropertyChanged(nameof(OverallDownloadProgress));
        OnPropertyChanged(nameof(IsQueueActivityAnimating));
    }

    private static string ResolveUninstallStage(string status)
    {
        if (status.Contains("准备", StringComparison.OrdinalIgnoreCase)) return "准备卸载";
        if (status.Contains("Nginx", StringComparison.OrdinalIgnoreCase)) return "清理代理配置";
        if (status.Contains("IIS", StringComparison.OrdinalIgnoreCase)) return "清理 IIS 绑定";
        if (status.Contains("Tomcat", StringComparison.OrdinalIgnoreCase)) return "清理 Tomcat 服务";
        if (status.Contains("目录", StringComparison.OrdinalIgnoreCase) || status.Contains("缓存", StringComparison.OrdinalIgnoreCase)) return "清理产品文件";
        if (status.Contains("同步", StringComparison.OrdinalIgnoreCase)) return "同步运行状态";
        if (status.Contains("完成", StringComparison.OrdinalIgnoreCase)) return "卸载完成";
        return "清理产品资源";
    }
}

public sealed class ProductRow(IReadOnlyList<ProductItem> items, int columns = 3)
{
    public IReadOnlyList<ProductItem> Items { get; } = items;
    public GridLength SecondColumnWidth => columns >= 2 ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
    public GridLength ThirdColumnWidth => columns >= 3 ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
    public ProductItem? Item1 => Items.ElementAtOrDefault(0);
    public ProductItem? Item2 => Items.ElementAtOrDefault(1);
    public ProductItem? Item3 => Items.ElementAtOrDefault(2);
}

public sealed class ProductCategoryFilter(string key, string name, int count, bool isSelected) : ObservableObject
{
    private bool _isSelected = isSelected;

    public string Key { get; } = key;
    public string DisplayText { get; } = $"{name}  {count}";
    public bool IsSelected { get => _isSelected; set => SetProperty(ref _isSelected, value); }
}

public sealed class ProductItem(string productId, string name, string level, string iconPath, ProductSource source) : ObservableObject
{
    public static readonly IReadOnlyList<string> CategoryOrder =
    [
        "评价系统",
        "实训系统",
        "考试考务",
        "教学平台",
        "电商运营",
        "财会管理",
        "物流供应链",
        "数字技术",
        "其他"
    ];

    private bool _isInstalled;
    private bool _isBusy;
    private ProductInstallQueueStatus? _queueState;
    private int _queuePosition;
    private double _downloadProgress;
    private bool _isDownloadProgressIndeterminate;
    private int _installSequence = int.MaxValue;
    private string _statusText = source == ProductSource.Local
        ? "旧包内置产品。在线刷新后如服务端返回下载地址，可自动安装。"
        : "在线产品库产品。";

    public string ProductId { get; } = productId;
    public string Name { get; } = name;
    public string Level { get; } = level;
    private string _iconPath = iconPath;
    public ProductSource Source { get; } = source;
    public string? RemoteIconUrl { get; init; }
    public string? RunEnvironment { get; init; }
    public string? SqlEnvironment { get; init; }
    public string? DevLanguage { get; init; }
    /// <summary>Original catalog Url: an optional product installation root, not a package URL.</summary>
    public string? InstallRoot { get; init; }
    public string? ExternalInstallPath { get; init; }
    public string? ExternalJavaDocBase { get; init; }
    public string? ExternalIisRuntime { get; init; }
    public bool IsExternalPlatform => !string.IsNullOrWhiteSpace(ExternalInstallPath);
    /// <summary>Original catalog SysType, normally 32 or 64.</summary>
    public string? SysType { get; init; }
    /// <summary>Whether the catalog source came from the original SVN field.</summary>
    public bool UsesSvn { get; init; }
    public string? DownloadUrl { get; init; }
    public string? FileName { get; init; }
    public string Category { get; } = Classify(name, level);
    public string DisplayName { get; } = ResolveDisplayName(name, level, source);
    public string FamilyAndIdText { get; } = ResolveDisplayName(name, level, source).Equals(name, StringComparison.OrdinalIgnoreCase)
        ? productId
        : $"{name} · {productId}";
    public string SourceText => IsExternalPlatform
        ? "来源：本地手动绑定"
        : Source == ProductSource.Online ? "来源：在线产品库" : "来源：旧包内置清单";
    public string InstallActionText => IsBusy
        ? "安装中"
        : QueueState == ProductInstallQueueStatus.Pending ? $"排队中 #{QueuePosition}" : "安装";
    public string UninstallActionText => IsBusy ? "卸载中" : "卸载";
    public string UpdateActionText => IsBusy
        ? "更新中"
        : QueueState == ProductInstallQueueStatus.Pending ? $"排队中 #{QueuePosition}" : "更新";
    public bool IsQueued => QueueState is ProductInstallQueueStatus.Pending or ProductInstallQueueStatus.Running;
    public bool CanProductAction => !IsBusy && !IsQueued;
    public bool CanUpdate => IsInstalled && !IsBusy && !IsQueued;
    public bool IsInstallationComplete => IsInstalled && !IsBusy && !IsQueued;
    public ProductInstallQueueStatus? QueueState => _queueState;
    public int QueuePosition => _queuePosition;
    public Visibility InstallButtonVisibility => IsInstalled ? Visibility.Collapsed : Visibility.Visible;
    public Visibility UninstallButtonVisibility => IsInstalled ? Visibility.Visible : Visibility.Collapsed;
    public Visibility UpdateButtonVisibility => IsInstalled ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CompletedIndicatorVisibility => IsInstallationComplete ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ProgressIndicatorVisibility => IsInstallationComplete ? Visibility.Collapsed : Visibility.Visible;
    public int InstallSequence
    {
        get => _installSequence;
        set => SetProperty(ref _installSequence, value);
    }
    public string EnvironmentSummary
    {
        get
        {
            var parts = new[] { RunEnvironment, SqlEnvironment, DevLanguage }
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Select(value => value!.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            return parts.Length == 0 ? $"版本：{Level}" : string.Join("  ·  ", parts);
        }
    }

    public string CompactStatusText
    {
        get
        {
            var status = (StatusText ?? string.Empty)
                .Replace("\r", " ", StringComparison.Ordinal)
                .Replace("\n", " ", StringComparison.Ordinal)
                .Trim();

            if (QueueState == ProductInstallQueueStatus.Pending)
            {
                return $"等待安装队列第 {QueuePosition} 项处理";
            }

            if (IsBusy || IsInstalled || status.StartsWith("安装失败", StringComparison.Ordinal) ||
                status.StartsWith("在线接口", StringComparison.Ordinal) ||
                status.StartsWith("下载", StringComparison.Ordinal))
            {
                return status;
            }

            return string.IsNullOrWhiteSpace(DownloadUrl)
                ? "等待在线下载地址"
                : "可下载并自动部署";
        }
    }

    public string IconPath
    {
        get => _iconPath;
        set => SetProperty(ref _iconPath, string.IsNullOrWhiteSpace(value) ? "/Assets/defaultimg.png" : value);
    }

    public string StatusText
    {
        get => _statusText;
        set
        {
            if (SetProperty(ref _statusText, value))
            {
                OnPropertyChanged(nameof(CompactStatusText));
            }
        }
    }

    public bool IsBusy
    {
        get => _isBusy;
        set
        {
            if (SetProperty(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(InstallActionText));
                OnPropertyChanged(nameof(UninstallActionText));
                OnPropertyChanged(nameof(UpdateActionText));
                OnPropertyChanged(nameof(CanProductAction));
                OnPropertyChanged(nameof(CanUpdate));
                OnPropertyChanged(nameof(CompactStatusText));
                NotifyInstallationVisualStateChanged();
            }
        }
    }

    public double DownloadProgress
    {
        get => _downloadProgress;
        set
        {
            if (SetProperty(ref _downloadProgress, Compat.Clamp(value, 0, 100)))
            {
                OnPropertyChanged(nameof(DisplayDownloadProgress));
                OnPropertyChanged(nameof(DownloadProgressText));
            }
        }
    }
    public bool IsDownloadProgressIndeterminate
    {
        get => _isDownloadProgressIndeterminate;
        set
        {
            if (SetProperty(ref _isDownloadProgressIndeterminate, value))
            {
                OnPropertyChanged(nameof(DisplayDownloadProgress));
                OnPropertyChanged(nameof(DownloadProgressText));
            }
        }
    }
    public double DisplayDownloadProgress => IsDownloadProgressIndeterminate ? 0d : DownloadProgress;
    public string DownloadProgressText => IsDownloadProgressIndeterminate ? string.Empty : $"{DownloadProgress:0}%";

    internal void SetQueueState(ProductInstallQueueStatus? state, int queuePosition)
    {
        if (SetProperty(ref _queueState, state))
        {
            OnPropertyChanged(nameof(IsQueued));
            OnPropertyChanged(nameof(InstallActionText));
            OnPropertyChanged(nameof(UninstallActionText));
            OnPropertyChanged(nameof(UpdateActionText));
            OnPropertyChanged(nameof(CanProductAction));
            OnPropertyChanged(nameof(CanUpdate));
            OnPropertyChanged(nameof(CompactStatusText));
            NotifyInstallationVisualStateChanged();
        }

        if (SetProperty(ref _queuePosition, Math.Max(0, queuePosition)))
        {
            OnPropertyChanged(nameof(InstallActionText));
            OnPropertyChanged(nameof(UpdateActionText));
            OnPropertyChanged(nameof(CompactStatusText));
        }
    }

    public bool IsInstalled
    {
        get => _isInstalled;
        set
        {
            if (SetProperty(ref _isInstalled, value))
            {
                OnPropertyChanged(nameof(InstallActionText));
                OnPropertyChanged(nameof(UninstallActionText));
                OnPropertyChanged(nameof(UpdateActionText));
                OnPropertyChanged(nameof(CanProductAction));
                OnPropertyChanged(nameof(CanUpdate));
                OnPropertyChanged(nameof(InstallButtonVisibility));
                OnPropertyChanged(nameof(UninstallButtonVisibility));
                OnPropertyChanged(nameof(UpdateButtonVisibility));
                OnPropertyChanged(nameof(CompactStatusText));
                NotifyInstallationVisualStateChanged();
            }
        }
    }

    private void NotifyInstallationVisualStateChanged()
    {
        OnPropertyChanged(nameof(IsInstallationComplete));
        OnPropertyChanged(nameof(CompletedIndicatorVisibility));
        OnPropertyChanged(nameof(ProgressIndicatorVisibility));
    }

    private static string Classify(string productName, string productLevel)
    {
        var text = $"{productName} {productLevel}";
        if (TextFiles.ContainsAny(text, "考务", "考试", "考核", "认证"))
        {
            return "考试考务";
        }

        if (TextFiles.ContainsAny(text, "评价", "评测", "测评"))
        {
            return "评价系统";
        }

        if (TextFiles.ContainsAny(text, "实训", "训练", "实操", "练习"))
        {
            return "实训系统";
        }

        if (TextFiles.ContainsAny(text, "课程", "教学", "课堂", "云课", "资源平台"))
        {
            return "教学平台";
        }

        if (TextFiles.ContainsAny(text, "网店", "电商", "跨境", "商品", "营销", "运营"))
        {
            return "电商运营";
        }

        if (TextFiles.ContainsAny(text, "财务", "会计", "财会", "税务"))
        {
            return "财会管理";
        }

        if (TextFiles.ContainsAny(text, "物流", "供应链", "仓储"))
        {
            return "物流供应链";
        }

        if (TextFiles.ContainsAny(text, "大数据", "人工智能", "云计算", "软件开发", "程序设计", "网络技术"))
        {
            return "数字技术";
        }

        return "其他";
    }

    private static string ResolveDisplayName(string productName, string productLevel, ProductSource productSource)
    {
        if (productSource == ProductSource.Online &&
            !string.IsNullOrWhiteSpace(productLevel) &&
            !productLevel.Equals("在线", StringComparison.OrdinalIgnoreCase) &&
            !productLevel.Equals(productName, StringComparison.OrdinalIgnoreCase))
        {
            return productLevel.Trim();
        }

        return productName;
    }

}
public sealed class DriveItem : ObservableObject
{
    /// <summary>Usage at or above this percentage is shown as a warning.</summary>
    public const double HighUsagePercent = 85d;
    /// <summary>Usage at or above this percentage is shown as critical.</summary>
    public const double CriticalUsagePercent = 95d;

    private double _percentUsed;
    private double _targetPercentUsed;
    private string _sizeText;
    private string _freeText;
    private string _usageLevel;

    public DriveItem(string name, long usedBytes, long totalBytes)
    {
        Name = name;
        _targetPercentUsed = CalculatePercent(usedBytes, totalBytes);
        _percentUsed = _targetPercentUsed;
        _sizeText = FormatSize(usedBytes, totalBytes);
        _freeText = FormatBytes(Math.Max(0L, totalBytes - usedBytes));
        _usageLevel = LevelFor(_targetPercentUsed);
    }

    public string Name { get; }

    /// <summary>The drive letter without the trailing separator, e.g. "C:".</summary>
    public string Label => Name.TrimEnd('\\', '/');

    public double PercentUsed
    {
        get => _percentUsed;
        private set => SetProperty(ref _percentUsed, value);
    }

    /// <summary>"used / total", e.g. "252.10 GB / 501 GB".</summary>
    public string SizeText
    {
        get => _sizeText;
        private set => SetProperty(ref _sizeText, value);
    }

    public string FreeText
    {
        get => _freeText;
        private set => SetProperty(ref _freeText, value);
    }

    /// <summary>"Normal", "High" (≥ 85 %) or "Critical" (≥ 95 %); drives the bar colour.</summary>
    public string UsageLevel
    {
        get => _usageLevel;
        private set => SetProperty(ref _usageLevel, value);
    }

    public void UpdateTarget(long usedBytes, long totalBytes)
    {
        _targetPercentUsed = CalculatePercent(usedBytes, totalBytes);
        SizeText = FormatSize(usedBytes, totalBytes);
        FreeText = FormatBytes(Math.Max(0L, totalBytes - usedBytes));
        UsageLevel = LevelFor(_targetPercentUsed);
    }

    public void SnapToTarget()
    {
        PercentUsed = _targetPercentUsed;
    }

    private static string LevelFor(double percent) =>
        percent >= CriticalUsagePercent ? "Critical" : percent >= HighUsagePercent ? "High" : "Normal";

    private static double CalculatePercent(long usedBytes, long totalBytes) => totalBytes <= 0 ? 0 : usedBytes * 100d / totalBytes;
    private static string FormatSize(long usedBytes, long totalBytes) => $"{FormatBytes(usedBytes)} / {FormatBytes(totalBytes)}";

    /// <summary>GB below 1 TB, otherwise TB, so large disks never need a thousands separator.</summary>
    internal static string FormatBytes(long bytes)
    {
        var gb = Math.Max(0L, bytes) / 1024d / 1024d / 1024d;
        if (gb >= 1000d)
        {
            return $"{gb / 1024d:0.##} TB";
        }

        return gb >= 100d ? $"{gb:0} GB" : $"{gb:0.#} GB";
    }
}


