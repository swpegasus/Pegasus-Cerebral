$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest

$core=Join-Path $PSScriptRoot 'ProgrammingPairUpdate.Core.psm1'
$windows=Join-Path $PSScriptRoot 'ProgrammingPairUpdate.Windows.psm1'
$r2=Join-Path $PSScriptRoot '..\R2CoreUpdate\R2CoreUpdate.Core.psm1'
foreach($path in @($core,$windows,$r2)){if(-not [IO.File]::Exists($path)){throw 'Composition source missing.'}}
$entry=Join-Path $PSScriptRoot 'Apply-ProgrammingPairUpdate.ps1'
$coreText=Get-Content -LiteralPath $core -Raw
$entryText=Get-Content -LiteralPath $entry -Raw
$corePin=[regex]::Match($coreText,'PriorOwnerStartUtc=''([^'']+)''').Groups[1].Value
$entryPin=[regex]::Match($entryText,'expectedOldStartUtc=''([^'']+)''').Groups[1].Value
$originalTicks=[DateTime]::Parse('2026-11-09T22:45:12.835269Z',[Globalization.CultureInfo]::InvariantCulture,[Globalization.DateTimeStyles]::RoundtripKind).ToUniversalTime().Ticks
$canonical=[DateTime]::new($originalTicks,[DateTimeKind]::Utc).ToString('O')
if($corePin -cne $canonical -or $entryPin -cne $canonical){throw 'Pinned old owner start is not the canonical Read-ServiceTuple format.'}

# This is the production entry's import and dispatch order, with no adapter
# operation invoked. The following fixture suite calls the actual controller.
Import-Module $core -Force -DisableNameChecking
Import-Module $windows -Force -DisableNameChecking
$transition=@(Get-Command Invoke-ProgrammingPairTransition -CommandType Function -ErrorAction SilentlyContinue)
$adapterCommand=@(Get-Command New-WindowsAdapter -CommandType Function -ErrorAction SilentlyContinue)
if($transition.Count -ne 1 -or $transition[0].Source -cne 'ProgrammingPairUpdate.Core' -or $adapterCommand.Count -ne 1 -or $adapterCommand[0].Source -cne 'ProgrammingPairUpdate.Windows' -or (New-WindowsAdapter).kind -cne 'windows'){throw 'Entry module dispatch changed.'}

$module=Get-Module ProgrammingPairUpdate.Windows
$bindings=& $module {
    param($backupModule)
    $before=[pscustomobject]@{require=(Get-Command Require).Source;capacity=(Get-Command Test-RecoveryCapacity).Source}
    Import-Module $backupModule -Function Copy-TreeVerified -Scope Local -DisableNameChecking
    [pscustomobject]@{before=$before;require=(Get-Command Require).Source;capacity=(Get-Command Test-RecoveryCapacity).Source;copy=(Get-Command Copy-TreeVerified).Source}
} $r2
if($bindings.before.require -cne 'ProgrammingPairUpdate.Core' -or $bindings.before.capacity -cne 'ProgrammingPairUpdate.Core' -or $bindings.require -cne $bindings.before.require -or $bindings.capacity -cne $bindings.before.capacity -or $bindings.copy -cne 'R2CoreUpdate.Core'){throw 'Backup helper displaced pair validation functions.'}

$fixtureResult=& (Join-Path $PSScriptRoot 'Test-ProgrammingPairTransition.Fixture.ps1') -UseExistingModuleComposition
if(@($fixtureResult).Count -ne 1 -or $fixtureResult -cne 'fixtureCases=20; installedEffects=0; sdkCalls=0; serviceCommands=0'){throw 'Controller composition fixture failed.'}
'entryImports=2; dispatch=callable; backupHelper=isolated; ownerStartFormat=canonical; '+$fixtureResult
