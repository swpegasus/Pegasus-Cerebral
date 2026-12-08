[CmdletBinding()]
param()
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
$base='C:\CodexProjects\Pegasus Cerebral\build\InstalledR2Update-20261109'
$package='C:\CodexProjects\Pegasus Cerebral\setup\R2CoreUpdate'
$exe=Join-Path $base 'Cerebral-R2-Core-Update.exe'
$seven='C:\Program Files\7-Zip\7z.exe'
function Start-ReadOnly7z([string[]]$argsList){
 $s=[Diagnostics.ProcessStartInfo]::new();$s.FileName=$seven;$s.UseShellExecute=$false;$s.CreateNoWindow=$true;$s.RedirectStandardOutput=$true;$s.RedirectStandardError=$true
 foreach($a in $argsList){$s.ArgumentList.Add($a)}
 return [Diagnostics.Process]::Start($s)
}
# The typed 7z adapter rejects this NSIS listing because its uncompressed-size
# fields are blank. Invoke the verified installed 7z binary without any shell.
$p=Start-ReadOnly7z @('t','-bd','-bb0','--',$exe)
try{
 $o=$p.StandardOutput.ReadToEndAsync();$e=$p.StandardError.ReadToEndAsync()
 if(-not$p.WaitForExit(180000)){throw 'Read-only archive test did not finish in bound.'}
 $stdout=$o.GetAwaiter().GetResult();$stderr=$e.GetAwaiter().GetResult()
 if($p.ExitCode-ne0 -or $stdout-notmatch'Everything is Ok' -or $stderr.Trim().Length-ne0){throw 'NSIS stream integrity test failed.'}
}finally{if(-not$p.HasExited){$p.Kill()};$p.Dispose()}
$files=@()
$custody=Get-Content -LiteralPath (Join-Path $package 'package-custody.generated.json') -Raw|ConvertFrom-Json
$custodySha=(Get-FileHash -LiteralPath (Join-Path $package 'package-custody.generated.json') -Algorithm SHA256).Hash.ToLowerInvariant()
$manifest=Get-Content -LiteralPath 'C:\CodexProjects\Pegasus Cerebral\build\CerebralSingleInstance-20261108\InstalledControl-01\FinalCandidateR2\source-core.files.json' -Raw|ConvertFrom-Json
$entries=@('source-core.files.json','Install-CerebralCore.ps1','Apply-R2CoreUpdate.ps1','R2CoreUpdate.Core.psm1','package-custody.generated.json')+@($manifest.files|ForEach-Object{'CorePayload\'+$_.path.Replace('/','\')})
$coreCount=0;[long]$coreBytes=0
foreach($name in $entries){
 $path='$_34_\'+$name
 $p=Start-ReadOnly7z @('e','-so','-bd','-bb0','--',$exe,$path)
 try{
  $errTask=$p.StandardError.ReadToEndAsync()
  $isCore=$name.StartsWith('CorePayload\',[StringComparison]::Ordinal)
  if($isCore){
   $relative=$name.Substring(12).Replace('\','/')
   $pin=@($manifest.files|Where-Object{$_.path-ceq$relative})
   if($pin.Count-ne1){throw 'Core entry absent from approved manifest.'}
   $wanted=$pin[0].sha256;$expectedBytes=[long]$pin[0].bytes
  }else{
   if($name-eq'package-custody.generated.json'){$wanted=$custodySha;$expectedBytes=(Get-Item -LiteralPath (Join-Path $package $name)).Length}
   else{$pin=@($custody.files|Where-Object{$_.path-ceq$name});if($pin.Count-ne1){throw 'Control entry absent from frozen custody.'};$wanted=$pin[0].sha256;$expectedBytes=[long]$pin[0].bytes}
  }
  $hasher=[Security.Cryptography.IncrementalHash]::CreateHash([Security.Cryptography.HashAlgorithmName]::SHA256)
  try{
   $buffer=[byte[]]::new(65536);[long]$bytesRead=0
   while(($n=$p.StandardOutput.BaseStream.Read($buffer,0,$buffer.Length))-gt0){
    $bytesRead+=$n
    if($bytesRead-gt$expectedBytes){throw 'Embedded stream exceeded its exact declared length.'}
    $hasher.AppendData($buffer,0,$n)
   }
   $hash=[Convert]::ToHexString($hasher.GetHashAndReset()).ToLowerInvariant()
  }finally{$hasher.Dispose()}
  if(-not$p.WaitForExit(30000)){throw 'Entry stream did not finish.'}
  if($p.ExitCode-ne0 -or $errTask.GetAwaiter().GetResult().Trim().Length-ne0){throw 'Entry stream failed.'}
  if($bytesRead-ne$expectedBytes -or $hash-cne$wanted){throw ('Embedded bytes differ from frozen custody: '+$name+' expectedBytes='+$expectedBytes+' actualBytes='+$bytesRead+' expectedSha='+$wanted+' actualSha='+$hash)}
  if($isCore){$coreCount++;$coreBytes+=$bytesRead}else{$files+=[ordered]@{name=$name;bytes=$bytesRead;sha256=$hash}}

 }finally{if(-not$p.HasExited){$p.Kill()};$p.Dispose()}
}
$result=[ordered]@{schema='cerebral.r2-updater-stream-qualification/1';installerSha256=(Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash.ToLowerInvariant();archiveTest='7z Everything is Ok';embeddedControlFiles=$files;coreFilesMatched=$coreCount;coreBytesMatched=$coreBytes;extractedDiskBytes=0;installerLaunched=$false;protectedEffects=0;typedAdapterFailure='archive_listing; registered run t also rejected; direct no-shell verified 7z used'}
$dst=Join-Path $base 'artifact-stream.actual.json'
if(Test-Path -LiteralPath $dst){throw 'Stream receipt collision.'}
[IO.File]::WriteAllText($dst,($result|ConvertTo-Json -Depth 6),[Text.UTF8Encoding]::new($false))
$result|ConvertTo-Json -Depth 6 -Compress
