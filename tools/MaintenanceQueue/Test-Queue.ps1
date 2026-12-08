# Actual ordinary-user process tests. No elevation or product/service operation.
#requires -Version 7.4
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'Queue.psm1') -Force
$fixture = Join-Path 'C:\CodexProjects\Pegasus Cerebral\.tmp' "maintenance-queue-$([guid]::NewGuid().ToString('N'))"
[void][IO.Directory]::CreateDirectory($fixture)
$root = Join-Path $fixture 'queue'
$pwsh = Join-Path $PSHOME 'pwsh.exe'
$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$checks = [Collections.Generic.List[string]]::new()
function Assert([bool]$Condition,[string]$Name) { if (-not $Condition) { throw "FAIL: $Name" }; $checks.Add($Name) }
function Refuses([scriptblock]$Action,[string]$Name) { $failed=$false; try { & $Action | Out-Null } catch { $failed=$true }; Assert $failed $Name }
function Drain($State,[int]$Count) {
    $deadline = [DateTime]::UtcNow.AddSeconds(40)
    do {
        Receive-QueueJobs $State 4
        if (@(Get-ChildItem -LiteralPath (Join-Path $root 'outgoing') -Directory).Count -eq $Count) { return }
        Start-Sleep -Milliseconds 100
    } while ([DateTime]::UtcNow -lt $deadline)
    throw 'Timed out collecting test jobs; retained fixture, no process kill or replay.'
}
$state = $null
try {
    $state = Initialize-Queue -Root $root -UserSid $sid -PowerShell $pwsh -Source $PSScriptRoot
    Refuses { Initialize-Queue -Root $root -UserSid $sid -PowerShell $pwsh -Source $PSScriptRoot } 'exclusive monitor lock'
    $payload = Join-Path $fixture 'payload.ps1'
    [IO.File]::WriteAllText($payload, @'
param([string]$Value)
Start-Sleep -Seconds 2
[Console]::Out.WriteLine($Value)
[Console]::Error.WriteLine('stderr sentinel')
exit 7
'@)
    $literal = 'spaces & literal $(never-run) ` quote "'
    $one = Submit-QueueJob -Root $root -Script $payload -Arguments @($literal) -WorkingDirectory $fixture
    $two = Submit-QueueJob -Root $root -Script $payload -Arguments @('second') -WorkingDirectory $fixture
    Drain $state 2
    $r1 = Read-QueueJson (Join-Path $root "outgoing\$($one.id)\receipt.json")
    $r2 = Read-QueueJson (Join-Path $root "outgoing\$($two.id)\receipt.json")
    Assert ($r1.state -eq 'failed' -and $r1.exitCode -eq 7 -and $r2.exitCode -eq 7) 'actual payload exit codes retained'
    Assert (([DateTime]$r1.startedUtc -lt [DateTime]$r2.endedUtc) -and ([DateTime]$r2.startedUtc -lt [DateTime]$r1.endedUtc)) 'independent jobs overlap'
    Assert (([IO.File]::ReadAllText((Join-Path $root "outgoing\$($one.id)\stdout.txt"))).Trim() -ceq $literal) 'arguments remain literal'
    Assert (([IO.File]::ReadAllText((Join-Path $root "outgoing\$($one.id)\stderr.txt"))).Contains('stderr sentinel')) 'stderr captured'
    Assert ($r1.pid -ne $r2.pid -and $r1.nativeStartUtc -and $r2.nativeStartUtc) 'distinct native process identities'
    $collected = Join-Path $fixture 'collected'
    & (Join-Path $PSScriptRoot 'Collect-Receipt.ps1') -Id $one.id -Root $root -Destination $collected -RemoveFromQueue | Out-Null
    Receive-QueueJobs $state
    Assert (-not (Test-Path -LiteralPath (Join-Path $root "outgoing\$($one.id)"))) 'collection acknowledgement removes exact terminal output'
    Assert (Test-Path -LiteralPath (Join-Path $collected 'receipt.json')) 'collected copy preserved'
    Refuses { Submit-QueueJob -Root $root -Script $payload -WorkingDirectory $fixture -Id '../escape' } 'path escaping identity refused'
    $bad = Submit-QueueJob -Root $root -Script $payload -WorkingDirectory $fixture
    [IO.File]::AppendAllText((Join-Path $bad.incoming 'script.ps1'), '#tampered')
    Receive-QueueJobs $state
    Start-Sleep -Milliseconds 800
    Receive-QueueJobs $state
    Assert (@(Get-ChildItem -LiteralPath (Join-Path $root 'archive') -Filter 'refused-*').Count -eq 1) 'changed script digest refused'
    # Offline never-accepted submissions survive; accepted work is not replayed.
    $stale = Submit-QueueJob -Root $root -Script $payload -WorkingDirectory $fixture
    $state.Lock.Dispose(); $state=$null
    $state = Initialize-Queue -Root $root -UserSid $sid -PowerShell $pwsh -Source $PSScriptRoot
    Assert (Test-Path -LiteralPath (Join-Path $root "incoming\$($stale.id).ready")) 'offline pending request survives startup'
    Assert (Test-Path -LiteralPath (Join-Path $root "archive\$($state.Session)\outgoing\$($two.id)\receipt.json")) 'startup preserves uncollected receipts'
    Drain $state 1
    Assert (Test-Path -LiteralPath (Join-Path $root "outgoing\$($stale.id)\receipt.json")) 'never-accepted backlog executes on next launch'
    # PAO CLI is resolved in an actual hidden child using the inherited PATH.
    $probe = Join-Path $fixture 'pao-probe.ps1'
    [IO.File]::WriteAllText($probe, @'
$ErrorActionPreference='Stop'
$pao = (Get-Command pao.exe -CommandType Application -ErrorAction Stop).Source
$helpText = @(& $pao help pwsh) -join "`n"
if ($LASTEXITCODE -ne 0 -or $helpText -notmatch '^PAO pwsh') { throw 'PAO help failed.' }
[pscustomobject]@{ pao=$pao; operation='pwsh'; elevated=([Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator) } | ConvertTo-Json -Compress
'@)
    $pao = Submit-QueueJob -Root $root -Script $probe -WorkingDirectory $fixture
    Drain $state 2
    $receipt = Read-QueueJson (Join-Path $root "outgoing\$($pao.id)\receipt.json")
    $paoOutput = Read-QueueJson (Join-Path $root "outgoing\$($pao.id)\stdout.txt")
    Assert ($receipt.exitCode -eq 0 -and $paoOutput.operation -eq 'pwsh') 'actual PAO CLI inherited PATH help'
    Assert (-not $paoOutput.elevated) 'fixture is ordinary user, not elevated acceptance'
    # Resource conflict waits while independent work may launch.
    $three = Submit-QueueJob -Root $root -Script $payload -Arguments @('third') -WorkingDirectory $fixture -Resources @('installed-cerebral')
    $four = Submit-QueueJob -Root $root -Script $payload -Arguments @('fourth') -WorkingDirectory $fixture -Resources @('installed-cerebral')
    Drain $state 4
    $r3 = Read-QueueJson (Join-Path $root "outgoing\$($three.id)\receipt.json")
    $r4 = Read-QueueJson (Join-Path $root "outgoing\$($four.id)\receipt.json")
    Assert (([DateTime]$r3.startedUtc -ge [DateTime]$r4.endedUtc) -or ([DateTime]$r4.startedUtc -ge [DateTime]$r3.endedUtc)) 'same-resource jobs serialize'
    # An uncertain job blocks its resource and survives another host session.
    $unknownId=[guid]::NewGuid().ToString('N')
    $unknown=Join-Path $root "running\$unknownId"
    [void][IO.Directory]::CreateDirectory($unknown)
    Write-QueueJson (Join-Path $unknown 'request.json') @{ resources=@('installed-cerebral') }
    $waiting=Submit-QueueJob -Root $root -Script $payload -WorkingDirectory $fixture -Resources @('installed-cerebral')
    Receive-QueueJobs $state
    Assert (Test-Path -LiteralPath $waiting.incoming) 'uncertain resource is not released or replayed'
    $state.Lock.Dispose(); $state=$null
    $state = Initialize-Queue -Root $root -UserSid $sid -PowerShell $pwsh -Source $PSScriptRoot
    Assert (Test-Path -LiteralPath $unknown) 'interrupted job evidence preserved at startup'
    $report = [ordered]@{ contract='pegasus.cerebral.maintenance-queue-tests/1'; tier='actual ordinary-user hidden child processes and disposable filesystem'; passed=$true; checks=@($checks); fixture=$fixture; elevatedAcceptance=$false; productEffects=$false; utc=[DateTime]::UtcNow.ToString('O') }
    Write-QueueJson (Join-Path $fixture 'qualification.json') $report
    $report | ConvertTo-Json -Depth 8
} catch {
    Write-QueueJson (Join-Path $fixture 'failure.json') @{ passed=$false; completedChecks=@($checks); error=$_.Exception.Message; fixture=$fixture }
    throw
} finally { if ($state) { $state.Lock.Dispose() } }
