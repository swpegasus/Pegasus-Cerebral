#requires -Version 7.4
[CmdletBinding()]
param(
 [Parameter(Mandatory)][ValidateSet('status','init','refresh','cache-status','cache-init','cache-refresh','cache-read')][string]$Operation,
 [Parameter(Mandatory)][ValidatePattern('^[a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{12}$')][string]$TaskId,
 [string]$ExpectedGeneration,
 [switch]$IncludePassiveReference
)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
# The caller passes its own host task ID explicitly. A resident PAO worker's
# inherited CODEX_THREAD_ID is not an attestation of the calling chat.
function New-CortexInvocation {
 param([string]$RequestedOperation,[string]$RequestedTaskId,[string]$ProjectRoot,
       [bool]$HasGeneration,[string]$Generation,[bool]$HasReferenceSwitch)
 if($RequestedOperation-cnotin@('status','init','refresh','cache-status','cache-init','cache-refresh','cache-read')){throw 'Unsupported Cortex operation.'}
 if($RequestedTaskId-cnotmatch'\A[a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{12}\z'){throw 'An exact caller task ID is required.'}
 if($ProjectRoot-cne'C:\CodexProjects\Pegasus Cerebral'){throw 'This helper is bound to the Cerebral project root.'}
 $privateCache=$RequestedOperation.StartsWith('cache-',[StringComparison]::Ordinal)
 if($RequestedOperation-ceq'cache-refresh'){
  if(-not$HasGeneration-or($Generation-cne'none'-and$Generation-cnotmatch'\A[a-f0-9]{64}\z')){throw 'cache-refresh requires an explicit expected generation: none or the exact snapshot SHA-256.'}
 }elseif($HasGeneration){throw 'ExpectedGeneration is valid only for cache-refresh.'}
 if($HasReferenceSwitch-and$RequestedOperation-cne'cache-read'){throw 'IncludePassiveReference is valid only for cache-read.'}
 $exe='C:\Program Files\Pegasus\Cortex\PegasusCortex.exe'
 if(-not[IO.File]::Exists($exe)){throw 'Installed public Cortex launcher is unavailable.'}
 $argv=[Collections.Generic.List[string]]::new()
 foreach($value in @('offline',$RequestedOperation,'--root',$ProjectRoot,'--task-id',$RequestedTaskId)){$argv.Add($value)}
 if($privateCache-or$RequestedOperation-ceq'init'){
  $path=Join-Path $ProjectRoot '.cortex\project.json'
  $file=Get-Item -LiteralPath $path -ErrorAction Stop
  if($file.Length-gt16384-or($file.Attributes-band[IO.FileAttributes]::ReparsePoint)){throw 'Invalid shared Cortex binding file.'}
  $text=[Text.UTF8Encoding]::new($false,$true).GetString([IO.File]::ReadAllBytes($path))
  $document=[Text.Json.JsonDocument]::Parse($text)
  try{
   $m=$document.RootElement
   if($m.ValueKind-ne[Text.Json.JsonValueKind]::Object){throw 'Verified shared Cortex binding changed.'}
   $keys=@('schema','projectId','writeNamespace','readNamespaces','hotMaximumUtf8Bytes','chunkMaximumRecords','chunkMaximumUtf8Bytes')
   $names=@($m.EnumerateObject()|ForEach-Object{$_.Name})
   if($names.Count-ne$keys.Count-or@($keys|Where-Object{$names-cnotcontains$_}).Count-ne0){throw 'Verified shared Cortex binding changed.'}
   foreach($pair in @(@('schema','pegasus.cortex.file-project/2.0'),@('projectId','pegasus-cerebral'),@('writeNamespace','project.pegasus-cerebral'))){
    $v=$m.GetProperty($pair[0]);if($v.ValueKind-ne[Text.Json.JsonValueKind]::String-or$v.GetString()-cne$pair[1]){throw 'Verified shared Cortex binding changed.'}
   }
   foreach($pair in @(@('hotMaximumUtf8Bytes',4096),@('chunkMaximumRecords',32),@('chunkMaximumUtf8Bytes',65536))){
    $v=$m.GetProperty($pair[0]);if($v.ValueKind-ne[Text.Json.JsonValueKind]::Number-or$v.GetInt32()-ne$pair[1]){throw 'Verified shared Cortex binding changed.'}
   }
   $reads=$m.GetProperty('readNamespaces')
   if($reads.ValueKind-ne[Text.Json.JsonValueKind]::Array-or$reads.GetArrayLength()-ne2){throw 'Verified shared Cortex binding changed.'}
   $expectedReads=@('project.pegasus-cerebral','knowledge.shared')
   for($i=0;$i-lt2;$i++){if($reads[$i].ValueKind-ne[Text.Json.JsonValueKind]::String-or$reads[$i].GetString()-cne$expectedReads[$i]){throw 'Verified shared Cortex binding changed.'}}
   foreach($value in @('--project-id',$m.GetProperty('projectId').GetString(),'--write-namespace',$m.GetProperty('writeNamespace').GetString())){$argv.Add($value)}
   foreach($ns in $expectedReads){$argv.Add('--read-namespace');$argv.Add($ns)}
  }finally{$document.Dispose()}
 }
 if($RequestedOperation-ceq'cache-refresh'){$argv.Add('--expected-generation');$argv.Add($Generation)}
 $start=[Diagnostics.ProcessStartInfo]::new()
 $start.FileName=$exe;$start.WorkingDirectory=$ProjectRoot;$start.UseShellExecute=$false;$start.CreateNoWindow=$true
 $start.RedirectStandardOutput=$true;$start.RedirectStandardError=$true
 foreach($value in $argv){[void]$start.ArgumentList.Add($value)}
 [pscustomobject]@{StartInfo=$start;PrivateCache=$privateCache}
}
function Read-CortexPrivateCacheFailureMetadata([object]$Response,[int]$ExitCode){
 $keys=@('stage','exceptionType','hResult')
 $names=@($Response.PSObject.Properties.Name)
 $present=@($names|Where-Object{$keys-ccontains$_})
 if(@($names|Where-Object{$keys-icontains$_-and$keys-cnotcontains$_}).Count){throw 'Invalid Cortex cache diagnostic field casing.'}
 if($present.Count-eq0){return ,[ordered]@{}}
 if($present.Count-ne3-or$ExitCode-eq0){throw 'Invalid Cortex cache failure diagnostic envelope.'}
 $state=$Response.PSObject.Properties['state'].Value
 $stage=$Response.PSObject.Properties['stage'].Value
 $type=$Response.PSObject.Properties['exceptionType'].Value
 $code=$Response.PSObject.Properties['hResult'].Value
 $stages=@('command','fresh-provider','refresh-validation','lease','atomic-preparation','replace','cleanup')
 $types=@('CortexPrivateReadCacheException','ProviderException','UnauthorizedAccessException','SecurityException',
  'CryptographicException','Win32Exception','FileNotFoundException','DirectoryNotFoundException','EndOfStreamException',
  'InvalidDataException','IOException','JsonException','DecoderFallbackException','EncoderFallbackException',
  'ObjectDisposedException','InvalidOperationException','ArgumentException','OperationCanceledException',
  'KeyNotFoundException','NotSupportedException','OtherException')
 if($state-isnot[string]-or$state-cnotin@('failed','security-rejected')-or
  $stage-isnot[string]-or$stage-cnotin$stages-or$type-isnot[string]-or$type-cnotin$types-or
  ($code-isnot[int]-and$code-isnot[long])-or$code-lt[int]::MinValue-or$code-gt[int]::MaxValue){
  throw 'Invalid bounded Cortex cache failure metadata.'
 }
 # The provider's closed labels and signed 32-bit error code are safe metadata;
 # arbitrary messages, paths, exception data and cache content remain excluded.
 return ,[ordered]@{stage=$stage;exceptionType=$type;hResult=[int]$code}
}
$root=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..')).TrimEnd('\')
$invocation=New-CortexInvocation -RequestedOperation $Operation -RequestedTaskId $TaskId -ProjectRoot $root -HasGeneration ($PSBoundParameters.ContainsKey('ExpectedGeneration')) -Generation $ExpectedGeneration -HasReferenceSwitch ($PSBoundParameters.ContainsKey('IncludePassiveReference'))
$p=[Diagnostics.Process]::Start($invocation.StartInfo)
$channels=@()
try{
 $watch=[Diagnostics.Stopwatch]::StartNew();$deadlineReached=$false
 foreach($entry in @(@('stdout',$p.StandardOutput.BaseStream),@('stderr',$p.StandardError.BaseStream))){
  $channels+=,[pscustomobject]@{Name=$entry[0];Stream=$entry[1];Buffer=[byte[]]::new(4096);Capture=[IO.MemoryStream]::new();Total=[long]0;Task=$null;Done=$false;Eof=$false;Failure=$false}
 }
 # Bound retained bytes while continuing both drains through natural child exit.
 # The 20-second deadline changes the result; it never cancels or abandons a child.
 while($true){
  foreach($channel in $channels){
   if($channel.Done){continue}
   try{
    if($null-ne$channel.Task-and$channel.Task.IsCompleted){
     $read=$channel.Task.GetAwaiter().GetResult();$channel.Task=$null
     if($read-eq0){$channel.Done=$true;$channel.Eof=$true;continue}
     $channel.Total+=$read
     $retain=[Math]::Min($read,[Math]::Max(0,1MB-$channel.Capture.Length))
     if($retain-gt0){$channel.Capture.Write($channel.Buffer,0,[int]$retain)}
    }
    if($null-eq$channel.Task){$channel.Task=$channel.Stream.ReadAsync($channel.Buffer,0,$channel.Buffer.Length)}
   }catch{$channel.Failure=$true;$channel.Done=$true;$channel.Task=$null}
  }
  if($watch.ElapsedMilliseconds-ge20000){$deadlineReached=$true}
  if($p.HasExited-and@($channels|Where-Object{-not$_.Done}).Count-eq0){break}
  $pending=[Threading.Tasks.Task[]]@($channels|Where-Object{$null-ne$_.Task}|ForEach-Object{$_.Task})
  if($pending.Count-gt0){[void][Threading.Tasks.Task]::WaitAny($pending,25)}else{[void]$p.WaitForExit(25)}
 }
 $captureTruncated=@($channels|Where-Object{$_.Total-gt$_.Capture.Length}).Count-gt0
 $captureFailed=@($channels|Where-Object{$_.Failure-or-not$_.Eof}).Count-gt0
 $helperExit=if($deadlineReached){124}elseif($captureTruncated-or$captureFailed){2}else{$p.ExitCode}
 $out=[ordered]@{contract='pegasus.cerebral.cortex-offline-invocation/1';operation=$Operation;taskId=$TaskId;exitCode=$p.ExitCode;helperExitCode=$helperExit;exitObserved=$true;stdoutEof=$channels[0].Eof;stderrEof=$channels[1].Eof;deadlineReached=$deadlineReached;captureTruncated=$captureTruncated;captureFailed=$captureFailed;stdoutBytes=$channels[0].Total;stderrBytes=$channels[1].Total;noKill=$true;automaticRetry=$false}
 if($deadlineReached-or$captureTruncated-or$captureFailed){
  $out.state=if($deadlineReached){'completed-after-soft-deadline'}else{'capture-failed'}
  $out|ConvertTo-Json -Compress;exit $helperExit
 }
 $stdout=[Text.UTF8Encoding]::new($false,$true).GetString($channels[0].Capture.ToArray())
 try{$j=$stdout|ConvertFrom-Json -Depth 30 -DateKind String}catch{$out.state='unrecognized-cli-result';$out.helperExitCode=2;$out|ConvertTo-Json -Compress;exit 2}
 $out.responseKeys=@($j.PSObject.Properties.Name)
 if($invocation.PrivateCache){
  $schema=[string]$j.schema
  if($schema-cnotin@('pegasus.cortex.private-read-cache-command/1','pegasus.cortex.private-read-cache-snapshot/1')-or$j.authoritative-isnot[bool]-or$j.authoritative-or$null-ne$j.coreStoreIdentity-or$j.loadedRevisionProof-isnot[bool]-or$j.loadedRevisionProof){throw 'Invalid passive Cortex cache response.'}
  $diagnostics=Read-CortexPrivateCacheFailureMetadata -Response $j -ExitCode $p.ExitCode
  foreach($key in @('schema','mode','state','code','authoritative','coreStoreIdentity','loadedRevisionProof','bindingSha256','bindingGeneration','snapshotGeneration','generation','sequence','truncated')){
   $property=$j.PSObject.Properties[$key];if($null-ne$property){$out[$key]=$property.Value}
  }
  foreach($key in $diagnostics.Keys){$out[$key]=$diagnostics[$key]}
  if($schema-ceq'pegasus.cortex.private-read-cache-snapshot/1'){
   # The CLI line terminator is transport framing, not part of the bounded snapshot.
   $snapshotBytes=[Text.Encoding]::UTF8.GetByteCount($stdout.TrimEnd([char[]]"`r`n"))
   if($Operation-cne'cache-read'-or$p.ExitCode-ne0-or$j.state-cne'passive-stale'-or$snapshotBytes-gt4096-or$j.content-isnot[string]){throw 'Invalid bounded passive Cortex snapshot.'}
   foreach($key in @('bindingSha256','bindingGeneration','generation')){if($j.$key-cnotmatch'\A[a-f0-9]{64}\z'){throw 'Invalid passive Cortex snapshot identity.'}}
   $out.snapshotUtf8Bytes=$snapshotBytes;$out.contentUtf8Bytes=[Text.Encoding]::UTF8.GetByteCount($j.content)
   if($IncludePassiveReference){$out.passiveReference=$j.content}
  }elseif($p.ExitCode-eq0){
   if($j.state-cnotin@('missing','initialized','snapshot','busy')){throw 'Invalid Cortex cache state.'}
   foreach($key in @('bindingSha256','bindingGeneration')){if($j.$key-cnotmatch'\A[a-f0-9]{64}\z'){throw 'Invalid Cortex cache identity.'}}
   if($null-ne$j.snapshotGeneration-and$j.snapshotGeneration-cnotmatch'\A[a-f0-9]{64}\z'){throw 'Invalid Cortex cache generation.'}
  }
  $out|ConvertTo-Json -Depth 5 -Compress;exit $helperExit
 }
 foreach($key in @('healthy','state','taskId','projectId','effectiveNamespaces','readNamespaces','writeNamespace','hasMore','network','service','utilizationRecorded')){
  $property=$j.PSObject.Properties[$key]
  if($null-ne$property){$out[$key]=$property.Value}
 }
 foreach($key in @('project','projection','status','error')){
  $property=$j.PSObject.Properties[$key]
  if($null-ne$property-and$null-ne$property.Value){$out[$key+'Keys']=@($property.Value.PSObject.Properties.Name)}
 }
 if($null-ne$j.PSObject.Properties['error']-and$null-ne$j.error){
  $out.errorCode=if($j.error-is[string]-and$j.error-ceq'The project root is not registered for offline Cortex use by the requested task ID.'){'task-registration-absent'}elseif($j.error-is[string]-and$j.error-ceq'The project root has only an unassigned legacy project-level offline registration; explicit migration is required.'){'legacy-registration-requires-disposition'}else{'unclassified-offline-failure'}
  $publicErrors=@{
   'An offline project registration is invalid or duplicate.'='offline-catalog-registration-invalid-or-duplicate'
   'The offline project catalog contains a null registration.'='offline-catalog-null-registration'
   'The offline project catalog uses a legacy or unsupported project-level schema; explicit task-scoped re-registration is required.'='offline-catalog-legacy-schema'
   'The offline task/project identifier or task/root binding conflicts with an existing registration.'='offline-catalog-binding-conflict'
  }
  if($j.error-is[string]-and$publicErrors.ContainsKey($j.error)){$out.errorCode=$publicErrors[$j.error]}
  if($j.error-is[string]){
   $out.errorSha256=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($j.error))).ToLowerInvariant()
   $out.errorUtf8Bytes=[Text.Encoding]::UTF8.GetByteCount($j.error)
   $allowedWords=@('the','a','an','is','are','not','for','by','in','on','to','with','and','or','of','has','was','only','requires','require','required','current','requested','user','installed','cortex','offline','registration','registered','project','root','task','id','catalog','configuration','config','schema','valid','invalid','incomplete','duplicate','null','missing','unavailable','found','exists','existing','unsupported','unassigned','legacy','migration','explicit','scoped','initialization','initialize','directory','file','path','access','denied','empty','malformed','format','binding','conflicts','same','different','read','write','cannot','must','be','expected','version','revision','checksum','integrity','hash','mismatch','changed','does','match','available','record','contains','entry','entries','v1','v2')
   $out.errorPublicWords=@([regex]::Matches($j.error.ToLowerInvariant(),'[a-z][a-z0-9_-]*')|ForEach-Object{if($allowedWords-ccontains$_.Value){$_.Value}else{'[redacted]'}})
   $out.errorFlags=[ordered]@{
    taskIdOption=$j.error.Contains('task-id',[StringComparison]::OrdinalIgnoreCase)
    unsupported=($j.error-match'unsupported|not valid|unknown|unrecognized')
    registration=$j.error.Contains('register',[StringComparison]::OrdinalIgnoreCase)
    legacy=$j.error.Contains('legacy',[StringComparison]::OrdinalIgnoreCase)
    manifest=$j.error.Contains('manifest',[StringComparison]::OrdinalIgnoreCase)
    profilePipe=($j.error-match'profile.pipe|profile_pipe')
    binding=$j.error.Contains('binding',[StringComparison]::OrdinalIgnoreCase)
   }
  }
 }
 if($null-ne$j.PSObject.Properties['project']-and$null-ne$j.project){
  $project=[ordered]@{}
  foreach($key in @('taskId','projectId','writeNamespace','readNamespaces')){if($null-ne$j.project.PSObject.Properties[$key]){$project[$key]=$j.project.$key}}
  $out.project=$project
 }
 if($null-ne$j.PSObject.Properties['projection']-and$null-ne$j.projection){
  $projection=[ordered]@{}
  foreach($key in @('contextCursor','itemCount','utf8Bytes','hasMore')){if($null-ne$j.projection.PSObject.Properties[$key]){$projection[$key]=$j.projection.$key}}
  $out.projection=$projection
 }
 if($null-ne$j.PSObject.Properties['frames']){$out.frameCount=@($j.frames).Count}
 # Never forward catalog paths, record bodies, HOT items, raw errors or stderr.
 $out|ConvertTo-Json -Depth 5 -Compress
 exit $p.ExitCode
}finally{foreach($channel in $channels){$channel.Capture.Dispose()};$p.Dispose()}
