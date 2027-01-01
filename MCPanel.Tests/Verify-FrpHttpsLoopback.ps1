# Run only on a disposable GitHub-hosted Windows runner. This temporary
# sandbox changes hosts and trusts an ephemeral test CA, restored in finally.
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_OS -ne 'Windows') {
    throw 'FRP integration validation is restricted to the disposable Windows CI runner.'
}
$version = '0.72.0'
$assetName = ('frp_{0}_windows_amd64.zip' -f $version)
$release = Invoke-RestMethod -Uri "https://api.github.com/repos/fatedier/frp/releases/tags/v$version" -Headers @{ 'User-Agent' = 'MCPanel-CI' }
if ($release.tag_name -ne "v$version" -or $release.draft -or $release.prerelease) {
    throw 'Expected stable upstream FRP release was not available.'
}
$asset = @($release.assets | Where-Object { $_.name -eq $assetName })
if ($asset.Count -ne 1 -or $asset[0].digest -notmatch '^sha256:[0-9a-fA-F]{64}$') {
    throw 'Could not verify official FRP release asset digest.'
}
$expectedUrl = "https://github.com/fatedier/frp/releases/download/v$version/$assetName"
if ($asset[0].browser_download_url -ne $expectedUrl) { throw 'Unexpected FRP asset URL.' }
$root = Join-Path $env:RUNNER_TEMP ("mcpanel-frp-integration-" + [Guid]::NewGuid().ToString('N'))
$hosts = Join-Path $env:WINDIR 'System32\drivers\etc\hosts'
$originalHosts = [IO.File]::ReadAllBytes($hosts)
try {
    New-Item -ItemType Directory -Path $root | Out-Null
    $zip = Join-Path $root $assetName
    Invoke-WebRequest -Uri $expectedUrl -OutFile $zip
    if ((Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash -ine $asset[0].digest.Substring(7)) {
        throw 'FRP release SHA-256 mismatch.'
    }
    Expand-Archive -LiteralPath $zip -DestinationPath $root
    $env:MCPANEL_FRP_LOOPBACK_BIN = Join-Path $root ('frp_{0}_windows_amd64' -f $version)
    [IO.File]::AppendAllText($hosts, [Environment]::NewLine + '127.0.0.1 mcpanel-https.test' + [Environment]::NewLine, [Text.Encoding]::ASCII)
    & ipconfig /flushdns | Out-Null
    & dotnet test MCPanel.Tests/MCPanel.Tests.csproj --configuration Release --framework net462 --no-build --filter 'TestCategory=FrpLoopbackIntegration' --logger 'console;verbosity=normal'
    if ($LASTEXITCODE -ne 0) { throw 'Real FRP loopback integration validation failed.' }
    # Share only the verified binaries with the next test in this disposable job.
    $combined = Join-Path $env:RUNNER_TEMP ('mcgo-combined-' + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $combined | Out-Null
    foreach ($binary in 'frps.exe','frpc.exe') {
        Copy-Item -LiteralPath (Join-Path $env:MCPANEL_FRP_LOOPBACK_BIN $binary) -Destination $combined
    }
    "MCPANEL_COMBINED_FRP=$combined" | Out-File -FilePath $env:GITHUB_ENV -Append -Encoding utf8
}
finally {
    [IO.File]::WriteAllBytes($hosts, $originalHosts)
    & ipconfig /flushdns | Out-Null
    Remove-Item Env:MCPANEL_FRP_LOOPBACK_BIN -ErrorAction SilentlyContinue
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
}
