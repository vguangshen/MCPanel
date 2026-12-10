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
            var infos = await Task.Run(WebsiteCertificateStore.List);
            var rows = infos.Select(info => new CertificateRow(info)).ToArray();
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
        var selected = (CertificateList.SelectedItem as CertificateRow)?.Info.Domains.FirstOrDefault(d => !d.StartsWith("*."));
        var dialog = new AcmeProfileDialog(_requiredDomain ?? selected) { Owner = this };
        dialog.ApplyTheme(_dark);
        dialog.ShowDialog();
        await RefreshAsync();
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
            StatusText.Text = $"导入成功，到期时间：{info.NotAfterUtc.ToLocalTime():yyyy-MM-dd HH:mm}。导入的外部证书尚未配置自动续期。";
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

    private sealed class CertificateRow
    {
        public CertificateRow(WebsiteCertificateInfo info) { Info = info; }
        internal WebsiteCertificateInfo Info { get; }
        public string Domains => string.Join(", ", Info.Domains);
        public string Expiry => $"到期：{Info.NotAfterUtc.ToLocalTime():yyyy-MM-dd HH:mm} · " +
            (Info.IsValidAt(DateTime.UtcNow) ? "有效" : "已过期或未生效");
        public string Issuer => Info.Issuer;
    }
}
