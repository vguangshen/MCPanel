# Real nginx + Tomcat validation of shared-domain subdirectory routing.
# Runs entirely on loopback in temporary directories: no hosts file, trust
# store, Windows service or system setting is changed. Official archives are
# verified (Tomcat SHA-512, Temurin SHA-256) before extraction.
# Use -BundleRoot to reuse an existing folder containing nginx\*, tomcat\* and jdk\*.
param([string]$BundleRoot)
$ErrorActionPreference = 'Stop'

$nginxVersion = '1.31.11'
$tomcatVersion = '9.0.125'
$ownsBundle = [string]::IsNullOrWhiteSpace($BundleRoot)
if ($ownsBundle) {
    $tempRoot = if ($env:RUNNER_TEMP) { $env:RUNNER_TEMP } else { [IO.Path]::GetTempPath() }
    $BundleRoot = Join-Path $tempRoot ('mcpanel-nginx-tomcat-' + [Guid]::NewGuid().ToString('N'))
}

function Get-Verified([string]$Name, [string]$Url, [string]$Algorithm, [string]$Expected) {
    $folder = Join-Path $BundleRoot ('dl-' + $Name)
    New-Item -ItemType Directory -Force -Path $folder | Out-Null
    $file = Join-Path $folder ([IO.Path]::GetFileName(([Uri]$Url).AbsolutePath).Replace('%2B', '+'))
    Invoke-WebRequest -UseBasicParsing -Uri $Url -OutFile $file
    if ($Expected -and (Get-FileHash -LiteralPath $file -Algorithm $Algorithm).Hash -ine $Expected) {
        throw "$Name archive checksum mismatch."
    }
    Expand-Archive -LiteralPath $file -DestinationPath (Join-Path $BundleRoot $Name) -Force
}

try {
    if ($ownsBundle) {
        Get-Verified 'nginx' "https://nginx.org/download/nginx-$nginxVersion.zip" SHA256 1913C83D49159B2624106DA6337095D34D835056CE585B91DD3AA76178F16538
        $tomcatZip = "apache-tomcat-$tomcatVersion-windows-x64.zip"
        $tomcatUrl = "https://archive.apache.org/dist/tomcat/tomcat-9/v$tomcatVersion/bin/$tomcatZip"
        $tomcatSha = ((Invoke-WebRequest -UseBasicParsing -Uri "$tomcatUrl.sha512").Content -split '\s+')[0]
        Get-Verified 'tomcat' $tomcatUrl 'SHA512' $tomcatSha
        $jdk = @(Invoke-RestMethod 'https://api.adoptium.net/v3/assets/latest/17/hotspot?architecture=x64&image_type=jdk&os=windows&vendor=eclipse')[0].binary.package
        if ($jdk.link -notmatch '^https://github\.com/adoptium/temurin17-binaries/releases/download/' -or $jdk.checksum -notmatch '^[0-9a-fA-F]{64}$') {
            throw 'Unexpected Temurin release metadata.'
        }
        Get-Verified 'jdk' $jdk.link 'SHA256' $jdk.checksum
    }
    $env:MCPANEL_NGINX_TOMCAT_ROOT = $BundleRoot
    & dotnet test MCPanel.Tests/MCPanel.Tests.csproj --configuration Release --framework net462 --no-build --filter 'TestCategory=NginxTomcatIntegration' --logger 'console;verbosity=detailed'
    if ($LASTEXITCODE -ne 0) { throw 'Real nginx + Tomcat subdirectory validation failed.' }
}
finally {
    Remove-Item Env:MCPANEL_NGINX_TOMCAT_ROOT -ErrorAction SilentlyContinue
    if ($ownsBundle -and (Test-Path -LiteralPath $BundleRoot)) { Remove-Item -LiteralPath $BundleRoot -Recurse -Force }
}
