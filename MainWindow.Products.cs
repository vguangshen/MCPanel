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

public partial class MainWindow
{
    private void WebsiteSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (WebsiteListScroll?.Items.Count > 0) WebsiteListScroll.ScrollIntoView(WebsiteListScroll.Items[0]);
    }

    private void ClearWebsiteSearch_Click(object sender, RoutedEventArgs e)
    {
        _model.WebsiteSearchKeyword = string.Empty;
        WebsiteSearchBox.Focus();
    }
    private void ClearWebsiteFilters_Click(object sender, RoutedEventArgs e)
    {
        _model.ClearWebsiteFilters();
        WebsiteSearchBox.Focus();
    }
    private void ClearProductFilters_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        _model.SelectProductCategory("全部");
        SearchBox.Focus();
    }

    private void WebsiteSearch_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        ClearWebsiteSearch_Click(sender, e);
        e.Handled = true;
    }

    private async void BindJavaPlatform_Click(object sender, RoutedEventArgs e) => await BindPlatformAsync(true);
    private async void BindIisPlatform_Click(object sender, RoutedEventArgs e) => await BindPlatformAsync(false);
    private void BindPlatformMenu_Click(object sender, RoutedEventArgs e)
    {
        PlatformBindingMenu.CustomPopupPlacementCallback ??= PlatformBindingMenu_Placement;
        PlatformBindingMenu.IsOpen = !PlatformBindingMenu.IsOpen;
        if (PlatformBindingMenu.IsOpen) BindJavaPlatformOption.Focus();
    }

    /// <summary>
    /// Opens the menu under the button with their right edges aligned, so it
    /// never hangs past the window's right edge. Falls back to opening above
    /// the button when there is no room below.
    /// </summary>
    private CustomPopupPlacement[] PlatformBindingMenu_Placement(Size popupSize, Size targetSize, Point offset)
    {
        var scale = targetSize.Width / Math.Max(1d, BindPlatformButton.ActualWidth);
        var x = targetSize.Width - popupSize.Width;
        return new[]
        {
            new CustomPopupPlacement(new Point(x, targetSize.Height + 6d * scale), PopupPrimaryAxis.Horizontal),
            new CustomPopupPlacement(new Point(x, -popupSize.Height - 6d * scale), PopupPrimaryAxis.Horizontal)
        };
    }

    private void PlatformBindingMenu_Opened(object sender, EventArgs e)
    {
        BindPlatformButton.Tag = "Open";
        BindPlatformChevron.Text = "";
    }

    private void PlatformBindingMenu_Closed(object sender, EventArgs e)
    {
        BindPlatformButton.Tag = null;
        BindPlatformChevron.Text = "";
    }
    private void PlatformBindingMenu_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        PlatformBindingMenu.IsOpen = false;
        BindPlatformButton.Focus();
        e.Handled = true;
    }

    private async Task BindPlatformAsync(bool java, ManualPlatformDefinition? existing = null)
    {
        PlatformBindingMenu.IsOpen = false;
        BindPlatformButton.IsEnabled = false;
        ProductItem? selectedProduct = null;
        try
        {
            var kind = java ? EnvironmentKind.Tomcat : EnvironmentKind.Iis;
            if (existing is null && !(await Task.Run(() => _runtimeService.GetState(kind))).IsInstalled)
            {
                MessageBox.Show($"请先在“环境”页面安装 {(java ? "Tomcat Server" : "Web Server / IIS")}。", "平台绑定", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var dialog = new PlatformBindingDialog(java, existing) { Owner = this };
            dialog.BindOperation = async (definition, token) =>
            {
                return await new ManualPlatformStore().ApplyWithRollbackAsync(definition, async () =>
                {
                    selectedProduct = definition.ToProduct();
                    selectedProduct.IsBusy = true;
                    if (existing is not null && definition.Path.Equals(existing.Path, StringComparison.OrdinalIgnoreCase) &&
                        definition.JavaDocBase == existing.JavaDocBase && definition.Architecture == existing.Architecture &&
                        definition.DetectedArchitecture == existing.DetectedArchitecture && definition.IisRuntime == existing.IisRuntime)
                        return "平台名称已保存。";
                    var result = await Task.Run(() => ProductDeploymentService.BindLocalPlatformAsync(
                        selectedProduct, definition.Path, java, token), token);
                    return result.Message;
                }, token);
            };
            PanelThemeService.Apply(_isDarkThemeActive, dialog.Resources);
            if (dialog.ShowDialog() != true) return;
            var definition = dialog.Definition;
            if (definition is null) return;
            _model.WebsiteSearchKeyword = definition.Name;
            _model.WebsiteOperationText = "已完成绑定：" + definition.Name;
            if (!string.IsNullOrWhiteSpace(dialog.ResultMessage))
                MessageBox.Show(dialog.ResultMessage!, "平台绑定", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"平台绑定失败：{ex.Message}", "平台绑定", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            if (selectedProduct is not null) selectedProduct.IsBusy = false;
            BindPlatformButton.IsEnabled = true;
            if (selectedProduct is not null)
            {
                try { await _model.RefreshInstalledProductsAsync(); }
                catch (Exception ex) { MessageBox.Show($"刷新平台列表失败：{ex.Message}", "平台绑定", MessageBoxButton.OK, MessageBoxImage.Warning); }
            }
        }
    }

private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) =>
        _model.ApplyProductFilter(SearchBox.Text);

    internal void ProductCategory_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is ProductCategoryFilter category)
        {
            _model.SelectProductCategory(category.Key);
        }
    }

    internal void ProductInstall_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is ProductItem product)
        {
            EnqueueProductInstall(product);
        }
    }

    /// <summary>
    /// 重试 on a failed queue record: queues the same product again through
    /// the normal install path (environment checks included). The SVN working
    /// copy left by the failed attempt is kept, so the download resumes.
    /// </summary>
    internal void RetryQueuedProduct_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (((FrameworkElement)sender).DataContext is not ProductInstallQueueItemViewModel item)
        {
            return;
        }

        var product = FindProduct(item.ProductId);
        if (product is null)
        {
            MessageBox.Show(
                $"产品 {item.ProductName}（{item.ProductId}）不在当前产品列表中，请先刷新在线列表后再重试。",
                "下载队列", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (_productInstallQueue.HasActiveOrQueued(product.ProductId))
        {
            _model.InstallationProgress.ShowCompletedQueue = false;
            return;
        }

        if (EnqueueProductInstall(product))
        {
            // Follow the retried task to the 下载中 tab.
            _model.InstallationProgress.ShowCompletedQueue = false;
        }
    }

    /// <summary>Queues an install or update; returns whether it was queued.</summary>
    private bool EnqueueProductInstall(ProductItem product)
    {
        if (product.IsBusy ||
            _productInstallQueue.HasActiveOrQueued(product.ProductId) ||
            _productUninstallInProgress)
        {
            return false;
        }

        var preflight = ProductEnvironmentPreflight.Check(product, _runtimeService);
        if (!preflight.CanInstall)
        {
            product.DownloadProgress = 0;
            product.IsDownloadProgressIndeterminate = false;
            product.StatusText = preflight.BuildMessage();
            MessageBox.Show(product.StatusText, "产品管理", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }

        try
        {
            var item = _productInstallQueue.Enqueue(product, product.IsInstalled);
            product.SetQueueState(item.State, item.QueuePosition);
            product.IsBusy = false;
            product.IsDownloadProgressIndeterminate = false;
            product.StatusText = $"已加入安装队列，等待第 {item.QueuePosition} 项处理。";
            return true;
        }
        catch (Exception ex)
        {
            product.SetQueueState(null, 0);
            product.IsBusy = false;
            product.DownloadProgress = 0;
            product.IsDownloadProgressIndeterminate = false;
            product.StatusText = $"加入安装队列失败：{ex.GetBaseException().Message}";
            _model.InstallationProgress.Hide();
            if (!_isClosed)
            {
                MessageBox.Show(product.StatusText, "产品管理", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        return false;
    }

    private void ProductInstallQueue_ItemChanged(ProductInstallQueueItemViewModel item)
    {
        var product = FindProduct(item.ProductId);
        if (product is null)
        {
            return;
        }

        if (item.IsTerminal)
        {
            product.SetQueueState(null, 0);
            product.IsBusy = false;
            product.IsDownloadProgressIndeterminate = false;
            return;
        }

        product.SetQueueState(item.State, item.QueuePosition);
        product.IsBusy = item.State == ProductInstallQueueStatus.Running;
        product.IsDownloadProgressIndeterminate = item.IsProgressIndeterminate;
        if (item.State == ProductInstallQueueStatus.Pending)
        {
            product.DownloadProgress = 0;
            product.StatusText = $"等待安装队列第 {item.QueuePosition} 项处理。";
        }
        else if (item.State == ProductInstallQueueStatus.Running)
        {
            product.StatusText = item.Message;
        }
    }

    private void ProductInstallQueue_ProgressChanged(
        ProductInstallQueueItemViewModel item,
        ProductInstallWorkerProgress progress)
    {
        var product = FindProduct(item.ProductId);
        if (product is null)
        {
            return;
        }

        product.SetQueueState(ProductInstallQueueStatus.Running, item.QueuePosition);
        product.IsBusy = true;
        product.DownloadProgress = progress.Stage == InstallProgressStage.Downloading
            ? progress.StagePercent ?? progress.Percent
            : 0;
        product.IsDownloadProgressIndeterminate = progress.Stage != InstallProgressStage.Completed &&
                                                  (progress.Stage != InstallProgressStage.Downloading || !progress.HasReliableTotal);
        product.StatusText = progress.Message;
    }

    private void ProductInstallQueue_ItemFinished(
        ProductInstallQueueItemViewModel item,
        ProductInstallWorkerProgress progress)
    {
        var product = FindProduct(item.ProductId);
        if (product is not null)
        {
            product.SetQueueState(null, 0);
            product.IsBusy = false;
            product.IsDownloadProgressIndeterminate = false;
            if (item.State == ProductInstallQueueStatus.Completed)
            {
                product.IsInstalled = true;
                product.DownloadProgress = 100;
                product.StatusText = progress.ResultMessage ?? progress.Message;
                _model.RecordProductInstalled(product.ProductId);
                _model.RefreshInstalledProducts();
            }
            else
            {
                product.DownloadProgress = 0;
                product.StatusText = item.State == ProductInstallQueueStatus.Cancelled
                    ? "产品安装或更新已取消；现有产品缓存会保留，重试时将重新校验并下载缺失文件。"
                    : progress.Message;
            }
        }

        TrackQueueTomcatRestart(item);
        if (item.IsFailed && WebPermissionDiagnostic.IsDiagnostic(progress.Message))
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (IsVisible) PanelDialogService.ShowWarning(this, WebPermissionDiagnostic.Title,
                    $"软件编号：{item.ProductId}\n{progress.Message}");
            }));
        }
    }

    private ProductItem? FindProduct(string productId) =>
        _model.Products.FirstOrDefault(product =>
            string.Equals(product.ProductId, productId, StringComparison.OrdinalIgnoreCase));

    private bool IsDownloadQueueFlyoutOpen =>
        DownloadQueueFlyoutLayer.Visibility == Visibility.Visible;

    private void DownloadQueueButton_Click(object sender, RoutedEventArgs e)
    {
        if (IsDownloadQueueFlyoutOpen)
        {
            CloseDownloadQueueFlyout();
            return;
        }

        _model.InstallationProgress.ShowCompletedQueue = false;
        OpenDownloadQueueFlyout();
    }

    private void DownloadQueueButton_PreviewMouseLeftButtonDown(
        object sender,
        MouseButtonEventArgs e)
    {
        // Treat a physical double-click as one toggle. This avoids WPF raising
        // two Click events (open, then immediately close), which is especially
        // easy to perceive as "no response" over a remote desktop connection.
        if (e.ClickCount > 1)
        {
            e.Handled = true;
        }
    }

    internal static bool ShouldCloseDownloadQueueFlyout(
        bool isOpen,
        bool toolbarButtonHovered,
        bool flyoutHovered) =>
        isOpen && !toolbarButtonHovered && !flyoutHovered;

    private void MainWindow_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (ShouldCloseDownloadQueueFlyout(
                IsDownloadQueueFlyoutOpen,
                DownloadQueueButton.IsMouseOver,
                DownloadQueueFlyoutCard.IsMouseOver))
        {
            CloseDownloadQueueFlyout();
        }
    }

    private void ProductsPage_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!ProductsPage.IsVisible)
        {
            CloseDownloadQueueFlyout();
        }
    }

    private void ProductsPage_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && IsDownloadQueueFlyoutOpen)
        {
            CloseDownloadQueueFlyout();
            e.Handled = true;
        }
    }

    private void OpenDownloadQueueFlyout()
    {
        DownloadQueueFlyoutLayer.Visibility = Visibility.Visible;
        DownloadQueueFlyoutCard.BeginAnimation(UIElement.OpacityProperty, null);
        DownloadQueueFlyoutCard.Opacity = 0d;

        if (DownloadQueueFlyoutCard.RenderTransform is ScaleTransform scale)
        {
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            scale.ScaleX = 0.94d;
            scale.ScaleY = 0.94d;

            var duration = TimeSpan.FromMilliseconds(170);
            var easing = new CubicEase { EasingMode = EasingMode.EaseOut };
            scale.BeginAnimation(
                ScaleTransform.ScaleXProperty,
                new DoubleAnimation(0.94d, 1d, duration)
                {
                    EasingFunction = easing,
                    FillBehavior = FillBehavior.HoldEnd
                });
            scale.BeginAnimation(
                ScaleTransform.ScaleYProperty,
                new DoubleAnimation(0.94d, 1d, duration)
                {
                    EasingFunction = easing,
                    FillBehavior = FillBehavior.HoldEnd
                });
            DownloadQueueFlyoutCard.BeginAnimation(
                UIElement.OpacityProperty,
                new DoubleAnimation(0d, 1d, TimeSpan.FromMilliseconds(130))
                {
                    EasingFunction = easing,
                    FillBehavior = FillBehavior.HoldEnd
                });
        }
        else
        {
            DownloadQueueFlyoutCard.Opacity = 1d;
        }
    }

    private void CloseDownloadQueueFlyout()
    {
        if (DownloadQueueFlyoutLayer.Visibility != Visibility.Visible)
        {
            return;
        }

        DownloadQueueFlyoutCard.BeginAnimation(UIElement.OpacityProperty, null);
        DownloadQueueFlyoutCard.Opacity = 1d;
        if (DownloadQueueFlyoutCard.RenderTransform is ScaleTransform scale)
        {
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            scale.ScaleX = 1d;
            scale.ScaleY = 1d;
        }

        DownloadQueueFlyoutLayer.Visibility = Visibility.Collapsed;
    }

    private void HideInstallationProgress_Click(object sender, RoutedEventArgs e) =>
        _model.InstallationProgress.Hide();

    internal void ToggleQueuedProductPause_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (((FrameworkElement)sender).DataContext is ProductInstallQueueItemViewModel item)
        {
            try
            {
                _productInstallQueue.TogglePause(item.QueueId);
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "下载队列", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }

    /// <summary>
    /// The product icon of a queue row: opens that system in the browser, at the
    /// address its website row shows. A product that is not deployed yet has none.
    /// </summary>
    internal void QueuedProductSite_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (((FrameworkElement)sender).DataContext is not ProductInstallQueueItemViewModel item)
        {
            return;
        }

        var url = FindInstalledProductUrl(_model.InstalledProducts, item.ProductId);
        if (url is null)
        {
            MessageBox.Show($"“{item.ProductName}”还没有可访问的地址，部署完成后再点击图标打开。", "打开系统", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        else if (!ShellOpen.TryUrl(url))
        {
            MessageBox.Show("该地址不是 http 或 https 网址，已取消打开：" + url, "打开系统", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    internal static string? FindInstalledProductUrl(IEnumerable<InstalledProductItem> products, string productId) =>
        products.FirstOrDefault(product => string.Equals(product.ProductId, productId, StringComparison.OrdinalIgnoreCase) &&
                                           !string.IsNullOrWhiteSpace(product.Url))?.Url;

    internal void RemoveQueuedProduct_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (((FrameworkElement)sender).DataContext is ProductInstallQueueItemViewModel item)
        {
            try
            {
                _productInstallQueue.Remove(item.QueueId);
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "下载队列", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }

    internal async void ProductUninstall_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is ProductItem product)
        {
            await UninstallProductAsync(product, product.DisplayName);
        }
    }

    private async Task UninstallProductAsync(ProductItem product, string displayName)
    {
        if (!product.IsInstalled ||
            product.IsBusy ||
            _productInstallQueue.HasActiveOrQueued(product.ProductId) ||
            _productUninstallInProgress)
        {
            return;
        }

        if (MessageBox.Show(
                product.IsExternalPlatform ? $"确定解除“{displayName}”的绑定吗？\n将移除平台运行绑定和面板记录，保留所选目录及软件文件。" : $"确定卸载“{displayName}”吗？\n将移除 IIS/Tomcat/Nginx 绑定、端口、安装记录、SVN 工作副本和下载缓存，不保留该产品目录。",
                "卸载产品",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        _productUninstallInProgress = true;
        var cancellation = new CancellationTokenSource();
        _productUninstallCancellation = cancellation;
        try
        {
            product.IsBusy = true;
            _model.InstallationProgress.BeginUninstall(product);
            product.StatusText = "正在卸载产品...";
            var uninstallProgress = new Progress<ProductUninstallProgress>(update =>
            {
                product.DownloadProgress = Compat.Clamp(update.Percent, 0, 100);
                product.StatusText = update.Status;
                _model.InstallationProgress.ReportUninstallProgress(update);
            });
            await _deploymentService.UninstallAsync(product, cancellation.Token, uninstallProgress);
            var uninstallDetail = _model.InstallationProgress.DetailText;
            var hasRouteWarning = uninstallDetail.Contains("Nginx", StringComparison.OrdinalIgnoreCase) &&
                                  uninstallDetail.Contains("未自动同步", StringComparison.OrdinalIgnoreCase);
            product.IsInstalled = false;
            product.DownloadProgress = 100;
            product.StatusText = "产品已卸载，可重新安装。";
            _model.RecordProductUninstalled(product.ProductId);
            _model.RefreshInstalledProducts();
            _model.InstallationProgress.Complete();
            await Task.Delay(350);
            _model.InstallationProgress.Hide();
            if (!_isClosed)
            {
                MessageBox.Show(
                    hasRouteWarning
                        ? $"{product.Name} 已卸载完成，但 {uninstallDetail}"
                        : $"{product.Name} 卸载完成。",
                    "产品管理",
                    MessageBoxButton.OK,
                    hasRouteWarning ? MessageBoxImage.Warning : MessageBoxImage.Information);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            product.StatusText = "卸载已取消；已保留产品文件，请刷新状态后重试。";
            _model.InstallationProgress.ReportStatus(product.StatusText);
            if (!_isClosed)
            {
                MessageBox.Show(product.StatusText, "产品管理", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        catch (Exception ex)
        {
            var logPath = EnvironmentOperationDiagnostics.RecordFailure("产品管理", $"卸载 {product.ProductId}", ex);
            var attachedLog = EnvironmentOperationDiagnostics.FindAttachedLogPath(ex);
            var effectiveLog = attachedLog ?? logPath;
            product.StatusText = string.IsNullOrWhiteSpace(effectiveLog)
                ? $"产品卸载失败：{ex.GetBaseException().Message}"
                : $"产品卸载失败：{ex.GetBaseException().Message}。详细日志：{effectiveLog}";
            _model.InstallationProgress.ReportStatus(product.StatusText);
            _model.InstallationProgress.Hide();
            if (!_isClosed)
            {
                MessageBox.Show(product.StatusText, "产品管理", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        finally
        {
            product.IsBusy = false;
            _model.InstallationProgress.Hide();
            _productUninstallInProgress = false;
            if (ReferenceEquals(_productUninstallCancellation, cancellation))
            {
                _productUninstallCancellation = null;
            }

            cancellation.Dispose();
        }
    }

    internal void InstalledProductOpen_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is InstalledProductItem item && Directory.Exists(item.InstallPath))
        {
            ShellOpen.Folder(item.InstallPath);
        }
    }

    internal void InstalledProductUrl_Click(object sender, MouseButtonEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is InstalledProductItem item &&
            !string.IsNullOrWhiteSpace(item.Url))
        {
            if (!ShellOpen.TryUrl(item.Url))
            {
                MessageBox.Show("该地址不是 http 或 https 网址，已取消打开：" + item.Url, "打开网址", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
    }

    internal void InstalledProductManageToggle_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is InstalledProductItem item)
        {
            item.IsManagementExpanded = !item.IsManagementExpanded;
        }
    }

    private void EnsureWebsiteRowVisible(string productId)
    {
        var row = _model.WebsiteView.Cast<object>()
            .OfType<WebsiteRow>()
            .FirstOrDefault(candidate => candidate.Item is InstalledProductItem product &&
                string.Equals(product.ProductId, productId, StringComparison.OrdinalIgnoreCase));
        if (row is null)
        {
            return;
        }

        WebsiteListScroll.ScrollIntoView(row);
        WebsiteListScroll.UpdateLayout();
        WebsiteListScroll.Dispatcher.BeginInvoke(
            DispatcherPriority.Loaded,
            new Action(() =>
            {
                if (WebsiteListScroll.Items.Contains(row))
                {
                    WebsiteListScroll.ScrollIntoView(row);
                }
            }));
    }

    internal async void InstalledProductTomcatAction_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not InstalledProductItem item ||
            sender is not Button button ||
            button.Tag is not string action ||
            !item.IsTomcatDeployment)
        {
            return;
        }

        try
        {
            TomcatProductInstanceManager.WriteOperationLog(item.ProductId, $"界面按钮：{action}。");

            if (action == "OpenLogs")
            {
                var logDirectory = _tomcatInstanceManager.GetLogDirectory(item.ProductId);
                Directory.CreateDirectory(logDirectory);
                ShellOpen.Folder(logDirectory);
                item.RefreshRuntime();
                return;
            }

            var message = action switch
            {
                "Start" => await _tomcatInstanceManager.StartAsync(item.ProductId, catalinaMode: false),
                "Catalina" => await _tomcatInstanceManager.StartAsync(item.ProductId, catalinaMode: true),
                _ => throw new NotSupportedException("未知 Tomcat 应用操作。")
            };
            TomcatProductInstanceManager.WriteOperationLog(item.ProductId, $"界面操作完成：{message}");

            var runtime = await Task.Run(() => TomcatProductInstanceManager.GetRuntimeInfo(item.ProductId));
            item.ApplyTomcatRuntime(runtime);
            _model.RefreshWebsiteFilterForRuntimeChange();
            EnsureWebsiteRowVisible(item.ProductId);
        }
        catch (Exception ex)
        {
            TomcatProductInstanceManager.WriteOperationLog(item.ProductId, $"界面操作失败：{ex.GetType().Name}: {ex.Message}");
            MessageBox.Show($"Tomcat 应用操作失败：{ex.Message}", "网站", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    internal void InstalledProductIis_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is InstalledProductItem item && item.IsTomcatDeployment)
        {
            var deploymentPath = item.GetTomcatDeploymentPath();
            if (!string.IsNullOrWhiteSpace(deploymentPath))
            {
                var directory = Directory.Exists(deploymentPath) ? deploymentPath : Path.GetDirectoryName(deploymentPath);
                if (!string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory))
                {
                    ShellOpen.Folder(directory);
                }
            }

            return;
        }

        var inetMgr = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "inetsrv", "InetMgr.exe");
        if (!File.Exists(inetMgr))
        {
            MessageBox.Show("未找到 IIS 管理器，请先安装 IIS 管理控制台。", "网站", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        ShellOpen.File(inetMgr);
    }

    internal async void InstalledProductDomain_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not InstalledProductItem item)
        {
            return;
        }

        if (!_productWebsiteService.IsNginxInstalled())
        {
            MessageBox.Show(
                "配置产品域名和 SSL 前，请先进入顶部“环境”页面安装 Nginx。",
                "网站", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            var dialog = new ProductWebsiteDialog(_productWebsiteService.Load(item.ProductId))
            {
                Owner = this
            };
            dialog.ApplyTheme(_isDarkThemeActive);
            if (dialog.ShowDialog() != true || dialog.ResultSettings is null)
            {
                return;
            }

            var message = await _productWebsiteService.SaveAsync(item.ProductId, dialog.ResultSettings);
            item.RefreshRuntime();
            MessageBox.Show(message, "网站", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"域名和 SSL 配置失败：{ex.Message}", "网站", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void CustomWebsiteCreate_Click(object sender, RoutedEventArgs e)
    {
        if (!_runtimeService.GetState(EnvironmentKind.Iis).IsInstalled)
        {
            MessageBox.Show(
                "创建网站前，请先进入顶部“环境”页面安装 Web Server / IIS。",
                "网站", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        await ShowCustomWebsiteDialogAsync(null);
    }

    internal async void CustomWebsiteEdit_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is CustomWebsiteItem item)
        {
            await ShowCustomWebsiteDialogAsync(item.Definition);
        }
    }

    private async Task ShowCustomWebsiteDialogAsync(CustomWebsiteDefinition? definition)
    {
        var dialog = new CustomWebsiteDialog(definition) { Owner = this };
        dialog.ApplyTheme(_isDarkThemeActive);
        if (dialog.ShowDialog() != true || dialog.ResultDefinition is null)
        {
            return;
        }

        try
        {
            var message = await _customWebsiteService.SaveAsync(
                dialog.ResultDefinition,
                dialog.CertificatePath,
                dialog.CertificatePassword);
            _model.RefreshCustomWebsites(_customWebsiteService.LoadAll());
            MessageBox.Show(message, "网站", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"IIS 网站保存失败：{ex.Message}", "网站", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    internal void CustomWebsiteBrowse_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is CustomWebsiteItem item)
        {
            if (!ShellOpen.TryUrl(item.Url))
            {
                MessageBox.Show("该地址不是 http 或 https 网址，已取消打开：" + item.Url, "打开网址", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
    }

    internal void CustomWebsiteOpenRoot_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is CustomWebsiteItem item && Directory.Exists(item.PhysicalPath))
        {
            ShellOpen.Folder(item.PhysicalPath);
        }
    }

    internal async void CustomWebsiteDelete_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not CustomWebsiteItem item ||
            MessageBox.Show(
                $"确定从 IIS 移除网站“{item.Name}”吗？\n网站根目录和所有业务文件都会保留。",
                "删除网站", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            var message = await _customWebsiteService.DeleteAsync(item.Definition);
            _model.RefreshCustomWebsites(_customWebsiteService.LoadAll());
            MessageBox.Show(message, "网站", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"删除 IIS 网站失败：{ex.Message}", "网站", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    internal async void InstalledProductUninstall_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is InstalledProductItem item)
        {
            await UninstallProductAsync(item.Product, item.DisplayName);
        }
    }

    private async void RefreshProducts_Click(object sender, RoutedEventArgs e)
    {
        if (!RefreshProductsButton.IsEnabled) return;
        RefreshProductsButton.IsEnabled = false;
        try
        {
            _model.ProductStoreStatus = "正在连接 regservice.itmc.cn 获取产品列表...";
            var products = await _storeClient.GetProductsAsync();
            if (products.Count == 0)
            {
                _model.ProductStoreStatus = "在线接口已响应，但当前账号没有返回可下载产品，已继续使用旧包内置产品清单。";
                return;
            }

            await _model.ReplaceProductsAsync(products);
            _productInstallQueue.SyncActiveItems();
        }
        catch (Exception ex)
        {
            _model.ProductStoreStatus = $"在线刷新失败：{ex.Message}。当前显示旧包内置产品清单。";
        }
        finally
        {
            RefreshProductsButton.IsEnabled = true;
        }
    }
}


