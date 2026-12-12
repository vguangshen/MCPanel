using System.Configuration;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.ServiceProcess;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MCPanel;

/// <summary>The self-hosted RustDesk server this machine's client registers with.</summary>
internal sealed record RustDeskServerSettings(string IdServer, string RelayServer, string ApiServer, string Key)
{
    public static RustDeskServerSettings Empty { get; } = new(string.Empty, string.Empty, string.Empty, string.Empty);
    public bool UsesPublicServer => string.IsNullOrWhiteSpace(IdServer);
}

/// <summary>Panel-side state persisted in StoreData\RustDesk\settings.json.</summary>
internal sealed class RustDeskSettingsFile
{
    public string IdServer { get; set; } = string.Empty;
    public string RelayServer { get; set; } = string.Empty;
    public string ApiServer { get; set; } = string.Empty;
    public string Key { get; set; } = string.Empty;
    /// <summary>DPAPI-protected permanent password that MCPanel last set.</summary>
    public string ProtectedPassword { get; set; } = string.Empty;
    public bool PublicFallback { get; set; }
    public string LastKnownId { get; set; } = string.Empty;
    public DateTime? LastAppliedAtUtc { get; set; }
    /// <summary>DPAPI-protected key of the remote link, kept so its QR code can be shown again.</summary>
    public string ProtectedLinkKey { get; set; } = string.Empty;
    public DateTime? LinkExpiresAtUtc { get; set; }
    /// <summary>Validity the operator last chose for the link; 0 means the default (7 days).</summary>
    public int LinkValidityHours { get; set; }
}

/// <summary>
/// The remote link: opening the URL (or scanning its QR code) connects without
/// any input until <see cref="ExpiresAtUtc"/>. An expired link keeps its URL,
/// so renewing it brings the same QR code back to life.
/// </summary>
internal sealed record RustDeskRemoteLink(string Url, DateTime ExpiresAtUtc, int ValidityHours)
{
    public bool IsExpired(DateTime nowUtc) => ExpiresAtUtc <= nowUtc;
}

internal sealed record RustDeskSnapshot(
    bool Installed,
    bool ServiceExists,
    bool ServiceRunning,
    string Version,
    string Id,
    string ExecutablePath,
    RustDeskServerSettings Server,
    bool ServerFromDeploymentDefaults,
    bool HasPassword,
    DateTime? LastAppliedAtUtc,
    DateTime CheckedAt)
{
    /// <summary>Registered with the ID server, from <c>--mcpanel-status</c>; null when unknown.</summary>
    public bool? Online { get; init; }
    public bool PublicFallback { get; init; }
    /// <summary>Remote sessions currently controlling this machine; null when unknown.</summary>
    public int? SessionCount { get; init; }
    /// <summary>The official RustDesk client is still installed next to MCPanelRD.</summary>
    public bool LegacyClientInstalled { get; init; }
}

/// <summary>Live state reported by <c>MCPanelRD.exe --mcpanel-status</c>.</summary>
internal sealed record RustDeskStatus(bool ServerRunning, string Id, bool? Online, int? SessionCount);

internal sealed record RustDeskRelease(string Version, string DownloadUrl, string? Sha256, string? Sha256Url = null)
{
    public string FileName
    {
        get
        {
            var name = Uri.TryCreate(DownloadUrl, UriKind.Absolute, out var uri) ? Path.GetFileName(uri.AbsolutePath) : string.Empty;
            return name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
                ? name
                : "MCPanelRD-custom-x86_64.zip";
        }
    }
}

/// <summary>
/// Installs and manages MCPanelRD, MCPanel's controlled-side build of
/// RustDesk (https://github.com/vguangshen/rustdesk, AGPL-3.0), so the
/// operator can reach every deployed school or company server through their
/// own RustDesk ID/relay server. MCPanelRD has its own service, install
/// folder, config and IPC pipes, so it never touches an official RustDesk
/// client on the same machine. MCPanel runs as invoker, so every change goes
/// through one elevated PowerShell script per operation (one UAC prompt).
/// </summary>
internal sealed class RustDeskService : IDisposable
{
    internal const string ClientName = "MCPanelRD";
    internal const string ServiceName = ClientName;
    internal const string ExecutableName = ClientName + ".exe";
    internal const string LatestReleaseApi = "https://api.github.com/repos/vguangshen/rustdesk/releases/latest";
    internal const string ReleaseDownloadPrefix = "https://github.com/vguangshen/rustdesk/releases/download/";
    internal const string PackageUrlSettingKey = "RustDesk.PackageUrl";
    internal const string IdServerSettingKey = "RustDesk.IdServer";
    internal const string RelayServerSettingKey = "RustDesk.RelayServer";
    internal const string ApiServerSettingKey = "RustDesk.ApiServer";
    internal const string KeySettingKey = "RustDesk.Key";
    /// <summary>Address of the web remote page, e.g. https://remote.example.com.</summary>
    internal const string WebUrlSettingKey = "RustDesk.WebUrl";
    /// <summary>MCPanelRD option holding <c>key:expiry-unix-seconds</c> of the remote link.</summary>
    internal const string LinkOption = "mcpanel-link";
    /// <summary>Validity choices on the 远程协助 page, in hours: 1 hour, 1 day, 7 days, 30 days.</summary>
    internal static readonly IReadOnlyList<int> LinkValidityChoices = new[] { 1, 24, 168, 720 };
    internal const int DefaultLinkValidityHours = 168;

    internal static int NormalizeLinkValidity(int hours) =>
        LinkValidityChoices.Contains(hours) ? hours : DefaultLinkValidityHours;

    private static readonly Regex HostPattern = new(@"^[A-Za-z0-9.\-\[\]:]{1,253}$", RegexOptions.CultureInvariant);
    private static readonly Regex ApiPattern = new(@"^https?://[A-Za-z0-9.\-\[\]:/_]{1,300}$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex KeyPattern = new(@"^[A-Za-z0-9+/=_\-]{1,128}$", RegexOptions.CultureInvariant);
    private static readonly Regex PasswordPattern = new(@"^[A-Za-z0-9_\-.@#]{6,32}$", RegexOptions.CultureInvariant);
    private static readonly Regex IdPattern = new(@"^[A-Za-z0-9_\-]{6,32}$", RegexOptions.CultureInvariant);
    private static readonly Regex AssetPattern = new(@"^MCPanelRD-(?<version>[0-9]+\.[0-9]+\.[0-9]+)-(?<revision>[0-9a-f]{7,40})-x86_64\.zip$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Sha256Pattern = new("^[0-9a-fA-F]{64}$", RegexOptions.CultureInvariant);
    private static readonly HttpClient DefaultClient = CreateClient();
    private static readonly TimeSpan StatusCacheLifetime = TimeSpan.FromSeconds(10);

    private readonly string _root;
    private readonly HttpClient _client;
    private readonly SemaphoreSlim _operationLock = new(1, 1);
    private DateTime _idReadAtUtc = DateTime.MinValue;
    private string _cachedId = string.Empty;
    private RustDeskStatus? _cachedStatus;

    public RustDeskService()
        : this(Path.Combine(ComponentPaths.StoreDataRoot, "RustDesk"), DefaultClient)
    {
    }

    internal RustDeskService(string root, HttpClient client)
    {
        _root = Path.GetFullPath(root);
        _client = client;
    }

    public string SettingsPath => Path.Combine(_root, "settings.json");
    public string LogPath => Path.Combine(_root, "logs", "rustdesk-operations.log");
    private string WorkPath => Path.Combine(_root, "work");
    private string DownloadPath => Path.Combine(ComponentPaths.DownloadsRoot, "RustDesk");

    internal static string? FindExecutable() => FindInProgramFiles(ClientName, ExecutableName);

    private static string? FindInProgramFiles(string folder, string executable)
    {
        foreach (var root in new[]
                 {
                     Environment.GetEnvironmentVariable("ProgramW6432"),
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)
                 })
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            var path = Path.Combine(root, folder, executable);
            if (File.Exists(path)) return path;
        }

        return null;
    }

    public async Task<RustDeskSnapshot> RefreshAsync(bool forceIdRead = false, CancellationToken cancellationToken = default)
    {
        var settings = LoadSettings(out var fromDefaults);
        var executable = FindExecutable();
        var (serviceExists, serviceRunning) = ReadServiceState();
        var version = string.Empty;
        if (executable is not null)
        {
            try
            {
                version = FileVersionInfo.GetVersionInfo(executable).ProductVersion ?? string.Empty;
            }
            catch
            {
                // Version is informational only.
            }
        }

        var id = settings.LastKnownId;
        if (executable is null || !serviceRunning)
        {
            _cachedStatus = null;
            _idReadAtUtc = DateTime.MinValue;
        }
        else if (forceIdRead || DateTime.UtcNow - _idReadAtUtc > StatusCacheLifetime)
        {
            _cachedStatus = await ReadStatusAsync(executable, cancellationToken);
            _idReadAtUtc = DateTime.UtcNow;
            var read = _cachedStatus?.Id ?? string.Empty;
            if (IdPattern.IsMatch(read))
            {
                _cachedId = read;
                if (!string.Equals(read, settings.LastKnownId, StringComparison.Ordinal))
                {
                    settings.LastKnownId = read;
                    TrySaveSettings(settings);
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(_cachedId)) id = _cachedId;
        var live = _cachedStatus is { ServerRunning: true } ? _cachedStatus : null;
        return new RustDeskSnapshot(
            executable is not null,
            serviceExists,
            serviceRunning,
            version,
            id,
            executable ?? string.Empty,
            ToServer(settings),
            fromDefaults,
            !string.IsNullOrWhiteSpace(settings.ProtectedPassword),
            settings.LastAppliedAtUtc,
            DateTime.Now)
        {
            Online = live?.Online,
            PublicFallback = settings.PublicFallback,
            SessionCount = live?.SessionCount,
            LegacyClientInstalled = FindInProgramFiles("RustDesk", "rustdesk.exe") is not null
        };
    }

    public string ReadPassword()
    {
        var settings = LoadSettings(out _);
        return LocalSecretProtector.Unprotect(settings.ProtectedPassword);
    }

    /// <summary>Downloads the client, installs it as a Windows service, registers it with the configured server and sets a permanent password.</summary>
    public async Task InstallAsync(RustDeskServerSettings server, Action<int, string>? progress, CancellationToken cancellationToken)
    {
        bool invalid = !IsValidForInstallation(server);
        if (!Environment.Is64BitOperatingSystem)
        {
            throw new NotSupportedException("MCPanelRD 只提供 64 位 Windows 版本，当前系统是 32 位。");
        }

        await _operationLock.WaitAsync(cancellationToken);
        try
        {
            progress?.Invoke(3, "正在确认 MCPanelRD 最新版本…");
            var release = await ResolveReleaseAsync(cancellationToken);
            var package = await DownloadAsync(release, progress, cancellationToken);
            var password = ExistingOrNewPassword();
            progress?.Invoke(85, invalid || server.UsesPublicServer
                ? "正在安装 MCPanelRD，将使用 RustDesk 公共服务器…"
                : "正在安装 MCPanelRD 并检查自建服务器注册状态，检测约需 3–24 秒…");
            // The remote link comes with the install, in the same elevated script (one UAC
            // prompt): a reinstall keeps the current link, a first install starts a 7-day one.
            var link = WebUrl().Length > 0 ? PlanInstallLink(LoadSettings(out _), DateTime.UtcNow) : null;
            var body = new StringBuilder()
                .Append(BuildInstallCommands(package, release.Sha256))
                .Append(BuildApplyCommands(invalid ? RustDeskServerSettings.Empty : server, password))
                .Append(!invalid && !server.UsesPublicServer ? BuildRegistrationCheck() : string.Empty)
                .Append(link is { } plan ? BuildLinkCommand(plan.Key, plan.ExpiresAtUtc, required: false) : string.Empty)
                .ToString();
            var outcome = await RunElevatedAsync("install", body, readId: true, cancellationToken);
            SaveAfterApply(server, password, invalid || outcome.fallback);
            if (link is { } applied && outcome.link) SaveLink(applied.Key, applied.ExpiresAtUtc, applied.ValidityHours);
            progress?.Invoke(100, "MCPanelRD 已安装并注册为自动启动的 Windows 服务。");
            PanelLog.Write(LogPath, $"Installed MCPanelRD {release.Version}." +
                (invalid ? " Invalid local profile, using public server." : outcome.fallback ? " Registration offline, using public server." : ""));
        }
        finally
        {
            _operationLock.Release();
        }
    }

    /// <summary>Writes the server settings (and keeps the current password) into the installed client.</summary>
    public Task ApplyServerAsync(RustDeskServerSettings server, CancellationToken cancellationToken)
    {
        ValidateServer(server);
        return RunLockedAsync(async () =>
        {
            RequireInstalled();
            await RunElevatedAsync("apply", RequireServiceCommands() + BuildApplyCommands(server, password: null), readId: true, cancellationToken);
            SaveAfterApply(server, password: null);
        }, cancellationToken);
    }

    public Task<string> SetPasswordAsync(string? password, CancellationToken cancellationToken)
    {
        var value = string.IsNullOrWhiteSpace(password) ? GeneratePassword() : password!.Trim();
        ValidatePassword(value);
        return RunLockedAsync(async () =>
        {
            RequireInstalled();
            await RunElevatedAsync("password", RequireServiceCommands() + BuildPasswordCommand(value), readId: true, cancellationToken);
            var settings = LoadSettings(out _);
            settings.ProtectedPassword = LocalSecretProtector.Protect(value);
            SaveSettings(settings);
            PanelLog.Write(LogPath, "Permanent password changed.");
            return value;
        }, cancellationToken);
    }

    /// <summary>
    /// Creates the remote link (one per device): a random key that MCPanelRD
    /// accepts as a password until it expires. The URL carries it in the
    /// fragment, which the browser never sends to the web server, so whoever
    /// opens the link or scans its QR code connects without typing anything.
    /// A new link replaces the old one and ends its sessions.
    /// </summary>
    /// <param name="validityHours">One of <see cref="LinkValidityChoices"/>; the link stays valid that long from now.</param>
    /// <param name="newKey">
    /// False keeps the current link (same URL and QR code) and only moves its
    /// expiry, which is how the validity is switched or an expired link renewed.
    /// True replaces it: the old link stops working and its sessions end.
    /// </param>
    public Task<RustDeskRemoteLink> SetLinkAsync(int validityHours, bool newKey, CancellationToken cancellationToken)
    {
        var webUrl = WebUrl();
        if (webUrl.Length == 0)
            throw new InvalidOperationException($"尚未配置网页远程地址，请在 MCPanel.exe.config 中设置 {WebUrlSettingKey}。");
        if (!LinkValidityChoices.Contains(validityHours))
            throw new ArgumentOutOfRangeException(nameof(validityHours), "不支持的链接有效期。");
        return RunLockedAsync(async () =>
        {
            RequireInstalled();
            var key = newKey ? GenerateLinkKey() : StoredLinkKey(LoadSettings(out _)) ?? GenerateLinkKey();
            var expiresAtUtc = DateTime.UtcNow.AddHours(validityHours);
            var outcome = await RunElevatedAsync("link", RequireServiceCommands() + BuildLinkCommand(key, expiresAtUtc), readId: true, cancellationToken);
            var id = outcome.id is { } read && IdPattern.IsMatch(read) ? read : LoadSettings(out _).LastKnownId;
            if (!IdPattern.IsMatch(id)) throw new InvalidOperationException("没有读到本机设备 ID，请稍后刷新再试。");
            SaveLink(key, expiresAtUtc, validityHours, id);
            PanelLog.Write(LogPath, $"Remote link {(newKey ? "replaced" : "set")}, valid {validityHours} h, expires {expiresAtUtc:u}.");
            return new RustDeskRemoteLink(BuildLinkUrl(webUrl, id, key), expiresAtUtc, validityHours);
        }, cancellationToken);
    }

    /// <summary>Turns the remote link off: MCPanelRD refuses its key and closes its sessions within a second.</summary>
    public Task EndLinkAsync(CancellationToken cancellationToken) => RunLockedAsync(async () =>
    {
        RequireInstalled();
        await RunElevatedAsync("link-end", RequireServiceCommands() + BuildLinkCommand(string.Empty, null), readId: false, cancellationToken);
        var settings = LoadSettings(out _);
        // A link that was turned off because it leaked must never come back: the
        // next one gets a new key.
        settings.ProtectedLinkKey = string.Empty;
        settings.LinkExpiresAtUtc = null;
        SaveSettings(settings);
        PanelLog.Write(LogPath, "Remote link turned off.");
    }, cancellationToken);

    /// <summary>The link of this machine, expired or not; null when there is none (or no web remote address).</summary>
    public RustDeskRemoteLink? ReadLink()
    {
        var settings = LoadSettings(out _);
        if (settings.LinkExpiresAtUtc is not { } expires || !IdPattern.IsMatch(settings.LastKnownId)) return null;
        var webUrl = WebUrl();
        var key = StoredLinkKey(settings);
        if (webUrl.Length == 0 || key is null) return null;
        return new RustDeskRemoteLink(BuildLinkUrl(webUrl, settings.LastKnownId, key), expires, NormalizeLinkValidity(settings.LinkValidityHours));
    }

    /// <summary>The validity to preselect when there is no link yet.</summary>
    public int PreferredLinkValidity() => NormalizeLinkValidity(LoadSettings(out _).LinkValidityHours);

    internal sealed record LinkPlan(string Key, DateTime ExpiresAtUtc, int ValidityHours);

    /// <summary>
    /// What the install script writes: the current link, kept as it is while it is
    /// still valid (a reinstall must not change a QR code already handed out), or
    /// renewed with its validity; otherwise a new link valid for 7 days.
    /// </summary>
    internal static LinkPlan PlanInstallLink(RustDeskSettingsFile settings, DateTime nowUtc)
    {
        var hours = NormalizeLinkValidity(settings.LinkValidityHours);
        var key = StoredLinkKey(settings);
        if (key is null) return new LinkPlan(GenerateLinkKey(), nowUtc.AddHours(DefaultLinkValidityHours), DefaultLinkValidityHours);
        return settings.LinkExpiresAtUtc is { } expires && expires > nowUtc
            ? new LinkPlan(key, expires, hours)
            : new LinkPlan(key, nowUtc.AddHours(hours), hours);
    }

    private static string? StoredLinkKey(RustDeskSettingsFile settings)
    {
        if (string.IsNullOrEmpty(settings.ProtectedLinkKey)) return null;
        try
        {
            var key = LocalSecretProtector.Unprotect(settings.ProtectedLinkKey);
            return key.Length >= 16 ? key : null;
        }
        catch (LocalSecretUnavailableException)
        {
            return null;
        }
    }

    private void SaveLink(string key, DateTime expiresAtUtc, int validityHours, string? id = null)
    {
        var settings = LoadSettings(out _);
        settings.ProtectedLinkKey = LocalSecretProtector.Protect(key);
        settings.LinkExpiresAtUtc = expiresAtUtc;
        settings.LinkValidityHours = validityHours;
        if (id is not null) settings.LastKnownId = id;
        SaveSettings(settings);
    }

    internal static string WebUrl()
    {
        var value = AppSetting(WebUrlSettingKey).Trim().TrimEnd('/');
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
               (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) &&
               string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment)
            ? value
            : string.Empty;
    }

    internal static string BuildLinkUrl(string webUrl, string id, string key) =>
        $"{webUrl.TrimEnd('/')}/?id={Uri.EscapeDataString(id)}#k={key}";

    /// <summary>192 random bits, URL-safe base64 without padding (32 characters).</summary>
    internal static string GenerateLinkKey()
    {
        var bytes = new byte[24];
        using (var random = RandomNumberGenerator.Create())
        {
            random.GetBytes(bytes);
        }

        return Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }

    /// <summary>
    /// Writes (or, with an empty key, clears) MCPanelRD's <c>mcpanel-link</c> option.
    /// Not <paramref name="required"/> (the install step): an MCPanelRD without link
    /// support is skipped instead of failing the install, and <c>$result.link</c>
    /// tells whether the link was written.
    /// </summary>
    internal static string BuildLinkCommand(string key, DateTime? expiresAtUtc, bool required = true)
    {
        var value = key.Length == 0 || expiresAtUtc is null
            ? string.Empty
            : key + ":" + new DateTimeOffset(DateTime.SpecifyKind(expiresAtUtc.Value, DateTimeKind.Utc)).ToUnixTimeSeconds();
        var set = $"Set-RustDeskOption '{LinkOption}' '{PathUtil.EscapePowerShellLiteral(value)}'" + Environment.NewLine;
        if (value.Length == 0)
            return WaitReadyCommand + set + "Write-Log 'Remote link cleared'" + Environment.NewLine;
        if (required)
            return WaitReadyCommand +
                   "$status = Get-RustDeskStatus" + Environment.NewLine +
                   "if (-not $status -or $status.remote_link -ne $true) { throw '当前 MCPanelRD 版本不支持链接远程，请先点击“重新安装”更新到最新版本。' }" + Environment.NewLine +
                   set + "$result.link = $true" + Environment.NewLine + "Write-Log 'Remote link set'" + Environment.NewLine;
        return "$status = Wait-RustDeskReady 90" + Environment.NewLine +
               "if ($status -and $status.remote_link -eq $true) {" + Environment.NewLine +
               "    " + set +
               "    $result.link = $true" + Environment.NewLine +
               "    Write-Log 'Remote link set'" + Environment.NewLine +
               "} else { Write-Log 'Remote link skipped: this MCPanelRD has no link support' }" + Environment.NewLine;
    }

    public Task StartServiceAsync(CancellationToken cancellationToken) => RunLockedAsync(async () =>
    {
        RequireInstalled();
        await RunElevatedAsync("start", RequireServiceCommands(), readId: true, cancellationToken);
    }, cancellationToken);

    public Task StopServiceAsync(CancellationToken cancellationToken) => RunLockedAsync(async () =>
    {
        RequireInstalled();
        await RunElevatedAsync("stop",
            $"Stop-Service -Name '{ServiceName}' -Force -ErrorAction Stop{Environment.NewLine}Write-Log 'Service stopped'{Environment.NewLine}",
            readId: false, cancellationToken);
    }, cancellationToken);

    public Task UninstallAsync(CancellationToken cancellationToken) => RunLockedAsync(async () =>
    {
        RequireInstalled();
        var body = new StringBuilder()
            .AppendLine("Write-Log 'Uninstalling MCPanelRD'")
            .AppendLine("Invoke-RustDesk @('--uninstall') | Out-Null")
            .AppendLine("$deadline = (Get-Date).AddSeconds(120)")
            .AppendLine("while ((Find-RustDesk) -and (Get-Date) -lt $deadline) { Start-Sleep -Seconds 2 }")
            .AppendLine("if (Find-RustDesk) { throw 'MCPanelRD 卸载程序已运行，但 MCPanelRD.exe 仍然存在，请稍后刷新或在 Windows 设置中卸载。' }")
            .ToString();
        await RunElevatedAsync("uninstall", body, readId: false, cancellationToken);
        var settings = LoadSettings(out _);
        settings.ProtectedPassword = string.Empty;
        settings.LastKnownId = string.Empty;
        settings.PublicFallback = false;
        settings.LastAppliedAtUtc = null;
        settings.ProtectedLinkKey = string.Empty;
        settings.LinkExpiresAtUtc = null;
        SaveSettings(settings);
        _cachedId = string.Empty;
        _cachedStatus = null;
        PanelLog.Write(LogPath, "Uninstalled MCPanelRD.");
    }, cancellationToken);

    public void OpenClient()
    {
        var executable = FindExecutable() ?? throw new InvalidOperationException("MCPanelRD 尚未安装。");
        ShellOpen.File(executable);
    }

    public void OpenLogDirectory() => ShellOpen.Folder(Path.GetDirectoryName(LogPath), create: true);

    internal async Task<RustDeskRelease> ResolveReleaseAsync(CancellationToken cancellationToken)
    {
        var custom = (ConfigurationManager.AppSettings[PackageUrlSettingKey] ?? string.Empty).Trim();
        if (custom.Length > 0)
        {
            if (!Uri.TryCreate(custom, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                throw new InvalidOperationException($"MCPanel.exe.config 中的 {PackageUrlSettingKey} 必须是完整的 http/https MCPanelRD zip 包地址。");
            }

            var match = AssetPattern.Match(Path.GetFileName(uri.AbsolutePath));
            return new RustDeskRelease(match.Success ? match.Groups["version"].Value : "custom", uri.AbsoluteUri, null);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApi);
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        string json;
        try
        {
            using var response = await _client.SendAsync(request, timeout.Token);
            response.EnsureSuccessStatusCode();
            json = await response.Content.ReadAsStringAsync();
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
                                   (ex is HttpRequestException || ex is TaskCanceledException))
        {
            throw new InvalidOperationException(
                "无法从 GitHub 获取 MCPanelRD 最新版本。内网环境请在 MCPanel.exe.config 中把 " +
                PackageUrlSettingKey + " 设为内部 zip 包地址后重试。", ex);
        }

        var release = ParseRelease(json);
        if (release.Sha256 is null)
        {
            string text;
            try
            {
                using var response = await _client.GetAsync(release.Sha256Url, timeout.Token);
                response.EnsureSuccessStatusCode();
                text = await response.Content.ReadAsStringAsync();
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
                                       (ex is HttpRequestException || ex is TaskCanceledException))
            {
                throw new InvalidOperationException("无法下载 MCPanelRD 的 SHA-256 校验文件，已取消安装。", ex);
            }

            release = release with
            {
                Sha256 = ParseSha256File(text) ?? throw new InvalidDataException("MCPanelRD 的 SHA-256 校验文件格式无效，已取消安装。")
            };
        }

        return release;
    }

    /// <summary>
    /// Picks the MCPanelRD zip from a GitHub release of the fork. The zip is
    /// unsigned, so a SHA-256 is mandatory: GitHub's asset digest when
    /// present, otherwise the <c>.sha256</c> file published next to it.
    /// </summary>
    internal static RustDeskRelease ParseRelease(string json)
    {
        using var document = JsonDocument.Parse(json);
        var release = document.RootElement;
        if (release.TryGetProperty("prerelease", out var pre) && pre.ValueKind == JsonValueKind.True)
        {
            throw new InvalidDataException("MCPanelRD 最新发布不是稳定版本。");
        }

        var assets = release.GetProperty("assets").EnumerateArray().ToList();
        foreach (var asset in assets)
        {
            var name = asset.GetProperty("name").GetString() ?? string.Empty;
            var match = AssetPattern.Match(name);
            if (!match.Success) continue;
            var url = ReleaseAssetUrl(asset);

            var digest = asset.TryGetProperty("digest", out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() : null;
            var sha256 = digest is not null && Regex.IsMatch(digest, "^sha256:[0-9a-fA-F]{64}$") ? digest.Substring(7).ToLowerInvariant() : null;
            string? sha256Url = null;
            if (sha256 is null)
            {
                var hashAsset = assets.FirstOrDefault(candidate =>
                    string.Equals(candidate.GetProperty("name").GetString(), name + ".sha256", StringComparison.OrdinalIgnoreCase));
                if (hashAsset.ValueKind != JsonValueKind.Object)
                {
                    throw new InvalidDataException("MCPanelRD 发布中缺少 SHA-256 校验信息，已取消。");
                }

                sha256Url = ReleaseAssetUrl(hashAsset);
            }

            return new RustDeskRelease(match.Groups["version"].Value, url, sha256, sha256Url);
        }

        throw new InvalidDataException("MCPanelRD 最新发布中没有 Windows x86_64 程序包。");
    }

    private static string ReleaseAssetUrl(JsonElement asset)
    {
        var url = asset.GetProperty("browser_download_url").GetString() ?? string.Empty;
        if (!url.StartsWith(ReleaseDownloadPrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("MCPanelRD 程序包地址不是 MCGoPanel 的 GitHub 发布地址，已取消。");
        }

        return url;
    }

    /// <summary>Reads the hash from a <c>sha256sum</c>-style line (<c>&lt;hash&gt; *&lt;file&gt;</c>).</summary>
    internal static string? ParseSha256File(string? text)
    {
        var first = (text ?? string.Empty).Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return first is not null && Sha256Pattern.IsMatch(first) ? first.ToLowerInvariant() : null;
    }

    private async Task<string> DownloadAsync(RustDeskRelease release, Action<int, string>? progress, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(DownloadPath);
        var target = Path.Combine(DownloadPath, release.FileName);
        if (release.Sha256 is not null && File.Exists(target) &&
            string.Equals(ComputeSha256(target), release.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            progress?.Invoke(80, $"已使用缓存的 MCPanelRD {release.Version} 程序包。");
            return target;
        }

        var partial = target + ".partial";
        PathUtil.TryDeleteFile(partial);
        progress?.Invoke(5, $"正在下载 MCPanelRD {release.Version}…");
        using (var response = await _client.GetAsync(release.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken))
        {
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength;
            using var source = await response.Content.ReadAsStreamAsync();
            using var destination = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            var buffer = new byte[81920];
            long received = 0;
            var lastPercent = -1;
            int read;
            while ((read = await source.ReadAsync(buffer, 0, buffer.Length, cancellationToken)) > 0)
            {
                await destination.WriteAsync(buffer, 0, read, cancellationToken);
                received += read;
                if (total is > 0)
                {
                    var percent = (int)(5 + received * 75 / total.Value);
                    if (percent != lastPercent)
                    {
                        lastPercent = percent;
                        progress?.Invoke(percent, $"正在下载 MCPanelRD {release.Version}… {received / 1048576d:0.0} / {total.Value / 1048576d:0.0} MB");
                    }
                }
            }
        }

        using (var stream = File.OpenRead(partial))
        {
            if (stream.Length < 1024 || stream.ReadByte() != 'P' || stream.ReadByte() != 'K')
            {
                PathUtil.TryDeleteFile(partial);
                throw new InvalidDataException("下载的 MCPanelRD 程序包不是有效的 zip 文件，请检查下载地址。");
            }
        }

        if (release.Sha256 is not null &&
            !string.Equals(ComputeSha256(partial), release.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            PathUtil.TryDeleteFile(partial);
            throw new InvalidDataException("MCPanelRD 程序包 SHA-256 校验失败，已删除下载文件。");
        }

        PathUtil.TryDeleteFile(target);
        File.Move(partial, target);
        return target;
    }

    private async Task<RustDeskScriptResult> RunElevatedAsync(string operation, string body, bool readId, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(WorkPath);
        Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
        RollingLogWriter.EnsureCapacity(LogPath);
        var id = Guid.NewGuid().ToString("N");
        var script = Path.Combine(WorkPath, $"rustdesk-{operation}-{id}.ps1");
        var result = Path.Combine(WorkPath, $"rustdesk-{operation}-{id}.json");
        try
        {
            File.WriteAllText(script, BuildElevatedScript(body, result, LogPath, readId), new UTF8Encoding(true));
            int exitCode;
            try
            {
                var run = await ProcessRunner.RunPowerShellFileAsync(script, elevated: true, cancellationToken: cancellationToken);
                exitCode = run.ExitCode;
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                throw new InvalidOperationException("已取消管理员授权，RustDesk 操作未执行。", ex);
            }
            finally
            {
                // The script may hold the permanent password; never leave it on disk.
                PathUtil.TryDeleteFile(script);
            }

            if (!JsonStateFile.TryRead<RustDeskScriptResult>(result, out var outcome))
            {
                throw new InvalidOperationException($"RustDesk 管理脚本没有返回结果（退出码 {exitCode}），请查看日志：{LogPath}");
            }

            if (!outcome.ok)
            {
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(outcome.message)
                    ? $"RustDesk 操作失败（退出码 {exitCode}）。"
                    : outcome.message);
            }

            _cachedStatus = null;
            _idReadAtUtc = DateTime.MinValue;
            if (readId && IdPattern.IsMatch(outcome.id ?? string.Empty))
            {
                _cachedId = outcome.id!;
                var settings = LoadSettings(out _);
                settings.LastKnownId = outcome.id!;
                TrySaveSettings(settings);
            }
            return outcome;
        }
        finally
        {
            PathUtil.TryDeleteFile(result);
        }
    }

    internal static string BuildElevatedScript(string body, string resultPath, string logPath, bool readId) =>
        $$"""
        $ErrorActionPreference = 'Stop'
        $ProgressPreference = 'SilentlyContinue'
        $resultPath = '{{PathUtil.EscapePowerShellLiteral(resultPath)}}'
        $logPath = '{{PathUtil.EscapePowerShellLiteral(logPath)}}'
        function Write-Log([string]$message) {
            try { Add-Content -LiteralPath $logPath -Value ('[' + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + '] ' + $message) -Encoding UTF8 } catch { }
        }
        function Find-RustDesk {
            foreach ($root in @($env:ProgramW6432, $env:ProgramFiles)) {
                if ($root) {
                    $candidate = Join-Path $root '{{ClientName}}\{{ExecutableName}}'
                    if (Test-Path -LiteralPath $candidate) { return $candidate }
                }
            }
            return $null
        }
        function Wait-RustDeskService([int]$seconds) {
            $deadline = (Get-Date).AddSeconds($seconds)
            while ((Get-Date) -lt $deadline) {
                $service = Get-Service -Name '{{ServiceName}}' -ErrorAction SilentlyContinue
                if ($service) {
                    Set-Service -Name '{{ServiceName}}' -StartupType Automatic -ErrorAction Stop
                    if ($service.Status -eq 'Running') { return $true }
                    try { Start-Service -Name '{{ServiceName}}' -ErrorAction Stop } catch { }
                }
                Start-Sleep -Seconds 2
            }
            return $false
        }
        function Invoke-RustDesk([string[]]$arguments) {
            $process = Start-Process -FilePath $script:exe -ArgumentList $arguments -Wait -PassThru -WindowStyle Hidden
            return $process.ExitCode
        }
        function Invoke-RustDeskOutput([string[]]$arguments) {
            # Only a direct pipe makes PowerShell wait for the GUI-subsystem exe and capture
            # what it prints. Wrapping the call in parentheses first returns an empty string.
            try { return (& $script:exe @arguments 2>$null | Out-String).Trim() } catch { return '' }
        }
        function Get-RustDeskStatus {
            $line = (Invoke-RustDeskOutput @('--mcpanel-status')) -split "`r?`n" | Where-Object { $_.Trim().StartsWith('{') } | Select-Object -Last 1
            if (-not $line) { return $null }
            try { return ($line | ConvertFrom-Json) } catch { return $null }
        }
        function Wait-RustDeskReady([int]$seconds) {
            $deadline = (Get-Date).AddSeconds($seconds)
            while ((Get-Date) -lt $deadline) {
                $status = Get-RustDeskStatus
                if ($status -and $status.server_running -eq $true) { return $status }
                Start-Sleep -Seconds 2
            }
            return $null
        }
        function Set-RustDeskOption([string]$name, [string]$value) {
            # Start-Process joins arguments with spaces, so an empty value must be a literal "".
            $argument = if ($value) { $value } else { '""' }
            Invoke-RustDesk @('--option', $name, $argument) | Out-Null
            $actual = Invoke-RustDeskOutput @('--option', $name)
            # A cleared field falls back to the default compiled into MCPanelRD, which the read-back then shows.
            if (-not $value -and $actual) { throw ('MCPanelRD 未清除配置 ' + $name + '，请核对客户端默认服务器。') }
            if ($value -and $actual -cne $value) { throw ('MCPanelRD 没有接受设置 ' + $name + '（读回的值：' + $actual + '）。') }
        }
        function Get-RustDeskId {
            for ($attempt = 0; $attempt -lt 15; $attempt++) {
                try { $value = (& $script:exe --get-id | Out-String).Trim() } catch { $value = '' }
                if ($value -match '^[A-Za-z0-9_\-]{6,32}$') { return $value }
                Start-Sleep -Seconds 2
            }
            return ''
        }
        $result = @{ ok = $false; id = ''; message = ''; link = $false }
        try {
            $script:exe = Find-RustDesk
        {{body}}
            $result.ok = $true
            if ({{(readId ? "$true" : "$false")}} -and $script:exe) { $result.id = Get-RustDeskId }
            Write-Log 'Operation completed'
        }
        catch {
            $result.message = $_.Exception.Message
            Write-Log ('FATAL: ' + $_.Exception.Message)
        }
        [IO.File]::WriteAllText($resultPath, ($result | ConvertTo-Json -Compress), (New-Object System.Text.UTF8Encoding $false))
        if ($result.ok) { exit 0 } else { exit 1 }
        """;

    private static string RequireServiceCommands() =>
        "if (-not $script:exe) { throw 'MCPanelRD 尚未安装。' }" + Environment.NewLine +
        "if (-not (Wait-RustDeskService 60)) { throw 'MCPanelRD Windows 服务无法启动。' }" + Environment.NewLine;

    /// <summary>
    /// Re-checks the package inside the elevated script, from a copy in a
    /// staging folder under Program Files that standard users cannot write,
    /// so the zip cannot be swapped between the hash check and the install.
    /// <c>--silent-install</c> copies the whole folder of the running exe.
    /// </summary>
    internal static string BuildInstallCommands(string package, string? sha256)
    {
        var expected = sha256 is not null && Sha256Pattern.IsMatch(sha256) ? sha256.ToLowerInvariant() : string.Empty;
        return new StringBuilder()
            .AppendLine($"$package = '{PathUtil.EscapePowerShellLiteral(package)}'")
            .AppendLine($"$expectedHash = '{expected}'")
            .AppendLine("$programFiles = if ($env:ProgramW6432) { $env:ProgramW6432 } else { $env:ProgramFiles }")
            .AppendLine($"$staging = Join-Path $programFiles '{ClientName}.setup'")
            .AppendLine("Write-Log ('Installing ' + $package)")
            .AppendLine("try {")
            .AppendLine("    if (Test-Path -LiteralPath $staging) { Remove-Item -LiteralPath $staging -Recurse -Force }")
            .AppendLine("    New-Item -ItemType Directory -Path $staging -Force | Out-Null")
            .AppendLine("    $stagedZip = Join-Path $staging 'package.zip'")
            .AppendLine("    Copy-Item -LiteralPath $package -Destination $stagedZip -Force")
            .AppendLine("    if ($expectedHash -and (Get-FileHash -LiteralPath $stagedZip -Algorithm SHA256).Hash.ToLowerInvariant() -ne $expectedHash) {")
            .AppendLine("        throw 'MCPanelRD 程序包 SHA-256 校验失败，已取消安装。'")
            .AppendLine("    }")
            .AppendLine("    $payload = Join-Path $staging 'payload'")
            .AppendLine("    Expand-Archive -LiteralPath $stagedZip -DestinationPath $payload -Force")
            .AppendLine($"    $installer = Join-Path $payload '{ExecutableName}'")
            .AppendLine($"    if (-not (Test-Path -LiteralPath $installer)) {{ throw 'MCPanelRD 程序包中没有 {ExecutableName}。' }}")
            // The installer runs its copy/registry/service batch synchronously, so
            // its exit is the only reliable end; on a reinstall the old exe and
            // service already satisfy any polling.
            .AppendLine("    $setup = Start-Process -FilePath $installer -ArgumentList '--silent-install' -WorkingDirectory $payload -WindowStyle Hidden -PassThru")
            .AppendLine("    if (-not $setup.WaitForExit(600000)) { throw 'MCPanelRD 安装程序 10 分钟内没有结束，已停止等待。' }")
            .AppendLine("    $script:exe = Find-RustDesk")
            .AppendLine($"    if (-not $script:exe) {{ throw 'MCPanelRD 安装失败：Program Files 中没有出现 {ExecutableName}。' }}")
            // --silent-install reports failures only on its own output and exits 0.
            .AppendLine("    if ((Get-FileHash -LiteralPath $script:exe -Algorithm SHA256).Hash -ne (Get-FileHash -LiteralPath $installer -Algorithm SHA256).Hash) {")
            .AppendLine($"        throw 'MCPanelRD 安装没有完成：Program Files 中的 {ExecutableName} 仍是旧版本。'")
            .AppendLine("    }")
            .AppendLine("    if (-not (Wait-RustDeskService 90)) {")
            .AppendLine("        Write-Log 'Service missing after install, registering it explicitly'")
            .AppendLine("        Invoke-RustDesk @('--install-service') | Out-Null")
            .AppendLine("        if (-not (Wait-RustDeskService 90)) { throw 'MCPanelRD 已安装，但 Windows 服务没有启动。' }")
            .AppendLine("    }")
            .AppendLine("}")
            .AppendLine("finally {")
            .AppendLine("    Remove-Item -LiteralPath $staging -Recurse -Force -ErrorAction SilentlyContinue")
            .AppendLine("}")
            .AppendLine("# MCPanel is the user interface; the shortcuts would open a controlled-side-only window.")
            .AppendLine($"Remove-Item -LiteralPath (Join-Path $env:PUBLIC 'Desktop\\{ClientName}.lnk') -Force -ErrorAction SilentlyContinue")
            .ToString();
    }

    internal static string BuildApplyCommands(RustDeskServerSettings server, string? password)
    {
        var builder = new StringBuilder();
        builder.Append(WaitReadyCommand);
        builder.AppendLine("Write-Log 'Applying server options'");
        foreach (var (option, value) in new[]
                 {
                     ("custom-rendezvous-server", server.IdServer),
                     ("relay-server", server.RelayServer),
                     ("api-server", server.ApiServer),
                     ("key", server.Key)
                 })
        {
            builder.AppendLine($"Set-RustDeskOption '{option}' '{PathUtil.EscapePowerShellLiteral((value ?? string.Empty).Trim())}'");
        }

        if (password is not null)
        {
            builder.Append(BuildPasswordCommand(password));
        }

        return builder.ToString();
    }

    /// <summary>
    /// The service reports Running before its <c>--server</c> process listens on
    /// the IPC pipe; settings sent earlier would be lost, because <c>--option</c>
    /// falls back to the caller's own profile and every command exits 0.
    /// </summary>
    private static readonly string WaitReadyCommand =
        "if (-not (Wait-RustDeskReady 90)) { throw 'MCPanelRD 服务已启动，但 90 秒内没有响应，设置未写入。' }" + Environment.NewLine;

    internal static string BuildPasswordCommand(string password) =>
        WaitReadyCommand +
        $"$output = Invoke-RustDeskOutput @('--password', '{PathUtil.EscapePowerShellLiteral(password)}')" + Environment.NewLine +
        "if ($output -notmatch 'Done!') { throw ('MCPanelRD 没有接受固定密码：' + $output) }" + Environment.NewLine +
        "$status = Get-RustDeskStatus" + Environment.NewLine +
        "if (-not $status -or $status.permanent_password_set -ne $true) { throw 'MCPanelRD 报告固定密码仍未设置。' }" + Environment.NewLine +
        "Write-Log 'Permanent password set'" + Environment.NewLine;

    internal static void ValidateServer(RustDeskServerSettings server)
    {
        if (!string.IsNullOrWhiteSpace(server.IdServer) && !HostPattern.IsMatch(server.IdServer.Trim()))
            throw new ArgumentException("ID 服务器只能填写域名或 IP（可带端口），不能包含空格或协议前缀。");
        if (!string.IsNullOrWhiteSpace(server.RelayServer) && !HostPattern.IsMatch(server.RelayServer.Trim()))
            throw new ArgumentException("中继服务器只能填写域名或 IP（可带端口）。");
        if (!string.IsNullOrWhiteSpace(server.ApiServer) && !ApiPattern.IsMatch(server.ApiServer.Trim()))
            throw new ArgumentException("API 服务器必须是 http:// 或 https:// 开头的地址。");
        if (!string.IsNullOrWhiteSpace(server.Key) && !KeyPattern.IsMatch(server.Key.Trim()))
            throw new ArgumentException("Key 应为服务器 id_ed25519.pub 中的公钥内容。");
        if (server.UsesPublicServer &&
            (!string.IsNullOrWhiteSpace(server.RelayServer) || !string.IsNullOrWhiteSpace(server.Key)))
            throw new ArgumentException("填写中继服务器或 Key 时必须同时填写 ID 服务器。");
    }

    internal static void ValidatePassword(string password)
    {
        if (!PasswordPattern.IsMatch(password))
            throw new ArgumentException("固定密码需为 6-32 位，只能包含字母、数字和 _ - . @ #。");
    }

    /// <summary>
    /// Six random digits, easy to read out over the phone and to type on a
    /// phone keypad. Drawn without modulo bias. MCPanelRD throttles wrong
    /// passwords per address, which is what keeps six digits workable.
    /// </summary>
    internal static string GeneratePassword()
    {
        var builder = new StringBuilder(6);
        var bytes = new byte[1];
        using var random = RandomNumberGenerator.Create();
        while (builder.Length < 6)
        {
            random.GetBytes(bytes);
            if (bytes[0] < 250) builder.Append((char)('0' + bytes[0] % 10));
        }

        return builder.ToString();
    }

    private string ExistingOrNewPassword()
    {
        try
        {
            var existing = ReadPassword();
            if (!string.IsNullOrWhiteSpace(existing) && PasswordPattern.IsMatch(existing)) return existing;
        }
        catch (LocalSecretUnavailableException)
        {
            // Settings copied from another machine: issue a fresh password.
        }

        return GeneratePassword();
    }

    private void SaveAfterApply(RustDeskServerSettings server, string? password, bool fallback = false)
    {
        var settings = LoadSettings(out _);
        settings.IdServer = server.IdServer.Trim();
        settings.RelayServer = server.RelayServer.Trim();
        settings.ApiServer = server.ApiServer.Trim();
        settings.Key = server.Key.Trim();
        if (password is not null) settings.ProtectedPassword = LocalSecretProtector.Protect(password);
        settings.PublicFallback = fallback;
        settings.LastAppliedAtUtc = DateTime.UtcNow;
        SaveSettings(settings);
    }

    internal RustDeskSettingsFile LoadSettings(out bool fromDeploymentDefaults)
    {
        if (JsonStateFile.TryRead<RustDeskSettingsFile>(SettingsPath, out var stored))
        {
            fromDeploymentDefaults = false;
            return stored;
        }

        // Fresh machines pick up the server pushed in MCPanel.exe.config, so a
        // school-wide rollout only needs the config file prepared once.
        fromDeploymentDefaults = true;
        var server = DeploymentServer();
        return new RustDeskSettingsFile
        {
            IdServer = server.IdServer, RelayServer = server.RelayServer,
            ApiServer = server.ApiServer, Key = server.Key
        };
    }

    internal static RustDeskServerSettings DeploymentServer() => DeploymentServer(AppSetting);

    internal static RustDeskServerSettings DeploymentServer(Func<string, string> read)
    {
        if (!string.IsNullOrWhiteSpace(read(IdServerSettingKey)))
            return new(read(IdServerSettingKey), read(RelayServerSettingKey), read(ApiServerSettingKey), read(KeySettingKey));
        var id = read("RustDesk.DefaultIdServer");
        return string.IsNullOrWhiteSpace(id) ? RustDeskServerSettings.Empty :
            new(id, read("RustDesk.DefaultRelayServer"), "", read("RustDesk.DefaultKey"));
    }

    internal static bool IsValidForInstallation(RustDeskServerSettings server)
    {
        try
        {
            ValidateServer(server);
            if (server.UsesPublicServer) return string.IsNullOrWhiteSpace(server.ApiServer);
            if (server.ApiServer.Length > 0 && !Uri.TryCreate(server.ApiServer, UriKind.Absolute, out _)) return false;
            foreach (var endpoint in new[] { server.IdServer, server.RelayServer })
            {
                if (endpoint.Length > 0 && (!Uri.TryCreate("tcp://" + endpoint, UriKind.Absolute, out var uri)
                    || uri.HostNameType == UriHostNameType.Basic || uri.Port == 0 || endpoint.EndsWith(":"))) return false;
            }
            if (server.Key.Length == 0) return true;
            var encoded = server.Key.Replace('-', '+').Replace('_', '/');
            return Convert.FromBase64String(encoded.PadRight(44, '=')).Length == 32;
        }
        catch (Exception error) when (error is FormatException or ArgumentException) { return false; }
    }

    // A failed IPC read is not evidence of server failure. Never move an active session.
    internal static string BuildRegistrationCheck() => """
        $offline = 0
        for ($i = 0; $i -lt 8; $i++) {
            Start-Sleep -Seconds 3
            $state = Get-RustDeskStatus
            if ($state.online -eq $true -or $state.controlled_sessions -gt 0) { break }
            if ($state.server_running -eq $true -and $state.online -eq $false -and $state.controlled_sessions -eq 0) {
                $offline++
            } else { $offline = 0 }
            if ($offline -ge 6) {
                Write-Log 'Registration failed repeatedly. Switching to public servers.'
                foreach ($name in @('custom-rendezvous-server','relay-server','api-server','key')) {
                    Set-RustDeskOption $name ''
                }
                $result.fallback = $true
                break
            }
        }

        """;

    private void SaveSettings(RustDeskSettingsFile settings)
    {
        Directory.CreateDirectory(_root);
        JsonStateFile.Write(SettingsPath, settings);
    }

    private void TrySaveSettings(RustDeskSettingsFile settings)
    {
        try
        {
            SaveSettings(settings);
        }
        catch
        {
            // Caching the ID is best-effort.
        }
    }

    private static string AppSetting(string key)
    {
        try
        {
            return (ConfigurationManager.AppSettings[key] ?? string.Empty).Trim();
        }
        catch
        {
            return string.Empty;
        }
    }

    private static RustDeskServerSettings ToServer(RustDeskSettingsFile settings) =>
        new(settings.IdServer ?? string.Empty, settings.RelayServer ?? string.Empty,
            settings.ApiServer ?? string.Empty, settings.Key ?? string.Empty);

    private static (bool Exists, bool Running) ReadServiceState()
    {
        try
        {
            using var controller = new ServiceController(ServiceName);
            var status = controller.Status;
            return (true, status == ServiceControllerStatus.Running);
        }
        catch
        {
            return (false, false);
        }
    }

    internal static async Task<int?> ReadSessionCountAsync(CancellationToken token)
    {
        var executable = FindExecutable();
        if (executable == null) return 0;
        using var service = new ServiceController(ServiceName);
        if (service.Status == ServiceControllerStatus.Stopped) return 0;
        if (service.Status != ServiceControllerStatus.Running) return null;
        var status = await ReadStatusAsync(executable, token);
        return status is { ServerRunning: true } ? status.SessionCount : null;
    }

    private static async Task<RustDeskStatus?> ReadStatusAsync(string executable, CancellationToken cancellationToken)
    {
        try
        {
            var result = await ProcessRunner.RunAsync(
                executable, "--mcpanel-status", Path.GetDirectoryName(executable), elevated: false,
                cancellationToken, captureOutput: true, timeout: TimeSpan.FromSeconds(8), outputEncoding: Encoding.UTF8);
            return ParseStatus(result.StandardOutput);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Parses the last JSON line printed by <c>MCPanelRD.exe --mcpanel-status</c>.</summary>
    internal static RustDeskStatus? ParseStatus(string? output)
    {
        var line = (output ?? string.Empty)
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(value => value.Trim())
            .LastOrDefault(value => value.StartsWith("{", StringComparison.Ordinal));
        if (line is null) return null;
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var running = root.TryGetProperty("server_running", out var value) && value.ValueKind == JsonValueKind.True;
            var id = root.TryGetProperty("id", out value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;
            bool? online = root.TryGetProperty("online", out value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? value.ValueKind == JsonValueKind.True : null;
            int? sessions = root.TryGetProperty("controlled_sessions", out value) && value.ValueKind == JsonValueKind.Number &&
                            value.TryGetInt32(out var count) && count >= 0
                ? count : null;
            return new RustDeskStatus(running, IdPattern.IsMatch(id) ? id : string.Empty, online, sessions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void RequireInstalled()
    {
        if (FindExecutable() is null) throw new InvalidOperationException("MCPanelRD 尚未安装，请先点击“安装”。");
    }

    private async Task RunLockedAsync(Func<Task> action, CancellationToken cancellationToken)
    {
        await _operationLock.WaitAsync(cancellationToken);
        try
        {
            await action();
        }
        finally
        {
            _operationLock.Release();
        }
    }

    private async Task<T> RunLockedAsync<T>(Func<Task<T>> action, CancellationToken cancellationToken)
    {
        await _operationLock.WaitAsync(cancellationToken);
        try
        {
            return await action();
        }
        finally
        {
            _operationLock.Release();
        }
    }

    private static string ComputeSha256(string path)
    {
        using var sha = SHA256.Create();
        using var stream = File.OpenRead(path);
        return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", string.Empty);
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"MCPanel/{ApplicationUpdateService.CurrentVersionText}");
        return client;
    }

    public void Dispose() => _operationLock.Dispose();

#pragma warning disable IDE1006 // JSON written by the elevated script uses lower-case names.
    internal sealed class RustDeskScriptResult
    {
        public bool ok { get; set; }
        public bool fallback { get; set; }
        public bool link { get; set; }
        public string? id { get; set; }
        public string? message { get; set; }
    }
#pragma warning restore IDE1006
}
