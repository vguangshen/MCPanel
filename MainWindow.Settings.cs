using System.Collections.ObjectModel;
using System.ComponentModel;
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
    private PanelSettingsDialog? _settingsDialog;

    /// <summary>Owner for pickers raised from 面板设置: the settings dialog while it is open.</summary>
    private Window SettingsDialogOwner => _settingsDialog is { IsVisible: true } dialog ? dialog : this;

    private void PanelSettings_Click(object sender, RoutedEventArgs e) => OpenPanelSettings();

    /// <summary>
    /// Opens the 面板设置 dialog (the header gear). Calling it while the dialog
    /// is already open just switches to <paramref name="section"/>.
    /// </summary>
    internal void OpenPanelSettings(string? section = null)
    {
        if (_settingsDialog is { IsVisible: true } open)
        {
            if (section is not null) open.SelectSection(section);
            open.Activate();
            return;
        }

        RefreshDatabaseToolState();
        RefreshPanelMemoryUsage();
        var dialog = new PanelSettingsDialog(this, section);
        _settingsDialog = dialog;
        try
        {
            dialog.ShowDialog();
        }
        finally
        {
            _settingsDialog = null;
            FocusActiveNavigationItem();
        }
    }

    internal void RefreshPanelMemoryUsageFromSettings() => RefreshPanelMemoryUsage();

    internal void RefreshDatabaseToolStateFromSettings() => RefreshDatabaseToolState();

    internal void StartupToggle_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _settingsService.SetStartupEnabled(_model.IsStartupEnabled);
            _model.SettingsStatus = _model.IsStartupEnabled
                ? "已开启登录时显示托盘。"
                : "已关闭登录时显示托盘。";
        }
        catch (Exception ex)
        {
            _model.IsStartupEnabled = _settingsService.IsStartupEnabled();
            _model.SettingsStatus = $"托盘设置失败：{ex.Message}";
            MessageBox.Show(_model.SettingsStatus, "面板设置", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    internal async void SettingsAction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string action)
        {
            return;
        }

        try
        {
            switch (action)
            {
                case "OpenStoreData":
                    _settingsService.OpenStoreDataDirectory();
                    _model.SettingsStatus = "已打开 StoreData 数据目录。";
                    break;
                case "OpenRuntime":
                    _settingsService.OpenRuntimeDirectory();
                    _model.SettingsStatus = "已打开软件根目录，可查看各组件的独立文件夹。";
                    break;
                case "OpenProducts":
                    _settingsService.OpenProductDirectory();
                    _model.SettingsStatus = "已打开产品安装目录。";
                    break;
                case "OpenLogs":
                    _settingsService.OpenLogDirectory();
                    _model.SettingsStatus = "已打开脚本和日志目录。";
                    break;
                case "ClearPanelMemory":
                    await ClearPanelMemoryAsync(button);
                    break;
            }
        }
        catch (Exception ex)
        {
            _model.SettingsStatus = ex.Message;
            MessageBox.Show(ex.Message, "面板设置", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    internal async void DatabaseToolAction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string action)
        {
            return;
        }

        var isNavicat = action.StartsWith("Navicat", StringComparison.Ordinal);
        var toolModel = isNavicat ? _model.NavicatTool : _model.SqlServerTool;
        try
        {
            switch (action)
            {
                case "NavicatInstall":
                    if (_settingsService.GetNavicatInstallation() is not null)
                    {
                        _model.SettingsStatus = "已检测到 Navicat，无需重复安装。";
                        return;
                    }

                    if (!ConfirmNavicatPremiumLiteInstall("安装 MySQL 连接工具"))
                    {
                        _model.SettingsStatus = "已取消安装 Navicat Premium Lite。";
                        return;
                    }

                    BeginDatabaseToolOperation(toolModel, "正在准备从 Navicat 官网下载 Premium Lite...");
                    await InstallNavicatPremiumLiteAsync(progress => UpdateDatabaseToolProgress(toolModel, progress));
                    if (_settingsService.GetNavicatInstallation() is null)
                    {
                        throw new FileNotFoundException(
                            $"Navicat Premium Lite 安装完成，但未在 {_settingsService.NavicatInstallRoot} 检测到 navicat.exe。");
                    }

                    _model.SettingsStatus = "Navicat Premium Lite 安装完成。";
                    break;

                case "SsmsInstall":
                    if (_settingsService.GetSqlManagementStudioInstallation() is not null)
                    {
                        _model.SettingsStatus = "已检测到 SQL Server Management Studio，无需重复安装。";
                        return;
                    }

                    var installSsms = MessageBox.Show(
                        "是否从微软官方下载并安装 SQL Server Management Studio？\n\n" +
                        $"安装目录：{_settingsService.SsmsInstallRoot}\n" +
                        "安装完成前请不要关闭或强制结束安装程序。",
                        "安装 SQL Server 连接工具",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Information);
                    if (installSsms != MessageBoxResult.Yes)
                    {
                        _model.SettingsStatus = "已取消安装 SQL Server Management Studio。";
                        return;
                    }

                    BeginDatabaseToolOperation(toolModel, "正在准备从微软官方下载 SQL Server Management Studio...");
                    await RunDatabaseToolOperationAsync(token =>
                        _settingsService.InstallSqlManagementStudioAsync(
                            progress => UpdateDatabaseToolProgress(toolModel, progress),
                            token));
                    if (_settingsService.GetSqlManagementStudioInstallation() is null)
                    {
                        throw new FileNotFoundException(
                            $"SQL Server Management Studio 安装完成，但未在 {_settingsService.SsmsInstallRoot} 检测到 Ssms.exe。");
                    }

                    _model.SettingsStatus = "SQL Server Management Studio 安装完成。";
                    break;

                case "NavicatUninstall":
                    await UninstallDatabaseToolAsync(DatabaseToolKind.Navicat, toolModel);
                    break;

                case "SsmsUninstall":
                    await UninstallDatabaseToolAsync(DatabaseToolKind.SqlServerManagementStudio, toolModel);
                    break;

                case "NavicatConnect":
                    if (!_settingsService.TryOpenNavicatForMySql())
                    {
                        throw new FileNotFoundException("未安装 MySQL 连接工具，请先点击“安装”或“配置路径”。");
                    }

                    var mysqlClipboard = MySqlCredentialStore.FormatForClipboard();
                    _model.SettingsStatus = ClipboardSafety.TrySetText(mysqlClipboard, sensitive: true)
                        ? "已打开 Navicat，并将 MySQL 连接信息复制到剪贴板。"
                        : "已打开 Navicat。剪贴板被其他程序占用，连接信息未能复制。";
                    break;

                case "SsmsConnect":
                    if (!_settingsService.TryOpenSqlManagementStudioForSqlServer())
                    {
                        throw new FileNotFoundException("未安装 SQL Server 连接工具，请先点击“安装”或“配置路径”。");
                    }

                    var sqlClipboard = SqlServerCredentialStore.FormatForClipboard();
                    _model.SettingsStatus = ClipboardSafety.TrySetText(sqlClipboard, sensitive: true)
                        ? "已打开 SQL Server Management Studio，并将连接信息复制到剪贴板。"
                        : "已打开 SQL Server Management Studio。剪贴板被其他程序占用，连接信息未能复制。";
                    break;

                case "NavicatConfigure":
                    SelectDatabaseToolPath(DatabaseToolKind.Navicat);
                    break;

                case "SsmsConfigure":
                    SelectDatabaseToolPath(DatabaseToolKind.SqlServerManagementStudio);
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            _model.SettingsStatus = "数据库工具操作已取消。";
        }
        catch (Exception ex)
        {
            _model.SettingsStatus = ex.Message;
            MessageBox.Show(ex.Message, "数据库工具", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            RefreshDatabaseToolState();
        }
    }

    private async Task UninstallDatabaseToolAsync(DatabaseToolKind kind, DatabaseToolViewModel toolModel)
    {
        var installation = kind == DatabaseToolKind.Navicat
            ? _settingsService.GetNavicatInstallation()
            : _settingsService.GetSqlManagementStudioInstallation();
        if (installation is null)
        {
            throw new FileNotFoundException("当前未检测到可卸载的数据库连接工具。");
        }

        var confirm = MessageBox.Show(
            $"确定卸载 {installation.DisplayName} 吗？\n\n" +
            $"检测来源：{installation.SourceText}\n" +
            $"程序路径：{installation.ExecutablePath}\n\n" +
            "面板会调用该产品自带或 Windows 注册的卸载程序，不会扫描或直接删除其他目录。",
            "卸载数据库工具",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes)
        {
            _model.SettingsStatus = $"已取消卸载 {installation.DisplayName}。";
            return;
        }

        BeginDatabaseToolOperation(toolModel, $"正在卸载 {installation.DisplayName}...");
        var result = string.Empty;
        await RunDatabaseToolOperationAsync(async token =>
        {
            result = kind == DatabaseToolKind.Navicat
                ? await _settingsService.UninstallNavicatAsync(token)
                : await _settingsService.UninstallSqlManagementStudioAsync(token);
        });
        if (File.Exists(installation.ExecutablePath))
        {
            result += $"\n\n卸载程序已经结束，但仍检测到：{installation.ExecutablePath}" +
                      "\n可能需要重启 Windows，或卸载没有完成；请按上面的日志位置检查。";
            _model.SettingsStatus = "卸载程序已结束，但仍检测到数据库工具，请查看日志。";
            MessageBox.Show(result, "数据库工具", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _model.SettingsStatus = result;
        MessageBox.Show(result, "数据库工具", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    internal void DatabaseToolPath_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement element || element.Tag is not string tag)
        {
            return;
        }

        var kind = tag switch
        {
            "NavicatPath" => DatabaseToolKind.Navicat,
            "SsmsPath" => DatabaseToolKind.SqlServerManagementStudio,
            _ => throw new InvalidOperationException("未知的数据库工具路径。")
        };

        try
        {
            _settingsService.OpenDatabaseToolDirectory(kind);
            _model.SettingsStatus = kind == DatabaseToolKind.Navicat
                ? "已打开 Navicat 安装目录。"
                : "已打开 SQL Server Management Studio 安装目录。";
        }
        catch (Exception ex)
        {
            _model.SettingsStatus = ex.Message;
            MessageBox.Show(ex.Message, "数据库工具", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        e.Handled = true;
    }

    private void SelectDatabaseToolPath(DatabaseToolKind kind)
    {
        var isNavicat = kind == DatabaseToolKind.Navicat;
        var dialog = new OpenFileDialog
        {
            Title = isNavicat
                ? "选择 Navicat 可执行文件"
                : "选择 SQL Server Management Studio 可执行文件",
            Filter = isNavicat
                ? "Navicat (navicat.exe)|navicat.exe|可执行文件 (*.exe)|*.exe"
                : "SQL Server Management Studio (Ssms.exe)|Ssms.exe|可执行文件 (*.exe)|*.exe"
        };

        var current = isNavicat
            ? _settingsService.GetNavicatInstallation()
            : _settingsService.GetSqlManagementStudioInstallation();
        if (current is not null)
        {
            dialog.InitialDirectory = Path.GetDirectoryName(current.ExecutablePath);
            dialog.FileName = Path.GetFileName(current.ExecutablePath);
        }

        if (dialog.ShowDialog(SettingsDialogOwner) != true)
        {
            return;
        }

        if (isNavicat)
        {
            _settingsService.SetNavicatPath(dialog.FileName);
            _model.SettingsStatus = "已保存 Navicat 配置路径。";
        }
        else
        {
            _settingsService.SetSqlManagementStudioPath(dialog.FileName);
            _model.SettingsStatus = "已保存 SQL Server Management Studio 配置路径。";
        }
    }

    private void BeginDatabaseToolOperation(DatabaseToolViewModel activeTool, string message)
    {
        _model.NavicatTool.SetBusy(true);
        _model.SqlServerTool.SetBusy(true);
        activeTool.SetProgressMessage(message);
        _model.SettingsStatus = message;
    }

    private void UpdateDatabaseToolProgress(DatabaseToolViewModel tool, InstallProgress progress)
    {
        Dispatcher.Invoke(() =>
        {
            tool.SetProgressMessage(progress.Message);
            _model.SettingsStatus = progress.Message;
        });
    }

    private void RefreshDatabaseToolState()
    {
        _model.NavicatTool.Apply(
            _settingsService.GetNavicatInstallation(),
            _settingsService.NavicatInstallRoot);
        var ssmsRecommendation = _settingsService.GetSqlManagementStudioRecommendation();
        _model.SqlServerTool.Apply(
            _settingsService.GetSqlManagementStudioInstallation(),
            _settingsService.SsmsInstallRoot,
            ssmsRecommendation.Release.DisplayName);
    }

    private bool ConfirmNavicatPremiumLiteInstall(string title)
    {
        var message =
            "未找到 Navicat。是否从 Navicat 官方下载并安装 Premium Lite？\n\n" +
            $"安装目录：{_settingsService.NavicatInstallRoot}\n" +
            "下载完成后会校验 PremiumSoft 官方数字签名。\n" +
            "Navicat 官网标注 Premium Lite 每家机构最多 5 位用户，请确认符合使用条件。";
        return MessageBox.Show(
                   message,
                   title,
                   MessageBoxButton.YesNo,
                   MessageBoxImage.Information) == MessageBoxResult.Yes;
    }

    private async Task InstallNavicatPremiumLiteAsync(Action<InstallProgress> progress)
    {
        if (_databaseToolCancellation is not null)
        {
            throw new InvalidOperationException("已有数据库工具正在下载或安装，请稍候。");
        }

        var cancellation = new CancellationTokenSource();
        _databaseToolCancellation = cancellation;
        try
        {
            await _settingsService.InstallNavicatPremiumLiteAsync(progress, cancellation.Token);
        }
        finally
        {
            if (ReferenceEquals(_databaseToolCancellation, cancellation))
            {
                _databaseToolCancellation = null;
            }

            cancellation.Dispose();
        }
    }

    private async Task RunDatabaseToolOperationAsync(Func<CancellationToken, Task> operation)
    {
        if (_databaseToolCancellation is not null)
        {
            throw new InvalidOperationException("已有数据库工具正在下载、安装或卸载，请稍候。");
        }

        var cancellation = new CancellationTokenSource();
        _databaseToolCancellation = cancellation;
        try
        {
            await operation(cancellation.Token);
        }
        finally
        {
            if (ReferenceEquals(_databaseToolCancellation, cancellation))
            {
                _databaseToolCancellation = null;
            }

            cancellation.Dispose();
        }
    }

    private async Task ClearPanelMemoryAsync(Button button)
    {
        if (Interlocked.Exchange(ref _panelMemoryCleanupInProgress, 1) != 0)
        {
            return;
        }

        button.IsEnabled = false;
        try
        {
            _model.SettingsStatus = "正在清理面板运行内存...";
            var result = await Task.Run(() => PanelMemoryService.Release(collectManagedObjects: true));
            RefreshPanelMemoryUsage(result.WorkingSetAfterBytes);

            var releasedBytes = Math.Max(0, result.WorkingSetBeforeBytes - result.WorkingSetAfterBytes);
            var releasedText = releasedBytes > 0
                ? $"工作集减少 {PanelSettingsService.FormatStorageSize(releasedBytes)}"
                : "当前工作集没有明显下降";
            _model.SettingsStatus = result.WorkingSetTrimmed
                ? $"已清理面板运行内存，{releasedText}。"
                : $"已完成托管内存回收，但 Windows 工作集整理未生效；{releasedText}。";

            if (!_isClosed)
            {
                MessageBox.Show(_model.SettingsStatus, "面板设置", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        finally
        {
            button.IsEnabled = true;
            Volatile.Write(ref _panelMemoryCleanupInProgress, 0);
        }
    }

    private void RefreshPanelMemoryUsage(long? workingSetBytes = null)
    {
        try
        {
            var bytes = workingSetBytes ?? PanelMemoryService.GetWorkingSetBytes();
            _model.PanelMemoryUsageText = $"当前占用  {PanelSettingsService.FormatStorageSize(bytes)}";
        }
        catch
        {
            _model.PanelMemoryUsageText = "暂时无法读取";
        }
    }

}
