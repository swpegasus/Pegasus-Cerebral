Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$script:ApprovedManifest = '1bf589bc4ac07da17b62bebb401d2dd781586a9bc5c176dfe7bce3d7daf43918'
$script:ApprovedHelper = 'beafe2245a2fe2fcec58403fd6e5583fd36322111c03dddcdd4961f22a449492'
$script:InstalledRoot = 'C:\Program Files\Pegasus\Cerebral'
$script:DataRoot = 'C:\ProgramData\Pegasus\Cerebral'
$script:StagePrefix = 'C:\Program Files\PegasusCerebral-R2Update-'
$script:Service = 'PegasusCerebral'
$script:OldRun = '9ecc2a3ba59946229dc79ae7f0c45c69'
$script:OldEffect = '42ce8a4c6c6045b9b84712f2f7afdb85'

function Require([bool]$Pass, [string]$Message) { if (-not $Pass) { throw "R2 Core update held: $Message" } }
function Hash-File([string]$Path) { (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant() }
function Same-Path([string]$A, [string]$B) { [IO.Path]::GetFullPath($A).TrimEnd('\').Equals([IO.Path]::GetFullPath($B).TrimEnd('\'), [StringComparison]::OrdinalIgnoreCase) }
function Under-Path([string]$Path, [string]$Parent) { [IO.Path]::GetFullPath($Path).StartsWith([IO.Path]::GetFullPath($Parent).TrimEnd('\')+'\', [StringComparison]::OrdinalIgnoreCase) }
function No-Reparse([string]$Path) {
    $full=[IO.Path]::GetFullPath($Path)
    for($part=$full;$null -ne $part;$part=[IO.Path]::GetDirectoryName($part)) {
        if([IO.File]::Exists($part) -or [IO.Directory]::Exists($part)) { Require (([IO.File]::GetAttributes($part) -band [IO.FileAttributes]::ReparsePoint) -eq 0) 'Reparse path.' }
    }
}
function Require-ProtectedDirectory([string]$Path) {
    Require ([IO.Directory]::Exists($Path)) 'Protected directory is absent.'
    No-Reparse $Path
    $acl=Get-Acl -LiteralPath $Path
    $owner=$acl.GetOwner([Security.Principal.SecurityIdentifier]).Value
    Require ($owner -in @('S-1-5-18','S-1-5-32-544')) 'Protected directory owner differs.'
    Require ($acl.AreAccessRulesProtected) 'Protected directory inherits access.'
    # File/directory write, delete, WRITE_DAC and WRITE_OWNER; read-only ACEs remain allowed.
    $writeBits=0x00000002 -bor 0x00000004 -bor 0x00000010 -bor 0x00000040 -bor 0x00000100 -bor 0x00010000 -bor 0x00040000 -bor 0x00080000
    foreach($ace in $acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier])) {
        if($ace.AccessControlType -ne [Security.AccessControl.AccessControlType]::Allow) { continue }
        if(([int]$ace.FileSystemRights -band $writeBits) -ne 0) { Require ($ace.IdentityReference.Value -in @('S-1-5-18','S-1-5-32-544')) 'Protected directory permits another writer.' }
    }
}
function Read-CoreManifest([string]$Path,[string]$ExpectedSha=$script:ApprovedManifest,[int]$ExpectedCount=170,[long]$ExpectedBytes=741152262) {
    Require ([IO.File]::Exists($Path)) 'Final manifest absent.'
    Require ((Hash-File $Path) -ceq $ExpectedSha) 'Final manifest hash differs from human approval.'
    $m=Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json -Depth 20
    Require ($m.schema -ceq 'cerebral.installed-core-source-manifest/1' -and $m.role -ceq 'source-core') 'Final manifest contract differs.'
    Require (@($m.groups).Count -eq 2 -and $m.groups[0] -ceq 'Applications' -and $m.groups[1] -ceq 'Resources') 'Final manifest groups differ.'
    Require (@($m.files).Count -eq $ExpectedCount) 'Final manifest file count differs.'
    $sum=[long]0
    foreach($f in $m.files) { $sum += [long]$f.bytes }
    Require ($sum -eq $ExpectedBytes) 'Final manifest byte total differs.'
    return $m
}
function Snapshot-Tree([string]$Root, [int]$MaxFiles=[int]::MaxValue, [long]$MaxBytes=[long]::MaxValue) {
    Require ([IO.Directory]::Exists($Root)) 'Required tree absent.'
    No-Reparse $Root
    $base=[IO.Path]::GetFullPath($Root).TrimEnd('\')
    $stack=[Collections.Generic.Stack[string]]::new();$stack.Push($base)
    $rows=[Collections.Generic.List[object]]::new();[long]$total=0
    while($stack.Count -gt 0) {
        foreach($item in Get-ChildItem -LiteralPath $stack.Pop() -Force) {
            Require (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0) 'Tree contains reparse entry.'
            $rel=$item.FullName.Substring($base.Length+1).Replace('\','/')
            if($item.PSIsContainer){$stack.Push($item.FullName);continue}
            Require ($rows.Count -lt $MaxFiles) 'Tree file count exceeded.'
            $total += [long]$item.Length
            Require ($total -le $MaxBytes) 'Tree bytes exceeded.'
            $rows.Add([pscustomobject]@{path=$rel;bytes=[long]$item.Length;sha256=(Hash-File $item.FullName)})
        }
    }
    return ,@($rows | Sort-Object -Property path)
}
function Get-TreeFootprint([string]$Root) {
    Require ([IO.Directory]::Exists($Root)) 'Recovery source tree absent.'
    No-Reparse $Root
    $pending=[Collections.Generic.Stack[string]]::new();$pending.Push([IO.Path]::GetFullPath($Root))
    [long]$bytes=0;[long]$files=0;[long]$directories=1
    while($pending.Count -gt 0){
        foreach($entry in Get-ChildItem -LiteralPath $pending.Pop() -Force){
            Require (($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0) 'Recovery source contains reparse entry.'
            if($entry.PSIsContainer){$directories++;$pending.Push($entry.FullName)}
            else{$files++;$bytes=[long]($bytes+[long]$entry.Length)}
        }
    }
    return [pscustomobject]@{bytes=$bytes;files=$files;directories=$directories}
}
function Test-RecoveryCapacity($Context) {
    # The helper also stages a second CorePayload and copies preserved Engines before publication.
    $sources=[Collections.Generic.List[string]]::new()
    $sources.Add($Context.installedRoot);$sources.Add($Context.dataRoot)
    foreach($userRoot in $Context.userRoots){
        Require (-not (Same-Path $userRoot $Context.installedRoot) -and -not (Under-Path $userRoot $Context.installedRoot) -and -not (Under-Path $Context.installedRoot $userRoot)) 'Declared user root overlaps installed program.'
        if(Under-Path $userRoot $Context.dataRoot){continue}
        Require (-not (Same-Path $userRoot $Context.dataRoot) -and -not (Under-Path $Context.dataRoot $userRoot)) 'Declared user root overlaps data source.'
        $sources.Add($userRoot)
    }
    [long]$copyBytes=0;[long]$entries=0
    foreach($source in $sources){$size=Get-TreeFootprint $source;$copyBytes=[long]($copyBytes+$size.bytes);$entries=[long]($entries+$size.files+$size.directories)}
    $core=Get-TreeFootprint $Context.coreRoot
    $copyBytes=[long]($copyBytes+$core.bytes)
    $entries=[long]($entries+$core.files+$core.directories)
    $engine=Join-Path $Context.installedRoot 'Applications\Worker\Engines'
    if([IO.Directory]::Exists($engine)){$engineSize=Get-TreeFootprint $engine;$copyBytes=[long]($copyBytes+$engineSize.bytes);$entries=[long]($entries+$engineSize.files+$engineSize.directories)}
    $metadata=[long]($entries*4096)
    $reserve=[Math]::Max([long]1GB,[long][Math]::Ceiling($copyBytes*0.10))
    $required=[long]($copyBytes+$metadata+$reserve)
    $volume=[IO.DriveInfo]::new([IO.Path]::GetPathRoot([IO.Path]::GetFullPath($Context.recoveryRoot)))
    Require ($volume.IsReady -and $volume.AvailableFreeSpace -ge $required) 'Recovery volume lacks space for whole-tree backup, helper staging, metadata, and reserve.'
    return [pscustomobject]@{sourceBytes=$copyBytes;metadataBytes=$metadata;reserveBytes=$reserve;requiredBytes=$required;availableBytes=$volume.AvailableFreeSpace;sourceFilesAndDirectories=$entries}
}
function Compare-Tree([string]$Root, $Expected) {
    $actual=Snapshot-Tree $Root
    Require ($actual.Count -eq @($Expected).Count) 'Tree file count changed.'
    for($i=0;$i -lt $actual.Count;$i++) {
        Require ($actual[$i].path -ceq $Expected[$i].path -and $actual[$i].bytes -eq $Expected[$i].bytes -and $actual[$i].sha256 -ceq $Expected[$i].sha256) 'Tree contents changed.'
    }
}
function Check-CorePayload([string]$Root,$Manifest,[switch]$SelectedGroupsOnly,$PreservedEngine=$null) {
    Require ([IO.Directory]::Exists($Root)) 'Physical CorePayload absent.'
    if($SelectedGroupsOnly){
        $rows=@(foreach($group in @('Applications','Resources')){foreach($row in (Snapshot-Tree (Join-Path $Root $group))){[pscustomobject]@{path=($group+'/'+$row.path);bytes=$row.bytes;sha256=$row.sha256}}})
    }else{$rows=Snapshot-Tree $Root}
    $enginePrefix='Applications/Worker/Engines/'
    if($null -ne $PreservedEngine){
        $engineRoot=Join-Path $Root 'Applications\Worker\Engines'
        Compare-Tree $engineRoot $PreservedEngine
        $rows=@($rows|Where-Object {-not $_.path.StartsWith($enginePrefix,[StringComparison]::OrdinalIgnoreCase)})
    }
    $pins=@{};foreach($f in $Manifest.files){Require ($f.path -cmatch '^(Applications|Resources)/[^\\:]+$' -and $f.path -cnotmatch '(^|/)(\.|\.\.|)(/|$)') 'Manifest path invalid.';if($null -ne $PreservedEngine -and $f.path.StartsWith($enginePrefix,[StringComparison]::OrdinalIgnoreCase)){continue};Require (-not $pins.ContainsKey([string]$f.path)) 'Duplicate manifest path.';$pins[[string]$f.path]=$f}
    Require ($rows.Count -eq $pins.Count) 'CorePayload file count differs.'
    foreach($row in $rows){Require ($row.path -cmatch '^(Applications|Resources)/') 'CorePayload has another group.';Require ($pins.ContainsKey($row.path)) 'CorePayload has an unlisted file.';$pin=$pins[$row.path];Require ($row.bytes -eq [long]$pin.bytes -and $row.sha256 -ceq [string]$pin.sha256) 'CorePayload byte pin changed.'}
}
function Copy-TreeVerified([string]$Source,[string]$Destination) {
    Require (-not [IO.Directory]::Exists($Destination)) 'Backup destination already exists.'
    $before=Snapshot-Tree $Source
    $base=[IO.Path]::GetFullPath($Source).TrimEnd('\')
    $dirs=[Collections.Generic.List[object]]::new()
    $pending=[Collections.Generic.Stack[string]]::new();$pending.Push($base)
    while($pending.Count -gt 0){
        $parent=$pending.Pop()
        foreach($entry in Get-ChildItem -LiteralPath $parent -Directory -Force){
            Require (($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0) 'Backup directory is a reparse point.'
            $relative=$entry.FullName.Substring($base.Length+1).Replace('\','/')
            $dirs.Add([pscustomobject]@{path=$relative;attributes=[int]$entry.Attributes;lastWriteUtcTicks=$entry.LastWriteTimeUtc.Ticks;aclSddl=(Get-Acl -LiteralPath $entry.FullName).Sddl})
            $pending.Push($entry.FullName)
        }
    }
    $fileMetadata=@(foreach($row in $before){$p=Join-Path $Source ($row.path.Replace('/','\'));$info=Get-Item -LiteralPath $p;[pscustomobject]@{path=$row.path;attributes=[int]$info.Attributes;lastWriteUtcTicks=$info.LastWriteTimeUtc.Ticks;aclSddl=(Get-Acl -LiteralPath $p).Sddl}})
    [IO.Directory]::CreateDirectory($Destination)|Out-Null
    foreach($dir in @($dirs|Sort-Object {($_.path.Split('/')).Length})){[IO.Directory]::CreateDirectory((Join-Path $Destination ($dir.path.Replace('/','\'))))|Out-Null}
    foreach($row in $before){$src=Join-Path $Source ($row.path.Replace('/','\'));$dst=Join-Path $Destination ($row.path.Replace('/','\'));[IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($dst))|Out-Null;[IO.File]::Copy($src,$dst,$false)}
    Compare-Tree $Destination $before
    Compare-Tree $Source $before
    $afterDirs=@(Get-ChildItem -LiteralPath $Destination -Directory -Recurse -Force | ForEach-Object {$_.FullName.Substring($Destination.TrimEnd('\').Length+1).Replace('\','/')} | Sort-Object)
    $beforeDirs=@($dirs | ForEach-Object {$_.path} | Sort-Object)
    Require (($afterDirs -join "`n") -ceq ($beforeDirs -join "`n")) 'Backup empty-directory topology changed.'
    return [pscustomobject]@{files=$before;directories=@($dirs|Sort-Object -Property path);fileMetadata=$fileMetadata;rootAclSddl=(Get-Acl -LiteralPath $Source).Sddl}
}
function Write-NewJson([string]$Path,$Value) {
    $bytes=[Text.UTF8Encoding]::new($false).GetBytes(($Value|ConvertTo-Json -Depth 18 -Compress))
    $f=[IO.File]::Open($Path,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::Read)
    try{$f.Write($bytes);$f.Flush($true)}finally{$f.Dispose()}
}
function Require-OldRun($Run) {
    Require ($Run.id -ceq $script:OldRun -and $Run.status -eq 'cancelling' -and $Run.cancelRequested -eq $true -and $Run.revision -eq 90) 'Old continuation changed.'
    Require ($Run.effect.id -ceq $script:OldEffect -and $Run.effect.commandId -ceq 'cerebral.host:compact' -and $Run.effect.commandVersion -eq 1 -and $Run.effect.state -eq 'dispatched' -and $Run.effect.replayPolicy -eq 'never') 'Old uncertain effect changed.'
    Require ($null -eq $Run.effect.result -and $null -eq $Run.effect.providerReceiptId) 'Old effect acquired an outcome.'
}
function Require-OwnerWork($Evidence) {
    Require-OldRun $Evidence.run
    Require ($Evidence.activePageComplete -eq $true -and $Evidence.legacyPageComplete -eq $true) 'Work pages incomplete.'
    Require ($Evidence.activeCount -eq 1 -and $Evidence.onlyActiveId -ceq $script:OldRun -and $Evidence.legacyCount -eq 0) 'Other active work remains.'
    Require ($Evidence.modelCount -eq 0 -and $Evidence.childCount -eq 0 -and $Evidence.uiCount -eq 0 -and $Evidence.otherInstalledProcessCount -eq 0) 'Model, child, installed process, or UI client remains.'
}
function Invoke-R2CorePipeline($Context,$Adapter) {
    # The production entrypoint supplies fixed roots and a real adapter. Fixtures must be explicit and isolated.
    Require ($Adapter.kind -in @('windows','fixture')) 'Unknown execution adapter.'
    if($Adapter.kind -eq 'fixture') { Require ($Context.fixture -eq $true -and $Context.installedRoot.StartsWith($Context.fixtureParent+'\',[StringComparison]::OrdinalIgnoreCase) -and $Context.dataRoot.StartsWith($Context.fixtureParent+'\',[StringComparison]::OrdinalIgnoreCase)) 'Fixture escaped task-owned root.' }
    else { Require ($Context.fixture -eq $false -and (Same-Path $Context.installedRoot $script:InstalledRoot) -and (Same-Path $Context.dataRoot $script:DataRoot) -and $Context.stageRoot.StartsWith($script:StagePrefix,[StringComparison]::OrdinalIgnoreCase) -and (Same-Path $Context.recoveryRoot (Join-Path $Context.stageRoot 'Recovery')) -and (Same-Path $Context.packageRoot (Join-Path $Context.stageRoot 'Package'))) 'Production roots changed.' }
    $stage='preflight';$stopAttempted=$false;$startAttempted=$false;$report=[ordered]@{contract='pegasus.cerebral.r2-core-update/1';state='held';startedUtc=[DateTime]::UtcNow.ToString('O');manifestSha256=$script:ApprovedManifest;stopAttempts=0;startAttempts=0;holdAttempts=0;dataRestoreAttempts=0;oldRun=$script:OldRun;oldEffect=$script:OldEffect;failureStage=$null}
    try {
        if($Context.fixture){$manifest=Read-CoreManifest $Context.manifestPath $Context.fixtureManifestSha $Context.fixtureFileCount $Context.fixtureBytes}
        else{$manifest=Read-CoreManifest $Context.manifestPath}
        $helperPin=if($Context.fixture){$Context.fixtureHelperSha}else{$script:ApprovedHelper}
        Require ((Hash-File $Context.helperPath) -ceq $helperPin) 'Reviewed helper pin changed.'
        Check-CorePayload $Context.coreRoot $manifest
        & $Adapter.Preflight $Context
        $before=& $Adapter.ReadOwner $Context 'old'
        Require-OwnerWork $before.work
        Require ($before.service.state -ceq 'Running' -and $before.service.pid -gt 0 -and $before.service.image -ceq (Join-Path $Context.installedRoot 'Applications\Worker\Cerebral.Worker.exe')) 'Old service generation differs.'
        $Context.oldService=$before.service
        $Context.beforeRecentIds=@($before.work.recentIds)
        $Context.beforeRecentSnapshotRow=$before.work.recentSnapshotRow
        $Context.beforeLegacyIds=@($before.work.legacyIds)
        $unrelated=[ordered]@{plugins=(Snapshot-Tree (Join-Path $Context.installedRoot 'Plugins'));installationIni=(Hash-File (Join-Path $Context.installedRoot 'installation.ini'));uninstaller=(Hash-File (Join-Path $Context.installedRoot 'Uninstall.exe'));bindingId=$before.bindingId;serviceImage=$before.service.image;serviceAccountSid=$before.service.accountSid;serviceStartMode=$before.service.startMode}
        $report.oldPid=$before.service.pid
        $intent=[ordered]@{contract='pegasus.cerebral.r2-core-update-intent/1';manifestSha256=$script:ApprovedManifest;oldPid=$before.service.pid;oldStartUtc=$before.service.startUtc;oldRun=$script:OldRun;oldEffect=$script:OldEffect;createdUtc=[DateTime]::UtcNow.ToString('O')}
        Write-NewJson $Context.intentPath $intent
        $stage='stop';$again=& $Adapter.ReadOwner $Context 'old'
        Require-OwnerWork $again.work
        Require ($again.service.pid -eq $before.service.pid -and $again.service.startUtc -ceq $before.service.startUtc -and $again.service.image -ceq $before.service.image -and $again.service.accountSid -ceq $before.service.accountSid -and $again.service.startMode -ceq $before.service.startMode) 'Old generation or SCM configuration changed before Stop.'
        $stopAttempted=$true;$report.stopAttempts=1
        & $Adapter.Stop $Context $again.service
        $stage='post-stop';$stopped=& $Adapter.ReadStopped $Context $again.service
        Require ($stopped.scmStopped -eq $true -and $stopped.oldPidExited -eq $true -and $stopped.replacementAbsent -eq $true -and $stopped.childCount -eq 0 -and $stopped.writerExcluded -eq $true) 'Stopped-state exclusion failed.'
        $stage='backup';$backup=[ordered]@{}
        foreach($item in @(@{name='Program';path=$Context.installedRoot},@{name='Data';path=$Context.dataRoot})){
            $backup[$item.name]=Copy-TreeVerified $item.path (Join-Path $Context.recoveryRoot ('Preimage\'+$item.name))
        }
        $index=0;foreach($userRoot in $Context.userRoots){
            if(Under-Path $userRoot $Context.dataRoot){$backup[('User'+$index)]=[pscustomobject]@{coveredBy='Data';relativePath=([IO.Path]::GetRelativePath($Context.dataRoot,$userRoot))}}
            else{$backup[('User'+$index)]=Copy-TreeVerified $userRoot (Join-Path $Context.recoveryRoot ('Preimage\User'+$index))}
            $index++
        }
        Write-NewJson (Join-Path $Context.recoveryRoot 'backup.manifest.json') $backup
        $engineRoot=Join-Path $Context.installedRoot 'Applications\Worker\Engines'
        $preservedEngine=if([IO.Directory]::Exists($engineRoot)){Snapshot-Tree $engineRoot}else{$null}
        $stage='publish';& $Adapter.Publish $Context
        Check-CorePayload $Context.installedRoot $manifest -SelectedGroupsOnly -PreservedEngine $preservedEngine
        Compare-Tree $Context.dataRoot $backup.Data.files
        $index=0;foreach($userRoot in $Context.userRoots){if(-not (Under-Path $userRoot $Context.dataRoot)){Compare-Tree $userRoot $backup[('User'+$index)].files};$index++}
        Compare-Tree (Join-Path $Context.installedRoot 'Plugins') $unrelated.plugins
        Require ((Hash-File (Join-Path $Context.installedRoot 'installation.ini')) -ceq $unrelated.installationIni -and (Hash-File (Join-Path $Context.installedRoot 'Uninstall.exe')) -ceq $unrelated.uninstaller) 'Installer-owned files changed.'
        $published=& $Adapter.ReadPublished $Context
        Require ($published.bindingId -ceq $unrelated.bindingId -and $published.serviceImage -ceq $unrelated.serviceImage -and $published.serviceAccountSid -ceq $unrelated.serviceAccountSid -and $published.serviceStartMode -ceq $unrelated.serviceStartMode -and $published.scmStopped -eq $true) 'Enrollment or service configuration changed before restart.'
        $stage='start';$report.startAttempts=1;$startAttempted=$true;& $Adapter.Start $Context
        $stage='hold';$report.holdAttempts=1
        $held=& $Adapter.Hold $Context
        Require ($held.durable -eq $true -and $held.paused -eq $true -and $held.state -ceq 'held' -and $held.capturedCount -eq 0 -and $held.newAcceptedCount -eq 0 -and $held.observedWritersAbsent -eq $true -and $held.gapBounded -eq $true) 'Candidate Hold or startup gap requires disposition.'
        $stage='accept';$accept=& $Adapter.Accept $Context
        Require ($accept.oldHistoryReadable -eq $true -and $accept.oldUnknown -eq $true -and $accept.cancelRequested -eq $true -and $accept.incompatibleBindingObserved -eq $true -and $accept.noReplay -eq $true -and $accept.noSubmit -eq $true) 'Candidate acceptance failed.'
        $report.state='installed-held';$report.holdId=$held.holdId;$report.newPid=$accept.newPid
        $report.startupGapNonAtomic=$true;$report.gapObservationBasis='complete recent and active work pages; no observed installed process or known UI; no global writer proof'
        $report.oldBindingDisposition='saved old binding mismatch observed; no resume or reconciliation attempted'
    } catch {
        $report.state=if($stopAttempted){'held-after-stop-or-attempt'}else{'preflight-refused'}
        $report.failureStage=$stage;$report.failureType=$_.Exception.GetType().Name
        $report.failureDetail=([string]$_.Exception.Message).Substring(0,[Math]::Min(500,([string]$_.Exception.Message).Length))
        # No automatic old-data restore or blind restart. Preserve both generations and receipts.
        if($startAttempted){try{& $Adapter.StopCandidate $Context}catch{$report.candidateStopUncertain=$true}}
    } finally {
        $report.finishedUtc=[DateTime]::UtcNow.ToString('O')
        try{Write-NewJson $Context.resultPath $report}catch{throw 'R2 update result could not be recorded; inspect protected recovery without retry.'}
    }
    return [pscustomobject]$report
}

Export-ModuleMember -Function Invoke-R2CorePipeline,Read-CoreManifest,Snapshot-Tree,Compare-Tree,Check-CorePayload,Copy-TreeVerified,Get-TreeFootprint,Test-RecoveryCapacity,Hash-File,Require-ProtectedDirectory,Same-Path,Under-Path,Require
