[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('publish','restore')][string]$Mode,
    [Parameter(Mandatory)][string]$FixtureRoot,
    [Parameter(Mandatory)][string]$SourcePairRoot,
    [Parameter(Mandatory)][string]$InstalledRoot,
    [Parameter(Mandatory)][string]$RecoveryRoot,
    [Parameter(Mandatory)][string]$ManifestPath,
    [Parameter(Mandatory)][string]$ExpectedManifestSha,
    [ValidateSet('none','after-service')][string]$FailurePoint='none'
)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
Import-Module (Join-Path $PSScriptRoot 'ProgrammingPairUpdate.Core.psm1') -Scope Local -DisableNameChecking
$parent=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\build\ProgrammingPairUpdate-20261109\Fixtures')).TrimEnd('\')
$root=[IO.Path]::GetFullPath($FixtureRoot).TrimEnd('\')
if(-not $root.StartsWith($parent+'\',[StringComparison]::OrdinalIgnoreCase) -or (Split-Path -Leaf $root) -cnotmatch '\A[0-9a-f]{32}\z'){
    throw 'Publication helper is review-held to a disposable task-owned fixture root.'
}
foreach($path in @($SourcePairRoot,$InstalledRoot,$RecoveryRoot,$ManifestPath)){
    if(-not ([IO.Path]::GetFullPath($path)).StartsWith($root+'\',[StringComparison]::OrdinalIgnoreCase)){throw 'Fixture helper path escaped disposable root.'}
}
$manifest=Read-PairManifest $ManifestPath $ExpectedManifestSha
$service=Join-Path $InstalledRoot 'Plugins\Service\pegasus.programming'
$desktop=Join-Path $InstalledRoot 'Plugins\Desktop\pegasus.programming'
$prior=Join-Path $RecoveryRoot 'PriorPair'
$incoming=Join-Path $RecoveryRoot 'IncomingPair'
$preimage=Join-Path $RecoveryRoot 'Preimage\OldPair'
if($Mode -ceq 'publish'){
    AssertPair $SourcePairRoot $manifest
    foreach($group in @('Service','Desktop')){
        $old=if($group -ceq 'Service'){$service}else{$desktop}
        if(-not [IO.Directory]::Exists($old) -or -not [IO.Directory]::Exists((Join-Path $preimage $group))){throw 'Exact old pair or verified preimage is missing.'}
        $saved=Snapshot (Join-Path $preimage $group)
        AssertSameFiles $old $saved
    }
    if([IO.Directory]::Exists($incoming) -or [IO.Directory]::Exists($prior)){throw 'Fixture publication already attempted.'}
    [IO.Directory]::CreateDirectory($incoming)|Out-Null
    [IO.Directory]::CreateDirectory($prior)|Out-Null
    foreach($group in @('Service','Desktop')){Copy-Item -LiteralPath (Join-Path $SourcePairRoot $group) -Destination (Join-Path $incoming $group) -Recurse -Force}
    AssertPair $incoming $manifest
    [IO.Directory]::Move($service,(Join-Path $prior 'Service'))
    [IO.Directory]::Move((Join-Path $incoming 'Service'),$service)
    if($FailurePoint -ceq 'after-service'){throw 'Disposable fixture publication failure after Service replacement.'}
    [IO.Directory]::Move($desktop,(Join-Path $prior 'Desktop'))
    [IO.Directory]::Move((Join-Path $incoming 'Desktop'),$desktop)
    AssertPair (Join-Path $InstalledRoot 'Plugins') $manifest -InstalledLayout
    [pscustomobject]@{published=$true;service=$true;desktop=$true;fixtureOnly=$true}
}else{
    foreach($group in @('Service','Desktop')){
        $target=if($group -ceq 'Service'){$service}else{$desktop}
        $old=Join-Path $prior $group
        if([IO.Directory]::Exists($old)){
            if([IO.Directory]::Exists($target)){Remove-Item -LiteralPath $target -Recurse -Force}
            [IO.Directory]::Move($old,$target)
        }
        if(-not [IO.Directory]::Exists($target) -or -not [IO.Directory]::Exists((Join-Path $preimage $group))){throw 'Old pair restoration is incomplete.'}
        AssertSameFiles $target (Snapshot (Join-Path $preimage $group))
    }
    [pscustomobject]@{verified=$true;scmStopped=$true;fixtureOnly=$true}
}
