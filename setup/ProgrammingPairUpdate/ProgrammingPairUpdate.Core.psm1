Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'

$script:FixedInstalled='C:\Program Files\Pegasus\Cerebral'
$script:FixedData='C:\ProgramData\Pegasus\Cerebral'
$script:OldRun='9ecc2a3ba59946229dc79ae7f0c45c69'
$script:OldEffect='42ce8a4c6c6045b9b84712f2f7afdb85'
$script:OldHold='156cfa88840c4e468125937e429f6f6a'
$script:ApprovedPairManifestSha=$null # Bind only after corrected candidate review and explicit plugin approval.
$script:PriorStageRoot='C:\Program Files\PegasusCerebral-ProgrammingPairUpdate-3E99FFD33E20430E8012C77CE20A30FA'
$script:PriorCustodySha='175815e9688ad6aae8e3e3b1556e148b1953fbb0c0ba7e9533220d1a81bc7c5f'
$script:PriorOwnerPid=72108
$script:PriorOwnerStartUtc='2026-11-09T22:45:12.8352690Z'

function Require([bool]$ok,[string]$message){if(-not $ok){throw "Programming pair update held: $message"}}
function Sha([string]$path){(Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()}
function SamePath([string]$a,[string]$b){[IO.Path]::GetFullPath($a).TrimEnd('\').Equals([IO.Path]::GetFullPath($b).TrimEnd('\'),[StringComparison]::OrdinalIgnoreCase)}
function UnderPath([string]$path,[string]$parent){[IO.Path]::GetFullPath($path).StartsWith([IO.Path]::GetFullPath($parent).TrimEnd('\')+'\',[StringComparison]::OrdinalIgnoreCase)}
function NoReparse([string]$path){for($p=[IO.Path]::GetFullPath($path);$p;$p=[IO.Path]::GetDirectoryName($p)){if([IO.File]::Exists($p) -or [IO.Directory]::Exists($p)){Require (([IO.File]::GetAttributes($p) -band [IO.FileAttributes]::ReparsePoint) -eq 0) 'Reparse path.'}}}
function NewJson([string]$path,$value){$bytes=[Text.UTF8Encoding]::new($false).GetBytes(($value|ConvertTo-Json -Depth 16 -Compress));$f=[IO.File]::Open($path,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::Read);try{$f.Write($bytes);$f.Flush($true)}finally{$f.Dispose()}}
function Put($context,[string]$name,$value){$context|Add-Member -NotePropertyName $name -NotePropertyValue $value -Force}

function Read-PairManifest([string]$path,[string]$expectedSha){
    Require ([IO.File]::Exists($path) -and $expectedSha -cmatch '\A[0-9a-f]{64}\z' -and (Sha $path) -ceq $expectedSha) 'Reviewed pair manifest pin missing or changed.'
    $m=Get-Content -LiteralPath $path -Raw|ConvertFrom-Json -Depth 12
    Require ($m.PSObject.Properties.Name -contains 'Service' -and $m.PSObject.Properties.Name -contains 'Desktop' -and @($m.Service).Count -eq 13 -and @($m.Desktop).Count -eq 3) 'Closed pair manifest shape changed.'
    $seen=[Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach($group in @('Service','Desktop')){
        foreach($row in $m.$group){
            $relative=[string]$row.path
            Require ($relative -cmatch '\A[A-Za-z0-9._/-]+\z' -and $relative -cnotmatch '(^|/)(\.|\.\.|)(/|$)' -and $seen.Add(($group+'/'+$relative))) 'Pair manifest path invalid or duplicated.'
            Require ([long]$row.bytes -ge 0 -and [string]$row.sha256 -cmatch '\A[0-9a-f]{64}\z') 'Pair manifest leaf pin invalid.'
        }
    }
    return $m
}
function Snapshot([string]$root){
    Require ([IO.Directory]::Exists($root)) 'Required tree is absent.'
    NoReparse $root
    $base=[IO.Path]::GetFullPath($root).TrimEnd('\')
    $pending=[Collections.Generic.Stack[string]]::new();$pending.Push($base)
    $files=[Collections.Generic.List[object]]::new();$dirs=[Collections.Generic.List[object]]::new()
    while($pending.Count -gt 0){
        foreach($item in Get-ChildItem -LiteralPath $pending.Pop() -Force){
            Require (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0) 'Tree contains reparse entry.'
            $rel=$item.FullName.Substring($base.Length+1).Replace('\','/')
            if($item.PSIsContainer){$dirs.Add([pscustomobject]@{path=$rel;aclSddl=(Get-Acl -LiteralPath $item.FullName).Sddl;attributes=[int]$item.Attributes;lastWriteUtcTicks=$item.LastWriteTimeUtc.Ticks});$pending.Push($item.FullName)}
            else{$files.Add([pscustomobject]@{path=$rel;bytes=[long]$item.Length;sha256=(Sha $item.FullName);aclSddl=(Get-Acl -LiteralPath $item.FullName).Sddl;attributes=[int]$item.Attributes;lastWriteUtcTicks=$item.LastWriteTimeUtc.Ticks})}
        }
    }
    return [pscustomobject]@{files=@($files|Sort-Object -Property path -CaseSensitive);directories=@($dirs|Sort-Object -Property path -CaseSensitive);rootAclSddl=(Get-Acl -LiteralPath $root).Sddl}
}
function AssertSameFiles([string]$root,$saved){
    $actual=Snapshot $root
    Require ($actual.files.Count -eq @($saved.files).Count -and $actual.directories.Count -eq @($saved.directories).Count -and $actual.rootAclSddl -ceq $saved.rootAclSddl) 'Tree topology or root ACL changed.'
    for($i=0;$i -lt $actual.files.Count;$i++){Require ($actual.files[$i].path -ceq $saved.files[$i].path -and $actual.files[$i].bytes -eq $saved.files[$i].bytes -and $actual.files[$i].sha256 -ceq $saved.files[$i].sha256 -and $actual.files[$i].aclSddl -ceq $saved.files[$i].aclSddl -and $actual.files[$i].attributes -eq $saved.files[$i].attributes -and $actual.files[$i].lastWriteUtcTicks -eq $saved.files[$i].lastWriteUtcTicks) 'Tree file bytes or metadata changed.'}
    for($i=0;$i -lt $actual.directories.Count;$i++){Require ($actual.directories[$i].path -ceq $saved.directories[$i].path -and $actual.directories[$i].aclSddl -ceq $saved.directories[$i].aclSddl -and $actual.directories[$i].attributes -eq $saved.directories[$i].attributes -and $actual.directories[$i].lastWriteUtcTicks -eq $saved.directories[$i].lastWriteUtcTicks) 'Tree directory metadata changed.'}
}
function AssertSameContent([string]$root,$saved){
    $actual=Snapshot $root
    Require ($actual.files.Count -eq @($saved.files).Count -and $actual.directories.Count -eq @($saved.directories).Count) 'Copied tree topology changed.'
    for($i=0;$i -lt $actual.files.Count;$i++){Require ($actual.files[$i].path -ceq $saved.files[$i].path -and $actual.files[$i].bytes -eq $saved.files[$i].bytes -and $actual.files[$i].sha256 -ceq $saved.files[$i].sha256) 'Copied tree file bytes changed.'}
    for($i=0;$i -lt $actual.directories.Count;$i++){Require ($actual.directories[$i].path -ceq $saved.directories[$i].path) 'Copied tree directory changed.'}
}
function AssertPair([string]$pairRoot,$manifest,[switch]$InstalledLayout){
    $parts=@{Service='Service';Desktop='Desktop'}
    foreach($group in $parts.Keys){
        $root=if($InstalledLayout){Join-Path $pairRoot ($group+'\pegasus.programming')}else{Join-Path $pairRoot $group}
        $saved=Snapshot $root
        $pins=[Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
        foreach($row in $manifest.$group){$pins.Add([string]$row.path,$row)}
        Require ($saved.files.Count -eq $pins.Count) 'Pair has extra or missing file.'
        foreach($row in $saved.files){Require ($pins.ContainsKey($row.path)) 'Pair has unlisted file.';$pin=$pins[$row.path];Require ($row.bytes -eq [long]$pin.bytes -and $row.sha256 -ceq [string]$pin.sha256) 'Pair leaf differs from reviewed pin.'}
    }
}
function CountNewOrdinal($before,$after){$prior=[Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal);foreach($id in $before){$null=$prior.Add([string]$id)};$count=0;foreach($id in $after){if(-not $prior.Contains([string]$id)){$count++}};return $count}
function TreeFootprint([string]$root){
    Require ([IO.Directory]::Exists($root)) 'Recovery source tree absent.'
    NoReparse $root
    $pending=[Collections.Generic.Stack[string]]::new();$pending.Push($root)
    [long]$bytes=0;[long]$entries=1
    while($pending.Count -gt 0){foreach($item in Get-ChildItem -LiteralPath $pending.Pop() -Force){Require (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0) 'Recovery source contains reparse entry.';$entries++;if($item.PSIsContainer){$pending.Push($item.FullName)}else{$bytes=[long]($bytes+[long]$item.Length)}}}
    return [pscustomobject]@{bytes=$bytes;entries=$entries}
}
function Test-RecoveryCapacity($c){
    Require (-not (UnderPath $c.sourcePairRoot $c.installedRoot) -and -not (UnderPath $c.installedRoot $c.sourcePairRoot)) 'Source pair overlaps installed program.'
    $sources=[Collections.Generic.List[string]]::new();$sources.Add($c.installedRoot);$sources.Add($c.dataRoot);$sources.Add($c.sourcePairRoot)
    foreach($userRoot in $c.userRoots){
        Require (-not (SamePath $userRoot $c.installedRoot) -and -not (UnderPath $userRoot $c.installedRoot) -and -not (UnderPath $c.installedRoot $userRoot)) 'User root overlaps installed program.'
        if(UnderPath $userRoot $c.dataRoot){continue}
        Require (-not (SamePath $userRoot $c.dataRoot) -and -not (UnderPath $c.dataRoot $userRoot)) 'User root overlaps service data.'
        $sources.Add($userRoot)
    }
    [long]$bytes=0;[long]$entries=0
    foreach($source in $sources){$size=TreeFootprint $source;$bytes=[long]($bytes+$size.bytes);$entries=[long]($entries+$size.entries)}
    # Another full candidate copy is staged by the helper before swapping the two folders.
    $pair=TreeFootprint $c.sourcePairRoot;$bytes=[long]($bytes+$pair.bytes);$entries=[long]($entries+$pair.entries)
    $metadata=[long]($entries*4096)
    $reserve=[long][Math]::Max([long]1GB,[long][Math]::Ceiling($bytes*0.10))
    $required=[long]($bytes+$metadata+$reserve)
    $drive=[IO.DriveInfo]::new([IO.Path]::GetPathRoot([IO.Path]::GetFullPath($c.recoveryRoot)))
    Require ($drive.IsReady -and $drive.AvailableFreeSpace -ge $required) 'Recovery volume lacks space for full preimages, pair staging, metadata and reserve.'
    return [pscustomobject]@{requiredBytes=$required;availableBytes=$drive.AvailableFreeSpace;sourceBytes=$bytes;entryCount=$entries}
}

function RequireOldWork($e){
    $r=$e.run
    Require ($r.id -ceq $script:OldRun -and $r.submission.conversationId -ceq 'fff83bb66a6b4cb1b678efdac4d48947' -and $r.submission.definitionId -ceq 'pegasus.conversation:chat' -and $r.submission.definitionVersion -ceq '1.0.1' -and $r.cancelRequested -eq $true -and $r.effect.id -ceq $script:OldEffect -and $r.effect.commandId -ceq 'cerebral.host:compact' -and $r.effect.commandVersion -eq 1 -and $r.effect.replayPolicy -ceq 'never' -and $null -eq $r.effect.result -and $null -eq $r.effect.providerReceiptId -and $null -eq $r.effect.error) 'Old uncertain effect changed.'
    Require ($r.status -ceq 'waiting' -and $r.revision -eq 91 -and $r.effect.state -ceq 'unknown') 'Old continuation disposition changed.'
    $bindings=@($r.submission.settingsSnapshot.packageBindings)
    $host=@($bindings|Where-Object {$_.id -ceq 'cerebral.host' -and $_.version -ceq '1.2.1'})
    $chat=@($bindings|Where-Object {$_.id -ceq 'pegasus.conversation' -and $_.version -ceq '1.0.0'})
    Require ($bindings.Count -eq 2 -and $host.Count -eq 1 -and $chat.Count -eq 1) 'Saved old package binding identity changed.'
    $dependency=@($chat[0].dependencies)
    Require ($host[0].loaded -eq $true -and @($host[0].dependencies).Count -eq 0 -and $null -eq $host[0].generation -and $chat[0].loaded -eq $true -and $null -eq $chat[0].generation -and $dependency.Count -eq 1 -and $dependency[0].id -ceq 'cerebral.host' -and $dependency[0].exactVersion -ceq '1.2.1' -and $dependency[0].resolvedVersion -ceq '1.2.1' -and $dependency[0].optional -eq $false -and $dependency[0].available -eq $true -and $null -eq $dependency[0].minimumVersion -and $null -eq $dependency[0].maximumVersionExclusive) 'Saved old package dependency changed.'
    Require ($e.workflowPageComplete -eq $true -and $e.legacyPageComplete -eq $true -and $e.activeRuns -eq 1 -and $e.onlyActiveId -ceq $script:OldRun -and $e.legacyActive -eq 0 -and $e.modelCount -eq 0 -and $e.childCount -eq 0 -and $e.clientCount -eq 0 -and $e.otherInstalledProcessCount -eq 0) 'Owner work, model, child or client is active or unbounded.'
}
function RequireHold($h){Require ($h.contract -ceq 'cerebral.owner-work-hold/1' -and $h.holdId -ceq $script:OldHold -and $h.generation -eq 1 -and $h.revision -eq 2 -and $h.engineEpoch -eq 1 -and $h.state -ceq 'held' -and $h.enginePaused -eq $true -and @($h.work).Count -eq 0) 'Exact owner maintenance Hold changed.'}

function Invoke-ProgrammingPairTransition($c,$adapter){
    if($adapter.kind -ceq 'fixture'){
        Require ($c.fixture -eq $true -and (UnderPath $c.installedRoot $c.fixtureParent) -and (UnderPath $c.dataRoot $c.fixtureParent)) 'Fixture escaped task-owned root.'
    }else{
        Require ($adapter.kind -ceq 'windows' -and $c.fixture -eq $false -and (SamePath $c.installedRoot $script:FixedInstalled) -and (SamePath $c.dataRoot $script:FixedData) -and $script:ApprovedPairManifestSha -cmatch '\A[0-9a-f]{64}\z' -and $c.expectedManifestSha -ceq $script:ApprovedPairManifestSha -and $c.priorStageRoot -ceq $script:PriorStageRoot -and $c.priorCustodySha -ceq $script:PriorCustodySha -and $c.expectedOldPid -eq $script:PriorOwnerPid -and $c.expectedOldStartUtc -ceq $script:PriorOwnerStartUtc) 'Production pair or prior attempt identity changed.'
    }
    $stage='prior-stage';$stopAttempted=$false;$startAttempted=$false;$publicationAttempted=$false
    $report=[ordered]@{contract='pegasus.cerebral.programming-pair-transition/1';state='review-held';manifestSha256=$c.expectedManifestSha;failureStage=$null;stopAttempts=0;startAttempts=0;holdStatusReadsAfterStart=0;holdMutationAttempts=0;dataRestoreAttempts=0;oldRun=$script:OldRun;oldEffect=$script:OldEffect;oldHold=$script:OldHold}
    try{
        $prior=& $adapter.ReadPriorStage $c
        $report.priorRecovery=$prior.priorRecovery
        $report.priorDisposition=$prior.code
        Require ($prior.admitted -eq $true -and $prior.code -ceq 'prior-recovery-empty' -and $prior.priorRecovery -ceq (Join-Path $c.priorStageRoot 'Recovery')) 'Prior attempt cannot be admitted.'
        $stage='preflight'
        $manifest=Read-PairManifest $c.manifestPath $c.expectedManifestSha
        AssertPair $c.sourcePairRoot $manifest
        $null=Test-RecoveryCapacity $c
        & $adapter.Preflight $c $manifest
        $before=& $adapter.ReadOwner $c 'before'
        RequireOldWork $before.work;RequireHold $before.hold
        $report.preStopHoldObservation='supported live owner status';$report.preStopHoldId=$before.hold.holdId
        Require ($before.service.state -ceq 'Running' -and $before.service.pid -eq $c.expectedOldPid -and $before.service.startUtc -ceq $c.expectedOldStartUtc -and $before.service.image -ceq (Join-Path $c.installedRoot 'Applications\Worker\Cerebral.Worker.exe') -and $before.lifecycle.revision -eq 0 -and $before.lifecycle.stagedVersion -eq $null -and $before.lifecycle.desiredGeneration -ceq 'legacy' -and $before.lifecycle.observedGeneration -ceq 'legacy' -and $before.lifecycle.desiredVersion -ceq '1.3.1' -and $before.lifecycle.observedVersion -ceq '1.3.1' -and $before.lifecycle.observedLoaded -eq $true -and $before.lifecycle.activeRuns -eq 0 -and $before.lifecycle.restartRequired -eq $false) 'Installed owner or legacy lifecycle changed.'
        Require (-not [IO.File]::Exists((Join-Path $c.installedRoot 'Plugins\Service\.lifecycle\pegasus.programming.json'))) 'Managed package lifecycle override exists.'
        $c.oldService=$before.service;$c.beforeWorkflowSnapshot=$before.work.workflowSnapshot;$c.beforeLegacyIds=@($before.work.legacyIds)
        # These are fresh after-failure admission baselines. The empty trusted
        # prior Recovery is the separate proof that the prior Stop path did not begin.
        $pins=[ordered]@{core=(Snapshot (Join-Path $c.installedRoot 'Applications'));resources=(Snapshot (Join-Path $c.installedRoot 'Resources'));oldPairService=(Snapshot (Join-Path $c.installedRoot 'Plugins\Service\pegasus.programming'));oldPairDesktop=(Snapshot (Join-Path $c.installedRoot 'Plugins\Desktop\pegasus.programming'));otherPlugins=(& $adapter.ReadOtherPlugins $c);bindingId=$before.bindingId;serviceImage=$before.service.image;serviceAccountSid=$before.service.accountSid;serviceStartMode=$before.service.startMode}
        Put $c 'coreBefore' $pins.core;Put $c 'resourcesBefore' $pins.resources;Put $c 'otherPluginsBefore' $pins.otherPlugins;Put $c 'bindingIdBefore' $pins.bindingId
        $stage='prior-stage';$prior=& $adapter.ReadPriorStage $c
        $report.priorDisposition=$prior.code
        Require ($prior.admitted -eq $true -and $prior.code -ceq 'prior-recovery-empty' -and $prior.priorRecovery -ceq (Join-Path $c.priorStageRoot 'Recovery')) 'Prior attempt changed before intent.'
        NewJson $c.intentPath ([ordered]@{contract='pegasus.cerebral.programming-pair-intent/1';manifestSha256=$c.expectedManifestSha;oldPid=$before.service.pid;oldStartUtc=$before.service.startUtc;oldHold=$script:OldHold;createdUtc=[DateTime]::UtcNow.ToString('O')})
        $stage='stop';$again=& $adapter.ReadOwner $c 'before-stop';RequireOldWork $again.work;RequireHold $again.hold
        Require ($again.service.pid -eq $c.expectedOldPid -and $again.service.pid -eq $before.service.pid -and $again.service.startUtc -ceq $c.expectedOldStartUtc -and $again.service.startUtc -ceq $before.service.startUtc -and $again.service.image -ceq $before.service.image -and $again.service.accountSid -ceq $before.service.accountSid -and $again.service.startMode -ceq $before.service.startMode -and $again.bindingId -ceq $before.bindingId -and $again.lifecycle.revision -eq 0 -and $again.lifecycle.desiredVersion -ceq '1.3.1' -and $again.lifecycle.observedVersion -ceq '1.3.1') 'Owner generation, binding or lifecycle changed before Stop.'
        Require ($again.work.workflowSnapshot -eq $before.work.workflowSnapshot -and ((@($again.work.legacyIds)|ConvertTo-Json -Compress) -ceq (@($before.work.legacyIds)|ConvertTo-Json -Compress))) 'Accepted work inventory changed before Stop.'
        AssertSameFiles (Join-Path $c.installedRoot 'Plugins\Service\pegasus.programming') $pins.oldPairService
        AssertSameFiles (Join-Path $c.installedRoot 'Plugins\Desktop\pegasus.programming') $pins.oldPairDesktop
        $stopAttempted=$true;$report.stopAttempts=1;& $adapter.Stop $c $again.service
        $stage='stopped';$stopped=& $adapter.ReadStopped $c $again.service
        Require ($stopped.scmStopped -eq $true -and $stopped.oldPidExited -eq $true -and $stopped.replacementAbsent -eq $true -and $stopped.childCount -eq 0 -and $stopped.writerExcluded -eq $true) 'Stopped-state exclusion failed.'
        AssertSameFiles (Join-Path $c.installedRoot 'Plugins\Service\pegasus.programming') $pins.oldPairService
        AssertSameFiles (Join-Path $c.installedRoot 'Plugins\Desktop\pegasus.programming') $pins.oldPairDesktop
        $report.stoppedHoldPreservationBasis='pre-Stop owner status plus writer exclusion and unchanged data bytes; no stopped-time SDK read'
        $stage='backup';$backup=& $adapter.Backup $c
        Require ($backup.verified -eq $true -and $backup.program -eq $true -and $backup.data -eq $true -and $backup.userRoots -eq $true -and $backup.pair -eq $true) 'Whole-root and pair preimages are incomplete.'
        Put $c 'dataBefore' (Snapshot $c.dataRoot)
        $stage='publish';$publicationAttempted=$true;& $adapter.Publish $c $manifest
        $published=& $adapter.AssertPublished $c $manifest $pins
        Require ($published.pair -eq $true -and $published.corePreserved -eq $true -and $published.dataPreserved -eq $true -and $published.otherPluginsPreserved -eq $true -and $published.scmStopped -eq $true -and $published.writerExcluded -eq $true -and $published.bindingId -ceq $pins.bindingId -and $published.serviceImage -ceq $pins.serviceImage -and $published.serviceAccountSid -ceq $pins.serviceAccountSid -and $published.serviceStartMode -ceq $pins.serviceStartMode) 'Published pair or prestart owner guard changed.'
        $stage='start';$startAttempted=$true;$report.startAttempts=1;& $adapter.Start $c
        $stage='hold';$report.holdStatusReadsAfterStart=1;$held=& $adapter.ObserveHold $c
        RequireHold $held.hold
        $report.postStartHoldObservation='fresh supported runtime owner status'
        Require ($held.sameNativeOwner -eq $true -and $held.newWorkflowRows -eq 0 -and $held.newLegacyIds -eq 0 -and $held.capturedCount -eq 0 -and $held.observedWritersAbsent -eq $true -and $held.gapBounded -eq $true) 'Startup gap or Hold requires disposition.'
        $stage='accept';$accept=& $adapter.AcceptService $c $manifest
        Require ($accept.loadedVersion -ceq $c.expectedServiceVersion -and $accept.loadedGeneration -ceq 'legacy' -and $accept.loaded -eq $true -and $accept.restartRequired -eq $false -and $accept.oldUnknownNever -eq $true -and $accept.noReplay -eq $true -and $accept.noSubmit -eq $true -and $accept.dataPreserved -eq $true -and $accept.otherPluginsPreserved -eq $true -and $accept.corePreserved -eq $true) 'Installed service pair acceptance failed.'
        $report.state='service-installed-held-desktop-pending';$report.newPid=$accept.newPid;$report.holdId=$held.hold.holdId;$report.desktopAcceptance='pending normal Main startup and supported catalog readback'
    }catch{
        $report.state=if($startAttempted){'recovery-required-after-start'}elseif($stopAttempted){'held-after-stop-or-attempt'}elseif([IO.File]::Exists($c.intentPath)){'held-after-intent-before-stop'}else{'preflight-refused'}
        $report.failureStage=$stage;$report.failureType=$_.Exception.GetType().Name
        if($stage -ceq 'prior-stage'){$report.failureCode=if($report.Contains('priorDisposition') -and $report['priorDisposition']){$report['priorDisposition']}else{'prior-inspection-uncertain'}}
        $report.failureDetail=([string]$_.Exception.Message).Substring(0,[Math]::Min(500,([string]$_.Exception.Message).Length))
        if($publicationAttempted -and -not $startAttempted){
            if($null -ne $c.PSObject.Properties['publisherUncertain'] -and $c.publisherUncertain -eq $true){$report.publisherWriterUnresolved=$true;$report.state='recovery-required-before-start'}
            else{try{$restored=& $adapter.RestoreOldPair $c;Require ($restored.verified -eq $true -and $restored.scmStopped -eq $true) 'Prestart pair restoration was not verified.';$report.oldPairRestoredBeforeStart=$true}catch{$report.prestartPairRestorationUncertain=$true;$report.state='recovery-required-before-start'}}
        }
        if($startAttempted){try{& $adapter.StopCandidate $c}catch{$report.candidateStopUncertain=$true}}
    }finally{
        $report.finishedUtc=[DateTime]::UtcNow.ToString('O')
        try{NewJson $c.resultPath $report}catch{throw 'Transition result could not be recorded; preserve recovery and do not retry.'}
    }
    return [pscustomobject]$report
}

Export-ModuleMember -Function Invoke-ProgrammingPairTransition,Read-PairManifest,Snapshot,AssertSameFiles,AssertSameContent,AssertPair,CountNewOrdinal,TreeFootprint,Test-RecoveryCapacity,Sha,SamePath,UnderPath,NoReparse,Require,RequireHold,NewJson,Put
