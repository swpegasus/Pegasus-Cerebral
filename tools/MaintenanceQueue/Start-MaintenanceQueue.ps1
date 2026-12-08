#requires -Version 7.4
param(
    [string]$Root = 'C:\CodexProjects\Pegasus Cerebral\MaintenanceQueue',
    [string]$SubmitterSid = 'S-1-5-21-1064206094-724938797-970556320-1001',
    [ValidateRange(1,16)][int]$MaximumParallel = 4,
    [switch]$CheckElevation
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
$elevated = $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if ($CheckElevation) {
    [pscustomobject]@{ administrator=$elevated; userSid=$identity.User.Value; localSystem=($identity.User.Value -eq 'S-1-5-18'); action= $(if ($elevated) {'Administrator token verified.'} else {'Run Cerebral Maintenance Queue (Administrator) from the desktop and accept Windows UAC.'}) } | ConvertTo-Json
    return
}
if (-not $elevated) {
    Write-Host 'Administrator elevation is required. No jobs were accepted.' -ForegroundColor Yellow
    throw 'Run Cerebral Maintenance Queue (Administrator) from the desktop and accept Windows UAC, or use PowerShell: Run as administrator.'
}
if ($identity.User.Value -eq 'S-1-5-18') { throw 'Launch in the signed-in administrator session, not LocalSystem.' }
Write-Host 'Elevation verified: this monitor has an Administrator token.' -ForegroundColor Green
Import-Module (Join-Path $PSScriptRoot 'Queue.psm1') -Force
$hostState = $null
try {
    $hostState = Initialize-Queue -Root $Root -UserSid $SubmitterSid -PowerShell (Join-Path $PSHOME 'pwsh.exe') -Source $PSScriptRoot -Secure
    Write-Host "Maintenance queue accepting jobs: $Root"
    Write-Host 'Submitted scripts run as administrator. Keep this window open; Ctrl+C stops intake.'
    Write-Host 'Pending jobs survive downtime; accepted/interrupted work is never replayed.'
    while ($true) {
        if (Test-Path -LiteralPath (Join-Path $Root "incoming\$($hostState.Session).stop")) { break }
        Receive-QueueJobs $hostState $MaximumParallel
        foreach ($event in @(Get-QueueDisplayEvents $hostState)) {
            $colour = if ($event.stream -eq 'stderr') { 'Red' } elseif ($event.stream -eq 'status') { 'Cyan' } else { 'Gray' }
            Write-Host ("[{0:HH:mm:ss}] [{1}] [{2}] {3}" -f [DateTime]::Now, $event.id.Substring(0,8), $event.stream, $event.text) -ForegroundColor $colour
        }
        if (Test-Path -LiteralPath (Join-Path $Root "incoming\$($hostState.Session).stop")) { break }
        Start-Sleep -Milliseconds 500
    }
} finally {
    if ($hostState) {
        $session = Read-QueueJson (Join-Path $Root 'session.json')
        $session.state = 'stopped'
        Write-QueueJson (Join-Path $Root 'session.json') $session
        $hostState.Lock.Dispose()
        Write-Host 'Intake stopped. Independent jobs were not killed; retain running evidence.'
    }
}
