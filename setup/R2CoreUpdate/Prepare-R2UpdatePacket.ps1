[CmdletBinding()]
param()
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$root='C:\CodexProjects\Pegasus Cerebral'
$packet=Join-Path $root 'setup\R2CoreUpdate'
$evidence=Join-Path $root 'build\InstalledR2Update-20261109'
$manifestPath=Join-Path $root 'build\CerebralSingleInstance-20261108\InstalledControl-01\FinalCandidateR2\source-core.files.json'
$approvedManifest='1bf589bc4ac07da17b62bebb401d2dd781586a9bc5c176dfe7bce3d7daf43918'
$approvedHelper='beafe2245a2fe2fcec58403fd6e5583fd36322111c03dddcdd4961f22a449492'
function Require([bool]$p,[string]$m){if(-not $p){throw $m}}
function Sha([string]$p){(Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash.ToLowerInvariant()}
function NoReparse([string]$p){for($n=[IO.Path]::GetFullPath($p);$n;$n=[IO.Path]::GetDirectoryName($n)){if(Test-Path -LiteralPath $n){Require (([IO.File]::GetAttributes($n)-band[IO.FileAttributes]::ReparsePoint)-eq 0) 'Reparse path refused.'}}}
NoReparse $root
Require ((Sha $manifestPath)-eq$approvedManifest) 'Approved manifest changed.'
$helper=Join-Path $root 'setup\Install-CerebralCore.ps1'
Require ((Sha $helper)-eq$approvedHelper) 'Reviewed helper changed.'
$m=Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
Require ($m.schema-eq'cerebral.installed-core-source-manifest/1') 'Manifest schema differs.'
Require ($m.files.Count-eq170) 'Expected 170 exact core leaves.'
Require (($m.files.bytes|Measure-Object -Sum).Sum-eq741152262) 'Core size differs.'
$seen=[Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$files=[Collections.Generic.List[object]]::new()
foreach($f in $m.files){
  Require ($f.path-match'^(Applications|Resources)/[A-Za-z0-9_./ -]+$') 'Unsafe core path.'
  Require (-not($f.path.Split('/')|Where-Object{$_-in@('.','..','')})) 'Unsafe path segment.'
  Require ($seen.Add($f.path)) 'Duplicate manifest path.'
  $src=Join-Path $root ('deploy\win-x64\'+$f.path.Replace('/','\'))
  NoReparse $src
  Require ((Get-Item -LiteralPath $src).Length-eq$f.bytes) 'Payload length changed.'
  Require ((Sha $src)-eq$f.sha256) 'Payload SHA changed.'
  $files.Add([ordered]@{path='CorePayload/'+$f.path;bytes=[long]$f.bytes;sha256=$f.sha256})
}
foreach($pair in @(
  @{path='source-core.files.json';src=$manifestPath},
  @{path='Install-CerebralCore.ps1';src=$helper},
  @{path='Apply-R2CoreUpdate.ps1';src=(Join-Path $packet 'Apply-R2CoreUpdate.ps1')},
  @{path='R2CoreUpdate.Core.psm1';src=(Join-Path $packet 'R2CoreUpdate.Core.psm1')}
)){
  NoReparse $pair.src
  $files.Add([ordered]@{path=$pair.path;bytes=(Get-Item -LiteralPath $pair.src).Length;sha256=(Sha $pair.src)})
}
$custody=[ordered]@{schema='cerebral.r2-core-update-custody/1';approvedCoreManifestSha256=$approvedManifest;expectedTaskOwnerSid='S-1-5-21-1064206094-724938797-970556320-1001';files=@($files)}
$custodyPath=Join-Path $packet 'package-custody.generated.json'
[IO.File]::WriteAllText($custodyPath,($custody|ConvertTo-Json -Depth 6),[Text.UTF8Encoding]::new($false))
$receipt=[ordered]@{schema='cerebral.r2-updater-prebuild/1';observedUtc=[DateTime]::UtcNow.ToString('O');approvedManifestSha256=$approvedManifest;coreLeaves=170;coreBytes=741152262;packageLeaves=174;custodySha256=(Sha $custodyPath);inputs=@($files|Where-Object{$_.path-notlike'CorePayload/*'});bootstrapSha256=(Sha (Join-Path $packet 'Cerebral-R2-Core-Update.nsi'));includeSha256=(Sha (Join-Path $packet 'R2CorePayload.generated.nsh'));protectedEffects=0;appBuilds=0}
$out=Join-Path $evidence ('prebuild-'+[DateTime]::UtcNow.ToString('yyyyMMddTHHmmssfff')+'.json')
[IO.File]::WriteAllText($out,($receipt|ConvertTo-Json -Depth 6),[Text.UTF8Encoding]::new($false))
[ordered]@{evidence=$out;custodySha256=$receipt.custodySha256;coreLeaves=170;protectedEffects=0}|ConvertTo-Json -Compress
