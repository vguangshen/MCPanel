using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace MCPanel;

/// <summary>
/// 面板设置 settings center, opened from the gear in the header tool strip.
/// A category rail on the left switches between the sections on the right;
/// every control binds to the main window's view model and forwards its
/// actions to the main window, so behaviour matches the former settings page.
/// </summary>
public partial class PanelSettingsDialog : PanelModalWindow
{
    internal const string GeneralSection = "General";
    internal const string StorageSection = "Storage";
    internal const string DatabaseSection = "Database";
    internal const string SystemSection = "System";

    private readonly MainWindow _main;

    internal PanelSettingsDialog(MainWindow main, string? initialSection = null)
    {
        _main = main;
        Owner = main;
        DataContext = main.DataContext;
        InitializeComponent();
        // The dialog carries its own copy of the theme dictionary (like the main
        // window); PanelThemeService keeps it in step when the theme changes.
        PanelThemeService.Apply(main.IsDarkThemeActive, Resources);
        SelectSection(initialSection ?? GeneralSection);
        PreviewKeyDown += Dialog_PreviewKeyDown;
        Loaded += (_, _) => FocusSelectedNavItem();
    }

    internal string CurrentSection { get; private set; } = GeneralSection;

    internal void SelectSection(string section)
    {
        var target = section switch
        {
            StorageSection => StorageNav,
            DatabaseSection => DatabaseNav,
            SystemSection => SystemNav,
            _ => GeneralNav
        };
        if (target.IsChecked == true)
        {
            ShowSection(section);
        }
        else
        {
            target.IsChecked = true;
        }
    }

    private void SectionNav_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { CommandParameter: string section })
        {
            ShowSection(section);
        }
    }

    private void ShowSection(string section)
    {
        // Checked fires for the default entry while the XAML is still loading.
        if (SystemSectionPanel is null || SectionTitle is null || SectionScroller is null)
        {
            return;
        }

        CurrentSection = section;
        SetVisible(GeneralSectionPanel, section == GeneralSection);
        SetVisible(StorageSectionPanel, section == StorageSection);
        SetVisible(DatabaseSectionPanel, section == DatabaseSection);
        SetVisible(SystemSectionPanel, section == SystemSection);
        (SectionTitle.Text, SectionSubtitle.Text) = section switch
        {
            StorageSection => ("存储与目录", "统一管理运行环境、产品、缓存和诊断文件的位置。"),
            DatabaseSection => ("数据库工具", "只检查已配置路径、软件目录、默认安装位置和桌面快捷方式，不扫描整块磁盘。"),
            SystemSection => ("系统信息", "本机硬件、操作系统与面板运行状态。"),
            _ => ("通用设置", "外观主题与开机启动方式。")
        };
        SectionScroller.ScrollToTop();

        if (section == StorageSection)
        {
            _main.RefreshPanelMemoryUsageFromSettings();
        }
        else if (section == DatabaseSection)
        {
            _main.RefreshDatabaseToolStateFromSettings();
        }
    }

    private static void SetVisible(UIElement element, bool visible) =>
        element.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

    private void FocusSelectedNavItem()
    {
        foreach (var child in SectionNav.Children)
        {
            if (child is RadioButton { IsChecked: true } button)
            {
                button.Focus();
                return;
            }
        }
    }

    private void Dialog_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Ctrl+Tab / Ctrl+Shift+Tab step through the categories, as in tabbed settings.
        if (e.Key != Key.Tab || (Keyboard.Modifiers & ModifierKeys.Control) == 0)
        {
            return;
        }

        var items = SectionNav.Children;
        var index = 0;
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i] is RadioButton { IsChecked: true }) index = i;
        }

        var step = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? -1 : 1;
        if (items[(index + step + items.Count) % items.Count] is RadioButton next)
        {
            next.IsChecked = true;
            next.Focus();
        }

        e.Handled = true;
    }

    private void ThemeMode_Click(object sender, RoutedEventArgs e) => _main.ThemeMode_Click(sender, e);

    private void StartupToggle_Click(object sender, RoutedEventArgs e) => _main.StartupToggle_Click(sender, e);

    private void SettingsAction_Click(object sender, RoutedEventArgs e) => _main.SettingsAction_Click(sender, e);

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
