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
    private bool _ready;

    internal GlobalWebsiteDialog(EnvironmentRuntimeService runtime)
    {
        _runtime = runtime;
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
        _ready = true;
        UpdateMode(false);
    }

    public void ApplyTheme(bool dark) => PanelThemeService.Apply(dark, Resources);

    private void ModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_ready) UpdateMode(true);
    }

    private void UpdateMode(bool resetPort)
    {
        var frp = ModeBox.SelectedIndex == 1;
        HttpPortLabel.Text = frp ? "本地中转端口" : "HTTP 端口";
        RedirectBox.IsEnabled = !frp;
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

    private void Preview_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var mode = ModeBox.SelectedIndex == 1 ? GlobalWebsiteIngressMode.FrpHttpsToHttp : GlobalWebsiteIngressMode.PublicNginx;
            var cert = CertificateBox.Text.Trim();
            var key = KeyBox.Text.Trim();
            if (!File.Exists(cert) || !File.Exists(key))
                throw new InvalidOperationException("请选择存在的证书与私钥文件。");

            var settings = new GlobalWebsiteAccessSettings(DomainBox.Text, mode, ParsePort(HttpPortBox.Text),
                ParsePort(HttpsPortBox.Text), cert, key, RedirectBox.IsChecked == true);
            var excluded = ExcludedBox.Text.Split(new[] { ' ', ',', '，', ';', '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            var plan = GlobalWebsiteRoutePlanner.Build(settings, _runtime.GetNginxOptions().Rules,
                NginxProductProxyService.LoadProductRoutes(), excluded);
            var result = new StringBuilder();
            result.AppendLine($"计划发布 {plan.PublishedRoutes.Count} 个产品，排除 {plan.SkippedRoutes.Count} 个。");
            foreach (var route in plan.PublishedRoutes)
                result.AppendLine(route.Url);
            foreach (var skipped in plan.SkippedRoutes)
                result.AppendLine($"未发布：{skipped.ProductId}（{skipped.Reason}）");
            if (plan.FrpProxyToml is not null)
            {
                result.AppendLine();
                result.AppendLine("FRP HTTPS 代理预览（尚未写入 frpc.toml）：");
                result.AppendLine(plan.FrpProxyToml);
            }
            PreviewBox.Text = result.ToString();
            StatusText.Text = "规划检查完成。尚未检查证书匹配、真实端口占用、DNS 或公网可达性，也未应用任何配置。";
        }
        catch (Exception error)
        {
            PreviewBox.Clear();
            StatusText.Text = error.Message;
        }
    }

    private static int ParsePort(string value)
    {
        if (!int.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is <= 0 or > 65535)
            throw new InvalidOperationException("端口必须为 1 到 65535 之间的整数。");
        return port;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
