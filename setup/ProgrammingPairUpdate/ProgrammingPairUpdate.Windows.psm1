Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
# The entry already imports Core. Importing it with -Force here unloads the
# caller's transition command, so only bind its exports in this module scope.
Import-Module (Join-Path $PSScriptRoot 'ProgrammingPairUpdate.Core.psm1') -Scope Local -DisableNameChecking

$script:Installed='C:\Program Files\Pegasus\Cerebral'
$script:Data='C:\ProgramData\Pegasus\Cerebral'
$script:OwnerSid='S-1-5-21-1064206094-724938797-970556320-1001'
$script:OldRun='9ecc2a3ba59946229dc79ae7f0c45c69'
$script:OldEffect='42ce8a4c6c6045b9b84712f2f7afdb85'

function Read-ServiceTuple {
    $svc=[Cerebral.Client.InstalledWorkerWindows]::ReadService()
    $config=Get-CimInstance Win32_Service -Filter "Name='PegasusCerebral'"
    Require ($null -ne $config -and $config.StartName -ceq 'NT AUTHORITY\LocalService' -and $svc.ServiceName -ceq 'PegasusCerebral' -and $svc.AccountSid -ceq 'S-1-5-19' -and $svc.DataDirectory -ceq $script:Data -and $svc.Executable -ceq (Join-Path $script:Installed 'Applications\Worker\Cerebral.Worker.exe')) 'Installed SCM identity changed.'
    $state=$svc.State.ToString()
    if($state -ceq 'Stopped'){return [pscustomobject]@{state=$state;pid=0;startUtc=$null;image=$svc.Executable;accountSid=$svc.AccountSid;startMode=[string]$config.StartMode}}
    Require ($state -ceq 'Running' -and $svc.ProcessId -gt 0) 'SCM service is not in an admitted state.'
    $p=[Diagnostics.Process]::GetProcessById($svc.ProcessId)
    try{Require ($p.MainModule.FileName -ceq $svc.Executable) 'Native service image differs.';return [pscustomobject]@{state=$state;pid=$svc.ProcessId;startUtc=$p.StartTime.ToUniversalTime().ToString('O');image=$svc.Executable;accountSid=$svc.AccountSid;startMode=[string]$config.StartMode}}finally{$p.Dispose()}
}
function Read-Binding {
    $b=[Cerebral.Client.InstalledWorkerBindingStore]::ReadRegistered()
    Require ($null -ne $b -and $b.OwnerSid -ceq $script:OwnerSid -and $b.ServiceName -ceq 'PegasusCerebral' -and $b.ServiceAccountSid -ceq 'S-1-5-19' -and $b.WorkerExecutable -ceq (Join-Path $script:Installed 'Applications\Worker\Cerebral.Worker.exe') -and $b.DataDirectory -ceq $script:Data) 'Installed owner enrollment changed.'
    return $b
}
function Get-Processes {return @(Get-CimInstance Win32_Process|Select-Object ProcessId,ParentProcessId,Name,ExecutablePath,CommandLine)}
function Count-Descendants([int]$ownerProcessId,$rows){$seen=[Collections.Generic.HashSet[int]]::new();$null=$seen.Add($ownerProcessId);do{$added=$false;foreach($row in $rows){if($seen.Contains([int]$row.ParentProcessId) -and $seen.Add([int]$row.ProcessId)){$added=$true}}}while($added);return ($seen.Count-1)}
function Count-Clients($rows){$count=0;foreach($row in $rows){if($row.Name -in @('Cerebral.Orchestrator.exe','Cerebral.Integrator.exe')){$count++};if($row.Name -eq 'dotnet.exe' -and ([string]::IsNullOrWhiteSpace([string]$row.CommandLine) -or [string]$row.CommandLine -match 'Cerebral\.(Orchestrator|Integrator)\.dll')){$count++}};return $count}
function Parse-Body([string]$body,[int]$maximum=1048576){Require ([Text.Encoding]::UTF8.GetByteCount($body) -le $maximum) 'Owner response exceeded finite bound.';return ,($body|ConvertFrom-Json -Depth 40 -NoEnumerate)}
function Invoke-Owner([string]$operation,$arguments=@{}){
    Require ($operation -in @('jobs.workflow.get','jobs.workflow.active-summaries','jobs.workflow.recent','queue.active-summaries','jobs.list','diagnostics','engine.work-hold.status','service-packages.inspect')) 'SDK operation outside read-only transition contract.'
    $client=[Cerebral.Client.CerebralClient]::ForInstalledWorker();$deadline=[Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(30))
    try{$doc=[Text.Json.JsonDocument]::Parse(($arguments|ConvertTo-Json -Depth 5 -Compress));try{$element=$doc.RootElement.Clone()}finally{$doc.Dispose()};$reply=[Cerebral.Client.CerebralClient].GetMethod('CommandAsync').Invoke($client,[object[]]@($operation,$element,$null,$deadline.Token)).GetAwaiter().GetResult();Require ($reply.Success -eq $true) 'Installed owner read refused.';return Parse-Body ($reply.Data.GetRawText()) $(if($operation -ceq 'jobs.list'){4194304}else{1048576})}finally{$deadline.Dispose();$client.Dispose()}
}
function Read-RecentSnapshot {$page=Invoke-Owner 'jobs.workflow.recent' @{limit=200};Require ($null -ne $page.PSObject.Properties['runs'] -and [long]$page.snapshotRow -ge 0) 'Workflow recent shape changed.';return [pscustomobject]@{snapshotRow=[long]$page.snapshotRow;ids=@($page.runs|ForEach-Object {$_.id})}}
function Read-LegacyIds {$jobs=Invoke-Owner 'jobs.list';Require ($jobs -is [array]) 'Legacy inventory is not an array.';$ids=[Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal);foreach($job in $jobs){Require ($null -ne $job.PSObject.Properties['id'] -and [string]$job.id -cmatch '\A[A-Za-z0-9._-]{1,100}\z' -and $ids.Add([string]$job.id)) 'Legacy inventory identity changed.'};return ,@($ids|Sort-Object -CaseSensitive)}
function Read-OwnerEvidence($c){
    $before=Read-ServiceTuple;$binding=Read-Binding
    $run=Invoke-Owner 'jobs.workflow.get' @{id=$script:OldRun}
    $active=Invoke-Owner 'jobs.workflow.active-summaries' @{limit=200}
    $legacy=Invoke-Owner 'queue.active-summaries' @{limit=200}
    $recent=Read-RecentSnapshot;$legacyIds=Read-LegacyIds
    $diag=Invoke-Owner 'diagnostics';$hold=Invoke-Owner 'engine.work-hold.status';$lifecycle=Invoke-Owner 'service-packages.inspect' @{id='pegasus.programming'}
    $rows=Get-Processes;$after=Read-ServiceTuple
    Require ($before.state -ceq 'Running' -and $before.pid -eq $after.pid -and $before.startUtc -ceq $after.startUtc -and $before.image -ceq $after.image -and $before.accountSid -ceq $after.accountSid -and $before.startMode -ceq $after.startMode) 'Owner generation changed during bounded read.'
    Require ($null -ne $active.PSObject.Properties['runs'] -and $null -ne $legacy.PSObject.Properties['jobs']) 'Active work page shape changed.'
    $otherInstalled=@($rows|Where-Object {$_.ExecutablePath -and ([string]$_.ExecutablePath).StartsWith($script:Installed+'\',[StringComparison]::OrdinalIgnoreCase) -and [int]$_.ProcessId -ne $before.pid}).Count
    $work=[pscustomobject]@{run=$run;workflowPageComplete=($null -eq $active.nextAfterRow);legacyPageComplete=($null -eq $legacy.nextAfterRow);activeRuns=@($active.runs).Count;onlyActiveId=$(if(@($active.runs).Count -eq 1){$active.runs[0].id}else{$null});legacyActive=@($legacy.jobs).Count;modelCount=@($diag.models).Count;childCount=(Count-Descendants $before.pid $rows);clientCount=(Count-Clients $rows);otherInstalledProcessCount=$otherInstalled;workflowSnapshot=$recent.snapshotRow;legacyIds=$legacyIds}
    return [pscustomobject]@{service=$before;bindingId=$binding.BindingId;hold=$hold;lifecycle=$lifecycle;work=$work}
}
function OtherPluginsSnapshot([string]$installed){
    $all=Snapshot (Join-Path $installed 'Plugins')
    $skip='\A(?:Service|Desktop)/pegasus\.programming(?:/|\z)'
    $directories=@(foreach($row in $all.directories){
        if($row.path -cmatch $skip){continue}
        if($row.path -cin @('Service','Desktop')){
            # Moving only the two pair folders updates their parent timestamps.
            [pscustomobject]@{path=$row.path;aclSddl=$row.aclSddl;attributes=$row.attributes;lastWriteUtcTicks=0}
        }else{$row}
    })
    return [pscustomobject]@{files=@($all.files|Where-Object {$_.path -cnotmatch $skip});directories=$directories;rootAclSddl=$all.rootAclSddl}
}
function SameSnapshot($a,$b){return (($a|ConvertTo-Json -Depth 12 -Compress) -ceq ($b|ConvertTo-Json -Depth 12 -Compress))}
function Test-UnlockedTree([string]$root){$pending=[Collections.Generic.Stack[string]]::new();$pending.Push($root);while($pending.Count -gt 0){foreach($item in Get-ChildItem -LiteralPath $pending.Pop() -Force){Require (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0) 'Stopped tree has reparse entry.';if($item.PSIsContainer){$pending.Push($item.FullName)}else{$f=[IO.File]::Open($item.FullName,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::None);$f.Dispose()}}}}
function Read-StoppedEvidence($c,$old){$svc=Read-ServiceTuple;$rows=Get-Processes;$oldExists=@($rows|Where-Object {$_.ProcessId -eq $old.pid}).Count -gt 0;$otherInstalled=@($rows|Where-Object {$_.ExecutablePath -and ([string]$_.ExecutablePath).StartsWith($script:Installed+'\',[StringComparison]::OrdinalIgnoreCase)}).Count;Test-UnlockedTree $c.dataRoot;foreach($u in $c.userRoots){Test-UnlockedTree $u};foreach($p in @((Join-Path $c.installedRoot 'Plugins\Service\pegasus.programming'),(Join-Path $c.installedRoot 'Plugins\Desktop\pegasus.programming'))){Test-UnlockedTree $p};return [pscustomobject]@{scmStopped=($svc.state -ceq 'Stopped');oldPidExited=(-not $oldExists);replacementAbsent=($svc.pid -eq 0);childCount=(Count-Descendants $old.pid $rows);writerExcluded=($otherInstalled -eq 0 -and (Count-Clients $rows) -eq 0)}}

function Assert-PriorProtected([string]$path,[bool]$file,[bool]$requireProtectedAcl=$false){
    Require ($(if($file){[IO.File]::Exists($path)}else{[IO.Directory]::Exists($path)})) 'Prior stage entry is absent.'
    NoReparse $path
    $acl=Get-Acl -LiteralPath $path -ErrorAction Stop
    Require ((-not $requireProtectedAcl -or $acl.AreAccessRulesProtected) -and $acl.GetOwner([Security.Principal.SecurityIdentifier]).Value -in @('S-1-5-18','S-1-5-32-544')) 'Prior stage owner or ACL changed.'
    $write=0x2 -bor 0x4 -bor 0x10 -bor 0x40 -bor 0x100 -bor 0x10000 -bor 0x40000 -bor 0x80000
    foreach($ace in $acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier])){
        Require ($ace.AccessControlType -ne [Security.AccessControl.AccessControlType]::Allow -or ([int]$ace.FileSystemRights -band $write) -eq 0 -or $ace.IdentityReference.Value -in @('S-1-5-18','S-1-5-32-544')) 'Prior stage permits another writer.'
    }
}
function Assert-PriorPackage($c,[scriptblock]$assertProtected){
    $package=Join-Path $c.priorStageRoot 'Package'
    $custodyPath=Join-Path $package 'package-custody.generated.json'
    & $assertProtected $custodyPath $true
    Require ((Get-Item -LiteralPath $custodyPath -ErrorAction Stop).Length -eq 3310 -and (Sha $custodyPath) -ceq $c.priorCustodySha) 'Prior custody pin changed.'
    $custody=Get-Content -LiteralPath $custodyPath -Raw -ErrorAction Stop|ConvertFrom-Json -Depth 12
    Require ($custody.schema -ceq 'pegasus.cerebral.programming-pair-custody/1' -and $custody.approvedManifestSha256 -ceq '991fa23c569f0b00f604c1ec2bf9d21363d6774e373dc4b62d9efa528880f54e' -and $custody.expectedTaskOwnerSid -ceq $script:OwnerSid -and @($custody.files).Count -eq 22) 'Prior custody contract changed.'
    $pins=[Collections.Generic.Dictionary[string,object]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach($row in $custody.files){
        $relative=[string]$row.path
        Require ($relative -cmatch '\A[A-Za-z0-9._/-]+\z' -and $relative -cnotmatch '(^|/)(\.|\.\.|)(/|$)' -and -not $pins.ContainsKey($relative) -and [string]$row.sha256 -cmatch '\A[0-9a-f]{64}\z' -and [long]$row.bytes -ge 0) 'Prior custody row changed.'
        $pins.Add($relative,$row)
    }
    $expectedDirectories=[Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach($relative in $pins.Keys){$parts=$relative.Split('/');for($i=1;$i -lt $parts.Length;$i++){$null=$expectedDirectories.Add(($parts[0..($i-1)] -join '/'))}}
    $seen=[Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $pending=[Collections.Generic.Stack[string]]::new();$pending.Push($package)
    while($pending.Count -gt 0){foreach($item in Get-ChildItem -LiteralPath $pending.Pop() -Force -ErrorAction Stop){
        Require (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0) 'Prior package reparse entry.'
        $relative=[IO.Path]::GetRelativePath($package,$item.FullName).Replace('\','/')
        if($item.PSIsContainer){Require ($expectedDirectories.Contains($relative)) 'Prior package has unlisted directory.';& $assertProtected $item.FullName $false;$pending.Push($item.FullName);continue}
        & $assertProtected $item.FullName $true
        if($relative -ceq 'package-custody.generated.json'){continue}
        Require ($pins.ContainsKey($relative) -and $seen.Add($relative)) 'Prior package has extra or repeated file.'
        $pin=$pins[$relative]
        Require ($item.Length -eq [long]$pin.bytes -and (Sha $item.FullName) -ceq [string]$pin.sha256) 'Prior package leaf differs.'
    }}
    Require ($seen.Count -eq 22 -and $pins['pair.manifest.json'].sha256 -ceq $custody.approvedManifestSha256 -and $pins['R2CoreUpdate.Core.psm1'].sha256 -ceq '37b02d42457f3eaf6430d060d031e3e7e621f7ea69c1ed9ba48829af796d347d') 'Prior package is incomplete.'
}
function Assert-PriorWriters([string]$priorRoot,$rows=$null,[int]$selfId=$PID){
    if($null -eq $rows){$rows=@(Get-CimInstance Win32_Process -ErrorAction Stop)}
    Require ($rows.Count -gt 0) 'Process view unavailable.'
    $mine=@($rows|Where-Object {[int]$_.ProcessId -eq $selfId})
    Require ($mine.Count -eq 1 -and [int]$mine[0].ParentProcessId -gt 0) 'Controller process identity unavailable.'
    $parent=@($rows|Where-Object {[int]$_.ProcessId -eq [int]$mine[0].ParentProcessId})
    Require ($parent.Count -eq 1 -and $parent[0].Name -ceq 'Cerebral-Programming-Pair-Update.exe') 'Updater parent identity changed.'
    foreach($row in $rows){
        $id=[int]$row.ProcessId
        if($id -eq $selfId -or $id -eq [int]$parent[0].ProcessId){continue}
        if($row.Name -ceq 'Cerebral-Programming-Pair-Update.exe'){throw 'Another Programming updater remains active.'}
        if($row.Name -in @('pwsh.exe','powershell.exe')){Require (-not [string]::IsNullOrWhiteSpace([string]$row.CommandLine)) 'PowerShell writer command line unavailable.'}
        if(-not [string]::IsNullOrWhiteSpace([string]$row.CommandLine)){
            Require (-not ([string]$row.CommandLine).Contains($priorRoot,[StringComparison]::OrdinalIgnoreCase)) 'Prior stage controller or helper remains active.'
        }
    }
}
function Count-PriorRecoveryEntries([string]$recovery){return @(Get-ChildItem -LiteralPath $recovery -Force -ErrorAction Stop).Count}
function Read-PriorStage($c){
    $recovery=Join-Path $c.priorStageRoot 'Recovery';$code='prior-inspection-uncertain'
    try{
        Require ($c.priorStageRoot -ceq 'C:\Program Files\PegasusCerebral-ProgrammingPairUpdate-3E99FFD33E20430E8012C77CE20A30FA' -and $c.priorCustodySha -ceq '175815e9688ad6aae8e3e3b1556e148b1953fbb0c0ba7e9533220d1a81bc7c5f') 'Prior stage binding changed.'
        $code='prior-stage-untrusted'
        foreach($path in @($c.priorStageRoot,(Join-Path $c.priorStageRoot 'Package'),$recovery,(Join-Path $c.priorStageRoot 'Public'))){Assert-PriorProtected $path $false $true}
        $top=@(Get-ChildItem -LiteralPath $c.priorStageRoot -Force -ErrorAction Stop)
        Require ($top.Count -eq 3 -and @($top|Where-Object {$_.PSIsContainer -and $_.Name -cin @('Package','Recovery','Public')}).Count -eq 3) 'Prior stage has an unlisted top-level entry.'
        $public=@(Get-ChildItem -LiteralPath (Join-Path $c.priorStageRoot 'Public') -Force -ErrorAction Stop)
        Require ($public.Count -eq 2 -and @($public|Where-Object {$_.Name -cin @('result.json','result.state.txt') -and -not $_.PSIsContainer}).Count -eq 2) 'Prior public receipt layout changed.'
        foreach($item in $public){Assert-PriorProtected $item.FullName $true}
        $priorPublicResult=Join-Path $c.priorStageRoot 'Public\result.json'
        Require ((Get-Item -LiteralPath $priorPublicResult -ErrorAction Stop).Length -eq 485 -and (Sha $priorPublicResult) -ceq '3057254b1dc816c6413d870e704158734e2fbf2b88c196037e457ae471db08e0') 'Prior public failure identity changed.'
        $code='prior-custody-untrusted';Assert-PriorPackage $c {param($path,$file) Assert-PriorProtected $path $file}
        $code='prior-recovery-unreadable';$entryCount=Count-PriorRecoveryEntries $recovery
        $code='prior-recovery-not-empty';Require ($entryCount -eq 0) 'Prior Recovery contains an entry.'
        $code='prior-writer-unresolved';Assert-PriorWriters $c.priorStageRoot
        return [pscustomobject]@{admitted=$true;code='prior-recovery-empty';priorRecovery=$recovery}
    }catch{return [pscustomobject]@{admitted=$false;code=$code;priorRecovery=$recovery}}
}

function New-WindowsAdapter {
    $adapter=[pscustomobject]@{
        kind='windows'
        ReadPriorStage={param($c) Read-PriorStage $c}
        Preflight={param($c,$manifest)
            foreach($leaf in @('Cerebral.Contracts.dll','Cerebral.Core.dll','Cerebral.Client.dll')){[void][Reflection.Assembly]::LoadFrom((Join-Path $c.installedRoot ('Applications\Worker\'+$leaf)))}
            $null=Read-Binding
            Require ((Count-Clients (Get-Processes)) -eq 0) 'Close Main and Configuration normally before plugin update.'
            Require ($c.userRoots.Count -gt 0) 'Declared user root absent.'
        }
        ReadOwner={param($c,$phase) Read-OwnerEvidence $c}
        ReadOtherPlugins={param($c) OtherPluginsSnapshot $c.installedRoot}
        Stop={param($c,$old)
            $svc=Read-ServiceTuple;Require ($svc.state -ceq 'Running' -and $svc.pid -eq $old.pid -and $svc.startUtc -ceq $old.startUtc -and $svc.image -ceq $old.image -and $svc.accountSid -ceq $old.accountSid -and $svc.startMode -ceq $old.startMode) 'Exact service generation changed before Stop.'
            $controller=[ServiceProcess.ServiceController]::new('PegasusCerebral');try{$controller.Stop();$controller.WaitForStatus([ServiceProcess.ServiceControllerStatus]::Stopped,[TimeSpan]::FromSeconds(60))}finally{$controller.Dispose()}
        }
        ReadStopped={param($c,$old) Read-StoppedEvidence $c $old}
        Backup={param($c)
            $r2=Join-Path $c.packageRoot 'R2CoreUpdate.Core.psm1'
            Require ((Sha $r2) -ceq '37b02d42457f3eaf6430d060d031e3e7e621f7ea69c1ed9ba48829af796d347d') 'Reviewed generic backup module changed.'
            # R2 also exports Require and Test-RecoveryCapacity. Bind only the
            # copy helper so the pair adapter keeps its own validation helpers.
            Import-Module $r2 -Function Copy-TreeVerified -Scope Local -DisableNameChecking
            $base=Join-Path $c.recoveryRoot 'Preimage';$backup=[ordered]@{}
            foreach($item in @(@{name='Program';path=$c.installedRoot},@{name='Data';path=$c.dataRoot},@{name='OldPair\Service';path=(Join-Path $c.installedRoot 'Plugins\Service\pegasus.programming')},@{name='OldPair\Desktop';path=(Join-Path $c.installedRoot 'Plugins\Desktop\pegasus.programming')})){$backup[$item.name]=Copy-TreeVerified $item.path (Join-Path $base $item.name)}
            $i=0;foreach($userRoot in $c.userRoots){if(UnderPath $userRoot $c.dataRoot){$backup[('User'+$i)]=[pscustomobject]@{coveredBy='Data';relativePath=[IO.Path]::GetRelativePath($c.dataRoot,$userRoot)}}else{$backup[('User'+$i)]=Copy-TreeVerified $userRoot (Join-Path $base ('User'+$i))};$i++}
            Put $c 'backup' $backup;NewJson (Join-Path $c.recoveryRoot 'backup.manifest.json') $backup
            [pscustomobject]@{verified=$true;program=$true;data=$true;userRoots=$true;pair=$true}
        }
        Publish={param($c,$manifest)
            $receipt=Join-Path $c.recoveryRoot 'pair-helper.result.json'
            $start=[Diagnostics.ProcessStartInfo]::new();$start.FileName=[Diagnostics.Process]::GetCurrentProcess().MainModule.FileName;$start.UseShellExecute=$false;$start.CreateNoWindow=$true
            foreach($arg in @('-NoProfile','-NonInteractive','-File',$c.helperPath,'-PackageRoot',$c.packageRoot,'-RecoveryRoot',$c.recoveryRoot,'-InstalledRoot',$c.installedRoot,'-ExpectedManifestSha',$c.expectedManifestSha,'-ReceiptPath',$receipt)){$null=$start.ArgumentList.Add($arg)}
            $p=[Diagnostics.Process]::Start($start);try{
                if(-not $p.WaitForExit(300000)){
                    $exited=$false
                    try{$p.Kill($true);$exited=$p.WaitForExit(30000)}catch{}
                    if(-not $exited){Put $c 'publisherUncertain' $true;throw 'Pair helper did not exit; restoration is prohibited while its writer may remain.'}
                    throw 'Pair helper timed out and was confirmed terminated before restoration.'
                }
                Require ($p.ExitCode -eq 0 -and [IO.File]::Exists($receipt)) 'Pair helper publication failed or lacks result.'
            }finally{$p.Dispose()}
            $result=Get-Content -LiteralPath $receipt -Raw|ConvertFrom-Json -Depth 8;Require ($result.published -eq $true) 'Pair helper did not confirm publication.'
        }
        AssertPublished={param($c,$manifest,$pins)
            AssertPair (Join-Path $c.installedRoot 'Plugins') $manifest -InstalledLayout
            AssertSameFiles (Join-Path $c.installedRoot 'Applications') $pins.core
            AssertSameFiles (Join-Path $c.installedRoot 'Resources') $pins.resources
            Require (SameSnapshot (OtherPluginsSnapshot $c.installedRoot) $pins.otherPlugins) 'Unrelated Plugins changed.'
            AssertSameFiles $c.dataRoot $c.dataBefore
            $stopped=Read-StoppedEvidence $c $c.oldService;$svc=Read-ServiceTuple;$binding=Read-Binding
            [pscustomobject]@{pair=$true;corePreserved=$true;dataPreserved=$true;otherPluginsPreserved=$true;scmStopped=$stopped.scmStopped;writerExcluded=$stopped.writerExcluded;bindingId=$binding.BindingId;serviceImage=$svc.image;serviceAccountSid=$svc.accountSid;serviceStartMode=$svc.startMode}
        }
        Start={param($c)
            $svc=Read-ServiceTuple;Require ($svc.state -ceq 'Stopped' -and $svc.image -ceq $c.oldService.image -and $svc.accountSid -ceq $c.oldService.accountSid -and $svc.startMode -ceq $c.oldService.startMode) 'Service changed before Start.'
            $controller=[ServiceProcess.ServiceController]::new('PegasusCerebral');try{$controller.Start();$controller.WaitForStatus([ServiceProcess.ServiceControllerStatus]::Running,[TimeSpan]::FromSeconds(60))}finally{$controller.Dispose()}
        }
        ObserveHold={param($c)
            $svc=Read-ServiceTuple;$c.newService=$svc;Require ($svc.state -ceq 'Running' -and $svc.pid -ne $c.oldService.pid -and $svc.image -ceq $c.oldService.image) 'Candidate native generation unavailable.'
            $hold=Invoke-Owner 'engine.work-hold.status';$recent=Read-RecentSnapshot;$legacyIds=Read-LegacyIds
            $active=Invoke-Owner 'jobs.workflow.active-summaries' @{limit=200};$legacy=Invoke-Owner 'queue.active-summaries' @{limit=200}
            Require ($null -eq $active.nextAfterRow -and $null -eq $legacy.nextAfterRow) 'Poststart active work page incomplete.'
            $newWorkflow=$(if($recent.snapshotRow -eq $c.beforeWorkflowSnapshot){0}else{1})
            $newLegacy=CountNewOrdinal $c.beforeLegacyIds $legacyIds
            $otherActive=@($active.runs|Where-Object {$_.id -cne $script:OldRun}).Count+@($legacy.jobs).Count
            $rows=Get-Processes;$observedAbsent=((Count-Clients $rows) -eq 0 -and @($rows|Where-Object {$_.ExecutablePath -and ([string]$_.ExecutablePath).StartsWith($script:Installed+'\',[StringComparison]::OrdinalIgnoreCase) -and [int]$_.ProcessId -ne $svc.pid}).Count -eq 0)
            [pscustomobject]@{hold=$hold;sameNativeOwner=($svc.accountSid -ceq $c.oldService.accountSid -and $svc.startMode -ceq $c.oldService.startMode);newWorkflowRows=$newWorkflow;newLegacyIds=$newLegacy;capturedCount=@($hold.work).Count;observedWritersAbsent=$observedAbsent;gapBounded=($newWorkflow -eq 0 -and $newLegacy -eq 0 -and $otherActive -eq 0 -and $observedAbsent)}
        }
        AcceptService={param($c,$manifest)
            $svc=Read-ServiceTuple;Require ($svc.pid -eq $c.newService.pid -and $svc.startUtc -ceq $c.newService.startUtc) 'Candidate generation changed.'
            $lifecycle=Invoke-Owner 'service-packages.inspect' @{id='pegasus.programming'}
            $diag=Invoke-Owner 'diagnostics';$run=Invoke-Owner 'jobs.workflow.get' @{id=$script:OldRun}
            $loaded=@($diag.servicePlugins|Where-Object {$_.id -ceq 'pegasus.programming' -and $_.loaded -eq $true -and $_.version -ceq $c.expectedServiceVersion})
            $old=($run.id -ceq $script:OldRun -and $run.status -ceq 'waiting' -and $run.revision -eq 91 -and $run.cancelRequested -eq $true -and $run.effect.id -ceq $script:OldEffect -and $run.effect.state -ceq 'unknown' -and $run.effect.replayPolicy -ceq 'never' -and $run.effect.commandId -ceq 'cerebral.host:compact' -and $run.effect.commandVersion -eq 1 -and $null -eq $run.effect.result -and $null -eq $run.effect.providerReceiptId)
            $other=SameSnapshot (OtherPluginsSnapshot $c.installedRoot) $c.otherPluginsBefore
            AssertSameFiles (Join-Path $c.installedRoot 'Applications') $c.coreBefore;AssertSameFiles (Join-Path $c.installedRoot 'Resources') $c.resourcesBefore
            $hold=Invoke-Owner 'engine.work-hold.status';RequireHold $hold
            $recent=Read-RecentSnapshot;$legacyIds=Read-LegacyIds
            $active=Invoke-Owner 'jobs.workflow.active-summaries' @{limit=200};$legacy=Invoke-Owner 'queue.active-summaries' @{limit=200}
            $noSubmit=($recent.snapshotRow -eq $c.beforeWorkflowSnapshot -and (CountNewOrdinal $c.beforeLegacyIds $legacyIds) -eq 0 -and $null -eq $active.nextAfterRow -and $null -eq $legacy.nextAfterRow -and @($active.runs).Count -eq 1 -and $active.runs[0].id -ceq $script:OldRun -and @($legacy.jobs).Count -eq 0)
            $final=Read-ServiceTuple;$binding=Read-Binding
            $noSubmit=($noSubmit -and $final.pid -eq $svc.pid -and $final.startUtc -ceq $svc.startUtc -and $binding.BindingId -ceq $c.bindingIdBefore)
            [pscustomobject]@{loadedVersion=$lifecycle.observedVersion;loadedGeneration=$lifecycle.observedGeneration;loaded=($lifecycle.observedLoaded -eq $true -and $loaded.Count -eq 1);restartRequired=$lifecycle.restartRequired;oldUnknownNever=$old;noReplay=($null -eq $run.effect.result -and $null -eq $run.effect.providerReceiptId);noSubmit=$noSubmit;dataPreserved=$old;otherPluginsPreserved=$other;corePreserved=$true;newPid=$svc.pid}
        }
        RestoreOldPair={param($c)
            $svc=Read-ServiceTuple;Require ($svc.state -ceq 'Stopped') 'Cannot restore old pair after candidate startup.'
            $receipt=Join-Path $c.recoveryRoot 'pair-helper.restore.json'
            $start=[Diagnostics.ProcessStartInfo]::new();$start.FileName=[Diagnostics.Process]::GetCurrentProcess().MainModule.FileName;$start.UseShellExecute=$false;$start.CreateNoWindow=$true
            foreach($arg in @('-NoProfile','-NonInteractive','-File',$c.helperPath,'-Mode','restore','-PackageRoot',$c.packageRoot,'-RecoveryRoot',$c.recoveryRoot,'-InstalledRoot',$c.installedRoot,'-ExpectedManifestSha',$c.expectedManifestSha,'-ReceiptPath',$receipt)){$null=$start.ArgumentList.Add($arg)}
            $p=[Diagnostics.Process]::Start($start);try{Require ($p.WaitForExit(300000) -and $p.ExitCode -eq 0) 'Old pair restoration uncertain.'}finally{$p.Dispose()}
            $out=Get-Content -LiteralPath $receipt -Raw|ConvertFrom-Json;return [pscustomobject]@{verified=($out.verified -eq $true);scmStopped=((Read-ServiceTuple).state -ceq 'Stopped')}
        }
        StopCandidate={param($c)
            $svc=Read-ServiceTuple;if($svc.state -ceq 'Stopped'){return}
            Require ($svc.state -ceq 'Running' -and $svc.pid -ne $c.oldService.pid -and ($null -eq $c.newService -or ($svc.pid -eq $c.newService.pid -and $svc.startUtc -ceq $c.newService.startUtc))) 'Candidate generation changed; no stop sent.'
            $controller=[ServiceProcess.ServiceController]::new('PegasusCerebral');try{$controller.Stop();$controller.WaitForStatus([ServiceProcess.ServiceControllerStatus]::Stopped,[TimeSpan]::FromSeconds(60))}finally{$controller.Dispose()}
        }
    }
    return $adapter
}

Export-ModuleMember -Function New-WindowsAdapter,Read-ServiceTuple,Read-Binding,Get-Processes,Count-Descendants,Count-Clients,Parse-Body,Read-RecentSnapshot,Read-LegacyIds,Read-OwnerEvidence,OtherPluginsSnapshot,SameSnapshot,Read-StoppedEvidence
