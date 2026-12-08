[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PackageRoot,
    [Parameter(Mandatory)][string]$RecoveryRoot,
    [Parameter(Mandatory)][string]$ExpectedTaskOwnerSid
)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
$approvedManifest='1bf589bc4ac07da17b62bebb401d2dd781586a9bc5c176dfe7bce3d7daf43918'
$approvedHelper='beafe2245a2fe2fcec58403fd6e5583fd36322111c03dddcdd4961f22a449492'
$fixedOwnerSid='S-1-5-21-1064206094-724938797-970556320-1001'
$fixedInstalled='C:\Program Files\Pegasus\Cerebral'
$fixedData='C:\ProgramData\Pegasus\Cerebral'
$stage='bootstrap';$result=$null;$exitCode=20;$root=$null;$recovery=$null;$publicRoot=$null;$publicValidated=$false;$pipelineStarted=$false
function Must([bool]$ok,[string]$message){if(-not $ok){throw "R2 Core update held: $message"}}
function FileSha([string]$path){(Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()}
function Full([string]$path){[IO.Path]::GetFullPath($path).TrimEnd('\')}
function IsProtected([string]$path){
    Must ([IO.Directory]::Exists($path)) 'Protected updater directory missing.'
    $full=Full $path
    for($p=$full;$null -ne $p;$p=[IO.Path]::GetDirectoryName($p)){if([IO.Directory]::Exists($p) -or [IO.File]::Exists($p)){Must (([IO.File]::GetAttributes($p) -band [IO.FileAttributes]::ReparsePoint) -eq 0) 'Updater stage traverses reparse point.'}}
    $acl=Get-Acl -LiteralPath $path
    Must ($acl.AreAccessRulesProtected) 'Updater stage ACL is inherited.'
    Must ($acl.GetOwner([Security.Principal.SecurityIdentifier]).Value -in @('S-1-5-18','S-1-5-32-544')) 'Updater stage owner differs.'
    $write=0x2 -bor 0x4 -bor 0x10 -bor 0x40 -bor 0x100 -bor 0x10000 -bor 0x40000 -bor 0x80000
    foreach($ace in $acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier])){if($ace.AccessControlType -eq [Security.AccessControl.AccessControlType]::Allow -and ([int]$ace.FileSystemRights -band $write) -ne 0){Must ($ace.IdentityReference.Value -in @('S-1-5-18','S-1-5-32-544')) 'Updater stage permits another writer.'}}
}
function IsProtectedFile([string]$path){
    Must ([IO.File]::Exists($path) -and ([IO.File]::GetAttributes($path) -band [IO.FileAttributes]::ReparsePoint) -eq 0) 'Protected package file missing or reparse.'
    $acl=Get-Acl -LiteralPath $path
    Must ($acl.GetOwner([Security.Principal.SecurityIdentifier]).Value -in @('S-1-5-18','S-1-5-32-544')) 'Protected package file owner differs.'
    $write=0x2 -bor 0x4 -bor 0x10 -bor 0x40 -bor 0x100 -bor 0x10000 -bor 0x40000 -bor 0x80000
    foreach($ace in $acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier])){if($ace.AccessControlType -eq [Security.AccessControl.AccessControlType]::Allow -and ([int]$ace.FileSystemRights -band $write) -ne 0){Must ($ace.IdentityReference.Value -in @('S-1-5-18','S-1-5-32-544')) 'Protected package file permits another writer.'}}
}
function Check-Custody([string]$package){
    $path=Join-Path $package 'package-custody.generated.json'
    Must ([IO.File]::Exists($path)) 'Package custody manifest missing.'
    IsProtectedFile $path
    $c=Get-Content -LiteralPath $path -Raw|ConvertFrom-Json -Depth 15
    Must ($c.schema -ceq 'cerebral.r2-core-update-custody/1' -and $c.approvedCoreManifestSha256 -ceq $approvedManifest -and $c.expectedTaskOwnerSid -ceq $fixedOwnerSid) 'Package custody contract or identity differs.'
    Must (@($c.files).Count -eq 174) 'Package custody file count differs.'
    $expected=[Collections.Generic.Dictionary[string,object]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach($row in $c.files){
        $relative=[string]$row.path
        Must ($relative -cmatch '^(CorePayload/(Applications|Resources)/[^\\:]+|source-core\.files\.json|Install-CerebralCore\.ps1|Apply-R2CoreUpdate\.ps1|R2CoreUpdate\.Core\.psm1)$' -and $relative -cnotmatch '(^|/)(\.|\.\.|)(/|$)') 'Package custody path invalid.'
        Must (-not $expected.ContainsKey($relative)) 'Duplicate package custody path.'
        Must ([string]$row.sha256 -cmatch '^[0-9a-f]{64}$' -and [long]$row.bytes -ge 0) 'Package custody pin invalid.'
        $expected.Add($relative,$row)
    }
    $expectedDirs=[Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach($relative in $expected.Keys){$parts=$relative.Split('/');for($i=1;$i -lt $parts.Length;$i++){$null=$expectedDirs.Add(($parts[0..($i-1)] -join '/'))}}
    $pending=[Collections.Generic.Stack[string]]::new();$pending.Push($package)
    $found=[Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    while($pending.Count -gt 0){
        foreach($item in Get-ChildItem -LiteralPath $pending.Pop() -Force){
            Must (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0) 'Package contains reparse entry.'
            $relative=$item.FullName.Substring($package.Length+1).Replace('\','/')
            if($item.PSIsContainer){Must ($expectedDirs.Contains($relative)) 'Package contains unlisted directory.';$pending.Push($item.FullName);continue}
            IsProtectedFile $item.FullName
            if($relative -ceq 'package-custody.generated.json'){continue}
            Must ($expected.ContainsKey($relative) -and $found.Add($relative)) 'Package contains extra or duplicate file.'
            $pin=$expected[$relative]
            Must ($item.Length -eq [long]$pin.bytes -and (FileSha $item.FullName) -ceq [string]$pin.sha256) 'Protected package byte pin changed.'
        }
    }
    Must ($found.Count -eq 174) 'Protected package missing file.'
    Must ($expected['source-core.files.json'].sha256 -ceq $approvedManifest -and $expected['Install-CerebralCore.ps1'].sha256 -ceq $approvedHelper) 'Approved manifest or helper pin differs.'
    return $c
}
function Read-ConfiguredUserRoot([string]$installed){
    $ini=Join-Path $installed 'installation.ini'
    Must ([IO.File]::Exists($ini) -and (Get-Item -LiteralPath $ini).Length -le 65536) 'Installed metadata unavailable or oversized.'
    $section='';$found=[Collections.Generic.List[string]]::new();$dataValues=[Collections.Generic.List[string]]::new()
    foreach($line in Get-Content -LiteralPath $ini){
        if($line -match '^\s*\[([^\]]+)\]\s*$'){$section=$Matches[1];continue}
        if($section -ceq 'Cerebral' -and $line -match '^\s*UserDataDir\s*=\s*(.*?)\s*$'){$found.Add($Matches[1])}
        if($section -ceq 'Cerebral' -and $line -match '^\s*DataDir\s*=\s*(.*?)\s*$'){$dataValues.Add($Matches[1])}
    }
    Must ($found.Count -eq 1 -and $dataValues.Count -eq 1 -and -not [string]::IsNullOrWhiteSpace($found[0]) -and (Full $dataValues[0]) -ceq $fixedData) 'Declared installed user/data roots are missing or ambiguous.'
    Must ([string]::IsNullOrWhiteSpace([Environment]::GetEnvironmentVariable('PEGASUS_CEREBRAL_HOME'))) 'Updater environment home overrides registered roots.'
    $machine=[Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::LocalMachine,[Microsoft.Win32.RegistryView]::Registry64)
    try{$key=$machine.OpenSubKey('Software\Pegasus\Cerebral',$false);try{$registered=$key.GetValue('UserDataDir')}finally{if($null -ne $key){$key.Dispose()}}}finally{$machine.Dispose()}
    Must ($registered -is [string] -and (Full $registered) -ceq (Full $found[0])) 'Registry and installed user-root base differ.'
    $raw=[Environment]::UserDomainName+'.'+[Environment]::UserName
    $invalid=[IO.Path]::GetInvalidFileNameChars()
    $folder=-join @($raw.ToCharArray()|ForEach-Object {if($_ -in $invalid -or [char]::IsControl($_)){'_'}else{$_}})
    $folder=$folder.Trim();if([string]::IsNullOrEmpty($folder)){$folder='current-user'}
    $root=Full (Join-Path (Full $registered) $folder)
    Must ([IO.Directory]::Exists($root) -and -not $root.StartsWith($installed+'\',[StringComparison]::OrdinalIgnoreCase)) 'Declared user root is invalid.'
    for($p=$root;$null -ne $p;$p=[IO.Path]::GetDirectoryName($p)){if([IO.Directory]::Exists($p)){Must (([IO.File]::GetAttributes($p) -band [IO.FileAttributes]::ReparsePoint) -eq 0) 'Declared user root traverses reparse point.'}}
    return $root
}
function Read-ServiceTuple {
    $svc=[Cerebral.Client.InstalledWorkerWindows]::ReadService()
    $state=$svc.State.ToString()
    $image=[string]$svc.Executable
    $configuration=Get-CimInstance Win32_Service -Filter "Name='PegasusCerebral'"
    Must ($null -ne $configuration -and $configuration.StartName -ceq 'NT AUTHORITY\LocalService') 'SCM account configuration changed.'
    Must ($svc.ServiceName -ceq 'PegasusCerebral' -and $svc.AccountSid -ceq 'S-1-5-19' -and $svc.DataDirectory -ceq $fixedData -and $image -ceq (Join-Path $fixedInstalled 'Applications\Worker\Cerebral.Worker.exe')) 'SCM service configuration changed.'
    if($state -ceq 'Stopped'){return [pscustomobject]@{state=$state;pid=0;image=$image;startUtc=$null;startMode=[string]$configuration.StartMode;accountSid=$svc.AccountSid}}
    Must ($state -ceq 'Running' -and $svc.ProcessId -gt 0) 'SCM service is not running.'
    $proc=[Diagnostics.Process]::GetProcessById($svc.ProcessId)
    try{$nativeImage=$proc.MainModule.FileName;$start=$proc.StartTime.ToUniversalTime().ToString('O');Must ($nativeImage -ceq $image) 'Native service image differs.';return [pscustomobject]@{state=$state;pid=$svc.ProcessId;image=$image;startUtc=$start;startMode=[string]$configuration.StartMode;accountSid=$svc.AccountSid}}
    finally{$proc.Dispose()}
}
function Read-Binding {
    $binding=[Cerebral.Client.InstalledWorkerBindingStore]::ReadRegistered()
    Must ($null -ne $binding -and $binding.OwnerSid -ceq $fixedOwnerSid -and $binding.ServiceName -ceq 'PegasusCerebral' -and $binding.ServiceAccountSid -ceq 'S-1-5-19' -and $binding.WorkerExecutable -ceq (Join-Path $fixedInstalled 'Applications\Worker\Cerebral.Worker.exe') -and $binding.DataDirectory -ceq $fixedData) 'Protected installed enrollment changed.'
    return $binding
}
function Get-Processes {
    return @(Get-CimInstance Win32_Process | Select-Object ProcessId,ParentProcessId,Name,ExecutablePath,CommandLine)
}
function Count-Descendants([int]$ownerProcessId,$rows){
    $seen=[Collections.Generic.HashSet[int]]::new();$null=$seen.Add($ownerProcessId)
    do{$added=$false;foreach($row in $rows){if($seen.Contains([int]$row.ParentProcessId) -and $seen.Add([int]$row.ProcessId)){$added=$true}}}while($added)
    return ($seen.Count-1)
}
function Count-InstalledUi($rows){
    $count=0
    foreach($row in $rows){
        if($row.Name -in @('Cerebral.Integrator.exe','Cerebral.Orchestrator.exe')){if([string]::IsNullOrWhiteSpace([string]$row.ExecutablePath) -or ([string]$row.ExecutablePath).StartsWith($fixedInstalled+'\',[StringComparison]::OrdinalIgnoreCase)){$count++}}
        if($row.Name -eq 'dotnet.exe' -and ([string]::IsNullOrWhiteSpace([string]$row.CommandLine) -or [string]$row.CommandLine -match 'Cerebral\.(Integrator|Orchestrator)\.dll')){$count++}
    }
    return $count
}
function Parse-OwnerBody([string]$body,[int]$maxBytes=1048576){
    Must ([Text.Encoding]::UTF8.GetByteCount($body) -le $maxBytes) 'Owner response exceeded bound.'
    return ,($body|ConvertFrom-Json -Depth 40 -NoEnumerate)
}
function Invoke-Owner([string]$operation,$arguments=@{}){
    Must ($operation -in @('jobs.workflow.get','jobs.workflow.active-summaries','queue.active-summaries','jobs.workflow.recent','jobs.list','diagnostics','engine.work-hold.status','engine.work-hold')) 'SDK operation outside updater contract.'
    $client=[Cerebral.Client.CerebralClient]::ForInstalledWorker()
    $deadline=[Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(30))
    try{
        $doc=[Text.Json.JsonDocument]::Parse(($arguments|ConvertTo-Json -Depth 5 -Compress))
        try{$element=$doc.RootElement.Clone()}finally{$doc.Dispose()}
        $reply=[Cerebral.Client.CerebralClient].GetMethod('CommandAsync').Invoke($client,[object[]]@($operation,$element,$null,$deadline.Token)).GetAwaiter().GetResult()
        Must ($reply.Success -eq $true) 'Installed owner operation refused.'
        $body=$reply.Data.GetRawText()
        # The legacy jobs.list contract has no ID-only projection. Its installed inventory already
        # exceeds 1 MiB; keep a separate finite 4 MiB bound and fail before Stop if it grows beyond it.
        return Parse-OwnerBody $body $(if($operation -ceq 'jobs.list'){4194304}else{1048576})
    }finally{$deadline.Dispose();$client.Dispose()}
}
function Read-RecentSnapshot {
    $page=Invoke-Owner 'jobs.workflow.recent' @{limit=200}
    Must ($null -ne $page.PSObject.Properties['runs'] -and $null -ne $page.PSObject.Properties['snapshotRow'] -and [long]$page.snapshotRow -ge 0) 'Recent work page shape changed.'
    return [pscustomobject]@{snapshotRow=[long]$page.snapshotRow;ids=@($page.runs|ForEach-Object {$_.id});hasOlder=($null -ne $page.nextBeforeRow)}
}
function Read-LegacyIds {
    $jobs=Invoke-Owner 'jobs.list'
    Must ($jobs -is [array]) 'Legacy job inventory is not an array.'
    $ids=[Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach($job in $jobs){Must ($null -ne $job.PSObject.Properties['id'] -and [string]$job.id -cmatch '\A[A-Za-z0-9._-]{1,100}\z' -and $ids.Add([string]$job.id)) 'Legacy job inventory is ambiguous.'}
    return ,@($ids|Sort-Object -CaseSensitive)
}
function Count-NewLegacyIds($before,$after){
    $prior=[Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach($id in $before){$null=$prior.Add([string]$id)}
    $count=0
    foreach($id in $after){if(-not $prior.Contains([string]$id)){$count++}}
    return $count
}
function Read-OwnerEvidence($context,[string]$phase){
    $before=Read-ServiceTuple
    $binding=Read-Binding
    $run=Invoke-Owner 'jobs.workflow.get' @{id='9ecc2a3ba59946229dc79ae7f0c45c69'}
    $active=Invoke-Owner 'jobs.workflow.active-summaries' @{limit=200}
    $legacy=Invoke-Owner 'queue.active-summaries' @{limit=200}
    $recent=Read-RecentSnapshot
    $legacyIds=Read-LegacyIds
    $diag=Invoke-Owner 'diagnostics'
    $rows=Get-Processes
    $after=Read-ServiceTuple
    Must ($before.pid -eq $after.pid -and $before.startUtc -ceq $after.startUtc -and $before.image -ceq $after.image -and $before.startMode -ceq $after.startMode -and $before.accountSid -ceq $after.accountSid) 'Native service generation or SCM configuration changed during owner read.'
    Must ($null -ne $active.PSObject.Properties['runs'] -and $null -ne $legacy.PSObject.Properties['jobs']) 'Work summary shape changed.'
    $otherInstalled=@($rows|Where-Object {$_.ExecutablePath -and ([string]$_.ExecutablePath).StartsWith($fixedInstalled+'\',[StringComparison]::OrdinalIgnoreCase) -and [int]$_.ProcessId -ne $before.pid}).Count
    $work=[pscustomobject]@{run=$run;activePageComplete=($null -eq $active.nextAfterRow);legacyPageComplete=($null -eq $legacy.nextAfterRow);activeCount=@($active.runs).Count;onlyActiveId=$(if(@($active.runs).Count -eq 1){$active.runs[0].id}else{$null});legacyCount=@($legacy.jobs).Count;modelCount=@($diag.models).Count;childCount=(Count-Descendants $before.pid $rows);uiCount=(Count-InstalledUi $rows);otherInstalledProcessCount=$otherInstalled;recentIds=$recent.ids;recentSnapshotRow=$recent.snapshotRow;legacyIds=$legacyIds}
    return [pscustomobject]@{service=$before;bindingId=$binding.BindingId;work=$work}
}
function Test-UnlockedTree([string]$root){
    $pending=[Collections.Generic.Stack[string]]::new();$pending.Push($root)
    while($pending.Count -gt 0){foreach($item in Get-ChildItem -LiteralPath $pending.Pop() -Force){Must (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0) 'Writer-exclusion tree contains reparse point.';if($item.PSIsContainer){$pending.Push($item.FullName)}else{$f=[IO.File]::Open($item.FullName,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::None);$f.Dispose()}}}
}
function New-WindowsAdapter {
    $adapter=[pscustomobject]@{
        kind='windows'
        Preflight={param($c)
            foreach($leaf in @('Cerebral.Contracts.dll','Cerebral.Core.dll','Cerebral.Client.dll')){[void][Reflection.Assembly]::LoadFrom((Join-Path $c.coreRoot ('Applications\Worker\'+$leaf)))}
            $binding=Read-Binding
            Must ($binding.OwnerSid -ceq $fixedOwnerSid) 'Task owner SID changed.'
            $rows=Get-Processes
            Must ((Count-InstalledUi $rows) -eq 0) 'Close Main and Configuration before launching the updater.'
            Must ($c.userRoots.Count -ge 1) 'Declared user roots absent.'
            $c|Add-Member -NotePropertyName capacity -NotePropertyValue (Test-RecoveryCapacity $c) -Force
        }
        ReadOwner={param($c,$phase) Read-OwnerEvidence $c $phase}
        Stop={param($c,$old)
            $now=Read-ServiceTuple
            Must ($now.state -ceq 'Running' -and $now.pid -eq $old.pid -and $now.startUtc -ceq $old.startUtc -and $now.image -ceq $old.image) 'SCM generation changed before Stop.'
            $service=[ServiceProcess.ServiceController]::new('PegasusCerebral')
            try{$service.Stop();$service.WaitForStatus([ServiceProcess.ServiceControllerStatus]::Stopped,[TimeSpan]::FromSeconds(60))}finally{$service.Dispose()}
        }
        ReadStopped={param($c,$old)
            $svc=Read-ServiceTuple;$rows=Get-Processes
            $oldExists=@($rows|Where-Object {$_.ProcessId -eq $old.pid}).Count -gt 0
            $otherInstalled=@($rows|Where-Object {$_.ExecutablePath -and ([string]$_.ExecutablePath).StartsWith($fixedInstalled+'\',[StringComparison]::OrdinalIgnoreCase)}).Count
            Test-UnlockedTree $c.dataRoot
            foreach($root in $c.userRoots){Test-UnlockedTree $root}
            [pscustomobject]@{scmStopped=($svc.state -ceq 'Stopped');oldPidExited=(-not $oldExists);replacementAbsent=($svc.pid -eq 0);childCount=(Count-Descendants $old.pid $rows);writerExcluded=($otherInstalled -eq 0 -and (Count-InstalledUi $rows) -eq 0)}
        }
        Publish={param($c)
            $receipt=Join-Path $c.recoveryRoot 'core-helper.receipt.json'
            $start=[Diagnostics.ProcessStartInfo]::new();$start.FileName=[Diagnostics.Process]::GetCurrentProcess().MainModule.FileName;$start.UseShellExecute=$false;$start.CreateNoWindow=$true
            foreach($arg in @('-NoProfile','-NonInteractive','-File',$c.helperPath,'-SourceRoot',$c.coreRoot,'-DestinationRoot',$c.installedRoot,'-ReceiptPath',$receipt)){$null=$start.ArgumentList.Add($arg)}
            $p=[Diagnostics.Process]::Start($start)
            try{Must ($p.WaitForExit(1800000)) 'Core helper outcome is uncertain after timeout; do not retry.';Must ($p.ExitCode -eq 0 -and [IO.File]::Exists($receipt)) 'Core helper publication failed or lacks receipt.'}finally{$p.Dispose()}
            $value=Get-Content -LiteralPath $receipt -Raw|ConvertFrom-Json -Depth 10
            Must ($value.ok -eq $true -and $value.publicationCompleted -eq $true) 'Core helper receipt did not confirm publication.'
        }
        ReadPublished={param($c) $svc=Read-ServiceTuple;$binding=Read-Binding;[pscustomobject]@{bindingId=$binding.BindingId;serviceImage=$svc.image;serviceAccountSid=$svc.accountSid;serviceStartMode=$svc.startMode;scmStopped=($svc.state -ceq 'Stopped')}}
        Start={param($c)
            $svc=Read-ServiceTuple;Must ($svc.state -ceq 'Stopped' -and $svc.startMode -ceq $c.oldService.startMode -and $svc.accountSid -ceq $c.oldService.accountSid) 'Service changed before Start.'
            $service=[ServiceProcess.ServiceController]::new('PegasusCerebral')
            try{$service.Start();$service.WaitForStatus([ServiceProcess.ServiceControllerStatus]::Running,[TimeSpan]::FromSeconds(60))}finally{$service.Dispose()}
        }
        Hold={param($c)
            $svc=Read-ServiceTuple;$c.newService=$svc
            Must ($svc.state -ceq 'Running' -and $svc.startMode -ceq $c.oldService.startMode -and $svc.accountSid -ceq $c.oldService.accountSid) 'Candidate service configuration changed.'
            $status=Invoke-Owner 'engine.work-hold.status'
            Must ($status.contract -ceq 'cerebral.owner-work-hold/1' -and $status.state -in @('none','resumed','cancelled')) 'Candidate Hold marker unavailable.'
            $request=[Guid]::NewGuid().ToString('N')
            $held=Invoke-Owner 'engine.work-hold' @{requestId=$request;mode='finish-current';expectedEpoch=[long]$status.engineEpoch;expectedGeneration=[long]$status.generation;expectedRevision=[long]$status.revision}
            Must ($held.requestId -ceq $request -and $held.state -ceq 'held' -and $held.enginePaused -eq $true) 'Candidate Hold is not durable and paused.'
            $recent=Read-RecentSnapshot
            $new=@($recent.ids|Where-Object {$_ -notin $c.beforeRecentIds})
            $legacyIds=Read-LegacyIds
            $newLegacyCount=Count-NewLegacyIds $c.beforeLegacyIds $legacyIds
            $active=Invoke-Owner 'jobs.workflow.active-summaries' @{limit=200}
            Must ($null -eq $active.nextAfterRow) 'Candidate work page incomplete.'
            $newActive=@($active.runs|Where-Object {$_.id -ne '9ecc2a3ba59946229dc79ae7f0c45c69'})
            $rows=Get-Processes
            $otherInstalled=@($rows|Where-Object {$_.ExecutablePath -and ([string]$_.ExecutablePath).StartsWith($fixedInstalled+'\',[StringComparison]::OrdinalIgnoreCase) -and [int]$_.ProcessId -ne $svc.pid}).Count
            $observedAbsent=($otherInstalled -eq 0 -and (Count-InstalledUi $rows) -eq 0)
            $snapshotStable=([long]$recent.snapshotRow -eq [long]$c.beforeRecentSnapshotRow)
            [pscustomobject]@{durable=$true;paused=$true;state=$held.state;capturedCount=@($held.work).Count;newAcceptedCount=($new.Count+$newActive.Count+$newLegacyCount+$(if($snapshotStable){0}else{1}));observedWritersAbsent=$observedAbsent;gapBounded=($snapshotStable -and $new.Count -eq 0 -and $newActive.Count -eq 0 -and $newLegacyCount -eq 0 -and $observedAbsent);holdId=$held.holdId}
        }
        Accept={param($c)
            $svc=Read-ServiceTuple;Must ($svc.pid -eq $c.newService.pid -and $svc.startUtc -ceq $c.newService.startUtc -and $svc.startMode -ceq $c.oldService.startMode -and $svc.accountSid -ceq $c.oldService.accountSid) 'Candidate generation or configuration changed.'
            $run=Invoke-Owner 'jobs.workflow.get' @{id='9ecc2a3ba59946229dc79ae7f0c45c69'}
            $bindings=@($run.submission.settingsSnapshot.packageBindings)
            $hostBinding=@($bindings|Where-Object {$_.id -ceq 'cerebral.host' -and $_.version -ceq '1.2.1'})
            $chatBinding=@($bindings|Where-Object {$_.id -ceq 'pegasus.conversation' -and $_.version -ceq '1.0.0'})
            $dependency=if($chatBinding.Count -eq 1){@($chatBinding[0].dependencies)}else{@()}
            $bindingExact=($bindings.Count -eq 2 -and $hostBinding.Count -eq 1 -and $chatBinding.Count -eq 1 -and @($hostBinding[0].dependencies).Count -eq 0 -and $hostBinding[0].loaded -eq $true -and $null -eq $hostBinding[0].generation -and $chatBinding[0].loaded -eq $true -and $null -eq $chatBinding[0].generation -and $dependency.Count -eq 1 -and $dependency[0].id -ceq 'cerebral.host' -and $dependency[0].optional -eq $false -and $dependency[0].available -eq $true -and $dependency[0].exactVersion -ceq '1.2.1' -and $dependency[0].resolvedVersion -ceq '1.2.1' -and $null -eq $dependency[0].minimumVersion -and $null -eq $dependency[0].maximumVersionExclusive)
            $unknown=($run.status -eq 'waiting' -and $run.effect.state -eq 'unknown' -and $run.effect.id -ceq '42ce8a4c6c6045b9b84712f2f7afdb85' -and $run.effect.commandId -ceq 'cerebral.host:compact' -and $run.effect.commandVersion -eq 1 -and $run.effect.replayPolicy -eq 'never' -and $null -eq $run.effect.error)
            [pscustomobject]@{oldHistoryReadable=($run.id -ceq '9ecc2a3ba59946229dc79ae7f0c45c69' -and $run.submission.conversationId -ceq 'fff83bb66a6b4cb1b678efdac4d48947' -and $run.submission.definitionId -ceq 'pegasus.conversation:chat' -and $run.submission.definitionVersion -ceq '1.0.1');oldUnknown=$unknown;cancelRequested=$run.cancelRequested;incompatibleBindingObserved=$bindingExact;noReplay=($null -eq $run.effect.result -and $null -eq $run.effect.providerReceiptId);noSubmit=$true;newPid=$svc.pid}
        }
        StopCandidate={param($c)
            $svc=Read-ServiceTuple
            if($svc.state -ceq 'Stopped'){return}
            Must ($null -ne $c.oldService -and $svc.state -ceq 'Running' -and $svc.pid -ne $c.oldService.pid) 'Candidate generation is not distinguishable from old owner; no stop sent.'
            if($null -ne $c.newService){Must ($svc.pid -eq $c.newService.pid -and $svc.startUtc -ceq $c.newService.startUtc) 'Candidate generation changed; no stop sent.'}
            $service=[ServiceProcess.ServiceController]::new('PegasusCerebral')
            try{$service.Stop();$service.WaitForStatus([ServiceProcess.ServiceControllerStatus]::Stopped,[TimeSpan]::FromSeconds(60))}finally{$service.Dispose()}
        }
    }
    return $adapter
}
try{
    $stage='identity'
    Must ($ExpectedTaskOwnerSid -ceq $fixedOwnerSid) 'Task owner SID differs.'
    $identity=[Security.Principal.WindowsIdentity]::GetCurrent()
    $principal=[Security.Principal.WindowsPrincipal]::new($identity)
    Must ($identity.User.Value -ceq $fixedOwnerSid -and $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) 'Signed-in task owner must launch the reviewed updater with normal administrator elevation.'
    $package=Full $PackageRoot;$recovery=Full $RecoveryRoot;$root=[IO.Path]::GetDirectoryName($package)
    Must ($root -cmatch '^C:\\Program Files\\PegasusCerebral-R2Update-[0-9A-Fa-f]{32}$' -and $package -ceq (Join-Path $root 'Package') -and $recovery -ceq (Join-Path $root 'Recovery') -and (Full $PSCommandPath) -ceq (Join-Path $package 'Apply-R2CoreUpdate.ps1')) 'Updater stage path differs.'
    $publicRoot=Join-Path $root 'Public'
    foreach($path in @($root,$package,$recovery,$publicRoot)){IsProtected $path}
    $publicRead=$false
    foreach($ace in (Get-Acl -LiteralPath $publicRoot).GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier])){if($ace.AccessControlType -eq [Security.AccessControl.AccessControlType]::Allow -and $ace.IdentityReference.Value -ceq $fixedOwnerSid -and ([int]$ace.FileSystemRights -band 0x21) -eq 0x21){$publicRead=$true}}
    Must $publicRead 'Public receipt directory is not readable by the exact task owner.'
    $publicValidated=$true
    Must (-not [IO.File]::Exists((Join-Path $recovery 'intent.json')) -and -not [IO.File]::Exists((Join-Path $recovery 'result.protected.json'))) 'Updater attempt already exists; inspect without retry.'
    $stage='custody';$null=Check-Custody $package
    $module=Join-Path $package 'R2CoreUpdate.Core.psm1'
    Import-Module -Name $module -Force -DisableNameChecking
    $manifest=Join-Path $package 'source-core.files.json';$helper=Join-Path $package 'Install-CerebralCore.ps1';$core=Join-Path $package 'CorePayload'
    Must ((FileSha $manifest) -ceq $approvedManifest -and (FileSha $helper) -ceq $approvedHelper) 'Approved package pins changed.'
    $userRoot=Read-ConfiguredUserRoot $fixedInstalled
    $context=[pscustomobject]@{fixture=$false;stageRoot=$root;packageRoot=$package;recoveryRoot=$recovery;installedRoot=$fixedInstalled;dataRoot=$fixedData;manifestPath=$manifest;helperPath=$helper;coreRoot=$core;userRoots=@($userRoot);beforeRecentIds=@();beforeRecentSnapshotRow=$null;beforeLegacyIds=@();oldService=$null;newService=$null;intentPath=(Join-Path $recovery 'intent.json');resultPath=(Join-Path $recovery 'result.protected.json')}
    $stage='pipeline';$adapter=New-WindowsAdapter
    $pipelineStarted=$true
    $result=Invoke-R2CorePipeline $context $adapter
    $exitCode=switch($result.state){'installed-held'{0};'preflight-refused'{20};default{30}}
}catch{
    if($pipelineStarted){
        $result=[pscustomobject]@{contract='pegasus.cerebral.r2-core-update/1';state='outcome-uncertain-after-intent';failureStage=$stage;failureType=$_.Exception.GetType().Name;manifestSha256=$approvedManifest;stopAttempts=$null;startAttempts=$null;holdAttempts=$null;dataRestoreAttempts=0}
        $exitCode=40
        if($null -ne $recovery -and [IO.Directory]::Exists($recovery)){
            $protectedPath=Join-Path $recovery 'result.protected.json'
            if(-not [IO.File]::Exists($protectedPath)){try{$bytes=[Text.UTF8Encoding]::new($false).GetBytes(($result|ConvertTo-Json -Depth 5 -Compress));$file=[IO.File]::Open($protectedPath,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::Read);try{$file.Write($bytes);$file.Flush($true)}finally{$file.Dispose()}}catch{}}
        }
    }else{
        $result=[pscustomobject]@{contract='pegasus.cerebral.r2-core-update/1';state='preflight-refused';failureStage=$stage;failureType=$_.Exception.GetType().Name;manifestSha256=$approvedManifest;stopAttempts=0;startAttempts=0;holdAttempts=0;dataRestoreAttempts=0}
        $exitCode=20
    }
}
try{
    if(-not $publicValidated){Write-Output ('R2 Core update: '+$result.state+'. No validated public receipt directory.');exit $exitCode}
    $public=[ordered]@{contract='pegasus.cerebral.r2-core-update-public/1';at=[DateTime]::UtcNow.ToString('O');state=$result.state;failureStage=$result.failureStage;manifestSha256=$approvedManifest;stopAttempts=$result.stopAttempts;startAttempts=$result.startAttempts;holdAttempts=$result.holdAttempts;dataRestoreAttempts=0;protectedReceipt=if($null -ne $recovery){Join-Path $recovery 'result.protected.json'}else{$null};message=if($result.state -ceq 'installed-held'){'Core update installed with work held for reviewed acceptance.'}else{'Update held. Preserve the installer stage and recovery; do not retry.'}}
    $receiptName='result.json'
    $bytes=[Text.UTF8Encoding]::new($false).GetBytes(($public|ConvertTo-Json -Depth 5 -Compress))
    $file=[IO.File]::Open((Join-Path $publicRoot $receiptName),[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::Read)
    try{$file.Write($bytes);$file.Flush($true)}finally{$file.Dispose()}
    Write-Output ('R2 Core update: '+$public.state+'. Receipt: '+(Join-Path $publicRoot $receiptName))
}catch{Write-Error 'R2 Core update receipt could not be written; preserve updater stage and inspect protected recovery.' -ErrorAction Continue;$exitCode=40}
exit $exitCode
