using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using static MCPanel.ExpressConfiguration;

namespace MCPanel;

internal enum ExpressEditor { Site, Policy, Import }

public partial class ExpressSettingsDialog : PanelModalWindow
{
    internal ExpressConfiguration Draft { get; }
    private readonly ExpressEditor _mode;
    private readonly ExpressSite? _site;
    private readonly List<string> _sources = new();
    private int _scan;
    private readonly Dictionary<string, string> _originalAccounts = new();
    private bool _changingApp;
    private (string Id, byte[]? Pending) _originalCredential;

    internal ExpressSettingsDialog(ExpressConfiguration settings, ExpressEditor mode, int index = -1)
    {
        InitializeComponent();
        Draft = settings.CloneDraft();
        _mode = mode;
        switch (mode)
        {
            case ExpressEditor.Site:
                Surface.Height = 570;
                Heading.Text = index < 0 ? "新增网站" : "编辑网站";
                if (index < 0)
                {
                    var i = 1;
                    while (Draft.Sites.Any(s => s.Name.Equals("site" + i, StringComparison.OrdinalIgnoreCase))) i++;
                    Draft.Sites.Add(new ExpressSite { Name = "site" + i, LocalOnly = true });
                    index = Draft.Sites.Count - 1;
                }
                _site = Draft.Sites[index];
                foreach (var app in _site.Applications.Where(a => a.CredentialId != ""))
                    _originalAccounts[app.CredentialId] = app.Account;
                Bits.ItemsSource = new[] { 64, 32 };
                Versions.ItemsSource = new[] { "v4.0", "v2.0", "None" };
                Modes.ItemsSource = new[] { "Integrated", "Classic" };
                Access.SelectedIndex = _site.LocalOnly ? 0 : _site.Publish ? 2 : 1;
                Apps.SelectionChanged += (_, _) =>
                {
                    _changingApp = true;
                    AccountPassword.Clear();
                    if (Apps.SelectedItem is ExpressApp selected)
                        _originalCredential = (selected.CredentialId, selected.Pending);
                    _changingApp = false;
                    var root = Apps.SelectedItem is ExpressApp { Path: "/" };
                    AppPath.IsReadOnly = root;
                    RemoveApp.IsEnabled = !root;
                };
                SiteForm.DataContext = _site;
                SiteForm.Visibility = Visibility.Visible;
                Apps.SelectedIndex = 0;
                Loaded += (_, _) => { SiteName.Focus(); SiteName.SelectAll(); };
                break;
            case ExpressEditor.Policy:
                Heading.Text = "进程回收设置";
                Surface.Width = 490;
                Surface.Height = 342;
                PolicyForm.DataContext = Draft;
                PolicyForm.Visibility = Visibility.Visible;
                break;
            case ExpressEditor.Import:
                Heading.Text = "导入 IIS / IIS Express 网站";
                Surface.Width = 620;
                Surface.Height = 400;
                ImportForm.Visibility = Visibility.Visible;
                All.Visibility = Visibility.Visible;
                Confirm.Content = "导入所选";
                Loaded += (_, _) => Scan();
                break;
        }
        Title = Heading.Text;
    }

    private async void Scan()
    {
        var version = ++_scan;
        Confirm.IsEnabled = All.IsEnabled = false;
        Candidates.ItemsSource = null;
        Notes.Text = Error.Text = "";
        DiscoveryHint.Text = "正在查找已有网站…";
        try
        {
            var manual = _sources.Count > 0;
            var paths = manual ? _sources.ToArray() : ExpressSiteDiscovery.Locations(ComponentPaths.ApplicationRoot,
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)).ToArray();
            var result = await Task.Run(() => ExpressSiteDiscovery.Scan(paths, Draft, SystemProbe.GetActiveTcpPorts(), manual));
            if (version != _scan || !IsVisible) return;
            Candidates.ItemsSource = result.Candidates;
            Candidates.SelectedIndex = 0;
            var count = result.Candidates.Count;
            Confirm.IsEnabled = All.IsEnabled = count > 0;
            DiscoveryHint.Text = count > 0 ? $"发现 {count} 个可导入的网站" : "没有可导入的网站，可手动选择配置文件。";
            Notes.Text = string.Join(Environment.NewLine, result.Warnings.Concat(result.Candidates
                .Where(c => c.Note != "").Select(c => c.Site.Name + "：" + c.Note)));
        }
        catch (Exception error) { if (version == _scan) DiscoveryHint.Text = error.Message; }
    }

    private void ChooseConfig(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "IIS Express 配置|*.config", FileName = "applicationhost.config" };
        if (dialog.ShowDialog(this) != true) return;
        if (MySqlOwnership.IsSameOrUnder(dialog.FileName, Root))
        {
            Error.Text = "请选择原版 IIS Express 配置，不能导入 Plus 自动生成的配置。";
            return;
        }
        _sources.Clear();
        _sources.Add(dialog.FileName);
        Scan();
    }

    private void PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_changingApp || Apps.SelectedItem is not ExpressApp app) return;
        if (AccountPassword.Password.Length == 0)
        {
            (app.CredentialId, app.Pending) = _originalCredential;
            return;
        }
        ExpressIdentity.Stage(app, AccountPassword.Password);
    }

    private async void CheckAccess(object sender, RoutedEventArgs e)
    {
        if (_site == null) return;
        try
        {
            var copy = Draft.CloneDraft().Sites[Draft.Sites.IndexOf(_site)];
            var report = await Task.Run(() => ExpressDiagnostics.Access(copy));
            MessageBox.Show(report, "网站权限检测");
        }
        catch (Exception error) { Error.Text = error.Message; }
    }

    private void NewApp(object sender, RoutedEventArgs e)
    {
        var apps = _site!.Applications;
        var i = 1;
        while (apps.Any(a => a.Path.Equals("/app" + i, StringComparison.OrdinalIgnoreCase))) i++;
        var app = new ExpressApp { Path = "/app" + i };
        apps.Add(app);
        Apps.SelectedItem = app;
    }

    private void DeleteApp(object sender, RoutedEventArgs e)
    {
        if (Apps.SelectedItem is not ExpressApp app || app.Path == "/") return;
        _site!.Applications.Remove(app);
        Apps.SelectedIndex = 0;
    }

    private void NewDirectory(object sender, RoutedEventArgs e)
    {
        if (Apps.SelectedItem is not ExpressApp app) return;
        var i = 1;
        while (app.Directories.Any(d => d.Path.Equals("/files" + i, StringComparison.OrdinalIgnoreCase))) i++;
        app.Directories.Add(new ExpressMount { Path = "/files" + i });
    }

    private void DeleteDirectory(object sender, RoutedEventArgs e)
    {
        if (Apps.SelectedItem is ExpressApp app && sender is Button { DataContext: ExpressMount mount })
            app.Directories.Remove(mount);
    }

    private void Browse(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ExpressMount mount, Parent: DockPanel row }) return;
        using var dialog = new System.Windows.Forms.FolderBrowserDialog { SelectedPath = mount.Folder };
        if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
        mount.Folder = dialog.SelectedPath;
        row.Children.OfType<TextBox>().Last().GetBindingExpression(TextBox.TextProperty)?.UpdateTarget();
    }

    private static bool Invalid(DependencyObject node)
    {
        if (Validation.GetHasError(node)) return true;
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(node); i++)
            if (Invalid(System.Windows.Media.VisualTreeHelper.GetChild(node, i))) return true;
        return false;
    }

    private void Save(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_mode == ExpressEditor.Import)
            {
                if (Candidates.SelectedItem is not ExpressCandidate selected) return;
                var items = sender == All ? Candidates.Items.Cast<ExpressCandidate>().ToArray() : new[] { selected };
                foreach (var item in items)
                {
                    if (Draft.Sites.Any(s => s.ImportKey == item.Site.ImportKey ||
                        s.Name.Equals(item.Site.Name, StringComparison.OrdinalIgnoreCase))) continue;
                    if (Draft.Ports.Contains(item.Site.Port)) item.Site.Port = 0;
                    Draft.Sites.Add(item.Site);
                }
            }
            else
            {
                if (Invalid(this)) throw new InvalidDataException("端口、内存和时间须填写整数。");
                if (_site is not null)
                {
                    foreach (var app in _site.Applications.Where(a => a.Account == ""))
                    {
                        app.CredentialId = "";
                        app.Pending = null;
                    }
                    if (Apps.SelectedItem is ExpressApp selectedApp && selectedApp.Account != "" && AccountPassword.Password.Length > 0)
                        ExpressIdentity.Stage(selectedApp, AccountPassword.Password);
                    if (_site.Applications.Any(a => a.Account != "" && (a.CredentialId == "" ||
                        _originalAccounts.TryGetValue(a.CredentialId, out var previous) && previous != a.Account)))
                        throw new InvalidDataException("请为自定义运行身份输入密码。");
                    _site.LocalOnly = Access.SelectedIndex == 0;
                    _site.Publish = Access.SelectedIndex == 2;
                    // Validate the edited site independently of other restored folders.
                    var current = Parse(Draft.Serialize()).Sites[Draft.Sites.IndexOf(_site)];
                    new ExpressConfiguration { Sites = { current } }.ValidateAndAssign(new(), _ => true);
                    if (Draft.Sites.Any(s => s != _site && s.Name.Equals(_site.Name, StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidDataException("网站名称已存在，请更换名称。");
                    if (_site.Port != 0 && Draft.Sites.Any(s => s != _site && s.Port == _site.Port))
                        throw new InvalidDataException("网站端口已占用，请更换端口或填 0 自动分配。");
                }
                else
                {
                    var check = Parse(Draft.Serialize());
                    check.Sites.Clear();
                    check.ValidateAndAssign(new(), _ => true);
                }
            }
            DialogResult = true;
        }
        catch (Exception error) { Error.Text = error.Message; }
    }
}
