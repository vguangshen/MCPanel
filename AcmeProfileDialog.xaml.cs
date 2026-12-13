using System.Windows;

namespace MCPanel;

public partial class AcmeProfileDialog : PanelModalWindow
{
    private string? _loadedDomain;

    private readonly WebsiteCertificateInfo? _imported;

    internal AcmeProfileDialog(string? initialDomain, WebsiteCertificateInfo? imported = null)
    {
        _imported = imported;
        InitializeComponent();
        DomainBox.Text = initialDomain ?? "";
        LoadExisting();
    }

    public void ApplyTheme(bool dark) => PanelThemeService.Apply(dark, Resources);
    private void DomainChanged(object sender, RoutedEventArgs e) => LoadExisting();

    private void LoadExisting()
    {
        if (string.IsNullOrWhiteSpace(DomainBox.Text)) return;
        try
        {
            var domain = GlobalWebsiteRoutePlanner.NormalizeDomain(DomainBox.Text);
            if (domain == _loadedDomain) return;
            var profile = WebsiteAcmeProfileStore.Load(domain);
            _loadedDomain = domain;
            ZoneBox.Text = profile?.Zone ?? "";
            EmailBox.Text = profile?.Email ?? "";
            AutomaticBox.IsChecked = profile?.AutoRenew ?? false;
            TokenBox.Clear();
            TermsBox.IsChecked = false;
            StatusText.Text = profile?.LastStatus ?? (_imported?.Covers(domain) == true
                ? "勾选自动续期并保存可接管现有证书。优先使用该域名已绑定的证书，仅全局 HTTPS 入口自动部署。"
                : "尚未配置该域名的 ACME 账户。");
        }
        catch (Exception error) { StatusText.Text = error.Message; }
    }

    private async void Save_Click(object sender, RoutedEventArgs e) => await SaveAsync(false);
    private async void Issue_Click(object sender, RoutedEventArgs e) => await SaveAsync(true);

    private async Task SaveAsync(bool issue)
    {
        var domain = DomainBox.Text;
        var zone = ZoneBox.Text;
        var email = EmailBox.Text;
        var secret = TokenBox.Password;
        var automatic = AutomaticBox.IsChecked == true;
        var terms = TermsBox.IsChecked == true;
        IsEnabled = false;
        StatusText.Text = issue ? "正在检查账户、DNS 验证和证书有效期…" : "正在保存续期配置…";
        try
        {
            StatusText.Text = await Task.Run(() => WebsiteCertificateRenewal.ConfigureAsync(domain, zone, email, secret,
                automatic, staging: false, acceptTerms: terms, issueNow: issue, imported: _imported));
            TokenBox.Clear();
        }
        catch (Exception error) { StatusText.Text = error.Message; }
        finally { IsEnabled = true; }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
