# Creates a current-user shortcut only. It does not launch or elevate anything.
param([string]$Desktop = [Environment]::GetFolderPath('Desktop'))
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$powerShell = 'C:\Program Files\PowerShell\7\pwsh.exe'
if (-not [IO.File]::Exists($powerShell)) { throw 'Installed PowerShell 7 is required.' }
$destination = Join-Path $Desktop 'Cerebral Maintenance Queue (Administrator).lnk'
if (Test-Path -LiteralPath $destination) { throw 'Shortcut already exists; refusing overwrite.' }
$shell = New-Object -ComObject WScript.Shell
$shortcut = $shell.CreateShortcut($destination)
$shortcut.TargetPath = $powerShell
$shortcut.Arguments = '-NoLogo -NoProfile -NoExit -File "C:\CodexProjects\Pegasus Cerebral\tools\MaintenanceQueue\Start-MaintenanceQueue.ps1"'
$shortcut.WorkingDirectory = 'C:\CodexProjects\Pegasus Cerebral'
$shortcut.Description = 'Human-started administrator maintenance queue; close monitor to stop intake.'
$shortcut.Save()
# Shell Link LinkFlags.RunAsUser (0x2000) is the Advanced > Run as administrator flag.
$bytes = [IO.File]::ReadAllBytes($destination)
if ([BitConverter]::ToUInt32($bytes,0) -ne 0x4c) { throw 'Unexpected Shell Link header.' }
$flags = [BitConverter]::ToUInt32($bytes,20) -bor 0x2000
[BitConverter]::GetBytes([uint32]$flags).CopyTo($bytes,20)
[IO.File]::WriteAllBytes($destination,$bytes)
$readback = $shell.CreateShortcut($destination)
[pscustomobject]@{ shortcut=$destination; target=$readback.TargetPath; arguments=$readback.Arguments; runAsAdministrator=([BitConverter]::ToUInt32([IO.File]::ReadAllBytes($destination),20) -band 0x2000) -ne 0; launched=$false } | ConvertTo-Json
