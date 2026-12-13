using Microsoft.Win32;
using System.Windows;
using System.Windows.Controls;

namespace MCPanel;

public partial class CertificateManagerDialog : PanelModalWindow
{
    private readonly string? _requiredDomain;
    private bool _dark;

    internal CertificateManagerDialog(string? requiredDomain = null)
    {
        _requiredDomain = requiredDomain;
        InitializeComponent();
        SelectButton.Visibility = requiredDomain is null ? Visibility.Collapsed : Visibility.Visible;
        Loaded += async (_, _) => await RefreshAsync();
    }

    internal WebsiteCertificateInfo? SelectedCertificate { get; private set; }

    public void ApplyTheme(bool dark) { _dark = dark; PanelThemeService.Apply(dark, Resources); }

    private async Task RefreshAsync()
    {
        try
        {
            var rows = await Task.Run(() =>
            {
                var infos = WebsiteCertificateStore.List();
                try
                {
                    var plans = WebsiteAcmeProfileStore.List().Where(p => !p.Staging).ToArray();
                    var binding = NginxRuntimeManager.LoadOptions()?.GlobalWebsiteBinding?.Settings;
                    var running = ManagedWindowsServiceController.IsRunning(WebsiteCertificateWindowsServiceManager.ServiceName);
                    return infos.Select(info => new CertificateRow(info, RenewalStatus(info, plans, binding, running))).ToArray();
                }
                catch (Exception error)
                {
                    SuppressedErrorLog.Record("读取证书续期状态", error, "ACME");
                    return infos.Select(info => new CertificateRow(info, "续期状态读取失败，请检查 ACME 配置")).ToArray();
                }
            });
            CertificateList.ItemsSource = rows;
            SummaryText.Text = $"已导入 {rows.Length} 张证书";
            if (_requiredDomain is not null)
                SummaryText.Text += $" · 绑定域名：{_requiredDomain}";
            CertificateList.SelectedIndex = rows.Length == 0 ? -1 : 0;
        }
        catch (Exception e) { StatusText.Text = e.Message; }
    }

    private async void Acme_Click(object sender, RoutedEventArgs e)
    {
        var imported = (CertificateList.SelectedItem as CertificateRow)?.Info;
        var selected = imported?.Domains.FirstOrDefault(d => !d.StartsWith("*."));
        var dialog = new AcmeProfileDialog(_requiredDomain ?? selected, imported) { Owner = this };
        dialog.ApplyTheme(_dark);
        dialog.ShowDialog();
        await RefreshAsync();
        StatusText.Text = "续期状态已刷新。仅已绑定的全局 HTTPS 域名支持自动部署。";
    }

    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        var cert = Browse("请选择完整 PEM 证书链", "证书文件 (*.pem;*.crt;*.cer)|*.pem;*.crt;*.cer|所有文件 (*.*)|*.*");
        if (cert is null) return;
        var key = Browse("请选择匹配的未加密 PEM 私钥", "私钥文件 (*.key;*.pem)|*.key;*.pem|所有文件 (*.*)|*.*");
        if (key is null) return;
        IsEnabled = false;
        StatusText.Text = "正在验证并导入证书…";
        try
        {
            var info = await Task.Run(() => WebsiteCertificateStore.Import(cert, key, _requiredDomain));
            await RefreshAsync();
            StatusText.Text = $"导入成功，到期时间：{info.NotAfterUtc.ToLocalTime():yyyy-MM-dd HH:mm}。可通过“申请 / 自动续期”接管该域名。";
            CertificateList.SelectedItem = CertificateList.Items.Cast<CertificateRow>()
                .FirstOrDefault(row => row.Info.CertificatePath == info.CertificatePath);
        }
        catch (Exception error) { StatusText.Text = error.Message; }
        finally { IsEnabled = true; }
    }

    private string? Browse(string title, string filter)
    {
        var picker = new OpenFileDialog { Title = title, Filter = filter, CheckFileExists = true, Multiselect = false };
        return picker.ShowDialog(this) == true ? picker.FileName : null;
    }

    private void SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SelectButton is null) return;
        SelectButton.IsEnabled = _requiredDomain is not null && CertificateList.SelectedItem is CertificateRow row &&
            row.Info.IsValidAt(DateTime.UtcNow) && row.Info.Covers(_requiredDomain);
    }

    private void Select_Click(object sender, RoutedEventArgs e)
    {
        if (_requiredDomain is null || CertificateList.SelectedItem is not CertificateRow row ||
            !row.Info.IsValidAt(DateTime.UtcNow) || !row.Info.Covers(_requiredDomain)) return;
        SelectedCertificate = row.Info;
        DialogResult = true;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    internal static string RenewalStatus(WebsiteCertificateInfo info, IEnumerable<WebsiteAcmeProfile> plans,
        GlobalWebsiteAccessSettings? binding, bool running)
    {
        var states = new List<string>();
        foreach (var plan in plans)
        {
            var bound = binding?.Domain == plan.Domain && string.Equals(binding.CertificatePath, info.CertificatePath, StringComparison.OrdinalIgnoreCase);
            if (!bound && !string.Equals(plan.CertificatePath, info.CertificatePath, StringComparison.OrdinalIgnoreCase)) continue;
            var state = !plan.AutoRenew ? "自动续期已关闭" : !running ? "续期服务未运行" :
                bound ? "自动续期并部署至全局入口" : "自动续期 · 未绑定此证书";
            states.Add($"{plan.Domain} · {state} · {plan.LastStatus}");
        }
        return states.Count == 0 ? "未接管自动续期" : string.Join(Environment.NewLine, states);
    }

    private sealed class CertificateRow
    {
        public CertificateRow(WebsiteCertificateInfo info, string renewal) { Info = info; Renewal = renewal; }
        public string Renewal { get; }
        internal WebsiteCertificateInfo Info { get; }
        public string Domains => string.Join(", ", Info.Domains);
        public string Expiry => $"到期：{Info.NotAfterUtc.ToLocalTime():yyyy-MM-dd HH:mm} · " +
            (Info.IsValidAt(DateTime.UtcNow) ? "有效" : "已过期或未生效");
        public string Issuer => Info.Issuer;
    }
}
