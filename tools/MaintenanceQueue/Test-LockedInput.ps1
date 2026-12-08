# Actual Windows sharing-lock handling and hidden payload, no product/elevation effect.
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
Import-Module (Join-Path $PSScriptRoot 'Queue.psm1') -Force
$fixture=Join-Path 'C:\CodexProjects\Pegasus Cerebral\.tmp' "maintenance-locked-$([guid]::NewGuid().ToString('N'))"
[void][IO.Directory]::CreateDirectory($fixture)
$payload=Join-Path $fixture 'payload.ps1'
[IO.File]::WriteAllText($payload,"[Console]::Out.WriteLine('locked input eventually executed once')")
$state=$null; $writer=$null
try {
    $root=Join-Path $fixture 'queue'
    $state=Initialize-Queue -Root $root -UserSid ([Security.Principal.WindowsIdentity]::GetCurrent().User.Value) -PowerShell (Join-Path $PSHOME 'pwsh.exe') -Source $PSScriptRoot
    $job=Submit-QueueJob -Root $root -Script $payload -WorkingDirectory $fixture
    $writer=[IO.File]::Open((Join-Path $job.incoming 'script.ps1'),'Open','Write',[IO.FileShare]'ReadWrite')
    Receive-QueueJobs $state
    if (@(Get-ChildItem -LiteralPath (Join-Path $root 'running') -Directory).Count) { throw 'Settling delay was skipped.' }
    Start-Sleep -Milliseconds 800
    Receive-QueueJobs $state
    if (-not (Test-Path -LiteralPath $job.incoming) -or @(Get-ChildItem -LiteralPath (Join-Path $root 'running') -Directory).Count) { throw 'Locked input was discarded or launched.' }
    if ($state.InputRetries["$($job.id).ready"].attempts -ne 1) { throw 'Sharing lock was not classified for retry.' }
    $writer.Dispose(); $writer=$null
    $deadline=[DateTime]::UtcNow.AddSeconds(20)
    do {
        Receive-QueueJobs $state
        if (Test-Path -LiteralPath (Join-Path $root "outgoing\$($job.id)\receipt.json")) { break }
        Start-Sleep -Milliseconds 100
    } while ([DateTime]::UtcNow -lt $deadline)
    $receipt=Read-QueueJson (Join-Path $root "outgoing\$($job.id)\receipt.json")
    if ($receipt.exitCode -ne 0 -or $receipt.id -ne $job.id) { throw 'Deferred original ID did not complete.' }
    $report=@{ passed=$true; tier='actual Windows file sharing lock and ordinary-user hidden payload'; initialSettle=$true; lockDeferred=$true; sameIdCompleted=$true; noAcceptedExecutionRetry=$true; fixture=$fixture }
    Write-QueueJson (Join-Path $fixture 'qualification.json') $report
    $report | ConvertTo-Json -Depth 5
} finally { if ($writer) { $writer.Dispose() }; if ($state) { $state.Lock.Dispose() } }
