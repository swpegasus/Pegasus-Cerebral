[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PackageRoot,
    [Parameter(Mandatory)][string]$RecoveryRoot,
    [Parameter(Mandatory)][string]$ExpectedTaskOwnerSid
)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$approvedManifest=$null # Bind only after corrected Programming pair review and explicit plugin approval.
$fixedOwnerSid='S-1-5-21-1064206094-724938797-970556320-1001'
$fixedInstalled='C:\Program Files\Pegasus\Cerebral'
$fixedData='C:\ProgramData\Pegasus\Cerebral'
$priorStageRoot='C:\Program Files\PegasusCerebral-ProgrammingPairUpdate-3E99FFD33E20430E8012C77CE20A30FA'
$priorCustodySha='175815e9688ad6aae8e3e3b1556e148b1953fbb0c0ba7e9533220d1a81bc7c5f'
$result=$null;$stage='bootstrap';$exitCode=20;$public=$null;$publicValidated=$false;$pipelineStarted=$false
function Must([bool]$ok,[string]$message){if(-not $ok){throw "Programming pair update held: $message"}}
function Full([string]$path){[IO.Path]::GetFullPath($path).TrimEnd('\')}
function IsProtected([string]$path){
    Must ([IO.Directory]::Exists($path)) 'Protected updater directory is missing.'
    for($p=Full $path;$p;$p=[IO.Path]::GetDirectoryName($p)){if([IO.Directory]::Exists($p) -or [IO.File]::Exists($p)){Must (([IO.File]::GetAttributes($p) -band [IO.FileAttributes]::ReparsePoint) -eq 0) 'Updater path traverses reparse point.'}}
    $acl=Get-Acl -LiteralPath $path
    Must ($acl.AreAccessRulesProtected -and $acl.GetOwner([Security.Principal.SecurityIdentifier]).Value -in @('S-1-5-18','S-1-5-32-544')) 'Updater directory ACL or owner changed.'
    $write=0x2 -bor 0x4 -bor 0x10 -bor 0x40 -bor 0x100 -bor 0x10000 -bor 0x40000 -bor 0x80000
    foreach($ace in $acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier])){if($ace.AccessControlType -eq [Security.AccessControl.AccessControlType]::Allow -and ([int]$ace.FileSystemRights -band $write) -ne 0){Must ($ace.IdentityReference.Value -in @('S-1-5-18','S-1-5-32-544')) 'Updater directory permits another writer.'}}
}
function IsProtectedFile([string]$path){
    Must ([IO.File]::Exists($path) -and ([IO.File]::GetAttributes($path) -band [IO.FileAttributes]::ReparsePoint) -eq 0) 'Protected package file is missing or reparse.'
    $acl=Get-Acl -LiteralPath $path
    Must ($acl.GetOwner([Security.Principal.SecurityIdentifier]).Value -in @('S-1-5-18','S-1-5-32-544')) 'Protected package file owner changed.'
    $write=0x2 -bor 0x4 -bor 0x10 -bor 0x40 -bor 0x100 -bor 0x10000 -bor 0x40000 -bor 0x80000
    foreach($ace in $acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier])){if($ace.AccessControlType -eq [Security.AccessControl.AccessControlType]::Allow -and ([int]$ace.FileSystemRights -band $write) -ne 0){Must ($ace.IdentityReference.Value -in @('S-1-5-18','S-1-5-32-544')) 'Protected package file permits another writer.'}}
}
function CheckCustody([string]$package){
    $custodyPath=Join-Path $package 'package-custody.generated.json';IsProtectedFile $custodyPath
    $custody=Get-Content -LiteralPath $custodyPath -Raw|ConvertFrom-Json -Depth 12
    Must ($custody.schema -ceq 'pegasus.cerebral.programming-pair-custody/1' -and $custody.approvedManifestSha256 -ceq $approvedManifest -and $custody.expectedTaskOwnerSid -ceq $fixedOwnerSid) 'Package custody contract differs.'
    $control=@('pair.manifest.json','Apply-ProgrammingPairUpdate.ps1','ProgrammingPairUpdate.Core.psm1','ProgrammingPairUpdate.Windows.psm1','Publish-ProgrammingPair.ps1','R2CoreUpdate.Core.psm1')
    $allowed=[Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach($name in $control){$null=$allowed.Add($name)}
    foreach($group in @('Service','Desktop')){foreach($leaf in @($custody.files|Where-Object {$_.path -like ('Pair/'+$group+'/*')})){$null=$allowed.Add([string]$leaf.path)}}
    Must ($allowed.Count -eq 22 -and @($custody.files).Count -eq 22) 'Closed custody file count differs.'
    $pins=[Collections.Generic.Dictionary[string,object]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach($row in $custody.files){
        $relative=[string]$row.path
        Must ($allowed.Contains($relative) -and $relative -cmatch '\A[A-Za-z0-9._/-]+\z' -and $relative -cnotmatch '(^|/)(\.|\.\.|)(/|$)' -and -not $pins.ContainsKey($relative) -and [string]$row.sha256 -cmatch '\A[0-9a-f]{64}\z' -and [long]$row.bytes -ge 0) 'Custody path or pin invalid.'
        $pins.Add($relative,$row)
    }
    $expectedDirectories=[Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach($relative in $pins.Keys){$parts=$relative.Split('/');for($i=1;$i -lt $parts.Length;$i++){$null=$expectedDirectories.Add(($parts[0..($i-1)] -join '/'))}}
    $seen=[Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $pending=[Collections.Generic.Stack[string]]::new();$pending.Push($package)
    while($pending.Count -gt 0){foreach($item in Get-ChildItem -LiteralPath $pending.Pop() -Force){
        Must (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0) 'Package reparse entry.'
        $relative=[IO.Path]::GetRelativePath($package,$item.FullName).Replace('\','/')
        if($item.PSIsContainer){Must ($expectedDirectories.Contains($relative)) 'Package has unlisted directory.';$pending.Push($item.FullName);continue}
        IsProtectedFile $item.FullName
        if($relative -ceq 'package-custody.generated.json'){continue}
        Must ($pins.ContainsKey($relative) -and $seen.Add($relative)) 'Package has extra or repeated file.'
        $pin=$pins[$relative]
        Must ($item.Length -eq [long]$pin.bytes -and (Get-FileHash -LiteralPath $item.FullName -Algorithm SHA256).Hash.ToLowerInvariant() -ceq [string]$pin.sha256) 'Protected package leaf differs.'
    }}
    Must ($seen.Count -eq 22 -and $pins['pair.manifest.json'].sha256 -ceq $approvedManifest -and $pins['R2CoreUpdate.Core.psm1'].sha256 -ceq '37b02d42457f3eaf6430d060d031e3e7e621f7ea69c1ed9ba48829af796d347d') 'Package custody is incomplete or frozen dependency changed.'
}
function ReadConfiguredUserRoot([string]$installed){
    $ini=Join-Path $installed 'installation.ini';Must ([IO.File]::Exists($ini) -and (Get-Item -LiteralPath $ini).Length -le 65536) 'Installed metadata unavailable.'
    $section='';$users=[Collections.Generic.List[string]]::new();$data=[Collections.Generic.List[string]]::new()
    foreach($line in Get-Content -LiteralPath $ini){
        if($line -match '^\s*\[([^\]]+)\]\s*$'){$section=$Matches[1];continue}
        if($section -ceq 'Cerebral' -and $line -match '^\s*UserDataDir\s*=\s*(.*?)\s*$'){$users.Add($Matches[1])}
        if($section -ceq 'Cerebral' -and $line -match '^\s*DataDir\s*=\s*(.*?)\s*$'){$data.Add($Matches[1])}
    }
    Must ($users.Count -eq 1 -and $data.Count -eq 1 -and (Full $data[0]) -ceq $fixedData -and -not [string]::IsNullOrWhiteSpace($users[0])) 'Installed user/data roots ambiguous.'
    Must ([string]::IsNullOrWhiteSpace([Environment]::GetEnvironmentVariable('PEGASUS_CEREBRAL_HOME'))) 'Updater environment overrides registered roots.'
    $machine=[Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::LocalMachine,[Microsoft.Win32.RegistryView]::Registry64)
    try{$key=$machine.OpenSubKey('Software\Pegasus\Cerebral',$false);Must ($null -ne $key) 'Registered user-root base absent.';try{$registered=$key.GetValue('UserDataDir')}finally{$key.Dispose()}}finally{$machine.Dispose()}
    Must ($registered -is [string] -and (Full $registered) -ceq (Full $users[0])) 'Registry and installed user-root base differ.'
    $raw=[Environment]::UserDomainName+'.'+[Environment]::UserName;$invalid=[IO.Path]::GetInvalidFileNameChars()
    $folder=-join @($raw.ToCharArray()|ForEach-Object {if($_ -in $invalid -or [char]::IsControl($_)){'_'}else{$_}})
    $folder=$folder.Trim();if([string]::IsNullOrEmpty($folder)){$folder='current-user'}
    $root=Full (Join-Path (Full $registered) $folder)
    Must ([IO.Directory]::Exists($root) -and -not $root.StartsWith($installed+'\',[StringComparison]::OrdinalIgnoreCase)) 'Declared user root unavailable.'
    for($p=$root;$p;$p=[IO.Path]::GetDirectoryName($p)){if([IO.Directory]::Exists($p)){Must (([IO.File]::GetAttributes($p) -band [IO.FileAttributes]::ReparsePoint) -eq 0) 'Declared user root traverses reparse point.'}}
    return $root
}
try{
    Must ($approvedManifest -cmatch '\A[0-9a-f]{64}\z') 'Corrected pair manifest and human plugin approval are not bound.'
    Must ($ExpectedTaskOwnerSid -ceq $fixedOwnerSid -and [Security.Principal.WindowsIdentity]::GetCurrent().User.Value -ceq $fixedOwnerSid) 'Exact task owner changed.'
    $package=Full $PackageRoot;$recovery=Full $RecoveryRoot;$root=[IO.Path]::GetDirectoryName($package)
    Must ($root -cmatch '\AC:\\Program Files\\PegasusCerebral-ProgrammingPairUpdate-[0-9a-fA-F]{32}\z' -and $recovery -ceq (Join-Path $root 'Recovery') -and $package -ceq (Join-Path $root 'Package')) 'Protected stage path differs.'
    $public=Join-Path $root 'Public'
    foreach($path in @($root,$package,$recovery,$public)){IsProtected $path}
    $publicRead=$false
    foreach($ace in (Get-Acl -LiteralPath $public).GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier])){if($ace.AccessControlType -eq [Security.AccessControl.AccessControlType]::Allow -and $ace.IdentityReference.Value -ceq $fixedOwnerSid -and ([int]$ace.FileSystemRights -band 0x21) -eq 0x21){$publicRead=$true}}
    Must $publicRead 'Public result directory is not readable by exact task owner.'
    $publicValidated=$true
    Must (-not [IO.File]::Exists((Join-Path $recovery 'intent.json')) -and -not [IO.File]::Exists((Join-Path $recovery 'result.protected.json'))) 'Updater attempt already exists.'
    $stage='custody';CheckCustody $package
    $stage='context';$userRoot=ReadConfiguredUserRoot $fixedInstalled
    Import-Module (Join-Path $package 'ProgrammingPairUpdate.Core.psm1') -Force -DisableNameChecking
    Import-Module (Join-Path $package 'ProgrammingPairUpdate.Windows.psm1') -Force -DisableNameChecking
    $context=[pscustomobject]@{fixture=$false;packageRoot=$package;recoveryRoot=$recovery;installedRoot=$fixedInstalled;dataRoot=$fixedData;sourcePairRoot=(Join-Path $package 'Pair');manifestPath=(Join-Path $package 'pair.manifest.json');helperPath=(Join-Path $package 'Publish-ProgrammingPair.ps1');expectedManifestSha=$approvedManifest;expectedServiceVersion='1.6.13';userRoots=@($userRoot);priorStageRoot=$priorStageRoot;priorCustodySha=$priorCustodySha;expectedOldPid=72108;expectedOldStartUtc='2026-11-09T22:45:12.8352690Z';intentPath=(Join-Path $recovery 'intent.json');resultPath=(Join-Path $recovery 'result.protected.json');oldService=$null;newService=$null;beforeLegacyIds=@();beforeWorkflowSnapshot=$null}
    $stage='module-dispatch'
    $transition=@(Get-Command Invoke-ProgrammingPairTransition -CommandType Function -ErrorAction SilentlyContinue)
    $windowsAdapter=@(Get-Command New-WindowsAdapter -CommandType Function -ErrorAction SilentlyContinue)
    Must ($transition.Count -eq 1 -and $transition[0].Source -ceq 'ProgrammingPairUpdate.Core' -and $windowsAdapter.Count -eq 1 -and $windowsAdapter[0].Source -ceq 'ProgrammingPairUpdate.Windows') 'Controller module exports are unavailable or ambiguous.'
    $adapter=New-WindowsAdapter
    Must ($adapter.kind -ceq 'windows') 'Controller adapter changed.'
    $stage='pipeline';$pipelineStarted=$true;$result=Invoke-ProgrammingPairTransition $context $adapter
    $exitCode=switch($result.state){'service-installed-held-desktop-pending'{0};'preflight-refused'{20};default{30}}
}catch{
    $result=[pscustomobject]@{contract='pegasus.cerebral.programming-pair-transition/1';state=$(if($pipelineStarted){'outcome-uncertain-after-intent'}else{'preflight-refused'});failureStage=$stage;failureType=$_.Exception.GetType().Name;stopAttempts=$(if($pipelineStarted){$null}else{0});startAttempts=$(if($pipelineStarted){$null}else{0});dataRestoreAttempts=0}
    $exitCode=if($pipelineStarted){40}else{20}
}
if($publicValidated){
    $priorCodes=@('prior-stage-untrusted','prior-custody-untrusted','prior-recovery-unreadable','prior-recovery-not-empty','prior-writer-unresolved','prior-inspection-uncertain')
    $priorCode=if($result.failureStage -ceq 'prior-stage' -and [string]$result.failureCode -cin $priorCodes){[string]$result.failureCode}else{$null}
    $priorDisposition=if($result.PSObject.Properties.Name -contains 'priorDisposition' -and [string]$result.priorDisposition -cin (@('prior-recovery-empty')+$priorCodes)){[string]$result.priorDisposition}else{$null}
    $receipt=[ordered]@{contract='pegasus.cerebral.programming-pair-public/1';state=$result.state;failureStage=$result.failureStage;failureCode=$priorCode;priorDisposition=$priorDisposition;manifestSha256=$approvedManifest;stopAttempts=$result.stopAttempts;startAttempts=$result.startAttempts;dataRestoreAttempts=0;protectedReceipt=(Join-Path $recovery 'result.protected.json');priorRecovery=$(if($priorDisposition){Join-Path $priorStageRoot 'Recovery'}else{$null});message=if($priorCode){'Prior attempt was not cleared for a new transaction. Preserve both stages and review the exact prior Recovery path.'}elseif($result.state -ceq 'service-installed-held-desktop-pending'){'Service Programming pair installed with owner Hold retained; Desktop adoption awaits normal Main startup.'}else{'Update held. Preserve stage and recovery; do not retry.'}}
    $bytes=[Text.UTF8Encoding]::new($false).GetBytes(($receipt|ConvertTo-Json -Depth 5 -Compress))
    $f=[IO.File]::Open((Join-Path $public 'result.json'),[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::Read)
    try{$f.Write($bytes);$f.Flush($true)}finally{$f.Dispose()}
    # The NSIS finish page consumes only this closed, one-line status. It never
    # renders arbitrary exception text or raw JSON in the user interface.
    $states=@('service-installed-held-desktop-pending','preflight-refused','held-after-intent-before-stop','held-after-stop-or-attempt','recovery-required-before-start','recovery-required-after-start','outcome-uncertain-after-intent')
    if([string]$result.state -cnotin $states){throw 'Public result state is outside the finish-page contract.'}
    $stateBytes=[Text.UTF8Encoding]::new($false).GetBytes([string]$result.state)
    $stateFile=[IO.File]::Open((Join-Path $public 'result.state.txt'),[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::Read)
    try{$stateFile.Write($stateBytes);$stateFile.Flush($true)}finally{$stateFile.Dispose()}
}
Write-Output ('Programming pair update: '+$result.state)
exit $exitCode
