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
    public string LastKnownId { get; set; } = string.Empty;
    public DateTime? LastAppliedAtUtc { get; set; }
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
    DateTime CheckedAt);

internal sealed record RustDeskRelease(string Version, string DownloadUrl, string? Sha256)
{
    public string FileName => string.IsNullOrWhiteSpace(Version) || Version == "custom"
        ? "rustdesk-custom-x86_64.exe"
        : $"rustdesk-{Version}-x86_64.exe";
}

/// <summary>
/// Installs and manages the RustDesk client on this machine so the operator
/// can reach every deployed school or company server through their own
/// RustDesk ID/relay server. MCPanel runs as invoker, so every change goes
/// through one elevated PowerShell script per operation (one UAC prompt).
/// </summary>
internal sealed class RustDeskService : IDisposable
{
    internal const string ServiceName = "RustDesk";
    internal const string LatestReleaseApi = "https://api.github.com/repos/rustdesk/rustdesk/releases/latest";
    internal const string PackageUrlSettingKey = "RustDesk.PackageUrl";
    internal const string IdServerSettingKey = "RustDesk.IdServer";
    internal const string RelayServerSettingKey = "RustDesk.RelayServer";
    internal const string ApiServerSettingKey = "RustDesk.ApiServer";
    internal const string KeySettingKey = "RustDesk.Key";

    private static readonly Regex HostPattern = new(@"^[A-Za-z0-9.\-\[\]:]{1,253}$", RegexOptions.CultureInvariant);
    private static readonly Regex ApiPattern = new(@"^https?://[A-Za-z0-9.\-\[\]:/_]{1,300}$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex KeyPattern = new(@"^[A-Za-z0-9+/=_\-]{1,128}$", RegexOptions.CultureInvariant);
    private static readonly Regex PasswordPattern = new(@"^[A-Za-z0-9_\-.@#]{8,32}$", RegexOptions.CultureInvariant);
    private static readonly Regex IdPattern = new(@"^[A-Za-z0-9_\-]{6,32}$", RegexOptions.CultureInvariant);
    private static readonly Regex AssetPattern = new(@"^rustdesk-(?<version>[0-9]+\.[0-9]+\.[0-9]+)-x86_64\.exe$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly HttpClient DefaultClient = CreateClient();
    private static readonly TimeSpan IdCacheLifetime = TimeSpan.FromSeconds(60);

    private readonly string _root;
    private readonly HttpClient _client;
    private readonly SemaphoreSlim _operationLock = new(1, 1);
    private DateTime _idReadAtUtc = DateTime.MinValue;
    private string _cachedId = string.Empty;

    public RustDeskService()
        : this(Path.Combine(ComponentPaths.StoreDataRoot, "RustDesk"), DefaultClient)
    {
    }

    internal RustDeskService(string root, HttpClient client)
    {
        _root = Path.GetFullPath(root);
        _client = client;
    }

    public string RootPath => _root;
    public string SettingsPath => Path.Combine(_root, "settings.json");
    public string LogPath => Path.Combine(_root, "logs", "rustdesk-operations.log");
    private string WorkPath => Path.Combine(_root, "work");
    private string DownloadPath => Path.Combine(ComponentPaths.DownloadsRoot, "RustDesk");

    internal static string? FindExecutable()
    {
        foreach (var root in new[]
                 {
                     Environment.GetEnvironmentVariable("ProgramW6432"),
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)
                 })
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            var path = Path.Combine(root, "RustDesk", "rustdesk.exe");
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
        if (executable is not null && serviceRunning &&
            (forceIdRead || DateTime.UtcNow - _idReadAtUtc > IdCacheLifetime || string.IsNullOrWhiteSpace(_cachedId)))
        {
            var read = await ReadIdAsync(executable, cancellationToken);
            _idReadAtUtc = DateTime.UtcNow;
            if (!string.IsNullOrWhiteSpace(read))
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
            DateTime.Now);
    }

    public string ReadPassword()
    {
        var settings = LoadSettings(out _);
        return LocalSecretProtector.Unprotect(settings.ProtectedPassword);
    }

    /// <summary>Downloads the client, installs it as a Windows service, registers it with the configured server and sets a permanent password.</summary>
    public async Task InstallAsync(RustDeskServerSettings server, Action<int, string>? progress, CancellationToken cancellationToken)
    {
        ValidateServer(server);
        if (!Environment.Is64BitOperatingSystem)
        {
            throw new NotSupportedException("RustDesk 客户端只提供 64 位 Windows 安装包，当前系统是 32 位。");
        }

        await _operationLock.WaitAsync(cancellationToken);
        try
        {
            progress?.Invoke(3, "正在确认 RustDesk 最新稳定版本…");
            var release = await ResolveReleaseAsync(cancellationToken);
            var installer = await DownloadAsync(release, progress, cancellationToken);
            var password = ExistingOrNewPassword();
            progress?.Invoke(85, "正在请求管理员授权，安装 RustDesk 服务并写入服务器配置…");
            var body = new StringBuilder()
                .AppendLine($"$installer = '{PathUtil.EscapePowerShellLiteral(installer)}'")
                .AppendLine("Write-Log ('Installing ' + $installer)")
                .AppendLine("Start-Process -FilePath $installer -ArgumentList '--silent-install' -WindowStyle Hidden")
                .AppendLine("$deadline = (Get-Date).AddSeconds(240)")
                .AppendLine("while (-not (Find-RustDesk) -and (Get-Date) -lt $deadline) { Start-Sleep -Seconds 2 }")
                .AppendLine("$script:exe = Find-RustDesk")
                .AppendLine("if (-not $script:exe) { throw 'RustDesk 安装超时：Program Files 中没有出现 rustdesk.exe。' }")
                .AppendLine("if (-not (Wait-RustDeskService 90)) {")
                .AppendLine("    Write-Log 'Service missing after install, registering it explicitly'")
                .AppendLine("    Invoke-RustDesk @('--install-service') | Out-Null")
                .AppendLine("    if (-not (Wait-RustDeskService 90)) { throw 'RustDesk 已安装，但 Windows 服务没有启动。' }")
                .AppendLine("}")
                .AppendLine("Start-Sleep -Seconds 5")
                .Append(BuildApplyCommands(server, password))
                .ToString();
            await RunElevatedAsync("install", body, readId: true, cancellationToken);
            SaveAfterApply(server, password);
            progress?.Invoke(100, "RustDesk 已安装并注册为自动启动的 Windows 服务。");
            PanelLog.Write(LogPath, $"Installed RustDesk {release.Version}.");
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

    /// <summary>Saves server settings without touching the installed client (used before installing).</summary>
    public void SaveServer(RustDeskServerSettings server)
    {
        ValidateServer(server);
        var settings = LoadSettings(out _);
        settings.IdServer = server.IdServer.Trim();
        settings.RelayServer = server.RelayServer.Trim();
        settings.ApiServer = server.ApiServer.Trim();
        settings.Key = server.Key.Trim();
        SaveSettings(settings);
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
            .AppendLine("Write-Log 'Uninstalling RustDesk'")
            .AppendLine("Invoke-RustDesk @('--uninstall') | Out-Null")
            .AppendLine("$deadline = (Get-Date).AddSeconds(120)")
            .AppendLine("while ((Find-RustDesk) -and (Get-Date) -lt $deadline) { Start-Sleep -Seconds 2 }")
            .AppendLine("if (Find-RustDesk) { throw 'RustDesk 卸载程序已运行，但 rustdesk.exe 仍然存在，请稍后刷新或在 Windows 设置中卸载。' }")
            .ToString();
        await RunElevatedAsync("uninstall", body, readId: false, cancellationToken);
        var settings = LoadSettings(out _);
        settings.ProtectedPassword = string.Empty;
        settings.LastKnownId = string.Empty;
        SaveSettings(settings);
        _cachedId = string.Empty;
        PanelLog.Write(LogPath, "Uninstalled RustDesk.");
    }, cancellationToken);

    public void OpenClient()
    {
        var executable = FindExecutable() ?? throw new InvalidOperationException("RustDesk 尚未安装。");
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
                throw new InvalidOperationException($"MCPanel.exe.config 中的 {PackageUrlSettingKey} 必须是完整的 http/https 安装包地址。");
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
                "无法从 GitHub 获取 RustDesk 最新版本。内网环境请在 MCPanel.exe.config 中把 " +
                PackageUrlSettingKey + " 设为内部下载地址后重试。", ex);
        }

        return ParseRelease(json);
    }

    internal static RustDeskRelease ParseRelease(string json)
    {
        using var document = JsonDocument.Parse(json);
        var release = document.RootElement;
        if (release.TryGetProperty("prerelease", out var pre) && pre.ValueKind == JsonValueKind.True)
        {
            throw new InvalidDataException("RustDesk 最新发布不是稳定版本。");
        }

        foreach (var asset in release.GetProperty("assets").EnumerateArray())
        {
            var name = asset.GetProperty("name").GetString() ?? string.Empty;
            var match = AssetPattern.Match(name);
            if (!match.Success) continue;
            var url = asset.GetProperty("browser_download_url").GetString() ?? string.Empty;
            if (!url.StartsWith("https://github.com/rustdesk/rustdesk/releases/download/", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("RustDesk 安装包地址不是官方 GitHub 发布地址，已取消。");
            }

            var digest = asset.TryGetProperty("digest", out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() : null;
            var sha256 = digest is not null && Regex.IsMatch(digest, "^sha256:[0-9a-fA-F]{64}$") ? digest.Substring(7) : null;
            return new RustDeskRelease(match.Groups["version"].Value, url, sha256);
        }

        throw new InvalidDataException("RustDesk 最新稳定版中没有 Windows x86_64 安装包。");
    }

    private async Task<string> DownloadAsync(RustDeskRelease release, Action<int, string>? progress, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(DownloadPath);
        var target = Path.Combine(DownloadPath, release.FileName);
        if (release.Sha256 is not null && File.Exists(target) &&
            string.Equals(ComputeSha256(target), release.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            progress?.Invoke(80, $"已使用缓存的 RustDesk {release.Version} 安装包。");
            return target;
        }

        var partial = target + ".partial";
        PathUtil.TryDeleteFile(partial);
        progress?.Invoke(5, $"正在下载 RustDesk {release.Version}…");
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
                        progress?.Invoke(percent, $"正在下载 RustDesk {release.Version}… {received / 1048576d:0.0} / {total.Value / 1048576d:0.0} MB");
                    }
                }
            }
        }

        using (var stream = File.OpenRead(partial))
        {
            if (stream.Length < 1024 || stream.ReadByte() != 'M' || stream.ReadByte() != 'Z')
            {
                PathUtil.TryDeleteFile(partial);
                throw new InvalidDataException("下载的 RustDesk 安装包不是有效的 Windows 程序，请检查下载地址。");
            }
        }

        if (release.Sha256 is not null &&
            !string.Equals(ComputeSha256(partial), release.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            PathUtil.TryDeleteFile(partial);
            throw new InvalidDataException("RustDesk 安装包 SHA-256 校验失败，已删除下载文件。");
        }

        PathUtil.TryDeleteFile(target);
        File.Move(partial, target);
        return target;
    }

    private async Task RunElevatedAsync(string operation, string body, bool readId, CancellationToken cancellationToken)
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

            if (readId && IdPattern.IsMatch(outcome.id ?? string.Empty))
            {
                _cachedId = outcome.id!;
                _idReadAtUtc = DateTime.UtcNow;
                var settings = LoadSettings(out _);
                settings.LastKnownId = outcome.id!;
                TrySaveSettings(settings);
            }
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
                    $candidate = Join-Path $root 'RustDesk\rustdesk.exe'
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
        function Get-RustDeskId {
            for ($attempt = 0; $attempt -lt 15; $attempt++) {
                try { $value = (& $script:exe --get-id | Out-String).Trim() } catch { $value = '' }
                if ($value -match '^[A-Za-z0-9_\-]{6,32}$') { return $value }
                Start-Sleep -Seconds 2
            }
            return ''
        }
        $result = @{ ok = $false; id = ''; message = '' }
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
        "if (-not $script:exe) { throw 'RustDesk 尚未安装。' }" + Environment.NewLine +
        "if (-not (Wait-RustDeskService 60)) { throw 'RustDesk Windows 服务无法启动。' }" + Environment.NewLine;

    internal static string BuildApplyCommands(RustDeskServerSettings server, string? password)
    {
        var builder = new StringBuilder();
        builder.AppendLine("Write-Log 'Applying server options'");
        foreach (var (option, value) in new[]
                 {
                     ("custom-rendezvous-server", server.IdServer),
                     ("relay-server", server.RelayServer),
                     ("api-server", server.ApiServer),
                     ("key", server.Key)
                 })
        {
            // Start-Process joins arguments with spaces, so an empty value must be a literal "".
            var argument = string.IsNullOrWhiteSpace(value) ? "'\"\"'" : $"'{PathUtil.EscapePowerShellLiteral(value.Trim())}'";
            builder.AppendLine($"Invoke-RustDesk @('--option', '{option}', {argument}) | Out-Null");
        }

        if (password is not null)
        {
            builder.Append(BuildPasswordCommand(password));
        }

        return builder.ToString();
    }

    private static string BuildPasswordCommand(string password) =>
        $"Invoke-RustDesk @('--password', '{PathUtil.EscapePowerShellLiteral(password)}') | Out-Null" + Environment.NewLine +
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
            throw new ArgumentException("固定密码需为 8-32 位，只能包含字母、数字和 _ - . @ #。");
    }

    internal static string GeneratePassword()
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnpqrstuvwxyz23456789";
        var bytes = new byte[12];
        using (var random = RandomNumberGenerator.Create())
        {
            random.GetBytes(bytes);
        }

        var builder = new StringBuilder(bytes.Length);
        foreach (var value in bytes)
        {
            builder.Append(alphabet[value % alphabet.Length]);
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

    private void SaveAfterApply(RustDeskServerSettings server, string? password)
    {
        var settings = LoadSettings(out _);
        settings.IdServer = server.IdServer.Trim();
        settings.RelayServer = server.RelayServer.Trim();
        settings.ApiServer = server.ApiServer.Trim();
        settings.Key = server.Key.Trim();
        if (password is not null) settings.ProtectedPassword = LocalSecretProtector.Protect(password);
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
        return new RustDeskSettingsFile
        {
            IdServer = AppSetting(IdServerSettingKey),
            RelayServer = AppSetting(RelayServerSettingKey),
            ApiServer = AppSetting(ApiServerSettingKey),
            Key = AppSetting(KeySettingKey)
        };
    }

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

    private static async Task<string> ReadIdAsync(string executable, CancellationToken cancellationToken)
    {
        try
        {
            var result = await ProcessRunner.RunAsync(
                executable, "--get-id", Path.GetDirectoryName(executable), elevated: false,
                cancellationToken, captureOutput: true, timeout: TimeSpan.FromSeconds(8), outputEncoding: Encoding.UTF8);
            var value = result.StandardOutput.Trim();
            return IdPattern.IsMatch(value) ? value : string.Empty;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static void RequireInstalled()
    {
        if (FindExecutable() is null) throw new InvalidOperationException("RustDesk 尚未安装，请先点击“安装”。");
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
        public string? id { get; set; }
        public string? message { get; set; }
    }
#pragma warning restore IDE1006
}
