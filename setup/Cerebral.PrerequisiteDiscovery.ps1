# Shared by the selection page and offline installation, including post-install checks.
# Discovery reads machine metadata only. Never execute a program found on PATH.
function Get-CerebralMachineValue([string]$Subkey, [string]$Name, [string]$View = 'Registry64') {
    $base = [Microsoft.Win32.RegistryKey]::OpenBaseKey('LocalMachine', $View)
    try {
        $key = $base.OpenSubKey($Subkey, $false)
        if ($null -eq $key) { return }
        try { return $key.GetValue($Name, $null, 'DoNotExpandEnvironmentNames') }
        finally { $key.Dispose() }
    } finally { $base.Dispose() }
}

function Test-CerebralLocalPath([string]$Path) {
    if ($Path -notmatch '^[A-Za-z]:\\' -or $Path.Substring(3) -match '[:*?"<>|%/]|(^|\\)\.\.?(\\|$)') { return $false }
    try {
        if ([IO.DriveInfo]::new($Path.Substring(0,3)).DriveType -ne 'Fixed') { return $false }
        $current = [IO.Path]::GetPathRoot($Path)
        foreach ($part in $Path.Substring(3).Split('\')) {
            if (-not $part) { continue }
            $current = [IO.Path]::Combine($current, $part)
            if ([IO.File]::GetAttributes($current) -band [IO.FileAttributes]::ReparsePoint) { return $false }
        }
        return $true
    } catch { return $false }
}

function Find-CerebralVersionDirectory([string]$Root, [string[]]$Files, [int]$Major = 10) {
    if (-not (Test-CerebralLocalPath $Root)) { return }
    $versions = Get-ChildItem -LiteralPath $Root -Directory -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -match '^\d+\.\d+\.\d+$' -and ($Major -eq 0 -or $_.Name.StartsWith("$Major.")) } |
        Sort-Object { [version]$_.Name } -Descending
    foreach ($version in $versions) {
        $valid = $true
        foreach ($file in $Files) {
            $item = [IO.Path]::Combine($version.FullName, $file)
            if (-not (Test-CerebralLocalPath $item) -or -not [IO.File]::Exists($item)) { $valid = $false; break }
        }
        if ($valid) { return $version.Name }
    }
}

function Get-CerebralDotnetSdkVersion {
    # Match the x64 apphosts' Global lookup. A PATH-only SDK cannot supply
    # their frameworks. A registered, incomplete root must not be masked.
    $root = Get-CerebralMachineValue 'SOFTWARE\dotnet\Setup\InstalledVersions\x64' 'InstallLocation' 'Registry32'
    if ([string]::IsNullOrWhiteSpace($root)) { $root = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'dotnet' }
    if (-not (Test-CerebralLocalPath $root)) { return }
    $hostPath = Join-Path $root 'dotnet.exe'
    if (-not (Test-CerebralLocalPath $hostPath) -or -not [IO.File]::Exists($hostPath)) { return }
    $fxr = Find-CerebralVersionDirectory (Join-Path $root 'host\fxr') @('hostfxr.dll') 0
    if (-not $fxr -or [version]$fxr -lt [version]'10.0.0') { return }
    foreach ($framework in 'Microsoft.NETCore.App','Microsoft.WindowsDesktop.App','Microsoft.AspNetCore.App') {
        $binary = switch ($framework) {
            'Microsoft.NETCore.App' { 'coreclr.dll' }
            'Microsoft.WindowsDesktop.App' { 'PresentationFramework.dll' }
            'Microsoft.AspNetCore.App' { 'Microsoft.AspNetCore.dll' }
        }
        if (-not (Find-CerebralVersionDirectory (Join-Path $root "shared\$framework") @("$framework.deps.json",$binary))) { return }
    }
    Find-CerebralVersionDirectory (Join-Path $root 'sdk') @('dotnet.dll','dotnet.runtimeconfig.json','MSBuild.dll')
}

function Get-CerebralMachineSearchDirectories {
    $raw = [string](Get-CerebralMachineValue 'SYSTEM\CurrentControlSet\Control\Session Manager\Environment' 'Path')
    foreach ($item in $raw.Split(';')) {
        $path = $item.Trim().Trim('"')
        if ($path -match '^%(ProgramFiles|ProgramW6432|ProgramFiles\(x86\)|SystemRoot|windir|SystemDrive)%(\\.*)?$') {
            $suffix = $Matches[2]
            $prefix = switch ($Matches[1]) {
                'ProgramFiles(x86)' { [Environment]::GetFolderPath('ProgramFilesX86') }
                'SystemRoot' { [Environment]::GetFolderPath('Windows') }
                'windir' { [Environment]::GetFolderPath('Windows') }
                'SystemDrive' { [IO.Path]::GetPathRoot([Environment]::SystemDirectory).TrimEnd('\') }
                default { [Environment]::GetFolderPath('ProgramFiles') }
            }
            $path = $prefix + $suffix
        }
        if (Test-CerebralLocalPath $path) { $path }
    }
}

function Get-CerebralPrerequisite([string]$Id) {
    $pf = [Environment]::GetFolderPath('ProgramFiles')
    $x86 = [Environment]::GetFolderPath('ProgramFilesX86')
    if ($Id -eq 'dotnet-sdk') {
        $value = Get-CerebralDotnetSdkVersion
        return [pscustomobject]@{ Present=[bool]$value; Version=$value }
    }
    if ($Id -eq 'vc-redist') {
        $key = 'SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64'
        $ready = (Get-CerebralMachineValue $key 'Installed') -eq 1
        return [pscustomobject]@{ Present=$ready; Version=(Get-CerebralMachineValue $key 'Version') }
    }

    $default = switch ($Id) {
        'powershell' { "$pf\PowerShell\7\pwsh.exe" }
        'git' { "$pf\Git\cmd\git.exe" }
        'node' { "$pf\nodejs\node.exe" }
        'python' { "$pf\Python314\python.exe" }
        'sevenzip' { "$pf\7-Zip\7z.exe" }
        'nsis' { "$x86\NSIS\makensis.exe" }
        'vs-buildtools' { "$pf\Microsoft Visual Studio\2026\BuildTools\MSBuild\Current\Bin\MSBuild.exe" }
        'wsl' { "$pf\WSL\wsl.exe" }
        default { return }
    }
    $name = [IO.Path]::GetFileName($default)
    $paths = @(
        $default
        if ($Id -eq 'vs-buildtools') {
            # The VS layout year and the registered product major can differ.
            foreach ($pfRoot in $pf,$x86) {
                $vs = Join-Path $pfRoot 'Microsoft Visual Studio'
                if (-not (Test-CerebralLocalPath $vs)) { continue }
                foreach ($dir in Get-ChildItem -LiteralPath $vs -Directory -ErrorAction SilentlyContinue) {
                    if ($dir.Name -match '^\d+$') {
                        [IO.Path]::Combine($dir.FullName,'BuildTools\MSBuild\Current\Bin\MSBuild.exe')
                    }
                }
            }
        }
        foreach ($view in 'Registry64','Registry32') {
            $app = Get-CerebralMachineValue "SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\$name" '' $view
            if ($app -is [string]) { $app.Trim('"') }
        }
        foreach ($folder in Get-CerebralMachineSearchDirectories) {
            # The Windows inbox WSL launcher alone does not prove package installation.
            if ($Id -eq 'wsl' -and $folder.TrimEnd('\') -ieq [Environment]::SystemDirectory) { continue }
            [IO.Path]::Combine($folder,$name)
            if ($Id -eq 'python') { [IO.Path]::Combine($folder,'python3.exe') }
        }
    )
    foreach ($path in $paths) {
        if (-not (Test-CerebralLocalPath $path) -or -not [IO.File]::Exists($path)) { continue }
        $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($path)
        $version = if ($info.ProductVersion) { $info.ProductVersion } else { $info.FileVersion }
        if ($Id -eq 'git') { $version = $version -replace '\.windows\.', '.' }
        if ($Id -eq 'nsis' -and -not $version) {
            # The NSIS launcher can lack a version resource.
            if ([IO.File]::Exists((Join-Path ([IO.Path]::GetDirectoryName($path)) 'Bin\makensis.exe'))) {
                return [pscustomobject]@{ Present=$true; Version=$null }
            }
        }
        if ($version -notmatch '^\d+(\.\d+){0,4}') { continue }
        return [pscustomobject]@{ Present=$true; Version=$Matches[0] }
    }
    return [pscustomobject]@{ Present=$false; Version=$null }
}
