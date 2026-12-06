using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace MCPanel;

internal enum ApplicationUpdateStage
{
    Idle,
    Checking,
    Downloading,
    Ready,
    Applying,
    UpToDate,
    Failed
}

/// <summary>A newer release found by a check, plus how to download it.</summary>
internal sealed class ApplicationUpdateOffer
{
    public ApplicationUpdateOffer(
        string version,
        string releaseNotes,
        Func<IProgress<double>, IProgress<string>, CancellationToken, Task<PreparedApplicationUpdate>> prepare)
    {
        Version = version;
        ReleaseNotes = releaseNotes;
        Prepare = prepare;
    }

    public string Version { get; }
    public string ReleaseNotes { get; }
    public Func<IProgress<double>, IProgress<string>, CancellationToken, Task<PreparedApplicationUpdate>> Prepare { get; }
}

/// <summary>
/// App-wide owner of the "check → silent download → click to apply" flow
/// shown at the right end of the status bar. It outlives MainWindow (the
/// window is torn down while MCPanel sits in the tray), so a download that
/// started in tray mode is still ready when the window is reopened.
/// </summary>
internal sealed class ApplicationUpdateCoordinator : INotifyPropertyChanged, IDisposable
{
    internal static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan TransientMessageDuration = TimeSpan.FromSeconds(5);

    private readonly Func<CancellationToken, Task<ApplicationUpdateOffer?>> _check;
    private readonly Func<PreparedApplicationUpdate, ApplicationUpdateAuthorization?> _authorize;
    private readonly Action<PreparedApplicationUpdate, ApplicationUpdateAuthorization?> _launch;
    private readonly Action<ApplicationUpdateAuthorization?> _cancelAuthorization;
    private readonly Action<PreparedApplicationUpdate> _discard;
    private readonly Action _exit;
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _applyCancellation;
    private PreparedApplicationUpdate? _prepared;
    private bool _checkStarted;
    private ApplicationUpdateStage _stage = ApplicationUpdateStage.Idle;
    private double _progress;
    private string _targetVersion = string.Empty;
    private string _releaseNotes = string.Empty;
    private string _statusText = string.Empty;
    private int _transientGeneration;
    private bool _disposed;

    public ApplicationUpdateCoordinator(ApplicationUpdateService service, Action exit)
        : this(
            token => CheckConfiguredSourceAsync(service, token),
            // Non-admin users get the UAC prompt here, at click time. The
            // elevated helper receives the package hash on its command line
            // (fixed at consent) and re-verifies the package against it, so a
            // user-writable plan file is never trusted on its own.
            prepared => service.RequestUpdateAuthorization(prepared.PackageSha256),
            (prepared, authorization) => service.LaunchUpdater(prepared, authorization),
            service.CancelUpdateAuthorization,
            service.DiscardPreparedUpdate,
            exit)
    {
    }

    /// <summary>Test seam without elevation: launch receives no authorization.</summary>
    internal ApplicationUpdateCoordinator(
        Func<CancellationToken, Task<ApplicationUpdateOffer?>> check,
        Action<PreparedApplicationUpdate> launch,
        Action<PreparedApplicationUpdate> discard,
        Action exit)
        : this(check, _ => null, (prepared, _) => launch(prepared), _ => { }, discard, exit)
    {
    }

    internal ApplicationUpdateCoordinator(
        Func<CancellationToken, Task<ApplicationUpdateOffer?>> check,
        Func<PreparedApplicationUpdate, ApplicationUpdateAuthorization?> authorize,
        Action<PreparedApplicationUpdate, ApplicationUpdateAuthorization?> launch,
        Action<ApplicationUpdateAuthorization?> cancelAuthorization,
        Action<PreparedApplicationUpdate> discard,
        Action exit)
    {
        _check = check ?? throw new ArgumentNullException(nameof(check));
        _authorize = authorize ?? throw new ArgumentNullException(nameof(authorize));
        _launch = launch ?? throw new ArgumentNullException(nameof(launch));
        _cancelAuthorization = cancelAuthorization ?? throw new ArgumentNullException(nameof(cancelAuthorization));
        _discard = discard ?? throw new ArgumentNullException(nameof(discard));
        _exit = exit ?? throw new ArgumentNullException(nameof(exit));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ApplicationUpdateStage Stage
    {
        get => _stage;
        private set
        {
            if (_stage == value) return;
            _stage = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsBusy));
            OnPropertyChanged(nameof(CanCheck));
            OnPropertyChanged(nameof(IsCheckLinkVisible));
            OnPropertyChanged(nameof(IsProgressVisible));
            OnPropertyChanged(nameof(IsProgressIndeterminate));
            OnPropertyChanged(nameof(IsReady));
            OnPropertyChanged(nameof(CanCancelApply));
            OnPropertyChanged(nameof(CheckLinkText));
            OnPropertyChanged(nameof(ToolTipText));
        }
    }

    /// <summary>0–100 while the package downloads and unpacks.</summary>
    public double Progress
    {
        get => _progress;
        private set
        {
            var clamped = Math.Max(0, Math.Min(100, value));
            if (Math.Abs(_progress - clamped) < 0.01) return;
            _progress = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ToolTipText));
        }
    }

    public string TargetVersion
    {
        get => _targetVersion;
        private set { _targetVersion = value; OnPropertyChanged(); OnPropertyChanged(nameof(ToolTipText)); }
    }

    public string StatusText
    {
        get => _statusText;
        private set { _statusText = value; OnPropertyChanged(); OnPropertyChanged(nameof(CheckLinkText)); OnPropertyChanged(nameof(ToolTipText)); }
    }

    public bool IsBusy => _stage is ApplicationUpdateStage.Checking or ApplicationUpdateStage.Downloading or ApplicationUpdateStage.Applying;
    public bool CanCheck => _stage is ApplicationUpdateStage.Idle or ApplicationUpdateStage.UpToDate or ApplicationUpdateStage.Failed;
    public bool IsCheckLinkVisible => _stage is not (ApplicationUpdateStage.Downloading or ApplicationUpdateStage.Ready or ApplicationUpdateStage.Applying);
    public bool IsProgressVisible => _stage is ApplicationUpdateStage.Downloading or ApplicationUpdateStage.Applying;
    public bool IsProgressIndeterminate => _stage == ApplicationUpdateStage.Applying || (_stage == ApplicationUpdateStage.Downloading && _progress <= 0);
    public bool IsReady => _stage == ApplicationUpdateStage.Ready;

    public string CheckLinkText => _stage switch
    {
        ApplicationUpdateStage.Checking => "正在检查...",
        ApplicationUpdateStage.UpToDate => "已是最新版本",
        ApplicationUpdateStage.Failed => "检查失败，重试",
        _ => "检查更新"
    };

    public string ToolTipText => _stage switch
    {
        ApplicationUpdateStage.Downloading => $"正在后台下载 MCGoPanel {_targetVersion}（{_progress:N0}%）",
        ApplicationUpdateStage.Ready => BuildReadyToolTip(),
        ApplicationUpdateStage.Applying => (string.IsNullOrWhiteSpace(_statusText) ? "正在启动更新..." : _statusText) + "\n点击可取消本次更新",
        ApplicationUpdateStage.UpToDate => $"当前已是最新版本（{ApplicationUpdateService.CurrentVersionText}）",
        ApplicationUpdateStage.Failed => string.IsNullOrWhiteSpace(_statusText) ? "检查更新失败，点击重试" : _statusText,
        _ => "检查 MCGoPanel 是否有新版本"
    };

    /// <summary>
    /// Checks for a newer release and, when one exists, downloads and stages
    /// it without asking. A silent (startup) check never shows errors; a
    /// user-initiated one reports "up to date" or the failure in the link.
    /// </summary>
    public async Task CheckAsync(bool userInitiated)
    {
        if (_disposed || !CanCheck) return;
        // The delayed startup check must not wipe out the result of a check
        // the user already started by hand.
        if (!userInitiated && _checkStarted) return;
        _checkStarted = true;

        Interlocked.Increment(ref _transientGeneration);
        StatusText = string.Empty;
        Progress = 0;
        Stage = ApplicationUpdateStage.Checking;
        ApplicationUpdateOffer? offer;
        try
        {
            using var checkTimeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            checkTimeout.CancelAfter(CheckTimeout);
            offer = await _check(checkTimeout.Token);
        }
        catch (Exception error) when (!_disposed)
        {
            Fail(userInitiated, "检查更新", error);
            return;
        }
        catch
        {
            return;
        }

        if (_disposed) return;
        if (offer is null)
        {
            if (userInitiated)
            {
                Stage = ApplicationUpdateStage.UpToDate;
                RevertToIdleLater();
            }
            else
            {
                Stage = ApplicationUpdateStage.Idle;
            }
            return;
        }

        TargetVersion = offer.Version;
        _releaseNotes = offer.ReleaseNotes ?? string.Empty;
        Stage = ApplicationUpdateStage.Downloading;
        PreparedApplicationUpdate prepared;
        try
        {
            var progress = new Progress<double>(value =>
            {
                if (_stage != ApplicationUpdateStage.Downloading) return;
                Progress = value;
                OnPropertyChanged(nameof(IsProgressIndeterminate));
            });
            var status = new Progress<string>(_ => { });
            prepared = await offer.Prepare(progress, status, _lifetime.Token);
        }
        catch (Exception error) when (!_disposed)
        {
            Fail(userInitiated, "下载更新", error);
            return;
        }
        catch
        {
            return;
        }

        if (_disposed)
        {
            TryDiscard(prepared);
            return;
        }

        _prepared = prepared;
        if (!string.IsNullOrWhiteSpace(prepared.ReleaseNotes)) _releaseNotes = prepared.ReleaseNotes;
        Progress = 100;
        Stage = ApplicationUpdateStage.Ready;
    }

    /// <summary>
    /// Applies the staged update: asks Windows for administrator consent right
    /// away (while the user is at the click), waits for running product
    /// installs, hands the plan to the elevated updater and exits MCPanel.
    /// Declining consent or cancelling the wait keeps the update ready.
    /// </summary>
    public async Task ApplyAsync(Func<IProgress<string>, CancellationToken, Task>? waitBeforeApply)
    {
        var prepared = _prepared;
        if (_disposed || _stage != ApplicationUpdateStage.Ready || prepared is null) return;

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _applyCancellation = cancellation;
        Stage = ApplicationUpdateStage.Applying;
        StatusText = "正在请求管理员授权...";
        ApplicationUpdateAuthorization? authorization = null;
        var launched = false;
        try
        {
            authorization = _authorize(prepared);
            if (waitBeforeApply is not null)
            {
                StatusText = "正在准备应用更新...";
                var status = new Progress<string>(value => { if (_stage == ApplicationUpdateStage.Applying) StatusText = value; });
                await waitBeforeApply(status, cancellation.Token);
            }

            cancellation.Token.ThrowIfCancellationRequested();
            StatusText = "正在启动安全更新器，MCGoPanel 即将重启...";
            _launch(prepared, authorization);
            launched = true;
            // The updater now owns the staged payload; never discard it here.
            _prepared = null;
        }
        catch (System.ComponentModel.Win32Exception error) when (error.NativeErrorCode == 1223)
        {
            // ERROR_CANCELLED: the user declined the UAC prompt.
            BackToReady();
            return;
        }
        catch (OperationCanceledException)
        {
            BackToReady();
            return;
        }
        catch (Exception error)
        {
            SuppressedErrorLog.Record("软件更新", error, "启动更新器");
            BackToReady();
            throw;
        }
        finally
        {
            _applyCancellation = null;
            if (!launched)
            {
                // Off the UI thread: cancelling may wait up to 3 s for the helper.
                var pending = authorization;
                if (pending is not null) _ = Task.Run(() => { try { _cancelAuthorization(pending); } catch { } });
            }
        }

        _exit();
    }

    /// <summary>True while an apply is waiting and can still be called off.</summary>
    public bool CanCancelApply => _stage == ApplicationUpdateStage.Applying && _applyCancellation is not null;

    /// <summary>Calls off a pending apply (e.g. while it waits for product installs).</summary>
    public void CancelApply()
    {
        try { _applyCancellation?.Cancel(); } catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _lifetime.Cancel(); } catch { }
        var prepared = Interlocked.Exchange(ref _prepared, null);
        TryDiscard(prepared);
        _lifetime.Dispose();
    }

    internal static async Task<ApplicationUpdateOffer?> CheckConfiguredSourceAsync(
        ApplicationUpdateService service,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(service.LoadGitHubUpdateRepository()))
        {
            var source = service.LoadGitHubReleaseUpdateSource();
            var update = await service.CheckGitHubReleaseAsync(source, cancellationToken);
            return IsNewer(update.Manifest.Version)
                ? new ApplicationUpdateOffer(
                    update.Manifest.Version,
                    update.Manifest.ReleaseNotes,
                    (progress, status, token) => service.PrepareGitHubReleaseAsync(update, progress, status, token))
                : null;
        }

        var manifestUrl = service.LoadManifestUrl();
        if (string.IsNullOrWhiteSpace(manifestUrl))
        {
            throw new InvalidOperationException("尚未配置在线更新地址（MCPanel.exe.config 中的 UpdateManifestUrl 或 GitHub 更新仓库）。");
        }

        var manifest = await service.CheckOnlineAsync(manifestUrl, cancellationToken);
        return IsNewer(manifest.Version)
            ? new ApplicationUpdateOffer(
                manifest.Version,
                manifest.ReleaseNotes,
                (progress, status, token) => service.PrepareOnlineAsync(manifest, progress, status, token))
            : null;
    }

    internal static bool IsNewer(string? version) =>
        System.Version.TryParse(version, out var target) && target > ApplicationUpdateService.CurrentVersion;

    private string BuildReadyToolTip()
    {
        var header = $"MCGoPanel {_targetVersion} 已下载完成，点击立即更新（软件将自动重启）";
        if (!string.IsNullOrWhiteSpace(_statusText)) header = $"{_statusText}\n{header}";
        var notes = _releaseNotes.Trim();
        if (notes.Length == 0) return header;
        if (notes.Length > 600) notes = notes.Substring(0, 600).TrimEnd() + "...";
        return $"{header}\n\n{notes}";
    }

    private void BackToReady()
    {
        if (_disposed) return;
        StatusText = "更新未开始，再次点击图标即可更新。";
        Stage = ApplicationUpdateStage.Ready;
    }

    private void Fail(bool userInitiated, string operation, Exception error)
    {
        SuppressedErrorLog.Record("软件更新", error, operation);
        if (!userInitiated)
        {
            // Silent startup checks stay invisible when offline or rate limited.
            Stage = ApplicationUpdateStage.Idle;
            return;
        }

        StatusText = error is OperationCanceledException
            ? $"{operation}超时，请检查网络后重试。"
            : $"{operation}失败：{error.GetBaseException().Message}";
        Stage = ApplicationUpdateStage.Failed;
    }

    private void RevertToIdleLater()
    {
        var generation = Interlocked.Increment(ref _transientGeneration);
        _ = RevertAsync();

        async Task RevertAsync()
        {
            try { await Task.Delay(TransientMessageDuration, _lifetime.Token); }
            catch { return; }
            if (!_disposed && generation == Volatile.Read(ref _transientGeneration) && _stage == ApplicationUpdateStage.UpToDate)
            {
                Stage = ApplicationUpdateStage.Idle;
            }
        }
    }

    private void TryDiscard(PreparedApplicationUpdate? prepared)
    {
        if (prepared is null) return;
        try { _discard(prepared); } catch { }
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
