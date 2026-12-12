# MCPanel

Modern WPF panel for configuring and installing .NET and Java software.

## Install MCPanel

Download [MCPanel-Setup.exe](https://github.com/vguangshen/MCPanel/releases/latest/download/MCPanel-Setup.exe)
and choose an installation directory. The small Chinese native installer runs
without .NET, checks for .NET Framework 4.6.2 or newer and Visual C++ 2010 SP1 x64,
and downloads only missing dependencies from Microsoft. The application package
and dependency installers are bound to SHA-256 pins. The installer does not force
a Windows restart; when a prerequisite requests one, restart before launching.

Close the panel from its system-tray menu before installing over an existing copy.
If component services hold the program open, stop those services before retrying.
Repair/upgrade retains database and website data and merges original configuration,
including recovery from a missing executable and an existing rollback snapshot.
Windows Settings opens MCPanel's complete uninstaller. Its confirmation lists
the managed components, databases, websites, configuration and caches that will
be removed. Back up data before confirming complete uninstall. It stops/removes
owned services, cleans owned startup entries/shortcuts/firewall rules, and removes
the installation directory. Locked files or unsuccessful official component
uninstallations stop cleanup and retain a usable retry entry. In-app updates and
installer repair preserve operational data and configuration. The portable ZIP
remains available as a separate asset.

Build an installer for an existing version-matched release ZIP:

```powershell
.\Build-OnlineInstaller.ps1 -PackageFile 'C:\MCPanel-1.3.66.zip'
```

Pass `-PackageUrl 'https://downloads.example.com/MCPanel-1.3.66.zip'` to use your
own HTTPS download site; serve the exact same ZIP. The generated EXE pins
that version and checksum. Its stable release asset name supports the download
link above without changing website code for each release. `Installer/dependencies.json`
is the pinned source for runtime metadata.

`MCPanel-Setup.exe` is MCPanel's own installer and complete uninstaller
(`Installer/MCPanel.Setup`, WPF on .NET Framework 4.5 so it runs before .NET 4.8
is installed). The central button installs or updates the panel. Expand the
bottom-right details button to change the destination, review prerequisites,
or follow individual deployment steps. New installs default to `D:\mcpanel`
when D: is a ready fixed drive, otherwise to `mcpanel` on the Windows drive.
An explicit `/DIR` takes priority over a previously registered location, which
in turn takes priority over the default. Render every page for design review with
`MCPanel-Setup.exe --render-preview <folder>`.

For offline administrative deployment, place the matching official ZIP on the
computer and run `MCPanel-Setup.exe /PACKAGEFILE="C:\MCPanel-1.3.66.zip"`.
Missing Microsoft runtime packages still require network access. Silent deployment
keeps the familiar switches `/VERYSILENT /NORESTART /DIR="D:\MCPanel" /LOG="setup.log"`
and `/RESTARTEXITCODE=3010`. Uninstall from Windows Settings, or run
`MCPanel-Setup.exe /UNINSTALL "D:\MCPanel" [/VERYSILENT]`; the uninstaller is kept in
`%ProgramData%\MCPanel.Setup` so it can remove the whole installation folder.

## Current Scope

- [IIS Express Plus](docs/iis-express-plus.md) hosts multiple sites and applications under an automatic Windows service, with compatibility-based process sharing, recovery, monitoring and optional global HTTPS.
- Material-style shell with a centred top navigation bar for Home (首页), Sites (网站), Products (产品管理), Environment (环境), IIS Plus, Account API (账号 API), Remote Assistance (远程协助), Logs (日志), and Settings (面板设置); the tiles drop their labels to icons when the window is narrow.
- Home dashboard with CPU and memory gauges, per-disk usage bars, and suite service status; hardware details, uptime, and version are on the Settings page.
- Product management with local legacy product fallback, online catalog refresh, product search, download status, and progress.
- Product installation checks IIS/Tomcat and database prerequisites before downloading, then re-applies the original Store version/database configuration after every SVN update.
- Windows starts the MCGoPanel background service at boot. It starts the installed shared Tomcat using its existing configuration, including per-product pause settings.
- Closing the main window hides it to the system tray while the lightweight queue supervision and durable install recovery remain active; use the tray icon to restore the window or the tray menu to exit the interactive panel.
- When the sign-in tray option is enabled, Windows starts `MCPanel.exe --tray`, so sign-in does not construct or display the main window. Existing Nginx, Tomcat, database, and FRP processes continue independently while the panel UI is closed.
- Account API has a dedicated top-navigation page for the embedded HTTP service, HMAC key lifecycle, health checks, redacted logs, start-stop, and automatic startup at boot when enabled. Its original routes and database methods are compiled into MCPanel; no standalone Account API executable is required.
- Product websites support Nginx-managed domains, PEM certificates, HTTPS redirect, WebSocket forwarding, and per-connection bandwidth limits.
- The Sites page can create and manage independent IIS websites, application pools, host bindings, PFX certificates, HTTPS redirect, MIME mappings, and site bandwidth limits.
- Product cache is stored beside the application under `Cache/products-cache.json`.
- SOAP integration for `http://regservice.itmc.cn/Service.asmx`.
- Download credentials for the legacy update/WebDAV/SVN store are kept in `McPanelStoreClient`.

## Code layout

The main window code-behind is kept focused on window lifecycle and UI event
routing. Its settings, product, and environment handlers live in
`MainWindow.*.cs` partials; reusable bindings are grouped under `ViewModels`,
`Controls`, `Converters`, and `Services`. The reliability tests follow the
same split under `MCPanel.Tests`, so adding a new feature does not require
extending one monolithic source file. Environment installers and runtime probes
are split into component partials (`EnvironmentInstaller.*.cs` and
`EnvironmentRuntimeService.*.cs`), with shared entry points for the current component controls.
Home and Environment controls share the same operation coordinator and Tomcat
mode-switch confirmation. Runtime samples run in the background; a component
operation invalidates older samples, and a failed probe retains the last known
state of that component while other cards continue updating.

Product installs use the durable queue worker; the previous single-request worker,
shared Tomcat HTTP-readiness loop, website status monitor, and single-task download
progress model have been removed. The progress overlay is used for uninstall work;
download state and controls belong to each queue item. `Infrastructure/LegacyRuntimeCompatibility.cs`
provides APIs missing from the supported .NET Framework 4.6.2 runtime. Old storage,
credential, service-registration and update-channel migrations remain active upgrade
paths and are retained.

Disk snapshots and inactive queue-session maintenance live in dedicated services
under `Services`. Disk sampling runs off the UI thread at ten-second intervals;
CPU and uptime retain their one-second updates. Queue list snapshots remain stable
during progress updates and are replaced only when their membership changes.

UI tests use an explicit initialization option and a temporary queue data root to
render the real window without starting installers, runtime synchronization, or
startup registration. The public window constructor retains normal startup behavior.

Application icons use local WPF vector paths in `Controls/PanelIcon.cs`, including
navigation, title-bar controls, dialogs and queue actions. They render without an
installed icon font or network access, including on Windows Server 2012. Size and
theme colors are inherited from the existing controls; ordinary text and numeric
download badges keep their normal UI font.

The Account API page polls the authenticated `/health/live` endpoint without
opening database connections. Use its database check button to run the existing
`/health` diagnostic; results show their check time and expire after one minute.
The original cloud routes are unchanged. Stop the Account API before importing
bridge settings, then enable it again to apply the imported listener and signing
configuration.

## RustDesk remote assistance

The 远程协助 page installs MCPanelRD on the machine as the automatic `MCPanelRD` Windows
service. MCPanelRD is a controlled-side build of RustDesk 1.5.3 made for MCPanel
(source: <https://github.com/vguangshen/rustdesk/tree/mcpanel>, AGPL-3.0; the
changes are listed in its `MCPANEL.md`). Compared with the official client it
accepts only the permanent password, never asks someone at the machine to
click "accept", hides its tray icon and connection window, never checks for
updates, and uses its own service, folder, config and device ID, so an
official RustDesk on the same machine is left alone. You connect to it with
an ordinary RustDesk client. MCPanel talks to it only through its command line;
`MCPanelRD.exe --mcpanel-status` reports the ID, whether it is registered with
the ID server and how many remote sessions are controlling the machine, which
the page shows.

The page registers MCPanelRD with your own hbbs/hbbr server and sets a
permanent password, so you can reach every deployed school or company server
by device ID. Install, server changes, password changes and
start/stop each run one elevated PowerShell script (one UAC prompt). The script
file is deleted right after it runs, and it is not transcribed, so the password
never reaches a log.

- The password MCPanel sets is DPAPI-protected in `StoreData\RustDesk\settings.json`.
  The page shows and copies it, and 复制连接信息 copies the machine name, ID and
  password for your deployment records.
- The tray checks active controlled sessions every four seconds. Windows shows
  a notification when the count grows or returns to zero. Clicking it opens
  远程协助 with a stop action. No device ID or password is included.
  This requires an interactive panel or tray and Windows notifications.
- Installation uses the local profile first, then deployment overrides, then
  the bundled RustDesk.DefaultIdServer, RustDesk.DefaultRelayServer and
  RustDesk.DefaultKey in MCPanel.exe.config. With no profile or an invalid
  profile it uses the public servers. Six consecutive offline readings with
  zero sessions during installation also switch to public servers. Unknown
  status does not count as offline. The preferred profile is retained for
  manual retry. Running sessions are not subject to periodic failover.
- For a roll-out, fill `RustDesk.IdServer`, `RustDesk.RelayServer`,
  `RustDesk.ApiServer` and `RustDesk.Key` in `MCPanel.exe.config`. A machine
  without its own saved settings shows these values, and 安装 applies them.
  These keys are preserved across updates.
- Every setting MCPanel writes is read back from the running service, and a
  password change must be confirmed by the service, so a change the service
  did not take is reported as a failure instead of being saved. A cleared field
  falls back to the server compiled into the MCPanelRD build (none by default).
- `RustDesk.PackageUrl` is empty by default, which resolves the latest
  `MCPanelRD-x.y.z-<commit>-x86_64.zip` release of the fork on GitHub. The
  build is unsigned, so a SHA-256 is required (GitHub's asset digest, or the
  `.sha256` file published beside the zip). The elevated script copies the zip
  into an admin-only folder under Program Files and checks the hash again there
  before it unpacks and installs. Set a full http(s) URL to an MCPanelRD zip to
  use an intranet mirror; such a mirror is not hash-checked.
- Uninstalling MCPanel leaves MCPanelRD installed. Uninstall it from the page
  first if remote access should end.

## Environment download URLs

The published application reads environment package URLs from `MCPanel.exe.config` beside the executable. Edit the matching `Environment.*` values before the next installation; no rebuild is needed.

- `Environment.Iis.UrlRewriteUrl` — IIS URL Rewrite MSI. IIS itself is enabled through Windows features.
- `Environment.Nginx.PackageUrl` — Nginx package.
- `Environment.MySql.PackageUrl` — MySQL package.
- `Environment.SqlServer.Sql2025ExpressUrl`, `Sql2025EnterpriseDeveloperUrl`, `Sql2022ExpressUrl`, `Sql2017ExpressUrl`, `Sql2012ExpressX64Url`, `Sql2012ExpressX86Url`, `Sql2008ExpressX64Url`, and `Sql2008ExpressX86Url` — SQL Server installers for the supported editions and architectures.
- `Environment.Tomcat.PackageUrl` — Tomcat package.
- `Environment.Frp.PackageUrl` — FRP Windows amd64 download source. The default is the NJU `LatestRelease/` directory, without a versioned filename. Each installation resolves the latest stable release from GitHub, then downloads that version from the mirror with an official-download fallback. If the API is unavailable, MCPanel discovers the latest stable Windows amd64 ZIP in the mirror directory. Existing versioned URLs are updated dynamically; custom direct ZIP URLs must serve the resolved version. If neither source can establish the latest version, installation stops instead of reusing an older release. Caches, archive paths, and the installed version marker follow the resolved version; SHA-256 is checked when supplied by the official release. Starting or managing an installed client does not check for updates or download files.

Values must be full `http://` or `https://` URLs. MCPanel validates every catalog entry at startup and reports the exact missing or invalid keys. The installer refuses to start with an incomplete executable configuration instead of silently choosing a different package. Customized values are preserved when the application updates; the complete built-in catalog remains available for tests and explicit compatibility loading.

## Run

```powershell
dotnet run --project .\MCPanel.csproj
```

## Publish

```powershell
.\Publish-WinX64.ps1
```

The default release is written to `D:\MCPanel`; pass `-OutputDirectory` to
choose another location. The canonical list of top-level entries preserved by
publishing, packaging, and in-app replacement is maintained in
`deployment-layout.json`. Its `preservedAppSettingKeys` list also controls
configuration merging for both in-app updates and publishing into an existing
installation, including explicitly empty AI settings. Conflicting legacy download
cache entries are retained for inspection rather than deleted. Older `StoreData\Runtime`,
`StoreData\Downloads`, `StoreData\Tools`, and `StoreData\ProductIcons`
directories are migrated on startup.

## Nginx and MySQL uninstallation

Component uninstall runs in one elevated operation. Nginx stops the MCPanel
service/watchdog first, then uses the documented `nginx -s quit` and `-s stop`
signals for remaining processes in that installation. MySQL waits for Windows
SCM to report `Stopped` and for its server processes to exit before `SC DELETE
MySQL80`; a failed stop never triggers forced database termination or file removal.
Service handles are closed before waiting for deletion, including the Windows
"marked for deletion" case.

Only the identified component directory is removed. Cleanup handles read-only
temporary directories and files, retries transient locks, and repairs a denied
entry's permissions under administrator authority. Shared roots, other services,
other installations and junction targets are protected. A file lock is reported
with the component path so the uninstall can be retried after closing its owner.
MySQL uninstall deletes that component's data and configuration, as stated in
the confirmation dialog; back up databases before confirming.

References: [Nginx on Windows](https://nginx.org/en/docs/windows.html),
[MySQL Windows service removal](https://dev.mysql.com/doc/refman/8.0/en/windows-start-service.html),
[Windows service deletion and open handles](https://learn.microsoft.com/en-us/windows/win32/api/winsvc/nf-winsvc-deleteservice),
and [directory deletion requirements](https://learn.microsoft.com/en-us/dotnet/api/system.io.directory.delete).

## Public GitHub Release updates

Every time MCPanel starts (including the `--tray` logon start) it silently checks
for the latest public release. When a newer version exists, the package is
downloaded and verified in the background while a ring at the right end of the
status bar, next to the version number, shows the progress. When it is ready the
ring turns into an update button; clicking it applies the update right away
(Windows asks for administrator consent, then MCPanel restarts). Running product
downloads/installs finish first. Declining the consent prompt keeps the
downloaded update for another click. The **检查更新** link beside the version
number runs the same check on demand. Startup checks never show errors; they are
recorded in `StoreData\Work\suppressed-errors.log`. No GitHub login,
access token, or per-computer setup is required. The default public repository is
`vguangshen/MCPanel`; optional deployment overrides remain available through
`GitHubUpdateRepository` or the legacy HTTPS `UpdateManifestUrl` setting. Missing
update settings use the public project automatically. Previously saved update
credentials are no longer read or used.

The standard release path is automated by `.github/workflows/release.yml`. Update
`Version`, `FileVersion`, and `AssemblyVersion` in `MCPanel.csproj`, update
`RELEASE-NOTES.md`, then push a `main` commit whose message starts with
`Release MCPanel `. The workflow runs the full regression suite, performs the
Win-x64 publish, creates the versioned ZIP and SHA-256 sidecar, writes
`update-manifest.json`, and publishes the matching GitHub Release.

For a manual artifact build, read the version from the project instead of copying
a version number into documentation:

```powershell
$version = ([xml](Get-Content .\MCPanel.csproj -Raw)).Project.PropertyGroup.Version
.\Build-UpdatePackage.ps1 -Version $version -GitHubRelease -ReleaseNotes '修复说明'
```

Publish the ZIP, its `.sha256` sidecar, and `update-manifest.json` as assets of
the matching `v<version>` GitHub Release. MCPanel retrieves the release and assets
through the GitHub API anonymously over HTTPS, follows signed asset redirects,
and verifies the ZIP SHA-256 before any extraction or replacement.

## Recover an interrupted update

The updater prepares and merges the incoming program before changing installed
files. Unchanged dependencies stay in place even when another process has them
open. Changed files are checked for locks, replaced with a rename journal, and
rolled back individually on failure. `MCPanel.exe` stays present until the final
atomic executable replacement; rollback never deletes untouched dependencies.

Versions 1.3.58 through 1.3.60 run the updater from the installed version. For an
installation whose executable/configuration is already missing, download
[Restore-Update.ps1](https://github.com/vguangshen/MCPanel/releases/latest/download/Restore-Update.ps1)
from the latest public release and run it in administrator PowerShell:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$env:USERPROFILE\Downloads\Restore-Update.ps1" -InstallDirectory "D:\MCPanel"
```

It reads the latest public release manifest, downloads that exact version's
package, checks the manifest and sidecar SHA-256, and restores the
program, and preserves original settings from the installation or rollback
snapshot. Database/website data and rollback copies are retained. It never runs
the old online updater or stops component services. Close the interactive panel
from its tray menu first. If a changed program file is locked, recovery reports
the exact path before modifying installed files. Add `-WhatIf` for a preview.

For offline recovery, place the official ZIP and its matching `.zip.sha256`
sidecar together and add `-PackageFile 'C:\Downloads\MCPanel-1.3.66.zip'`.
