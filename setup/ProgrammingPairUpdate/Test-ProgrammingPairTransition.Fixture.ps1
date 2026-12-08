param([switch]$UseExistingModuleComposition)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
if(-not $UseExistingModuleComposition){Import-Module (Join-Path $PSScriptRoot 'ProgrammingPairUpdate.Core.psm1') -Force -DisableNameChecking}
$fixtureParent=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\build\ProgrammingPairUpdate-20261109\Fixtures'))
$heldManifest=Get-Content -LiteralPath (Join-Path $PSScriptRoot '..\..\build\InstalledR2Update-20261109\ProgrammingPairQualification-01\package-leaves.after.manifest.actual.json') -Raw|ConvertFrom-Json -Depth 12

function New-Case([string]$name){
    $root=Join-Path $fixtureParent ([Guid]::NewGuid().ToString('N'))
    $installed=Join-Path $root 'Installed';$data=Join-Path $root 'Data';$source=Join-Path $root 'CandidatePair';$recovery=Join-Path $root 'Recovery'
    foreach($p in @((Join-Path $installed 'Applications\Worker'),(Join-Path $installed 'Resources'),(Join-Path $installed 'Plugins\Service\pegasus.programming'),(Join-Path $installed 'Plugins\Desktop\pegasus.programming'),(Join-Path $installed 'Plugins\Service\other'),(Join-Path $source 'Service'),(Join-Path $source 'Desktop'),(Join-Path $data 'Users\fixture-user'),$recovery,(Join-Path $root 'Prior\Recovery'))){[IO.Directory]::CreateDirectory($p)|Out-Null}
    [IO.File]::WriteAllText((Join-Path $installed 'Applications\Worker\Cerebral.Worker.exe'),'installed-r2-worker')
    [IO.File]::WriteAllText((Join-Path $installed 'Resources\brand.txt'),'installed-r2-resource')
    [IO.File]::WriteAllText((Join-Path $installed 'Plugins\Service\other\other.dll'),'unrelated-plugin')
    [IO.File]::WriteAllText((Join-Path $installed 'Plugins\Service\pegasus.programming\service-plugin.json'),'old-service')
    [IO.File]::WriteAllText((Join-Path $installed 'Plugins\Desktop\pegasus.programming\desktop-plugin.json'),'old-desktop')
    [IO.File]::WriteAllText((Join-Path $data 'state.db'),'old-data')
    [IO.File]::WriteAllText((Join-Path $data 'Users\fixture-user\prefs.json'),'old-user')
    $manifest=[ordered]@{Service=@();Desktop=@()}
    foreach($group in @('Service','Desktop')){
        foreach($row in $heldManifest.$group){
            $path=Join-Path (Join-Path $source $group) ([string]$row.path).Replace('/','\')
            [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))|Out-Null
            [IO.File]::WriteAllText($path,('fixture-'+$group+'-'+$row.path))
            $manifest[$group]+=[ordered]@{path=$row.path;bytes=(Get-Item -LiteralPath $path).Length;sha256=(Sha $path)}
        }
    }
    $manifestPath=Join-Path $root 'pair.manifest.json'
    [IO.File]::WriteAllText($manifestPath,($manifest|ConvertTo-Json -Depth 8),[Text.UTF8Encoding]::new($false))
    if($name -eq 'source-extra'){[IO.File]::WriteAllText((Join-Path $source 'Service\unlisted.bin'),'extra')}
    if($name -eq 'lifecycle-override'){$override=Join-Path $installed 'Plugins\Service\.lifecycle\pegasus.programming.json';[IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($override))|Out-Null;[IO.File]::WriteAllText($override,'{}')}
    if($name -eq 'prior-marker'){[IO.File]::WriteAllText((Join-Path $root 'Prior\Recovery\intent.json'),'fixture marker')}
    if($name -eq 'prior-unlisted'){[IO.File]::WriteAllText((Join-Path $root 'Prior\Recovery\unexpected.bin'),'fixture unlisted entry')}
    $userRoot=Join-Path $data 'Users\fixture-user'
    if($name -eq 'user-outside'){$userRoot=Join-Path $root 'ExternalUser';[IO.Directory]::CreateDirectory($userRoot)|Out-Null;[IO.File]::WriteAllText((Join-Path $userRoot 'prefs.json'),'external-user')}
    $context=[pscustomobject]@{fixture=$true;fixtureParent=$fixtureParent;fixtureRoot=$root;installedRoot=$installed;dataRoot=$data;sourcePairRoot=$source;recoveryRoot=$recovery;manifestPath=$manifestPath;expectedManifestSha=(Sha $manifestPath);expectedServiceVersion='1.6.12';userRoots=@($userRoot);priorStageRoot=(Join-Path $root 'Prior');priorCustodySha='fixture';expectedOldPid=1001;expectedOldStartUtc='2026-11-09T23:00:00.0000000Z';intentPath=(Join-Path $recovery 'intent.json');resultPath=(Join-Path $recovery 'result.json');oldService=$null;beforeLegacyIds=@();beforeWorkflowSnapshot=$null}
    return [pscustomobject]@{root=$root;context=$context}
}
function New-Adapter([string]$scenario){
    $state=[pscustomobject]@{scenario=$scenario;service='Running';priorReads=0;stopCalls=0;startCalls=0;holdCalls=0;publishCalls=0;restoreCalls=0;candidateStopCalls=0}
    $helper=Join-Path $PSScriptRoot 'Publish-ProgrammingPair.Fixture.ps1'
    $run=[pscustomobject]@{id='9ecc2a3ba59946229dc79ae7f0c45c69';status='waiting';revision=91;cancelRequested=$true;submission=[pscustomobject]@{conversationId='fff83bb66a6b4cb1b678efdac4d48947';definitionId='pegasus.conversation:chat';definitionVersion='1.0.1';settingsSnapshot=[pscustomobject]@{packageBindings=@([pscustomobject]@{id='cerebral.host';version='1.2.1';loaded=$true;generation=$null;dependencies=@()},[pscustomobject]@{id='pegasus.conversation';version='1.0.0';loaded=$true;generation=$null;dependencies=@([pscustomobject]@{id='cerebral.host';exactVersion='1.2.1';resolvedVersion='1.2.1';optional=$false;available=$true;minimumVersion=$null;maximumVersionExclusive=$null})})}};effect=[pscustomobject]@{id='42ce8a4c6c6045b9b84712f2f7afdb85';commandId='cerebral.host:compact';commandVersion=1;replayPolicy='never';state='unknown';result=$null;providerReceiptId=$null;error=$null}}
    $hold=[pscustomobject]@{contract='cerebral.owner-work-hold/1';holdId='156cfa88840c4e468125937e429f6f6a';generation=1;revision=2;engineEpoch=1;state='held';enginePaused=$true;work=@()}
    if($scenario -eq 'hold-changed'){$hold.revision=3}
    $work=[pscustomobject]@{run=$run;workflowPageComplete=$true;legacyPageComplete=$true;activeRuns=1;onlyActiveId=$run.id;legacyActive=0;modelCount=0;childCount=0;clientCount=0;otherInstalledProcessCount=0;workflowSnapshot=1;legacyIds=@('old.job')}
    $script:state=$state;$script:helper=$helper;$script:hold=$hold;$script:work=$work
    $adapter=[pscustomobject]@{
        kind='fixture';state=$state
        ReadPriorStage={param($c)
            $script:state.priorReads++
            $recovery=Join-Path $c.priorStageRoot 'Recovery'
            if($script:state.scenario -eq 'prior-late-marker' -and $script:state.priorReads -eq 2){[IO.File]::WriteAllText((Join-Path $recovery 'intent.json'),'fixture late marker')}
            $code=if($script:state.scenario -eq 'prior-access'){'prior-recovery-unreadable'}elseif($script:state.scenario -eq 'prior-writer'){'prior-writer-unresolved'}elseif($script:state.scenario -eq 'prior-custody'){'prior-custody-untrusted'}elseif(@(Get-ChildItem -LiteralPath $recovery -Force).Count -ne 0){'prior-recovery-not-empty'}else{'prior-recovery-empty'}
            [pscustomobject]@{admitted=($code -ceq 'prior-recovery-empty');code=$code;priorRecovery=$recovery}
        }
        Preflight={param($c,$m) if($script:state.scenario -eq 'preflight-fail'){throw 'Fixture preflight refusal.'}}
        ReadOwner={param($c,$phase)
            if($script:state.scenario -eq 'old-pair-drift' -and $phase -ceq 'before-stop'){[IO.File]::WriteAllText((Join-Path $c.installedRoot 'Plugins\Service\pegasus.programming\service-plugin.json'),'drifted-old-service')}
            [pscustomobject]@{service=[pscustomobject]@{state='Running';pid=$(if($script:state.scenario -eq 'prior-generation'){1002}else{1001});startUtc='2026-11-09T23:00:00.0000000Z';image=(Join-Path $c.installedRoot 'Applications\Worker\Cerebral.Worker.exe');accountSid='S-1-5-19';startMode='Auto'};bindingId='fixture-r2-binding';hold=$script:hold;lifecycle=[pscustomobject]@{revision=0;stagedVersion=$null;desiredGeneration='legacy';observedGeneration='legacy';desiredVersion='1.3.1';observedVersion='1.3.1';observedLoaded=$true;activeRuns=0;restartRequired=$false};work=$script:work}
        }
        ReadOtherPlugins={param($c) [pscustomobject]@{serviceOther=(Snapshot (Join-Path $c.installedRoot 'Plugins\Service\other'))}}
        Stop={param($c,$old) $script:state.stopCalls++;if($script:state.scenario -eq 'stop-fail'){throw 'Fixture Stop uncertain.'};$script:state.service='Stopped'}
        ReadStopped={param($c,$old) [pscustomobject]@{scmStopped=($script:state.service -eq 'Stopped');oldPidExited=$true;replacementAbsent=$true;childCount=0;writerExcluded=$true}}
        Backup={param($c)
            if($script:state.scenario -eq 'backup-fail'){throw 'Fixture backup refused.'}
            $base=Join-Path $c.recoveryRoot 'Preimage'
            foreach($item in @(@{name='Program';path=$c.installedRoot},@{name='Data';path=$c.dataRoot},@{name='OldPair\Service';path=(Join-Path $c.installedRoot 'Plugins\Service\pegasus.programming')},@{name='OldPair\Desktop';path=(Join-Path $c.installedRoot 'Plugins\Desktop\pegasus.programming')})){
                $dst=Join-Path $base $item.name
                [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($dst))|Out-Null
                Copy-Item -LiteralPath $item.path -Destination $dst -Recurse
                AssertSameContent $dst (Snapshot $item.path)
            }
            foreach($userRoot in $c.userRoots){if(-not (UnderPath $userRoot $c.dataRoot)){$dst=Join-Path $base 'ExternalUser';Copy-Item -LiteralPath $userRoot -Destination $dst -Recurse;AssertSameContent $dst (Snapshot $userRoot)}}
            [pscustomobject]@{verified=$true;program=$true;data=$true;userRoots=$true;pair=$true}
        }
        Publish={param($c,$m)
            $script:state.publishCalls++
            if($script:state.scenario -eq 'publisher-uncertain'){
                Put $c 'publisherUncertain' $true
                throw 'Fixture publisher exit could not be confirmed.'
            }
            & $script:helper -Mode publish -FixtureRoot $c.fixtureRoot -SourcePairRoot $c.sourcePairRoot -InstalledRoot $c.installedRoot -RecoveryRoot $c.recoveryRoot -ManifestPath $c.manifestPath -ExpectedManifestSha $c.expectedManifestSha -FailurePoint $(if($script:state.scenario -eq 'publish-fail'){'after-service'}else{'none'})|Out-Null
        }
        AssertPublished={param($c,$m,$pins)
            AssertPair (Join-Path $c.installedRoot 'Plugins') $m -InstalledLayout
            AssertSameFiles (Join-Path $c.installedRoot 'Applications') $pins.core
            AssertSameFiles (Join-Path $c.installedRoot 'Resources') $pins.resources
            AssertSameFiles (Join-Path $c.installedRoot 'Plugins\Service\other') $pins.otherPlugins.serviceOther
            AssertSameFiles $c.dataRoot $c.dataBefore
            [pscustomobject]@{pair=$true;corePreserved=$true;dataPreserved=$true;otherPluginsPreserved=$true;scmStopped=($script:state.service -eq 'Stopped');writerExcluded=$true;bindingId='fixture-r2-binding';serviceImage=$pins.serviceImage;serviceAccountSid='S-1-5-19';serviceStartMode='Auto'}
        }
        Start={param($c) $script:state.startCalls++;$script:state.service='Running'}
        ObserveHold={param($c) $script:state.holdCalls++;[pscustomobject]@{hold=$script:hold;sameNativeOwner=$true;newWorkflowRows=$(if($script:state.scenario -eq 'gap'){1}else{0});newLegacyIds=0;capturedCount=0;observedWritersAbsent=$true;gapBounded=($script:state.scenario -ne 'gap')}}
        AcceptService={param($c,$m) [pscustomobject]@{loadedVersion='1.6.12';loadedGeneration='legacy';loaded=($script:state.scenario -ne 'accept-fail');restartRequired=$false;oldUnknownNever=$true;noReplay=$true;noSubmit=$true;dataPreserved=$true;otherPluginsPreserved=$true;corePreserved=$true;newPid=2002}}
        RestoreOldPair={param($c) $script:state.restoreCalls++;& $script:helper -Mode restore -FixtureRoot $c.fixtureRoot -SourcePairRoot $c.sourcePairRoot -InstalledRoot $c.installedRoot -RecoveryRoot $c.recoveryRoot -ManifestPath $c.manifestPath -ExpectedManifestSha $c.expectedManifestSha}
        StopCandidate={param($c) $script:state.candidateStopCalls++;$script:state.service='Stopped'}
    }
    return $adapter
}

$cases=[Collections.Generic.List[string]]::new()
try{
    foreach($scenario in @('success','user-outside','preflight-fail','source-extra','lifecycle-override','hold-changed','stop-fail','backup-fail','publish-fail','publisher-uncertain','gap','accept-fail','prior-marker','prior-unlisted','prior-access','prior-writer','prior-custody','prior-generation','prior-late-marker','old-pair-drift')){
        $fixture=New-Case $scenario;$cases.Add($fixture.root)
        $adapter=New-Adapter $scenario
        $result=Invoke-ProgrammingPairTransition $fixture.context $adapter
        switch($scenario){
            'success' {if($result.state -cne 'service-installed-held-desktop-pending' -or $adapter.state.stopCalls -ne 1 -or $adapter.state.startCalls -ne 1 -or $adapter.state.holdCalls -ne 1 -or $result.dataRestoreAttempts -ne 0){throw ('Fixture success failed: '+($result|ConvertTo-Json -Compress))}}
            'user-outside' {if($result.state -cne 'service-installed-held-desktop-pending' -or -not [IO.File]::Exists((Join-Path $fixture.context.recoveryRoot 'Preimage\ExternalUser\prefs.json'))){throw 'External user root was not retained.'}}
            'preflight-fail' {if($result.state -cne 'preflight-refused' -or $adapter.state.stopCalls -ne 0){throw 'Preflight crossed Stop gate.'}}
            'source-extra' {if($result.state -cne 'preflight-refused' -or $adapter.state.stopCalls -ne 0){throw 'Unlisted pair leaf crossed Stop gate.'}}
            'lifecycle-override' {if($result.state -cne 'preflight-refused' -or $adapter.state.stopCalls -ne 0){throw 'Managed lifecycle override crossed Stop gate.'}}
            'hold-changed' {if($result.state -cne 'preflight-refused' -or $adapter.state.stopCalls -ne 0){throw 'Changed owner Hold crossed Stop gate.'}}
            'stop-fail' {if($result.state -cne 'held-after-stop-or-attempt' -or $adapter.state.publishCalls -ne 0){throw 'Stop failure crossed publication gate.'}}
            'backup-fail' {if($result.state -cne 'held-after-stop-or-attempt' -or $adapter.state.publishCalls -ne 0){throw 'Backup failure crossed publication gate.'}}
            'publish-fail' {if($result.state -cne 'held-after-stop-or-attempt' -or $adapter.state.restoreCalls -ne 1 -or $result.oldPairRestoredBeforeStart -ne $true -or $adapter.state.startCalls -ne 0 -or [IO.File]::ReadAllText((Join-Path $fixture.context.installedRoot 'Plugins\Service\pegasus.programming\service-plugin.json')) -cne 'old-service'){throw ('Prestart publication restore failed: '+($result|ConvertTo-Json -Compress))}}
            'publisher-uncertain' {if($result.state -cne 'recovery-required-before-start' -or $result.publisherWriterUnresolved -ne $true -or $adapter.state.stopCalls -ne 1 -or $adapter.state.publishCalls -ne 1 -or $adapter.state.restoreCalls -ne 0 -or $adapter.state.startCalls -ne 0 -or $adapter.state.candidateStopCalls -ne 0 -or $result.dataRestoreAttempts -ne 0){throw ('Unresolved publisher crossed restoration or Start gate: '+($result|ConvertTo-Json -Compress))}}
            'gap' {if($result.state -cne 'recovery-required-after-start' -or $adapter.state.candidateStopCalls -ne 1 -or $result.dataRestoreAttempts -ne 0){throw 'Startup gap failure restored data or missed candidate stop.'}}
            'accept-fail' {if($result.state -cne 'recovery-required-after-start' -or $adapter.state.candidateStopCalls -ne 1 -or $result.dataRestoreAttempts -ne 0){throw 'Poststart load failure restored data or missed candidate stop.'}}
            {$_ -in @('prior-marker','prior-unlisted','prior-access','prior-writer','prior-custody')} {if($result.state -cne 'preflight-refused' -or $result.failureStage -cne 'prior-stage' -or $adapter.state.priorReads -ne 1 -or $adapter.state.stopCalls -ne 0 -or [IO.File]::Exists($fixture.context.intentPath)){throw ('Prior stage refusal crossed intent or Stop: '+$scenario)}}
            'prior-generation' {if($result.state -cne 'preflight-refused' -or $adapter.state.stopCalls -ne 0 -or [IO.File]::Exists($fixture.context.intentPath)){throw 'Prior native generation crossed intent.'}}
            'prior-late-marker' {if($result.state -cne 'preflight-refused' -or $result.failureStage -cne 'prior-stage' -or $adapter.state.priorReads -ne 2 -or $adapter.state.stopCalls -ne 0 -or [IO.File]::Exists($fixture.context.intentPath)){throw 'Late prior Recovery marker crossed intent.'}}
            'old-pair-drift' {if($result.state -cne 'held-after-intent-before-stop' -or $adapter.state.stopCalls -ne 0 -or -not [IO.File]::Exists($fixture.context.intentPath)){throw 'Fresh old-pair drift was not stopped before Stop.'}}
        }
        if(-not [IO.File]::Exists($fixture.context.resultPath)){throw 'Protected fixture result absent.'}
    }
    'fixtureCases=20; installedEffects=0; sdkCalls=0; serviceCommands=0'
}finally{
    foreach($case in $cases){$full=[IO.Path]::GetFullPath($case);if($full.StartsWith($fixtureParent.TrimEnd('\')+'\',[StringComparison]::OrdinalIgnoreCase) -and (Split-Path -Leaf $full) -cmatch '\A[0-9a-f]{32}\z' -and [IO.Directory]::Exists($full)){Remove-Item -LiteralPath $full -Recurse -Force}}
}
