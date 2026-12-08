$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest

$packet=Join-Path $PSScriptRoot '..\..\build\ProgrammingPairUpdate-20261109\SealedPacket-991fa23c\Source'
$fixtureParent=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\build\ProgrammingPairUpdate-20261109\Fixtures\PriorReader')).TrimEnd('\')
$root=Join-Path $fixtureParent ([Guid]::NewGuid().ToString('N'))
$package=Join-Path $root 'Package'
$recovery=Join-Path $root 'Recovery'
$custodySha='175815e9688ad6aae8e3e3b1556e148b1953fbb0c0ba7e9533220d1a81bc7c5f'
$oldStage='C:\Program Files\PegasusCerebral-ProgrammingPairUpdate-3E99FFD33E20430E8012C77CE20A30FA'
$cases=0
try{
    [IO.Directory]::CreateDirectory($package)|Out-Null
    [IO.Directory]::CreateDirectory($recovery)|Out-Null
    $custodyPath=Join-Path $packet 'package-custody.generated.json'
    $custody=Get-Content -LiteralPath $custodyPath -Raw|ConvertFrom-Json -Depth 12
    Copy-Item -LiteralPath $custodyPath -Destination (Join-Path $package 'package-custody.generated.json')
    foreach($row in $custody.files){
        $relative=([string]$row.path).Replace('/','\')
        $destination=Join-Path $package $relative
        [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination))|Out-Null
        Copy-Item -LiteralPath (Join-Path $packet $relative) -Destination $destination
    }
    Import-Module (Join-Path $PSScriptRoot 'ProgrammingPairUpdate.Core.psm1') -Force -DisableNameChecking
    Import-Module (Join-Path $PSScriptRoot 'ProgrammingPairUpdate.Windows.psm1') -Force -DisableNameChecking
    $module=Get-Module ProgrammingPairUpdate.Windows
    $context=[pscustomobject]@{priorStageRoot=$root;priorCustodySha=$custodySha}
    $refused=& $module {param($c) Read-PriorStage $c} $context
    if($refused.admitted -ne $false -or $refused.code -cne 'prior-inspection-uncertain'){throw 'Production prior-stage binding accepted a fixture root.'};$cases++
    $empty=& $module {param($path) Count-PriorRecoveryEntries $path} $recovery
    if($empty -ne 0){throw 'Empty Recovery was not enumerated exactly.'};$cases++
    $marker=Join-Path $recovery 'intent.json';[IO.File]::WriteAllText($marker,'fixture marker')
    $occupied=& $module {param($path) Count-PriorRecoveryEntries $path} $recovery
    if($occupied -ne 1){throw 'Occupied Recovery was not enumerated exactly.'};$cases++
    Remove-Item -LiteralPath $marker -Force
    $skipFixtureAcl={param($path,$file) if(-not (Test-Path -LiteralPath $path)){throw 'Fixture package entry absent.'}}
    & $module {param($c,$check) Assert-PriorPackage $c $check} $context $skipFixtureAcl
    $cases++

    $context.priorCustodySha='0'*64
    $failed=$false;try{& $module {param($c,$check) Assert-PriorPackage $c $check} $context $skipFixtureAcl}catch{$failed=$true}
    if(-not $failed){throw 'Changed prior custody pin was accepted.'};$cases++
    $context.priorCustodySha=$custodySha

    $leaf=Join-Path $package 'Pair\Service\service-plugin.json'
    [IO.File]::AppendAllText($leaf,'fixture drift')
    $failed=$false;try{& $module {param($c,$check) Assert-PriorPackage $c $check} $context $skipFixtureAcl}catch{$failed=$true}
    if(-not $failed){throw 'Changed prior package leaf was accepted.'};$cases++
    Copy-Item -LiteralPath (Join-Path $packet 'Pair\Service\service-plugin.json') -Destination $leaf -Force

    [IO.File]::WriteAllText((Join-Path $package 'unexpected.bin'),'fixture extra')
    $failed=$false;try{& $module {param($c,$check) Assert-PriorPackage $c $check} $context $skipFixtureAcl}catch{$failed=$true}
    if(-not $failed){throw 'Unlisted prior package leaf was accepted.'};$cases++

    $rows=@(
        [pscustomobject]@{ProcessId=100;ParentProcessId=50;Name='pwsh.exe';CommandLine='pwsh -File new-stage-controller.ps1'},
        [pscustomobject]@{ProcessId=50;ParentProcessId=1;Name='Cerebral-Programming-Pair-Update.exe';CommandLine='new updater'},
        [pscustomobject]@{ProcessId=200;ParentProcessId=1;Name='pwsh.exe';CommandLine='pwsh -File unrelated.ps1'}
    )
    & $module {param($path,$processes) Assert-PriorWriters $path $processes 100} $oldStage $rows
    $cases++
    $rows[2].CommandLine='pwsh -File "'+$oldStage+'\Package\Publish-ProgrammingPair.ps1"'
    $failed=$false;try{& $module {param($path,$processes) Assert-PriorWriters $path $processes 100} $oldStage $rows}catch{$failed=$true}
    if(-not $failed){throw 'Prior helper writer was accepted.'};$cases++
    $rows[2].CommandLine=$null
    $failed=$false;try{& $module {param($path,$processes) Assert-PriorWriters $path $processes 100} $oldStage $rows}catch{$failed=$true}
    if(-not $failed){throw 'Uninspectable PowerShell writer was accepted.'};$cases++
    $rows[2].Name='Cerebral-Programming-Pair-Update.exe';$rows[2].CommandLine='old updater'
    $failed=$false;try{& $module {param($path,$processes) Assert-PriorWriters $path $processes 100} $oldStage $rows}catch{$failed=$true}
    if(-not $failed){throw 'Concurrent updater was accepted.'};$cases++

    $failed=$false;try{& $module {param($path) Assert-PriorProtected $path $false $true} $root}catch{$failed=$true}
    if(-not $failed){throw 'Unprotected fixture directory was accepted as a protected stage.'};$cases++
    'priorReaderFixtureCases='+$cases+'; oldStageReads=0; installedEffects=0; privilegedPass=not-run'
}finally{
    $full=[IO.Path]::GetFullPath($root)
    if($full.StartsWith($fixtureParent+'\',[StringComparison]::OrdinalIgnoreCase) -and (Split-Path -Leaf $full) -cmatch '\A[0-9a-f]{32}\z' -and [IO.Directory]::Exists($full)){Remove-Item -LiteralPath $full -Recurse -Force}
}
