using Microsoft.Win32;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;

namespace MCPanel;

public partial class GlobalWebsiteDialog : PanelModalWindow
{
    private readonly EnvironmentRuntimeService _runtime;
    private readonly FrpManager _frpManager;
    private bool _ready;
    private bool _dark;
    internal bool Applied { get; private set; }

    internal GlobalWebsiteDialog(EnvironmentRuntimeService runtime, FrpManager frpManager)
    {
        _runtime = runtime;
        _frpManager = frpManager;
        InitializeComponent();
        var options = runtime.GetNginxOptions();
        var profile = options.GlobalWebsiteBinding;
        var settings = profile?.Settings;
        DomainBox.Text = settings?.Domain ?? "";
        ModeBox.SelectedIndex = settings?.Mode == GlobalWebsiteIngressMode.FrpHttpsToHttp ? 1 : 0;
        HttpPortBox.Text = (settings?.HttpPort ?? NginxProductProxyService.ResolveDefaultPublicPort(options)).ToString(CultureInfo.InvariantCulture);
        HttpsPortBox.Text = (settings?.HttpsPort ?? 443).ToString(CultureInfo.InvariantCulture);
        CertificateBox.Text = settings?.CertificatePath ?? "";
        KeyBox.Text = settings?.PrivateKeyPath ?? "";
        ExcludedBox.Text = string.Join(", ", profile?.ExcludedProductIds ?? Array.Empty<string>());
        RedirectBox.IsChecked = settings?.RedirectHttpToHttps == true;
        RemoveBindingButton.IsEnabled = profile is not null;
        _ready = true;
        UpdateMode(false);
    }

    public void ApplyTheme(bool dark) { _dark = dark; PanelThemeService.Apply(dark, Resources); }

    private void ModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_ready) UpdateMode(true);
    }

    private void UpdateMode(bool resetPort)
    {
        var frp = ModeBox.SelectedIndex == 1;
        HttpPortLabel.Text = frp ? "本地中转端口" : "HTTP 端口";
        RedirectBox.IsEnabled = !frp;
        AdoptBox.Visibility = frp ? Visibility.Visible : Visibility.Collapsed;
        if (frp) RedirectBox.IsChecked = false;
        if (resetPort)
            HttpPortBox.Text = (frp ? 17443 : NginxProductProxyService.ResolveDefaultPublicPort(_runtime.GetNginxOptions())).ToString(CultureInfo.InvariantCulture);
        PreviewBox.Clear();
    }

    private void BrowseCertificate_Click(object sender, RoutedEventArgs e) =>
        Browse(CertificateBox, "证书文件 (*.pem;*.crt;*.cer)|*.pem;*.crt;*.cer|所有文件 (*.*)|*.*");

    private void BrowseKey_Click(object sender, RoutedEventArgs e) =>
        Browse(KeyBox, "私钥文件 (*.key;*.pem)|*.key;*.pem|所有文件 (*.*)|*.*");

    private void Browse(TextBox box, string filter)
    {
        var picker = new OpenFileDialog { Filter = filter, CheckFileExists = true, Multiselect = false };
        if (picker.ShowDialog(this) == true) box.Text = picker.FileName;
    }

    private void ChooseCertificate_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var domain = GlobalWebsiteRoutePlanner.NormalizeDomain(DomainBox.Text);
            var dialog = new CertificateManagerDialog(domain) { Owner = this };
            dialog.ApplyTheme(_dark);
            if (dialog.ShowDialog() == true && dialog.SelectedCertificate is { } info)
            {
                CertificateBox.Text = info.CertificatePath;
                KeyBox.Text = info.PrivateKeyPath;
            }
        }
        catch (Exception error) { StatusText.Text = error.Message; }
    }

    private (GlobalWebsiteAccessPlan Plan, string[] Excluded, string Revision) Preview()
    {
        var mode = ModeBox.SelectedIndex == 1 ? GlobalWebsiteIngressMode.FrpHttpsToHttp : GlobalWebsiteIngressMode.PublicNginx;
        var cert = CertificateBox.Text.Trim();
        var key = KeyBox.Text.Trim();
        if (!File.Exists(cert) || !File.Exists(key))
            throw new InvalidOperationException("请选择存在的证书与私钥文件。");
        var settings = new GlobalWebsiteAccessSettings(DomainBox.Text, mode, ParsePort(HttpPortBox.Text),
            ParsePort(HttpsPortBox.Text), cert, key, RedirectBox.IsChecked == true);
        var excluded = ExcludedBox.Text.Split(new[] { ' ', ',', '，', ';', '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        var current = _runtime.GetNginxOptions();
        var plan = GlobalWebsiteRoutePlanner.Build(settings, current.Rules, NginxProductProxyService.LoadProductRoutes(), excluded);
        var result = new StringBuilder();
        result.AppendLine($"计划发布 {plan.PublishedRoutes.Count} 个产品，排除 {plan.SkippedRoutes.Count} 个。");
        foreach (var route in plan.PublishedRoutes) result.AppendLine(route.Url);
        foreach (var skipped in plan.SkippedRoutes) result.AppendLine($"未发布：{skipped.ProductId}（{skipped.Reason}）");
        if (plan.FrpProxyToml is not null)
        {
            result.AppendLine();
            result.AppendLine("FRP HTTPS 代理示意（应用时检查并复用符合条件的已有代理）：");
            result.AppendLine(plan.FrpProxyToml);
        }
        PreviewBox.Text = result.ToString();
        StatusText.Text = "规划完成。正式应用会验证证书、配置及实际 HTTPS 入口；原访问方式保持不变。";
        return (plan, excluded, NginxConfigurationCoordinator.Revision(current));
    }

    private void Preview_Click(object sender, RoutedEventArgs e)
    {
        try { Preview(); }
        catch (Exception error) { PreviewBox.Clear(); StatusText.Text = error.Message; }
    }

    private async void Apply_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var proposal = Preview();
            if (proposal.Plan.PublishedRoutes.Count == 0)
                throw new InvalidOperationException("没有可发布的教学产品。");
            var settings = proposal.Plan.Settings;
            var confirm = MessageBox.Show(
                $"确定将 {proposal.Plan.PublishedRoutes.Count} 个教学产品发布到 {settings.Domain} 吗？\n" +
                "以后新安装的兼容产品将自动继承。已有独立域名和原 IP 访问方式保留；排除项只影响新全局入口。\n" +
                "注意：共享域名下各产品属于同一浏览器安全源，任一产品的脚本漏洞都可能影响其他产品的登录会话；互不信任的系统请排除并使用独立域名。\n" +
                (settings.Mode == GlobalWebsiteIngressMode.FrpHttpsToHttp
                    ? "FRPS 需已配置 HTTPS 虚拟主机端口，DNS 应直接指向 FRPS。已有同域名代理只在明确勾选接管时修改。"
                    : "需要公网 DNS 和防火墙允许 HTTPS。不会自动停止其他监听服务。"),
                "全局域名绑定", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes) return;
            var adopt = AdoptBox.IsChecked == true;
            IsEnabled = false;
            StatusText.Text = "正在校验证书、应用配置和验证 HTTPS 入口…";
            var message = await Task.Run(() => _runtime.ApplyGlobalWebsiteAsync(settings, proposal.Excluded, _frpManager,
                adopt, proposal.Revision));
            Applied = true;
            RemoveBindingButton.IsEnabled = true;
            var stored = _runtime.GetNginxOptions().GlobalWebsiteBinding?.Settings;
            if (stored is not null) { CertificateBox.Text = stored.CertificatePath; KeyBox.Text = stored.PrivateKeyPath; }
            StatusText.Text = message;
            MessageBox.Show(message, "全局域名绑定", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception error) { StatusText.Text = error.Message; }
        finally { IsEnabled = true; }
    }

    private async void RemoveBinding_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var options = _runtime.GetNginxOptions();
            var binding = options.GlobalWebsiteBinding;
            if (binding is null) { RemoveBindingButton.IsEnabled = false; return; }
            var prompt = "确定解除 " + binding.Settings.Domain + " 的全局 HTTPS 绑定？\n" +
                "原有 IP 访问、独立域名、证书库及续期账户会保留；已配置的自动续期可以在 SSL 证书管理中关闭。" +
                (binding.Settings.Mode == GlobalWebsiteIngressMode.FrpHttpsToHttp
                    ? "\n只删除此功能管理的 FRP HTTPS 代理（包含明确接管的代理），保留其他映射。" : "");
            if (MessageBox.Show(prompt, "解除全局域名绑定", MessageBoxButton.YesNo, MessageBoxImage.Warning)
                != MessageBoxResult.Yes) return;
            IsEnabled = false;
            StatusText.Text = "正在安全解除全局绑定…";
            var message = await Task.Run(() => _runtime.RemoveGlobalWebsiteAsync(_frpManager,
                NginxConfigurationCoordinator.Revision(options)));
            Applied = true;
            RemoveBindingButton.IsEnabled = false;
            PreviewBox.Clear();
            StatusText.Text = message;
            MessageBox.Show(message, "全局域名绑定", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception error) { StatusText.Text = error.Message; }
        finally { IsEnabled = true; }
    }

    private static int ParsePort(string value)
    {
        if (!int.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is <= 0 or > 65535)
            throw new InvalidOperationException("端口必须为 1 到 65535 之间的整数。");
        return port;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
