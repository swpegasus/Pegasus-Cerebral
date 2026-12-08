# Disposable filesystem recovery with synthetic acceptance markers. No OS job launch.
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$module=Import-Module (Join-Path $PSScriptRoot 'Queue.psm1') -Force -PassThru
$fixture=Join-Path 'C:\CodexProjects\Pegasus Cerebral\.tmp' "maintenance-recovery-$([guid]::NewGuid().ToString('N'))"
[void][IO.Directory]::CreateDirectory($fixture)
$payload=Join-Path $fixture 'payload.ps1'
[IO.File]::WriteAllText($payload,"throw 'Recovery unit test must not execute.'")
$state=$null
try {
    $root=Join-Path $fixture 'queue'
    $state=Initialize-Queue -Root $root -UserSid ([Security.Principal.WindowsIdentity]::GetCurrent().User.Value) -PowerShell (Join-Path $PSHOME 'pwsh.exe') -Source $PSScriptRoot
    $pending=Submit-QueueJob -Root $root -Script $payload -WorkingDirectory $fixture
    $accepted=Submit-QueueJob -Root $root -Script $payload -WorkingDirectory $fixture
    $uncertain=Submit-QueueJob -Root $root -Script $payload -WorkingDirectory $fixture
    foreach ($job in @($pending,$accepted,$uncertain)) { [IO.Directory]::Move($job.incoming,(Join-Path $root "host\claim-$($job.id)")) }
    Write-QueueJson (Join-Path $root "archive\seen-$($accepted.id).json") @{ id=$accepted.id }
    [void][IO.Directory]::CreateDirectory((Join-Path $root "running\$($uncertain.id)"))
    [void][IO.Directory]::CreateDirectory((Join-Path $root "host\seal-$($pending.id)"))
    $state.Lock.Dispose(); $state=$null
    $state=Initialize-Queue -Root $root -UserSid ([Security.Principal.WindowsIdentity]::GetCurrent().User.Value) -PowerShell (Join-Path $PSHOME 'pwsh.exe') -Source $PSScriptRoot
    & $module { param($s) Recover-QueueClaims $s } $state
    if (-not (Test-Path -LiteralPath $pending.incoming)) { throw 'Never-accepted claim not recovered.' }
    if (-not (Test-Path -LiteralPath (Join-Path $root "host\claim-$($accepted.id)")) -or (Test-Path -LiteralPath $accepted.incoming)) { throw 'Accepted claim was replayed.' }
    if (-not (Test-Path -LiteralPath (Join-Path $root "host\claim-$($uncertain.id)")) -or (Test-Path -LiteralPath $uncertain.incoming)) { throw 'Published uncertain claim was replayed.' }
    if (@(Get-ChildItem -LiteralPath (Join-Path $root 'archive') -Directory -Filter 'recovered-seal-*').Count -ne 1) { throw 'Unused seal not preserved.' }
    $report=@{ passed=$true; tier='disposable filesystem with synthetic acceptance/publication state'; neverAcceptedRecovered=$true; acceptedExcluded=$true; publishedUncertainExcluded=$true; unusedSealPreserved=$true; actualProcessLaunches=0; fixture=$fixture }
    Write-QueueJson (Join-Path $fixture 'qualification.json') $report
    $report | ConvertTo-Json -Depth 5
} finally { if ($state) { $state.Lock.Dispose() } }
