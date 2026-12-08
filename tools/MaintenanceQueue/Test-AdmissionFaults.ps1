# Explicit injected-failure unit tests, not live elevated/native launch evidence.
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$module=Import-Module (Join-Path $PSScriptRoot 'Queue.psm1') -Force -PassThru
$fixture=Join-Path 'C:\CodexProjects\Pegasus Cerebral\.tmp' "maintenance-faults-$([guid]::NewGuid().ToString('N'))"
[void][IO.Directory]::CreateDirectory($fixture)
$payload=Join-Path $fixture 'payload.ps1'
[IO.File]::WriteAllText($payload,"throw 'Fault test must never execute this payload.'")
$state=$null
try {
    $root=Join-Path $fixture 'queue'
    $state=Initialize-Queue -Root $root -UserSid ([Security.Principal.WindowsIdentity]::GetCurrent().User.Value) -PowerShell (Join-Path $PSHOME 'pwsh.exe') -Source $PSScriptRoot
    $state.InputSettleMilliseconds=0
    $one=Submit-QueueJob -Root $root -Script $payload -WorkingDirectory $fixture -Resources @('installed-cerebral')
    $two=Submit-QueueJob -Root $root -Script $payload -WorkingDirectory $fixture -Resources @('installed-cerebral')
    # Force an unknown process creation result. No OS process is actually created.
    & $module { $script:Attempts=0; function script:Start-QueueProcess { $script:Attempts++; throw 'injected launch uncertainty' } }
    Receive-QueueJobs $state
    $attempts=& $module { $script:Attempts }
    $running=@(Get-ChildItem -LiteralPath (Join-Path $root 'running') -Directory)
    if ($attempts -ne 1 -or $running.Count -ne 1 -or @(Get-ChildItem -LiteralPath (Join-Path $root 'incoming') -Directory -Filter '*.ready').Count -ne 1) { throw 'Uncertain launch did not retain same-resource reservation.' }
    $third=Submit-QueueJob -Root $root -Script $payload -WorkingDirectory $fixture -Resources @('independent-resource')
    Receive-QueueJobs $state 1
    if ((& $module { $script:Attempts }) -ne 1) { throw 'Uncertain launch did not retain concurrency slot.' }
    [IO.File]::WriteAllText((Join-Path $root "incoming\$($state.Session).stop"),'stop')
    Receive-QueueJobs $state 4
    if ((& $module { $script:Attempts }) -ne 1 -or -not (Test-Path -LiteralPath $third.incoming)) { throw 'Stop-intake did not block a new independent launch.' }
    $events=@(Get-QueueDisplayEvents $state)
    if (@($events | Where-Object text -match 'payload started').Count) { throw 'Unconfirmed launch displayed as started.' }
    $report=@{ passed=$true; tier='unit tests with injected native-launch failure'; unknownResourceRetained=$true; unknownSlotRetained=$true; stopBeforeLaunch=$true; noFalseStartedStatus=$true; actualProcessLaunches=0; fixture=$fixture }
    Write-QueueJson (Join-Path $fixture 'qualification.json') $report
    $report | ConvertTo-Json -Depth 6
} finally { if ($state) { $state.Lock.Dispose() } }
