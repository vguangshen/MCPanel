param(
    [Parameter(Mandatory = $true)][string]$InstallerFile,
    [Parameter(Mandatory = $true)][string]$PackageFile
)

$ErrorActionPreference = 'Stop'
$InstallerFile = [IO.Path]::GetFullPath($InstallerFile)
$PackageFile = [IO.Path]::GetFullPath($PackageFile)
$root = Join-Path ([IO.Path]::GetTempPath()) ('MCI-' + [Guid]::NewGuid().ToString('N').Substring(0, 10))
[IO.Directory]::CreateDirectory($root) | Out-Null

function Invoke-Setup([string]$Directory, [string]$Package = $PackageFile, [string]$Exe = $InstallerFile, [int]$ExpectedExitCode = 0, [string]$ExtraArguments = '') {
    $info = [Diagnostics.ProcessStartInfo]::new()
    $info.FileName = $Exe
    $log = Join-Path $root ([Guid]::NewGuid().ToString('N') + '.log')
    $info.Arguments = '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP- "/DIR=' + $Directory + '" "/PACKAGEFILE=' + $Package + '" "/LOG=' + $log + '" ' + $ExtraArguments
    $info.UseShellExecute = $false
    $process = [Diagnostics.Process]::Start($info)
    try {
        if (!$process.WaitForExit(90000)) { $process.Kill(); throw 'Native installer timed out.' }
        $exitCode = $process.ExitCode
    } finally { $process.Dispose() }
    if ($ExpectedExitCode -eq 0 -and $exitCode -ne 0) {
        if (Test-Path -LiteralPath $log) { Get-Content -LiteralPath $log -Tail 50 | Write-Host }
        throw ('Installer failed: ' + $exitCode)
    }
    if ($ExpectedExitCode -ne 0 -and $exitCode -eq 0) {
        if (Test-Path -LiteralPath $log) { Get-Content -LiteralPath $log -Tail 70 | Write-Host }
        throw ('Expected the installer to stop without modifying the application: ' + $Directory)
    }
    return $exitCode
}

function Invoke-RegisteredUninstall([string]$Directory, [bool]$ExpectSuccess = $true) {
    $registration = $null
    foreach ($id in @('{4877D128-D808-4B6B-B4CB-D4D0476F5275}_is1', 'MCPanel.Setup.IntegrationTest_is1')) {
        $key = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\' + $id
        $entry = Get-ItemProperty -LiteralPath $key -ErrorAction SilentlyContinue
        if ($entry -and $entry.InstallLocation.TrimEnd('\') -ieq $Directory.TrimEnd('\')) { $registration = $entry; break }
    }
    if (!$registration -or $registration.MCPanelUninstallProtocol -ne 2 -or $registration.UninstallString -notmatch '^"([^"]+)"\s+(.+)$') {
        throw 'Windows Settings is not registered to the complete MCPanel uninstaller.'
    }
    $info = [Diagnostics.ProcessStartInfo]::new()
    $info.FileName = $Matches[1]; $info.Arguments = $Matches[2] + ' -Silent'
    $info.WorkingDirectory = [IO.Path]::GetTempPath(); $info.UseShellExecute = $false
    $process = [Diagnostics.Process]::Start($info)
    try {
        if (!$process.WaitForExit(120000)) { $process.Kill(); throw 'Registered uninstall timed out.' }
        if (($process.ExitCode -eq 0) -ne $ExpectSuccess) { throw ('Unexpected complete uninstall exit code: ' + $process.ExitCode) }
    } finally { $process.Dispose() }
    if ($ExpectSuccess -and ((Test-Path -LiteralPath $Directory) -or (Test-Path -LiteralPath $key))) {
        throw 'Complete uninstall left its installation directory or Windows Settings entry.'
    }
}

try {
    $install = Join-Path $root '中文 安装'
    $null = Invoke-Setup $install
    $executable = Join-Path $install 'MCPanel.exe'
    $config = Join-Path $install 'MCPanel.exe.config'
    $uninstall = Join-Path $env:ProgramData 'MCPanel.Setup\MCPanel-Setup.exe'
    if (!(Test-Path -LiteralPath $executable) -or !(Test-Path -LiteralPath $uninstall)) { throw 'Fresh setup did not install both application and uninstaller.' }
    if (Test-Path -LiteralPath (Join-Path $install 'Maintenance\unins000.exe')) { throw 'The retired Inno Setup uninstaller is still installed.' }
    foreach ($shortcut in @((Join-Path ([Environment]::GetFolderPath('CommonPrograms')) 'MCPanel\MCPanel.lnk'), (Join-Path ([Environment]::GetFolderPath('CommonDesktopDirectory')) 'MCPanel.lnk'))) {
        if (!(Test-Path -LiteralPath $shortcut)) { throw ('Setup did not create its shortcut: ' + $shortcut) }
    }
    Write-Host 'Passed: MCPanel-Setup installs the real application into a Unicode path with spaces, with shortcuts and uninstaller, without starting the UI.'
    & (Join-Path $PSScriptRoot 'Verify-InstallerUI.ps1') -InstallerFile $InstallerFile -InstallDirectory (Join-Path $root 'preview')

    # Exercise the installed services through SCM, with no interactive panel process.
    $hostName = 'MCGoPanelHost'
    $apiName = 'MCGoPanelAccountApi'
    $panelHost = Get-CimInstance Win32_Service -Filter "Name='$hostName'"
    $apiService = Get-CimInstance Win32_Service -Filter "Name='$apiName'"
    if ($panelHost.StartMode -ne 'Auto' -or $panelHost.State -ne 'Running' -or
        (Get-Process -Id $panelHost.ProcessId).SessionId -ne 0) { throw 'The panel was not installed as a session-0 automatic service.' }
    if ($apiService.StartMode -ne 'Manual' -or $apiService.State -ne 'Stopped') { throw 'A fresh disabled API should remain offline.' }
    $fixture = Join-Path $install 'Tomcat\apache-tomcat-boot-test'
    if (Test-Path -LiteralPath $fixture) { throw 'Unexpected pre-existing Tomcat fixture.' }
    foreach ($directory in 'bin','conf') { [IO.Directory]::CreateDirectory((Join-Path $fixture $directory)) | Out-Null }
    [IO.File]::WriteAllText((Join-Path $fixture 'conf\server.xml'), '<Server/>')
    [IO.File]::WriteAllText((Join-Path $fixture 'bin\startup.bat'), '@echo service-started>"%CATALINA_BASE%\logs\boot-test.txt"', [Text.Encoding]::ASCII)
    $apiSettings = Join-Path $install 'AccountApi\account-api-settings.json'
    [IO.File]::WriteAllText($apiSettings, '{"Enabled":true}')
    $null = Invoke-Setup $install
    Restart-Service $hostName
    if (!(Test-Path -LiteralPath (Join-Path $fixture 'logs\boot-test.txt'))) { throw 'Tomcat startup script was not invoked in session 0.' }
    $apiService = Get-CimInstance Win32_Service -Filter "Name='$apiName'"
    if ($apiService.StartMode -ne 'Auto' -or $apiService.State -ne 'Running' -or
        (Get-Process -Id $apiService.ProcessId).SessionId -ne 0) { throw 'Enabled API is not an automatic session-0 service.' }
    Restart-Service $apiName
    $ini = [IO.File]::ReadAllText((Join-Path $install 'AccountApi\config.ini'))
    $secret = [regex]::Match($ini, '(?im)^SigningSecret=(.+)$').Groups[1].Value.Trim()
    $port = [regex]::Match($ini, '(?im)^Port=(\d+)').Groups[1].Value
    $timestamp = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
    $nonce = [Guid]::NewGuid().ToString('N')
    $payload = "$timestamp`n$nonce`nGET`n/health/live`n"
    $hmac = [Security.Cryptography.HMACSHA256]::new([Text.Encoding]::UTF8.GetBytes($secret))
    try { $signature = [Convert]::ToBase64String($hmac.ComputeHash([Text.Encoding]::UTF8.GetBytes($payload))).TrimEnd('=').Replace('+','-').Replace('/','_') }
    finally { $hmac.Dispose() }
    $headers = @{'X-MarchCenter-Timestamp'="$timestamp"; 'X-MarchCenter-Nonce'=$nonce; 'X-MarchCenter-Signature'=$signature}
    $live = Invoke-RestMethod "http://127.0.0.1:$port/health/live" -Headers $headers -TimeoutSec 10
    if (!$live.deviceId) { throw 'Session-0 Account API did not return the signed live response.' }
    if ($live.bindAddress -ne '0.0.0.0') { throw ('The fresh authenticated API did not bind to all interfaces: ' + $live.bindAddress) }
    [IO.File]::WriteAllText($apiSettings, '{"Enabled":false}')
    Stop-Service $apiName
    $fixturePath = [IO.Path]::GetFullPath($fixture)
    if ($fixturePath -ne [IO.Path]::Combine($install,'Tomcat','apache-tomcat-boot-test')) { throw 'Unexpected fixture path.' }
    Remove-Item -Recurse -Force -LiteralPath $fixturePath
    Write-Host 'Passed: SCM auto-start settings, session-0 Tomcat launch and authenticated Account API response.'

    [xml]$document = Get-Content -LiteralPath $config -Raw -Encoding UTF8
    $urlMigrations = Get-Content -LiteralPath (Join-Path $PSScriptRoot '..\Installer\download-url-migrations.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    foreach ($setting in $document.configuration.appSettings.add) {
        if ($setting.key -eq 'Environment.Tomcat.PackageUrl') { $setting.value = '保留原配置' }
        if ($setting.key -eq 'Environment.Iis.UrlRewriteUrl') { $setting.value = '' }
        foreach ($migration in $urlMigrations) {
            if ($setting.key -ieq $migration.Key) { $setting.value = $migration.PreviousUrl }
        }
        if ($setting.key -eq 'Environment.SqlServer.Sql2012ExpressX64Url') { $setting.value = 'https://custom.example.test/sql2012.exe?source=private' }
    }
    $document.Save($config)
    foreach ($name in @('StoreData', 'web', 'MySQL', 'Nginx', 'Diagnostics')) {
        $directory = Join-Path $install $name
        [IO.Directory]::CreateDirectory($directory) | Out-Null
        [IO.File]::WriteAllText((Join-Path $directory 'keep.txt'), $name)
    }
    $library = Join-Path $install 'System.Buffers.dll'
    $libraryBytes = [IO.File]::ReadAllBytes($library)
    $handle = [IO.File]::Open($library, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try { $null = Invoke-Setup $install } finally { $handle.Dispose() }
    [xml]$document = Get-Content -LiteralPath $config -Raw -Encoding UTF8
    if (($document.configuration.appSettings.add | Where-Object key -eq 'Environment.Tomcat.PackageUrl').value -ne '保留原配置') { throw 'Repair lost Unicode configuration settings.' }
    if (($document.configuration.appSettings.add | Where-Object key -eq 'Environment.Iis.UrlRewriteUrl').value -ne '') { throw 'Repair lost explicitly empty settings.' }
    foreach ($migration in $urlMigrations) {
        if (($document.configuration.appSettings.add | Where-Object key -eq $migration.Key).value -ne $migration.CurrentUrl) { throw "Repair preserved a retired SQL Server download URL: $($migration.Key)" }
    }
    if (($document.configuration.appSettings.add | Where-Object key -eq 'Environment.SqlServer.Sql2012ExpressX64Url').value -ne 'https://custom.example.test/sql2012.exe?source=private') { throw 'Repair replaced a custom SQL Server source.' }
    Write-Host 'Passed: repair preserves configuration and skips an unchanged DLL that remains open in another process.'
    Write-Host 'Passed: native repair migrates retired SQL Server defaults while retaining a custom download source.'

    $rollback = Join-Path $install 'StoreData\Updates\Rollback\Current'
    [IO.Directory]::CreateDirectory($rollback) | Out-Null
    [IO.File]::Copy($config, (Join-Path $rollback 'MCPanel.exe.config'))
    # Release the service image before deliberately damaging this test installation.
    Stop-Service $hostName
    [IO.File]::Delete($executable)
    [IO.File]::WriteAllText($config, '<configuration />')
    $null = Invoke-Setup $install
    [xml]$document = Get-Content -LiteralPath $config -Raw -Encoding UTF8
    if (($document.configuration.appSettings.add | Where-Object key -eq 'Environment.Tomcat.PackageUrl').value -ne '保留原配置') { throw 'Missing-EXE recovery did not prefer the original rollback configuration.' }
    Write-Host 'Passed: installer restores a missing executable and recovers original settings from the rollback snapshot.'

    $beforeConcurrent = (Get-FileHash -LiteralPath $executable -Algorithm SHA256).Hash
    $lockFile = Join-Path $install 'StoreData\Updates\apply-update.lock'
    $handle = [IO.File]::Open($lockFile, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    try { $null = Invoke-Setup $install -ExpectedExitCode 1 } finally { $handle.Dispose() }
    if ((Get-FileHash -LiteralPath $executable -Algorithm SHA256).Hash -ne $beforeConcurrent) { throw 'A concurrent updater lock did not protect the installation.' }
    [IO.File]::Delete($lockFile)
    Write-Host 'Passed: native setup honors the existing in-app update transaction lock.'

    $executableHash = (Get-FileHash -LiteralPath $executable -Algorithm SHA256).Hash
    $configBytes = [IO.File]::ReadAllBytes($config)
    # Release the service image before deliberately damaging this test installation.
    Stop-Service $hostName
    [IO.File]::WriteAllText($library, 'different locked library')
    $handle = [IO.File]::Open($library, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try { $null = Invoke-Setup $install -ExpectedExitCode 1 } finally { $handle.Dispose() }
    if ((Get-FileHash -LiteralPath $executable -Algorithm SHA256).Hash -ne $executableHash -or
        [Convert]::ToBase64String([IO.File]::ReadAllBytes($config)) -ne [Convert]::ToBase64String($configBytes)) { throw 'Locked changed DLL modified the existing executable or configuration.' }
    [IO.File]::WriteAllBytes($library, $libraryBytes)
    Write-Host 'Passed: a changed locked DLL stops setup before any application files are modified.'

    $corrupt = Join-Path $root 'corrupt.zip'
    [IO.File]::WriteAllText($corrupt, 'damaged package')
    $null = Invoke-Setup (Join-Path $root 'bad-package') -Package $corrupt -ExpectedExitCode 1
    if (Test-Path -LiteralPath (Join-Path $root 'bad-package\MCPanel.exe')) { throw 'Corrupt package was installed.' }
    $null = Invoke-Setup ([IO.Path]::GetPathRoot($root)) -ExpectedExitCode 1
    Write-Host 'Passed: invalid package hashes and drive-root targets are rejected.'

    & (Join-Path $PSScriptRoot 'Verify-InstallerUI.ps1') -UninstallRoot $install
    # Upgrade the legacy ARP entry through the exact headless startup migration.
    $registrationKey = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{4877D128-D808-4B6B-B4CB-D4D0476F5275}_is1'
    Set-ItemProperty -LiteralPath $registrationKey -Name UninstallString -Value ('"' + (Join-Path $install 'Maintenance\unins000.exe') + '"')
    $migration = Start-Process -FilePath $executable -ArgumentList '--register-uninstaller' -PassThru -Wait
    if ($migration.ExitCode -ne 0 -or (Get-ItemProperty -LiteralPath $registrationKey).UninstallString -notlike ('"' + $uninstall + '" /UNINSTALL*')) { throw 'Legacy online update did not migrate the uninstall entry.' }
    $migration.Dispose()
    Write-Host 'Passed: existing installations migrate their old Inno Setup uninstall entry to MCPanel-Setup after an online update.'

    $outside = Join-Path $root 'outside'
    [IO.Directory]::CreateDirectory($outside) | Out-Null
    [IO.File]::WriteAllText((Join-Path $outside 'keep.txt'), 'outside data')
    $link = Join-Path $install 'web\external-link'
    & cmd.exe /d /c ('mklink /J "' + $link + '" "' + $outside + '"') | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Unable to create outside-directory junction fixture.' }
    $readOnly = Join-Path $install 'Nginx\keep.txt'
    [IO.File]::SetAttributes($readOnly, [IO.FileAttributes]::ReadOnly)
    $handle = [IO.File]::Open((Join-Path $install 'StoreData\keep.txt'), [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try { Invoke-RegisteredUninstall $install $false } finally { $handle.Dispose() }
    if (!(Test-Path -LiteralPath $executable) -or !(Test-Path -LiteralPath (Join-Path $install 'Uninstall-MCPanel.ps1')) -or !(Test-Path -LiteralPath $registrationKey)) { throw 'A blocked uninstall removed the application or retry entry.' }
    Write-Host 'Passed: a locked data file blocks uninstall before removing the application, and preserves a usable retry entry.'
    # Exercise a running service whose executable is locked until SCM stops it.
    $serviceName = 'MCPanelFullUninstallTest' + [Guid]::NewGuid().ToString('N')
    $serviceRoot = Join-Path $install 'Runtime\UninstallFixture'
    [IO.Directory]::CreateDirectory($serviceRoot) | Out-Null
    $serviceSource = Join-Path $root 'UninstallService.cs'
    [IO.File]::WriteAllText($serviceSource, @'
using System.ServiceProcess;
class Fixture : ServiceBase {
    Fixture(string name) { ServiceName = name; }
    protected override void OnStart(string[] arguments) { }
    protected override void OnStop() { }
    static void Main(string[] arguments) { Run(new Fixture(arguments[0])); }
}
'@)
    $serviceExe = Join-Path $serviceRoot 'MCPanel.UninstallServiceFixture.exe'
    & (Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe') /nologo /target:winexe /reference:System.ServiceProcess.dll ('/out:' + $serviceExe) $serviceSource
    if ($LASTEXITCODE -ne 0) { throw 'Unable to compile running service uninstall fixture.' }
    & sc.exe create $serviceName binPath= ('"' + $serviceExe + '" ' + $serviceName) start= demand | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Unable to register running service uninstall fixture.' }
    & sc.exe start $serviceName | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Unable to start running service uninstall fixture.' }
    $run = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey('Software\Microsoft\Windows\CurrentVersion\Run')
    try { $run.SetValue('MCPanel', '"' + $executable + '" --tray') } finally { $run.Dispose() }
    $firewall = New-Object -ComObject HNetCfg.FwPolicy2
    $ruleName = 'MCPanel Uninstall Fixture ' + [Guid]::NewGuid().ToString('N')
    $rule = New-Object -ComObject HNetCfg.FWRule
    $rule.Name = $ruleName; $rule.ApplicationName = $serviceExe; $rule.Direction = 1; $rule.Action = 1; $rule.Enabled = $false
    $firewall.Rules.Add($rule)
    [void][Runtime.InteropServices.Marshal]::ReleaseComObject($rule)
    try {
        Invoke-RegisteredUninstall $install
        & sc.exe query $serviceName | Out-Null
        if ($LASTEXITCODE -ne 1060) { throw 'Complete uninstall left a managed service registered.' }
        $global:LASTEXITCODE = 0
        $run = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Software\Microsoft\Windows\CurrentVersion\Run')
        try { if ($run -and $run.GetValue('MCPanel')) { throw 'Complete uninstall left its startup entry.' } } finally { if ($run) { $run.Dispose() } }
        if (@($firewall.Rules | Where-Object Name -eq $ruleName).Count -gt 0) { throw 'Complete uninstall left its program firewall rule.' }
        foreach ($shortcut in @((Join-Path ([Environment]::GetFolderPath('CommonPrograms')) 'MCPanel\MCPanel.lnk'), (Join-Path ([Environment]::GetFolderPath('CommonDesktopDirectory')) 'MCPanel.lnk'))) {
            if (Test-Path -LiteralPath $shortcut) { throw ('Complete uninstall left its shortcut: ' + $shortcut) }
        }
    } finally {
        & sc.exe stop $serviceName 2>&1 | Out-Null
        & sc.exe delete $serviceName 2>&1 | Out-Null
        $global:LASTEXITCODE = 0
        try { $firewall.Rules.Remove($ruleName) } catch { }
        [void][Runtime.InteropServices.Marshal]::ReleaseComObject($firewall)
    }
    if ([IO.File]::ReadAllText((Join-Path $outside 'keep.txt')) -ne 'outside data') { throw 'Complete uninstall followed a junction outside the installation.' }
    Write-Host 'Passed: Windows Settings uninstall removes the complete installation directory, readonly data and registration, while preserving junction targets outside it.'

    & (Join-Path $PSScriptRoot 'Verify-InstallerPrerequisites.ps1') -PackageFile $PackageFile -CaseRoot $root
    $guiInstall = Join-Path $root 'uninstall-ui-completion'
    $null = Invoke-Setup $guiInstall
    & (Join-Path $PSScriptRoot 'Verify-InstallerUI.ps1') -UninstallRoot $guiInstall -CompleteUninstall
    if (Test-Path -LiteralPath $guiInstall) { throw 'The interactive uninstall button left the installation directory.' }
} finally {
    if (Test-Path -LiteralPath $root) {
        Get-ChildItem -LiteralPath $root -Directory -Recurse -Force | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint } | ForEach-Object { [IO.Directory]::Delete($_.FullName, $false) }
        Get-ChildItem -LiteralPath $root -File -Recurse -Force | ForEach-Object { $_.IsReadOnly = $false }
        Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction Continue
    }
}
