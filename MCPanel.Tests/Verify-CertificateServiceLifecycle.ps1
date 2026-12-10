# Exercise the actual service host under SCM on a fresh, isolated runner.
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_OS -ne 'Windows') {
    throw 'Certificate service lifecycle test is restricted to disposable Windows CI.'
}
$name = 'MCPanelCertificate'
if (Get-Service -Name $name -ErrorAction SilentlyContinue) { throw 'Refusing to replace an existing certificate service.' }
$root = Join-Path $env:RUNNER_TEMP ('mcpanel-certificate-service-' + [Guid]::NewGuid().ToString('N'))
$registered = $false
try {
    New-Item -ItemType Directory -Path $root | Out-Null
    Copy-Item -Path '.\bin\Release\net462\*' -Destination $root -Recurse -Force
    $exe = Join-Path $root 'MCPanel.exe'
    if (!(Test-Path -LiteralPath $exe -PathType Leaf)) { throw 'Missing service executable.' }

    $admins = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
    $system = [Security.Principal.SecurityIdentifier]::new('S-1-5-18')
    $acl = [Security.AccessControl.DirectorySecurity]::new()
    $acl.SetOwner($admins)
    $acl.SetAccessRuleProtection($true, $false)
    foreach ($sid in @($admins, $system)) {
        $rule = [Security.AccessControl.FileSystemAccessRule]::new(
            $sid, [Security.AccessControl.FileSystemRights]::FullControl,
            [Security.AccessControl.InheritanceFlags]'ContainerInherit, ObjectInherit',
            [Security.AccessControl.PropagationFlags]::None,
            [Security.AccessControl.AccessControlType]::Allow)
        $acl.AddAccessRule($rule)
    }
    Set-Acl -LiteralPath $root -AclObject $acl

    $image = '"' + $exe + '" --certificate-service "' + $root + '"'
    New-Service -Name $name -BinaryPathName $image -DisplayName 'MCPanel CI certificate service' -StartupType Manual | Out-Null
    $registered = $true
    Start-Service -Name $name
    (Get-Service -Name $name).WaitForStatus('Running', [TimeSpan]::FromSeconds(45))
    $running = Get-CimInstance Win32_Service -Filter "Name='$name'"
    if ($running.StartName -ne 'LocalSystem' -or $running.ProcessId -le 0) { throw 'Expected SCM LocalSystem service process.' }
    if ((Get-Process -Id $running.ProcessId).SessionId -ne 0) { throw 'Certificate service must run without an interactive desktop.' }
    $store = Join-Path $root 'StoreData\Certificates'
    if (!(Test-Path -LiteralPath $store -PathType Container)) { throw 'Service did not initialize the certificate store.' }
    $storeAcl = Get-Acl -LiteralPath $store
    if (!$storeAcl.AreAccessRulesProtected) { throw 'Certificate store ACL inherits broad permissions.' }
    foreach ($rule in $storeAcl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier])) {
        if ($rule.AccessControlType -eq 'Allow' -and $rule.IdentityReference.Value -notin @('S-1-5-32-544', 'S-1-5-18')) {
            throw 'Unexpected access to certificate store.'
        }
    }
    $env:MCPANEL_CERTIFICATE_SERVICE_TEST_ROOT = $root
    try {
        & dotnet test MCPanel.Tests/MCPanel.Tests.csproj --configuration Release --framework net462 --no-build --filter 'TestCategory=CertificateServiceIntegration' --logger 'console;verbosity=normal'
        if ($LASTEXITCODE -ne 0) { throw 'Certificate service upgrade suspend/resume integration failed.' }
    }
    finally {
        Remove-Item Env:MCPANEL_CERTIFICATE_SERVICE_TEST_ROOT -ErrorAction SilentlyContinue
    }
    Stop-Service -Name $name
    (Get-Service -Name $name).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
    Start-Service -Name $name
    (Get-Service -Name $name).WaitForStatus('Running', [TimeSpan]::FromSeconds(45))
    Stop-Service -Name $name
    (Get-Service -Name $name).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
    Write-Host 'Passed: real Windows SCM start, stop, restart, LocalSystem/session-0 and private store ACL.'
}
finally {
    if ($registered) {
        Stop-Service -Name $name -ErrorAction SilentlyContinue
        & sc.exe delete $name | Out-Null
        if ($LASTEXITCODE -ne 0) { Write-Warning 'CI certificate service cleanup did not complete.' }
    }
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
}
