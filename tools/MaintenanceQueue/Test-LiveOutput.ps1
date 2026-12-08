# Actual ordinary-user incremental output test, no production queue or product effects.
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
Import-Module (Join-Path $PSScriptRoot 'Queue.psm1') -Force
$fixture=Join-Path 'C:\CodexProjects\Pegasus Cerebral\.tmp' "maintenance-live-$([guid]::NewGuid().ToString('N'))"
[void][IO.Directory]::CreateDirectory($fixture)
$payload=Join-Path $fixture 'progress.ps1'
[IO.File]::WriteAllText($payload, @'
[Console]::Out.WriteLine('first progress line')
Start-Sleep -Seconds 3
[Console]::Error.WriteLine('error progress line')
[Console]::Out.WriteLine('last progress line')
'@)
$state=$null
try {
    $root=Join-Path $fixture 'queue'
    $state=Initialize-Queue -Root $root -UserSid ([Security.Principal.WindowsIdentity]::GetCurrent().User.Value) -PowerShell (Join-Path $PSHOME 'pwsh.exe') -Source $PSScriptRoot
    $job=Submit-QueueJob -Root $root -Script $payload -WorkingDirectory $fixture
    $events=[Collections.Generic.List[object]]::new()
    $early=$false
    $deadline=[DateTime]::UtcNow.AddSeconds(30)
    do {
        Receive-QueueJobs $state
        foreach ($event in @(Get-QueueDisplayEvents $state)) {
            $events.Add($event)
            if ($event.stream -eq 'stdout' -and $event.text.Contains('first progress line') -and -not (Test-Path -LiteralPath (Join-Path $root "outgoing\$($job.id)\receipt.json"))) { $early=$true }
        }
        if (@($events | Where-Object { $_.stream -eq 'status' -and $_.text.Contains('receipt ready') }).Count) { break }
        Start-Sleep -Milliseconds 100
    } while ([DateTime]::UtcNow -lt $deadline)
    if (-not $early) { throw 'First stdout was not visible before completion.' }
    if (@($events | Where-Object { $_.stream -eq 'stderr' -and $_.text.Contains('error progress line') }).Count -ne 1) { throw 'stderr not displayed exactly once.' }
    if (@($events | Where-Object { $_.stream -eq 'stdout' -and $_.text.Contains('last progress line') }).Count -ne 1) { throw 'last stdout not displayed exactly once.' }
    if (@($events | Where-Object { $_.stream -eq 'status' -and $_.text.Contains('receipt ready') }).Count -ne 1) { throw 'completion not displayed exactly once.' }
    $report=@{ passed=$true; tier='actual ordinary-user hidden child with incremental log reader'; earlyStdout=$early; events=@($events); fixture=$fixture; elevatedAcceptance=$false }
    Write-QueueJson (Join-Path $fixture 'qualification.json') $report
    $report | ConvertTo-Json -Depth 8
} finally { if ($state) { $state.Lock.Dispose() } }
