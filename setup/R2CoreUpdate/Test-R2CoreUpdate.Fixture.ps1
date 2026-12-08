$ErrorActionPreference='Stop'
$module=Join-Path $PSScriptRoot 'R2CoreUpdate.Core.psm1'
Import-Module -Name $module -Force
$fixtureParent=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\build\Installation\R2CoreUpdateFixtures'))
function New-Case([string]$Name) {
    $root=Join-Path $fixtureParent ([guid]::NewGuid().ToString('N'))
    $installed=Join-Path $root 'Installed';$data=Join-Path $root 'Data';$package=Join-Path $root 'Package';$core=Join-Path $package 'CorePayload';$user=Join-Path $root 'User'
    foreach($p in @((Join-Path $installed 'Applications\Worker'),(Join-Path $installed 'Resources'),(Join-Path $installed 'Plugins'),$data,(Join-Path $core 'Applications\Worker'),(Join-Path $core 'Resources'),$user,(Join-Path $root 'Recovery'))){[IO.Directory]::CreateDirectory($p)|Out-Null}
    [IO.File]::WriteAllText((Join-Path $installed 'Applications\Worker\Cerebral.Worker.exe'),'old-worker')
    [IO.File]::WriteAllText((Join-Path $installed 'Resources\brand.txt'),'old-brand')
    [IO.File]::WriteAllText((Join-Path $data 'state.db'),'saved-state')
    [IO.File]::WriteAllText((Join-Path $user 'prefs.txt'),'saved-user')
    [IO.File]::WriteAllText((Join-Path $installed 'Plugins\plugin.txt'),'preserved-plugin')
    [IO.File]::WriteAllText((Join-Path $installed 'installation.ini'),'preserved-installation')
    [IO.File]::WriteAllText((Join-Path $installed 'Uninstall.exe'),'preserved-uninstaller')
    [IO.File]::WriteAllText((Join-Path $core 'Applications\Worker\Cerebral.Worker.exe'),'new-worker')
    [IO.File]::WriteAllText((Join-Path $core 'Resources\brand.txt'),'new-brand')
    if($Name -eq 'preserved-engine'){
        foreach($path in @((Join-Path $installed 'Applications\Worker\Engines\Custom'),(Join-Path $core 'Applications\Worker\Engines\A'))){[IO.Directory]::CreateDirectory($path)|Out-Null}
        [IO.File]::WriteAllText((Join-Path $installed 'Applications\Worker\Engines\Custom\engine.dll'),'installed-engine')
        [IO.File]::WriteAllText((Join-Path $core 'Applications\Worker\Engines\A\engine.dll'),'candidate-seed')
    }
    $helper=Join-Path $package 'Install-CerebralCore.ps1';[IO.File]::WriteAllText($helper,'# fixture helper pin only')
    $manifest=Join-Path $package 'source-core.files.json'
    $relatives=@('Applications/Worker/Cerebral.Worker.exe','Resources/brand.txt')
    if($Name -eq 'preserved-engine'){$relatives+= 'Applications/Worker/Engines/A/engine.dll'}
    $files=@(foreach($relative in $relatives){$file=Join-Path $core ($relative.Replace('/','\'));[ordered]@{path=$relative;bytes=(Get-Item -LiteralPath $file).Length;sha256=(Hash-File $file)}})
    [ordered]@{schema='cerebral.installed-core-source-manifest/1';role='source-core';groups=@('Applications','Resources');files=$files}|ConvertTo-Json -Depth 5|Set-Content -LiteralPath $manifest -Encoding utf8
    $fixtureBytes=[long]0;foreach($entry in $files){$fixtureBytes += [long]$entry['bytes']}
    $context=[pscustomobject]@{fixture=$true;fixtureParent=$fixtureParent;installedRoot=$installed;dataRoot=$data;recoveryParent=(Join-Path $root 'Recovery');recoveryRoot=(Join-Path $root 'Recovery');manifestPath=$manifest;coreRoot=$core;helperPath=$helper;fixtureManifestSha=(Hash-File $manifest);fixtureFileCount=$files.Count;fixtureBytes=$fixtureBytes;fixtureHelperSha=(Hash-File $helper);userRoots=@($user);beforeRecentIds=@();beforeRecentSnapshotRow=$null;beforeLegacyIds=@();oldService=$null;newService=$null;intentPath=(Join-Path $root 'Recovery\intent.json');resultPath=(Join-Path $root 'Recovery\result.json');name=$Name}
    return [pscustomobject]@{root=$root;context=$context}
}
function New-FakeAdapter([string]$Scenario) {
    $state=[pscustomobject]@{scenario=$Scenario;service='running';stopCalls=0;startCalls=0;holdCalls=0;candidateStopCalls=0;publishCalls=0}
    $run=[pscustomobject]@{id='9ecc2a3ba59946229dc79ae7f0c45c69';status='cancelling';cancelRequested=$true;revision=90;effect=[pscustomobject]@{id='42ce8a4c6c6045b9b84712f2f7afdb85';commandId='cerebral.host:compact';commandVersion=1;state='dispatched';replayPolicy='never';result=$null;providerReceiptId=$null}}
    $work=[pscustomobject]@{run=$run;activePageComplete=$true;legacyPageComplete=$true;activeCount=1;onlyActiveId=$run.id;legacyCount=0;modelCount=0;childCount=0;uiCount=0;otherInstalledProcessCount=0;recentIds=@($run.id);recentSnapshotRow=1;legacyIds=@()}
    $adapter=[pscustomobject]@{
        kind='fixture';state=$state
        Preflight={param($c) if($state.scenario -eq 'preflight-fail'){throw 'Fixture preflight refused.'}}
        ReadOwner={param($c,$phase) [pscustomobject]@{service=[pscustomobject]@{state='Running';pid=1001;startUtc='2026-11-09T20:00:00.0000000Z';image=(Join-Path $c.installedRoot 'Applications\Worker\Cerebral.Worker.exe');accountSid='S-1-5-19';startMode='Auto'};bindingId='fixture-binding';work=$work}}
        Stop={param($c,$old) $state.stopCalls++;if($state.scenario -eq 'stop-fail'){throw 'Fixture Stop failed.'};$state.service='stopped'}
        ReadStopped={param($c,$old) [pscustomobject]@{scmStopped=($state.service -eq 'stopped');oldPidExited=$true;replacementAbsent=$true;childCount=0;writerExcluded=($state.scenario -ne 'poststop-fail')}}
        Publish={param($c) $state.publishCalls++;foreach($r in @('Applications\Worker\Cerebral.Worker.exe','Resources\brand.txt')){[IO.File]::Copy((Join-Path $c.coreRoot $r),(Join-Path $c.installedRoot $r),$true)};if($state.scenario -eq 'publish-fail'){throw 'Fixture publication failed.'}}
        ReadPublished={param($c) [pscustomobject]@{bindingId='fixture-binding';serviceImage=(Join-Path $c.installedRoot 'Applications\Worker\Cerebral.Worker.exe');serviceAccountSid='S-1-5-19';serviceStartMode='Auto';scmStopped=($state.service -eq 'stopped')}}
        Start={param($c) $state.startCalls++;$state.service='running'}
        Hold={param($c) $state.holdCalls++;if($state.scenario -eq 'gap'){[IO.File]::WriteAllText((Join-Path $c.dataRoot 'state.db'),'new-work')};[pscustomobject]@{durable=$true;paused=$true;state='held';capturedCount=0;newAcceptedCount=$(if($state.scenario -eq 'gap'){1}else{0});observedWritersAbsent=($state.scenario -ne 'gap');gapBounded=($state.scenario -ne 'gap');holdId='fixture-hold'}}
        Accept={param($c) [pscustomobject]@{oldHistoryReadable=$true;oldUnknown=$true;cancelRequested=$true;incompatibleBindingObserved=$true;noReplay=$true;noSubmit=$true;newPid=2002}}
        StopCandidate={param($c) $state.candidateStopCalls++;$state.service='stopped'}
    }
    foreach($name in @('Preflight','ReadOwner','Stop','ReadStopped','Publish','ReadPublished','Start','Hold','Accept','StopCandidate')){$adapter.$name=$adapter.$name.GetNewClosure()}
    return $adapter
}
$cases=[Collections.Generic.List[string]]::new()
try {
    foreach($scenario in @('success','preserved-engine','preflight-fail','stop-fail','poststop-fail','publish-fail','gap')) {
        $fixture=New-Case $scenario;$cases.Add($fixture.root)
        $adapter=New-FakeAdapter $scenario
        $result=Invoke-R2CorePipeline $fixture.context $adapter
        switch($scenario){
            'success' {if($result.state -cne 'installed-held' -or $adapter.state.stopCalls -ne 1 -or $adapter.state.startCalls -ne 1 -or $adapter.state.holdCalls -ne 1 -or $result.dataRestoreAttempts -ne 0){throw ('Success fixture failed: '+($result|ConvertTo-Json -Compress)+' state='+($adapter.state|ConvertTo-Json -Compress))}}
            'preserved-engine' {if($result.state -cne 'installed-held' -or [IO.File]::ReadAllText((Join-Path $fixture.context.installedRoot 'Applications\Worker\Engines\Custom\engine.dll')) -cne 'installed-engine' -or [IO.File]::Exists((Join-Path $fixture.context.installedRoot 'Applications\Worker\Engines\A\engine.dll'))){throw ('Engine preservation fixture failed: '+($result|ConvertTo-Json -Compress))}}
            'preflight-fail' {if($result.state -cne 'preflight-refused' -or $adapter.state.stopCalls -ne 0){throw 'Preflight fixture crossed effect gate.'}}
            'stop-fail' {if($result.state -cne 'held-after-stop-or-attempt' -or $adapter.state.stopCalls -ne 1 -or $adapter.state.publishCalls -ne 0){throw 'Stop failure fixture crossed publication gate.'}}
            'poststop-fail' {if($result.state -cne 'held-after-stop-or-attempt' -or $adapter.state.publishCalls -ne 0){throw 'Post-stop failure crossed backup/publication gate.'}}
            'publish-fail' {if($result.state -cne 'held-after-stop-or-attempt' -or $adapter.state.startCalls -ne 0 -or -not [IO.File]::Exists((Join-Path $fixture.context.recoveryRoot 'backup.manifest.json'))){throw 'Publication failure did not retain backup and stopped state.'}}
            'gap' {if($result.state -cne 'held-after-stop-or-attempt' -or $adapter.state.candidateStopCalls -ne 1 -or $result.dataRestoreAttempts -ne 0 -or [IO.File]::ReadAllText((Join-Path $fixture.context.dataRoot 'state.db')) -cne 'new-work' -or [IO.File]::ReadAllText((Join-Path $fixture.context.recoveryRoot 'Preimage\Data\state.db')) -cne 'saved-state'){throw 'Gap fixture restored old data or failed to retain both generations.'}}
        }
        if(-not [IO.File]::Exists($fixture.context.resultPath)){throw 'Fixture result receipt absent.'}
    }
    'fixtureCases=7; protectedEffects=0; sdkCommands=0; serviceCommands=0'
} finally {
    foreach($case in $cases){
        $full=[IO.Path]::GetFullPath($case)
        if($full.StartsWith($fixtureParent.TrimEnd('\')+'\',[StringComparison]::OrdinalIgnoreCase) -and (Split-Path -Leaf $full) -match '^[0-9a-f]{32}$' -and [IO.Directory]::Exists($full)){Remove-Item -LiteralPath $full -Recurse -Force}
    }
}
