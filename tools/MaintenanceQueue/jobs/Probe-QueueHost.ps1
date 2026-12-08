# Read-only challenge response. No service, file, policy or product mutation.
param([Parameter(Mandatory)][ValidatePattern('^[a-f0-9]{32}$')][string]$Nonce)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
$process = [Diagnostics.Process]::GetCurrentProcess()
$pao = (Get-Command pao.exe -CommandType Application -ErrorAction Stop).Source
$helpText = @(& $pao help pwsh) -join "`n"
$paoExit = $LASTEXITCODE
if ($paoExit -ne 0 -or $helpText -notmatch '^PAO pwsh') { throw 'PAO CLI help probe failed.' }
[ordered]@{
    contract='pegasus.cerebral.maintenance-host-probe/1'; nonce=$Nonce
    pid=$PID; nativeStartUtc=$process.StartTime.ToUniversalTime().ToString('O'); sessionId=$process.SessionId
    userSid=$identity.User.Value; administrator=$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    localSystem=($identity.User.Value -eq 'S-1-5-18'); mainWindowHandle=$process.MainWindowHandle.ToInt64()
    pao=$pao; paoHelpExit=$paoExit; paoHelpOperation='pwsh'; utc=[DateTime]::UtcNow.ToString('O')
} | ConvertTo-Json -Depth 5
