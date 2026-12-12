namespace MCPanel;

/// <summary>
/// Shared by both elevated IIS binding paths. Grants Modify, only within the
/// managed site's own directory and keeping existing ACLs, to the actual pool
/// identity, IIS_IUSRS and IUSR (S-1-5-17). Legacy ASP.NET products often impersonate
/// (&lt;identity impersonate="true"/&gt;), so their setup pages write web.config
/// as the anonymous user IUSR rather than the pool identity; IUSR used to
/// write through "Authenticated Users" inherited from the drive, which the
/// hardened install root no longer passes down.
/// </summary>
internal static class ManagedIisPermissionsScript
{
    internal const string Functions = """
        function Grant-McPanelIisProductAccess($managedRoot, $productRoot, $poolName, $appcmd) {
            $root = [IO.Path]::GetFullPath($managedRoot).TrimEnd('\', '/')
            $path = [IO.Path]::GetFullPath($productRoot).TrimEnd('\', '/')
            if (!$path.StartsWith($root + '\', [StringComparison]::OrdinalIgnoreCase)) { return }
            $downloads = Join-Path $root '.downloads'
            if ($path.Equals($downloads, [StringComparison]::OrdinalIgnoreCase) -or
                $path.StartsWith($downloads + '\', [StringComparison]::OrdinalIgnoreCase)) { return }

            $failure = @{ Path = $path; Account = ''; Mask = 0 }
            trap {
                $reason = $_.Exception.Message
                try {
                    $report = [IO.File]::Open($PSCommandPath + '.acl-error', [IO.FileMode]::CreateNew, [IO.FileAccess]::Write)
                    try {
                        $data = [Text.Encoding]::UTF8.GetBytes((@($failure.Path, $failure.Account, $failure.Mask, $reason) -join "`n"))
                        $report.Write($data, 0, $data.Length)
                    } finally { $report.Dispose() }
                } catch { }
                throw $reason
            }
            $directory = Get-Item -LiteralPath $path -Force -ErrorAction Stop
            if (!$directory.PSIsContainer) { throw ('网站目录不存在：' + $path) }
            for ($ancestor = $directory; $ancestor; $ancestor = $ancestor.Parent) {
                if (($ancestor.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                    throw ('拒绝通过重解析点修改网站目录权限：' + $ancestor.FullName)
                }
            }
            $identityType = [string](& $appcmd list apppool "$poolName" /text:processModel.identityType)
            if ($LASTEXITCODE -ne 0) { throw ('无法读取应用程序池身份：' + $poolName) }
            switch ($identityType.Trim()) {
                'LocalSystem' { $sid = 'S-1-5-18' }
                'LocalService' { $sid = 'S-1-5-19' }
                'NetworkService' { $sid = 'S-1-5-20' }
                'ApplicationPoolIdentity' {
                    $account = New-Object System.Security.Principal.NTAccount -ArgumentList ('IIS AppPool\' + $poolName)
                    $sid = $account.Translate([System.Security.Principal.SecurityIdentifier]).Value
                }
                'SpecificUser' {
                    $name = [string](& $appcmd list apppool "$poolName" /text:processModel.userName)
                    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($name)) { throw ('无法读取应用程序池账户：' + $poolName) }
                    if ($name.StartsWith('.\')) { $name = $env:COMPUTERNAME + '\' + $name.Substring(2) }
                    $account = New-Object System.Security.Principal.NTAccount -ArgumentList $name
                    $sid = $account.Translate([System.Security.Principal.SecurityIdentifier]).Value
                }
                default { throw ('未知的 IIS 应用程序池身份：' + $identityType) }
            }

            $accounts = foreach ($value in (@($sid, 'S-1-5-17', 'S-1-5-32-568') | Select-Object -Unique)) {
                New-Object System.Security.Principal.SecurityIdentifier -ArgumentList $value
            }
            function Set-McPanelIisAcl($item) {
                $failure.Path = $item.FullName
                if (([IO.File]::GetAttributes($item.FullName) -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                    throw ('拒绝修改重解析点权限：' + $item.FullName)
                }
                $acl = $item.GetAccessControl()
                $required = [Security.AccessControl.FileSystemRights]::Modify
                $inheritance = [Security.AccessControl.InheritanceFlags]::None
                if ($item -is [IO.DirectoryInfo]) {
                    $required = $required -bor [Security.AccessControl.FileSystemRights]::DeleteSubdirectoriesAndFiles
                    $inheritance = [Security.AccessControl.InheritanceFlags]::ContainerInherit -bor [Security.AccessControl.InheritanceFlags]::ObjectInherit
                }
                $rules = $acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier])
                $changed = $false
                foreach ($identity in $accounts) {
                    $present = $false
                    foreach ($rule in $rules) {
                        if (!$rule.IdentityReference.Equals($identity)) { continue }
                        if ($rule.AccessControlType -eq [Security.AccessControl.AccessControlType]::Deny) {
                            if (($rule.PropagationFlags -band [Security.AccessControl.PropagationFlags]::InheritOnly) -eq 0 -and
                                ($rule.FileSystemRights -band $required) -ne 0) {
                                $failure.Account = $identity.Value
                                $failure.Mask = [int]($rule.FileSystemRights -band $required)
                                throw 'Windows 访问控制规则明确拒绝了该账户的权限。'
                            }
                        } elseif (($rule.FileSystemRights -band $required) -eq $required -and
                            ($rule.InheritanceFlags -band $inheritance) -eq $inheritance -and
                            $rule.PropagationFlags -eq [Security.AccessControl.PropagationFlags]::None) {
                            $present = $true
                        }
                    }
                    if (!$present) {
                        $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule -ArgumentList $identity,$required,$inheritance,([Security.AccessControl.PropagationFlags]::None),([Security.AccessControl.AccessControlType]::Allow)))
                        $changed = $true
                    }
                }
                if (!$changed) { return }
                if (([IO.File]::GetAttributes($item.FullName) -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                    throw ('拒绝修改重解析点权限：' + $item.FullName)
                }
                $item.SetAccessControl($acl)
            }
            Set-McPanelIisAcl $directory
            $pending = New-Object 'System.Collections.Generic.Stack[System.IO.DirectoryInfo]'
            $pending.Push($directory)
            while ($pending.Count -gt 0) {
                $current = $pending.Pop()
                if (([IO.File]::GetAttributes($current.FullName) -band [IO.FileAttributes]::ReparsePoint) -ne 0) { continue }
                $failure.Path = $current.FullName
                foreach ($item in (Get-ChildItem -LiteralPath $current.FullName -Force -ErrorAction Stop)) {
                    if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { continue }
                    Set-McPanelIisAcl $item
                    if ($item.PSIsContainer) { $pending.Push($item) }
                }
            }
        }
        """;
}
