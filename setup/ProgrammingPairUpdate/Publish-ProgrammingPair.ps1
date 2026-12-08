[CmdletBinding()]
param(
    [ValidateSet('publish','restore')][string]$Mode='publish',
    [Parameter(Mandatory)][string]$PackageRoot,
    [Parameter(Mandatory)][string]$RecoveryRoot,
    [Parameter(Mandatory)][string]$InstalledRoot,
    [Parameter(Mandatory)][string]$ExpectedManifestSha,
    [Parameter(Mandatory)][string]$ReceiptPath
)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$approvedManifest=$null # Bind only with the independently reviewed corrected pair.
Import-Module (Join-Path $PSScriptRoot 'ProgrammingPairUpdate.Core.psm1') -Force -DisableNameChecking

Require ($approvedManifest -cmatch '\A[0-9a-f]{64}\z' -and $ExpectedManifestSha -ceq $approvedManifest) 'Production pair helper is review-held.'
Require (SamePath $InstalledRoot 'C:\Program Files\Pegasus\Cerebral') 'Installed root differs.'
$stage=[IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($PackageRoot))
Require ((SamePath $RecoveryRoot (Join-Path $stage 'Recovery')) -and (SamePath $PackageRoot (Join-Path $stage 'Package'))) 'Helper stage layout differs.'
Require ((SamePath $ReceiptPath (Join-Path $RecoveryRoot $(if($Mode -ceq 'publish'){'pair-helper.result.json'}else{'pair-helper.restore.json'}))) -and -not [IO.File]::Exists($ReceiptPath)) 'Helper receipt location changed or reused.'
foreach($path in @($stage,$PackageRoot,$RecoveryRoot,$InstalledRoot,(Join-Path $InstalledRoot 'Plugins'))){NoReparse $path}
$svc=Get-CimInstance Win32_Service -Filter "Name='PegasusCerebral'"
Require ($null -ne $svc -and $svc.State -ceq 'Stopped' -and [int]$svc.ProcessId -eq 0 -and $svc.StartName -ceq 'NT AUTHORITY\LocalService') 'Service is not proved stopped.'
$manifest=Read-PairManifest (Join-Path $PackageRoot 'pair.manifest.json') $ExpectedManifestSha
$source=Join-Path $PackageRoot 'Pair'
AssertPair $source $manifest
$oldLive=Join-Path $RecoveryRoot 'OldLive'
$newPair=Join-Path $RecoveryRoot 'NewPair'
$publishedCandidate=Join-Path $RecoveryRoot 'PublishedCandidate'

if($Mode -ceq 'publish'){
    Require (-not [IO.Directory]::Exists($oldLive) -and -not [IO.Directory]::Exists($newPair) -and -not [IO.Directory]::Exists($publishedCandidate)) 'Pair helper attempt already exists.'
    foreach($group in @('Service','Desktop')){
        $root=Join-Path $InstalledRoot ('Plugins\'+$group+'\pegasus.programming')
        Require ([IO.Directory]::Exists($root)) 'Old installed pair is missing.'
        NoReparse $root
    }
    $oldSnapshots=[ordered]@{}
    foreach($group in @('Service','Desktop')){$oldSnapshots[$group]=Snapshot (Join-Path $InstalledRoot ('Plugins\'+$group+'\pegasus.programming'))}
    NewJson (Join-Path $RecoveryRoot 'old-live.snapshot.json') $oldSnapshots
    [IO.Directory]::CreateDirectory($newPair)|Out-Null
    foreach($group in @('Service','Desktop')){
        $from=Join-Path $source $group;$to=Join-Path $newPair $group
        [IO.Directory]::CreateDirectory($to)|Out-Null
        foreach($file in (Get-ChildItem -LiteralPath $from -File -Recurse -Force)){
            Require (($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0) 'Candidate leaf is reparse.'
            $relative=[IO.Path]::GetRelativePath($from,$file.FullName)
            $destination=Join-Path $to $relative
            [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination))|Out-Null
            [IO.File]::Copy($file.FullName,$destination,$false)
        }
    }
    AssertPair $newPair $manifest
    [IO.Directory]::CreateDirectory($oldLive)|Out-Null
    foreach($group in @('Service','Desktop')){
        $live=Join-Path $InstalledRoot ('Plugins\'+$group+'\pegasus.programming')
        [IO.Directory]::Move($live,(Join-Path $oldLive $group))
        [IO.Directory]::Move((Join-Path $newPair $group),$live)
    }
    AssertPair (Join-Path $InstalledRoot 'Plugins') $manifest -InstalledLayout
    NewJson $ReceiptPath ([ordered]@{contract='pegasus.cerebral.programming-pair-publication/1';published=$true;manifestSha256=$ExpectedManifestSha;oldPairPreserved=$true})
    exit 0
}

Require ([IO.File]::Exists((Join-Path $RecoveryRoot 'old-live.snapshot.json'))) 'Old-live snapshot absent for restoration.'
$oldSnapshots=Get-Content -LiteralPath (Join-Path $RecoveryRoot 'old-live.snapshot.json') -Raw|ConvertFrom-Json -Depth 16
[IO.Directory]::CreateDirectory($publishedCandidate)|Out-Null
foreach($group in @('Service','Desktop')){
    $live=Join-Path $InstalledRoot ('Plugins\'+$group+'\pegasus.programming')
    $old=Join-Path $oldLive $group
    if([IO.Directory]::Exists($old)){
        if([IO.Directory]::Exists($live)){[IO.Directory]::Move($live,(Join-Path $publishedCandidate $group))}
        [IO.Directory]::Move($old,$live)
    }
    AssertSameFiles $live $oldSnapshots.$group
}
NewJson $ReceiptPath ([ordered]@{contract='pegasus.cerebral.programming-pair-restoration/1';verified=$true;scmStopped=$true;manifestSha256=$ExpectedManifestSha})
exit 0
