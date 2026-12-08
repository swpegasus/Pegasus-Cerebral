[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^run-[0-9a-f]{32}$')][string]$RunLeaf,
    [Parameter(Mandatory)][ValidateRange(1,33554432)][long]$ExpectedMsbuildBytes,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{64}$')][string]$ExpectedMsbuildSha256,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{64}$')][string]$ExpectedSourceFreezeSha256
)

# Test-only native functional observation. No captured installer or production
# verifier image is read, executed, signed, or published by this fixture.
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$workspace=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$caseParent=Join-Path $workspace 'build\NativeBootstrapFunctionalS2'
$caseRoot=Join-Path $caseParent $RunLeaf
$packetPath=Join-Path $workspace 'build\NativeBootstrapFunctionalS4\source-freeze.json'
$native=Join-Path $workspace 'tools\SharedInstallerNative\v1'
$project=Join-Path $PSScriptRoot 'NativeBootstrapFunctionalFixture.vcxproj'
$fixtureSource=Join-Path $PSScriptRoot 'NativeBootstrapFunctionalFixture.cpp'
$resultPath=Join-Path $caseRoot 'result.json'
if ($PSBoundParameters.Count -ne 4 -or [string]$PSVersionTable.PSVersion -cne '7.6.9' -or
    -not [OperatingSystem]::IsWindows() -or -not [Environment]::Is64BitProcess -or
    [IO.Directory]::Exists($caseRoot) -or [IO.File]::Exists($caseRoot)) { throw 'A fresh exact ordinary fixture host and root are required.' }
$identity=[Security.Principal.WindowsIdentity]::GetCurrent()
try {
    $selfProcess=[Diagnostics.Process]::GetCurrentProcess()
    try { $session=$selfProcess.SessionId } finally { $selfProcess.Dispose() }
    if ($identity.User.Value -cne 'S-1-5-21-1064206094-724938797-970556320-1001' -or
        $session -ne 1 -or $identity.ImpersonationLevel -ne [Security.Principal.TokenImpersonationLevel]::None -or
        ([Security.Principal.WindowsPrincipal]::new($identity)).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'The fixed ordinary owner, session, or token changed.'
    }
} finally { $identity.Dispose() }

$pf=[Environment]::GetFolderPath([Environment+SpecialFolder]::ProgramFilesX86)
$vs=Join-Path $pf 'Microsoft Visual Studio\18\BuildTools'
$vc=Join-Path $vs 'VC\Tools\MSVC\14.51.36231'
$sdk=Join-Path $pf 'Windows Kits\10'
$targets=Join-Path $vs 'MSBuild\Microsoft\VC\v180'
$msbuild=Join-Path $vs 'MSBuild\Current\Bin\MSBuild.exe'
$sourcePaths=@(
    (Join-Path $workspace 'tools\SharedInstallerPublication\v1\Pegasus.DirectoryIdentity.cs'),
    (Join-Path $native 'RetainedWindowsPath.cs'),(Join-Path $native 'RetainedBuildInputs.cs'),
    (Join-Path $native 'OwnedBuildJob.cs'),(Join-Path $native 'OwnedBuildProcess.cs'),
    (Join-Path $native 'BootstrapMain.cpp'),(Join-Path $native 'ChildLaunch.cpp'),
    (Join-Path $native 'ResourceFile.cpp'),(Join-Path $native 'ProtectedStage.cpp'),
    (Join-Path $native 'ProtectedStage.h'),(Join-Path $native 'ChildLaunch.h'),
    (Join-Path $native 'ResourceFile.h'),(Join-Path $native 'New-PegasusBootstrapResources.ps1'),
    $project,$fixtureSource,$PSCommandPath
)
$toolPaths=@($msbuild)
foreach($arch in @('x64','x86')) {
    foreach($tool in @('cl.exe','link.exe')) {$toolPaths+=Join-Path $vc "bin\Hostx64\$arch\$tool"}
    foreach($tool in @('rc.exe','mt.exe')) {$toolPaths+=Join-Path $sdk "bin\10.0.26100.0\$arch\$tool"}
}
foreach($name in @('Microsoft.Cpp.Default.props','Microsoft.Cpp.props','Microsoft.Cpp.targets','Microsoft.Cpp.Current.targets','Microsoft.Build.CppTasks.Common.dll')) {
    $toolPaths+=Join-Path $targets $name
}
if ($null -eq $pf -or $pf.Length -eq 0 -or $msbuild.Length -gt 240 -or
    [IO.Path]::GetFullPath($msbuild) -cne $msbuild) { throw 'The fixed VS build tool coordinate is unavailable.' }

# Bootstrap from exact held UTF-8 bytes. The DirectoryIdentity implementation
# then owns named ancestor chains; the compiled process owner is maintained code.
$held=[Collections.Generic.List[IO.FileStream]]::new()
$heldMap=[Collections.Generic.Dictionary[string,IO.FileStream]]::new([StringComparer]::OrdinalIgnoreCase)
$heldPins=[Collections.Generic.Dictionary[string,object]]::new([StringComparer]::OrdinalIgnoreCase)
$leases=[Collections.Generic.List[object]]::new()
$leasedPaths=[Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$operations=[Collections.Generic.List[object]]::new()
$scenarios=[Collections.Generic.List[object]]::new()
$fixtureOutputs=[Collections.Generic.List[object]]::new()
$primary=$null; $cleanup=[Collections.Generic.List[Exception]]::new(); $reportWritten=$false
$phase='input-admission';$caseCreated=$false;$toolPostPassed=$false
function Hold-File([string]$Path) {
    if($script:heldMap.ContainsKey($Path)){return $script:heldMap[$Path]}
    $stream=[IO.FileStream]::new($Path,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
    if (($stream.Length -le 0) -or ([IO.File]::GetAttributes($Path) -band [IO.FileAttributes]::ReparsePoint)) {
        $stream.Dispose(); throw 'A held test input is not ordinary.'
    }
    $script:held.Add($stream)
    $script:heldMap.Add($Path,$stream)
    $script:heldPins.Add($Path,[pscustomobject]@{Bytes=$stream.Length;Sha=(Hash-Held $stream)})
    return $stream
}
function Read-HeldBytes([IO.FileStream]$Stream,[int]$Maximum) {
    if($Stream.Length -le 0 -or $Stream.Length -gt $Maximum){throw 'A retained source exceeds its declared bound.'}
    $result=[byte[]]::new([int]$Stream.Length);$offset=0;$Stream.Position=0
    while($offset -lt $result.Length){$count=$Stream.Read($result,$offset,$result.Length-$offset);if($count -le 0){throw 'A retained source is truncated.'};$offset+=$count}
    $Stream.Position=0
    return ,$result
}
function Hash-Held([IO.FileStream]$Stream) {
    $Stream.Position=0
    $sha=[Convert]::ToHexStringLower([Security.Cryptography.SHA256]::HashData($Stream))
    $Stream.Position=0
    return $sha
}
function New-FixedDirectory([string]$Path) {
    $parent=[IO.Path]::GetDirectoryName($Path)
    if(-not $script:leasedPaths.Contains($parent)){throw 'A fixed fixture parent has no original native lease.'}
    foreach($lease in $script:leases) { $lease.Lease.AssertAt($lease.Path) }
    [Cerebral.NativeFunctionalTest.ExclusiveDirectory]::Create($Path)
    if($Path -ceq $script:caseRoot){$script:caseCreated=$true}
    $lease=[Pegasus.SharedInstallerPublication.V1.DirectoryIdentityLease]::Open($Path,$true)
    $script:leases.Add([pscustomobject]@{Path=$Path;Lease=$lease})
    $null=$script:leasedPaths.Add($Path)
    foreach($heldLease in $script:leases) { $heldLease.Lease.AssertAt($heldLease.Path) }
}
function Hold-Ancestors([string]$Path) {
    $missing=[Collections.Generic.List[string]]::new()
    for($cursor=[IO.Path]::GetDirectoryName($Path);$null -ne $cursor;$cursor=[IO.Path]::GetDirectoryName($cursor)) {
        if($script:leasedPaths.Contains($cursor)){break}
        $missing.Add($cursor)
    }
    for($i=$missing.Count-1;$i -ge 0;$i--){
        $cursor=$missing[$i]
        $lease=[Pegasus.SharedInstallerPublication.V1.DirectoryIdentityLease]::Open($cursor,$true)
        $script:leases.Add([pscustomobject]@{Path=$cursor;Lease=$lease});$null=$script:leasedPaths.Add($cursor)
    }
}
function Write-ExactBytes([string]$Path,[byte[]]$Bytes) {
    if($Bytes.Length -gt 65536){throw 'A task-owned diagnostic or generated text exceeds its byte bound.'}
    if(-not $script:leasedPaths.Contains([IO.Path]::GetDirectoryName($Path))){throw 'A task-owned write parent has no original native lease.'}
    $file=[IO.FileStream]::new($Path,[IO.FileMode]::CreateNew,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
    try {
        $file.Write($bytes);$file.Flush($true);$file.Position=0
        if($file.Length -ne $bytes.Length -or (Hash-Held $file) -cne [Convert]::ToHexStringLower([Security.Cryptography.SHA256]::HashData($bytes))) {
            throw 'A task-owned generated file differs before close.'
        }
    } finally { $file.Dispose() }
}
function Write-Exact([string]$Path,[string]$Text) {
    Write-ExactBytes $Path ([Text.UTF8Encoding]::new($false,$true).GetBytes($Text))
}
$bootstrap=@'
using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
namespace Cerebral.NativeFunctionalTest;
public static class ExclusiveDirectory {
  [DllImport("kernel32.dll",EntryPoint="CreateDirectoryW",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
  [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern bool CreateDirectory(string path, IntPtr security);
  public static void Create(string path) { if(!CreateDirectory(path,IntPtr.Zero)) throw new IOException("Fixed fixture directory collision.",new Win32Exception(Marshal.GetLastWin32Error())); }
}
'@
$ownerSource=@'
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Pegasus.InstallerBuild.Shared;
namespace Cerebral.NativeFunctionalTest;
public sealed class FixedObservation {
  public string State { get; }
  public int? ExitCode { get; }
  public byte[] Stdout { get; }
  public byte[] Stderr { get; }
  public bool StdoutTruncated { get; }
  public bool StderrTruncated { get; }
  public int StartError { get; }
  public string[] CleanupErrors { get; }
  internal FixedObservation(OwnedBuildObservation value) {
    State=value.State.ToString(); ExitCode=value.ExitCode;
    Stdout=(byte[])value.Stdout.Clone(); Stderr=(byte[])value.Stderr.Clone();
    StdoutTruncated=value.StdoutTruncated; StderrTruncated=value.StderrTruncated;
    StartError=value.StartError; CleanupErrors=new List<string>(value.CleanupErrors).ToArray();
  }
}
public sealed class FixedOriginal : IDisposable {
  private sealed class Admission : IBuildAdmissionLifetime {
    private readonly FixedOriginal owner;
    internal Admission(FixedOriginal owner) { this.owner=owner; }
    public void RequireHeld() => owner.RequireHeld();
  }
  private readonly Admission admission;
  private RetainedBuildInputs? inputs;
  private OwnedBuildProcess? original;
  private readonly Guid id=Guid.NewGuid();
  private bool disposed;
  public Guid Id=>id;
  public FixedObservation? LastObservation { get; private set; }
  public void RequireHeld() { if(disposed || inputs is null) throw new InvalidOperationException("Original input custody is unavailable."); }
  public FixedOriginal(string[] cohort) { admission=new Admission(this); inputs=RetainedBuildInputs.Open(cohort); }
  public FixedObservation? Run(string exe,string[] args,string cwd,Dictionary<string,string> env) {
    RequireHeld();
    try { var start=OwnedBuildProcess.Start(id,exe,args,cwd,env,inputs!,admission); original=start.Owner ?? OwnedBuildProcess.FindFor(id,admission); }
    catch {
      original ??= OwnedBuildProcess.FindFor(id,admission);
      if(original is not null) LastObservation=Settle(); // same registered original, no replay
      throw;
    }
    if(original is null) throw new IOException("The original build operation has no associated owner.");
    LastObservation=Settle();
    return LastObservation;
  }
  private FixedObservation Settle() {
    while(true) {
      try { var observation=original!.Observe(TimeSpan.FromHours(1),CancellationToken.None);
        if(observation.State==OwnedBuildState.Completed || observation.State==OwnedBuildState.CaptureFailed || observation.State==OwnedBuildState.NeverStarted)
          return new FixedObservation(observation);
      } catch { /* Same original remains retained for another observation. */ }
      Thread.Sleep(1000);
    }
  }
  public void Dispose() {
    if(disposed) return;
    original ??= OwnedBuildProcess.FindFor(id,admission);
    if(original is not null) {
      LastObservation ??= Settle();
      original.RequireTerminalForRelease(); original.Dispose(); original=null;
    }
    inputs?.Dispose(); inputs=null; disposed=true;
  }
}
'@

try {
    if([IO.Path]::GetFullPath($PSCommandPath) -cne (Join-Path $PSScriptRoot 'NativeBootstrapFunctional.Tests.ps1')){
        throw 'The original test script coordinate differs.'
    }
    $packetStream=Hold-File $packetPath
    if($packetStream.Length -gt 131072 -or (Hash-Held $packetStream) -cne $ExpectedSourceFreezeSha256){
        throw 'The caller-admitted source packet differs on its retained stream.'
    }
    $packetText=[Text.UTF8Encoding]::new($false,$true).GetString((Read-HeldBytes $packetStream 131072))
    $packet=$packetText|ConvertFrom-Json -Depth 20
    if($packet.schema -cne 'cerebral.native-bootstrap-functional-source-freeze/3' -or
        @($packet.current).Count -ne 3 -or @($packet.dependencies).Count -ne 13){
        throw 'The fixed test source packet is incomplete.'
    }
    $expected=[Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
    foreach($path in $sourcePaths){
        $relative=[IO.Path]::GetRelativePath($workspace,$path).Replace('\','/')
        if(-not $expected.TryAdd($relative,$path)){throw 'The fixed source cohort is duplicated.'}
    }
    $seen=[Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach($row in @($packet.dependencies)+@($packet.current)) {
        $relative=[string]$row.path
        if(-not $expected.ContainsKey($relative) -or -not $seen.Add($relative) -or
            ($row.bytes -isnot [int] -and $row.bytes -isnot [long]) -or $row.bytes -le 0 -or
            $row.sha256 -isnot [string] -or $row.sha256 -cnotmatch '^[0-9a-f]{64}$') {
            throw 'A source packet row is outside the exact closed cohort.'
        }
    }
    if($seen.Count -ne $expected.Count){throw 'A source packet row is missing.'}
    $bootstrapRelative=[IO.Path]::GetRelativePath($workspace,$sourcePaths[0]).Replace('\','/')
    $bootstrapRows=@($packet.dependencies|Where-Object{$_.path -ceq $bootstrapRelative})
    if($bootstrapRows.Count -ne 1){throw 'The original bootstrap source pin is unavailable.'}
    $bootstrapStream=Hold-File $sourcePaths[0]
    if($bootstrapStream.Length -ne $bootstrapRows[0].bytes -or
        (Hash-Held $bootstrapStream) -cne $bootstrapRows[0].sha256){
        throw 'The same retained bootstrap source differs before type compilation.'
    }
    $firstBytes=Read-HeldBytes $bootstrapStream 65536
    Add-Type -TypeDefinition ([Text.UTF8Encoding]::new($false,$true).GetString($firstBytes)) -ErrorAction Stop
    Add-Type -TypeDefinition $bootstrap -ErrorAction Stop
    for($cursor=$caseParent;$null -ne $cursor;$cursor=[IO.Path]::GetDirectoryName($cursor)) {
        $script:leases.Insert(0,[pscustomobject]@{Path=$cursor;Lease=([Pegasus.SharedInstallerPublication.V1.DirectoryIdentityLease]::Open($cursor,$true))})
        $null=$script:leasedPaths.Add($cursor)
    }
    foreach($path in @($packetPath)+$sourcePaths+$toolPaths){Hold-Ancestors $path}
    foreach($row in @($packet.dependencies)+@($packet.current)){
        $stream=Hold-File $expected[[string]$row.path]
        if($stream.Length -ne $row.bytes -or (Hash-Held $stream) -cne $row.sha256){throw 'A held source differs after ancestor custody.'}
    }
    $msbuildStream=Hold-File $msbuild
    if($msbuildStream.Length -ne $ExpectedMsbuildBytes -or (Hash-Held $msbuildStream) -cne $ExpectedMsbuildSha256){
        throw 'The explicitly admitted MSBuild row differs after ancestor custody.'
    }
    foreach($path in $toolPaths[1..($toolPaths.Count-1)]){$null=Hold-File $path}
    if($packetStream.Length -gt 131072 -or (Hash-Held $packetStream) -cne $ExpectedSourceFreezeSha256 -or
        $msbuildStream.Length -ne $ExpectedMsbuildBytes -or (Hash-Held $msbuildStream) -cne $ExpectedMsbuildSha256){
        throw 'A held packet or selected MSBuild input changed before effects.'
    }
    New-FixedDirectory $caseRoot
    foreach($name in @('generated','outputs','intermediate','temp','user','diagnostics')){New-FixedDirectory (Join-Path $caseRoot $name)}
    $adapterFile=Join-Path $caseRoot 'FixedOriginal.adapter.cs'
    Write-Exact $adapterFile $ownerSource
    $null=Hold-File $adapterFile
    $compiledSources=@($sourcePaths[1..4]) + @($adapterFile)
    Add-Type -LiteralPath $compiledSources -ErrorAction Stop
    $win=[Environment]::GetFolderPath([Environment+SpecialFolder]::Windows)
    $common=[Environment]::GetFolderPath([Environment+SpecialFolder]::CommonApplicationData)
    $environment=[Collections.Generic.Dictionary[string,string]]::new([StringComparer]::OrdinalIgnoreCase)
    $environment['SystemRoot']=$win;$environment['WINDIR']=$win
    $environment['SystemDrive']=[IO.Path]::GetPathRoot($win).Substring(0,2)
    $environment['ComSpec']=Join-Path $win 'System32\cmd.exe'
    $environment['ProgramData']=$common;$environment['ALLUSERSPROFILE']=$common
    $environment['TEMP']=Join-Path $caseRoot 'temp';$environment['TMP']=$environment['TEMP']
    $environment['MSBUILDDISABLENODEREUSE']='1'
    $environment['PATH']=(Join-Path $vs 'MSBuild\Current\Bin')+';'+(Join-Path $vc 'bin\Hostx64\x64')+';'+(Join-Path $sdk 'bin\10.0.26100.0\x64')+';'+(Join-Path $win 'System32')
    function Invoke-FixedOriginal([string]$Executable,[string[]]$Arguments,[string]$Working,[Collections.Generic.Dictionary[string,string]]$Env,[string[]]$Cohort,[string]$Label,[string]$Architecture,[Nullable[int]]$ExpectedExit) {
        if($Label -cnotmatch '^[A-Za-z0-9-]{1,80}$' -or $Architecture -cnotin @('x64','Win32')){throw 'An original operation label or architecture is not fixed.'}
        $observed=$null;$childFailure=$null;$failures=[Collections.Generic.List[Exception]]::new()
        $row=$null;$rowAdded=$false
        $owner=[Cerebral.NativeFunctionalTest.FixedOriginal]::new($Cohort)
        try {
            $row=[ordered]@{label=$Label;architecture=$Architecture;operationId=$owner.Id.ToString('N');
                state='Unobserved';exit=$null;startError=$null;
                stdoutBytes=$null;stderrBytes=$null;stdoutSha256=$null;stderrSha256=$null;
                stdoutTruncated=$null;stderrTruncated=$null;cleanupCount=$null;
                stdoutSaved=$false;stderrSaved=$false;ownerReleased=$false}
            try{$observed=$owner.Run($Executable,$Arguments,$Working,$Env)}catch{$childFailure=$_.Exception}
            if($null -eq $observed){$observed=$owner.LastObservation}
            if($null -eq $observed -and $null -eq $childFailure){
                $childFailure=[IO.InvalidDataException]::new('The original operation returned without a terminal observation.')
            }
            if($null -ne $observed){
                try{
                    $row.state=[string]$observed.State;$row.exit=$observed.ExitCode;$row.startError=$observed.StartError
                    $row.stdoutTruncated=$observed.StdoutTruncated;$row.stderrTruncated=$observed.StderrTruncated
                    $row.cleanupCount=$observed.CleanupErrors.Count
                    $exitWrong=if($null -eq $ExpectedExit){$row.exit -notin @(-1073740286,-1073740791)}else{$row.exit -ne $ExpectedExit}
                    if($row.state -cne 'Completed' -or $exitWrong -or $row.stdoutTruncated -or $row.stderrTruncated -or $row.cleanupCount -ne 0){
                        if($null -eq $childFailure){$childFailure=[IO.InvalidDataException]::new('The original fixture child did not meet its typed terminal disposition.')}
                    }
                }catch{$failures.Add($_.Exception)}
                foreach($streamKind in @('stdout','stderr')){
                    try{
                        [byte[]]$captured=$observed.$streamKind
                        $row["${streamKind}Bytes"]=$captured.Length
                        $row["${streamKind}Sha256"]=[Convert]::ToHexStringLower([Security.Cryptography.SHA256]::HashData($captured))
                        $path=Join-Path $caseRoot "diagnostics\$Label.$streamKind.bin"
                        Write-ExactBytes $path $captured
                        $row["${streamKind}Saved"]=$true
                    }catch{$failures.Add($_.Exception)}
                }
            }
            $script:operations.Add($row);$rowAdded=$true
        }catch{$failures.Add($_.Exception)}
        finally{
            try{$owner.Dispose();if($null -ne $row){$row.ownerReleased=$true}}catch{$failures.Add($_.Exception)}
            if(-not $rowAdded -and $null -ne $row){
                try{$script:operations.Add($row);$rowAdded=$true}catch{$failures.Add($_.Exception)}
            }
        }
        if($null -ne $childFailure){$failures.Insert(0,$childFailure)}
        if($failures.Count -eq 1){throw $failures[0]}
        if($failures.Count -gt 1){throw [AggregateException]::new('Original child, diagnostics, or release did not qualify.', $failures.ToArray())}
    }
    $baseArgs=@($project,'/nologo','/noAutoResponse','/v:minimal','/m:1','/nr:false','/t:Build',
        '/p:Configuration=Release','/p:PlatformToolset=v145','/p:VCToolsVersion=14.51.36231',
        '/p:WindowsTargetPlatformVersion=10.0.26100.0','/p:PreferredToolArchitecture=x64',
        "/p:VCTargetsPath=$targets\", "/p:VsInstallRoot=$vs\", "/p:VCToolsInstallDir=$vc\", "/p:WindowsSdkDir=$sdk\",
        '/p:UseSharedCompilation=false','/p:BuildInParallel=false','/p:ImportDirectoryBuildProps=false',
        '/p:ImportDirectoryBuildTargets=false','/p:EnableVcpkgArtifactsIntegration=false',
        '/p:DisableInstalledVCTargetsDefaultsUse=true',"/p:UserRootDir=$(Join-Path $caseRoot 'user')\",
        '/p:ForceImportBeforeCppProps=','/p:ForceImportAfterCppProps=','/p:ForceImportAfterCppDefaultProps=',
        '/p:ForceImportBeforeCppTargets=','/p:ForceImportAfterCppTargets=')
    function Assert-FixturePe([IO.FileStream]$Stream,[string]$Architecture) {
        if($Stream.Length -lt 128 -or $Stream.Length -gt 536870912){throw 'A fixed fixture image is outside its PE bound.'}
        $dos=[byte[]]::new(64);$Stream.Position=0
        if($Stream.Read($dos,0,64) -ne 64 -or $dos[0] -ne 77 -or $dos[1] -ne 90){throw 'A fixed fixture output lacks an MZ header.'}
        $offset=[BitConverter]::ToInt32($dos,60)
        if($offset -lt 64 -or $offset -gt 1048576 -or $offset+6 -gt $Stream.Length){throw 'A fixed fixture PE offset is outside its bound.'}
        $pe=[byte[]]::new(6);$Stream.Position=$offset
        if($Stream.Read($pe,0,6) -ne 6 -or $pe[0] -ne 80 -or $pe[1] -ne 69 -or $pe[2] -ne 0 -or $pe[3] -ne 0){throw 'A fixed fixture output lacks a PE signature.'}
        $machine=[BitConverter]::ToUInt16($pe,4)
        $expectedMachine=if($Architecture -ceq 'x64'){0x8664}else{0x014c}
        if($machine -ne $expectedMachine){throw 'A fixed fixture image has the wrong PE machine.'}
        $Stream.Position=0
    }
    function Build-Fixed([string]$Kind,[string]$Outcome,[string]$Platform,[string]$Tag,[string]$Generated) {
        $out=Join-Path $caseRoot "outputs\$Platform-$Tag";New-FixedDirectory $out
        $obj=Join-Path $caseRoot "intermediate\$Platform-$Tag";New-FixedDirectory $obj
        $buildArgs=@($baseArgs)+@("/p:Platform=$Platform","/p:FixtureKind=$Kind","/p:FixtureOutcome=$Outcome",
            "/p:FixtureNativeRoot=$native","/p:FixtureGeneratedRoot=$Generated","/p:OutDir=$out\","/p:IntDir=$obj\",
            "/p:TargetName=$Tag")
        $arch=if($Platform -ceq 'x64'){'x64'}else{'x86'}
        $cohort=@($sourcePaths+$toolPaths)
        if($Kind -ceq 'Outer') {
            $cohort+=@((Join-Path $Generated 'bootstrap-identity.json'),
                (Join-Path $Generated 'BootstrapIdentity.generated.h'),
                (Join-Path $Generated 'BootstrapResources.generated.rc'),
                $script:selectedVerifier,$script:inner)
            if($null -ne $script:alteredResource){$cohort+=$script:alteredResource}
        }
        $environment['PATH']=(Join-Path $vs 'MSBuild\Current\Bin')+';'+(Join-Path $vc "bin\Hostx64\$arch")+';'+(Join-Path $sdk "bin\10.0.26100.0\$arch")+';'+(Join-Path $win 'System32')
        $script:phase="compile-$Platform-$Tag"
        Invoke-FixedOriginal $msbuild $buildArgs $caseRoot $environment $cohort $script:phase $Platform 0
        $image=Join-Path $out "$Tag.exe"
        if(-not [IO.File]::Exists($image)){throw 'The original compiler did not create its fixed fixture image.'}
        $imageStream=Hold-File $image
        Assert-FixturePe $imageStream $Platform
        $machineName=if($Platform -ceq 'x64'){'AMD64'}else{'I386'}
        $script:fixtureOutputs.Add([ordered]@{architecture=$Platform;kind=$Kind;tag=$Tag;
            path=$image;bytes=$imageStream.Length;sha256=(Hash-Held $imageStream);
            machine=$machineName})
        return $image
    }
    $inner=Join-Path $caseRoot 'inner-not-an-installer.bin';Write-Exact $inner "NOT AN INSTALLER`n"
    $null=Hold-File $inner
    foreach($architecture in @('x64','Win32')) {
      New-FixedDirectory (Join-Path $caseRoot $architecture)
      New-FixedDirectory (Join-Path $caseRoot "generated\$architecture")
      $verifier=Build-Fixed 'Verifier' 'Success' $architecture 'inert-success' ''
      $nonzero=Build-Fixed 'Verifier' 'Nonzero' $architecture 'inert-nonzero' ''
      $crash=Build-Fixed 'Verifier' 'Crash' $architecture 'inert-crash' ''
      $stageRefusal=Build-Fixed 'StageRefusal' '' $architecture 'stage-refusal' ''
      $phase="stage-refusal-$architecture"
      Invoke-FixedOriginal $stageRefusal @($caseRoot) $caseRoot $environment @($sourcePaths+$toolPaths+$stageRefusal) $phase $architecture 0
    foreach($variant in @('success','nonzero','crash','missing101','missing102','missing103','length101','length102','length103','digest101','digest102','digest103')) {
        $scenario=Join-Path $caseRoot "$architecture\$variant";New-FixedDirectory $scenario
        $generated=Join-Path $caseRoot "generated\$architecture\$variant";New-FixedDirectory $generated
        $selected=if($variant -ceq 'nonzero'){$nonzero}elseif($variant -ceq 'crash'){$crash}else{$verifier}
        $script:selectedVerifier=$selected;$script:alteredResource=$null
        $render=& (Join-Path $native 'New-PegasusBootstrapResources.ps1') -ProductRole cerebral -ReleaseVersion 0.2.23 -ManagedVerifier $selected -InnerInstaller $inner -OutputDirectory $generated -RenderOnly
        $rc=[string]$render.ResourceScriptText
        Write-Exact (Join-Path $generated 'bootstrap-identity.json') ([string]$render.IdentityText)
        Write-Exact (Join-Path $generated 'BootstrapIdentity.generated.h') ([string]$render.HeaderText)
        if($variant -cmatch '^missing(101|102|103)$') {
            $missingId=$Matches[1]
            $rc=($rc -split "`n" | Where-Object {$_ -notmatch "^$missingId RCDATA "}) -join "`n"
        }
        if($variant -cmatch '^(length|digest)(101|102|103)$') {
            $id=$Matches[2]
            $original=if($id -ceq '101'){$selected}elseif($id -ceq '102'){$inner}else{Join-Path $generated 'bootstrap-identity.json'}
            $altered=Join-Path $generated "altered-$id.bin"
            $bytes=[IO.File]::ReadAllBytes($original)
            if($variant.StartsWith('length')){
                $longer=[byte[]]::new($bytes.Length+1)
                [Array]::Copy($bytes,0,$longer,1,$bytes.Length)
                $bytes=$longer
            }else{$bytes[0]=[byte]($bytes[0] -bxor 1)}
            $s=[IO.FileStream]::new($altered,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
            try{$s.Write($bytes);$s.Flush($true)}finally{$s.Dispose()}
            $rc=$rc.Replace($original.Replace('\','/'),$altered.Replace('\','/'))
            $script:alteredResource=$altered
        }
        Write-Exact (Join-Path $generated 'BootstrapResources.generated.rc') $rc
        foreach($generatedFile in @('bootstrap-identity.json','BootstrapIdentity.generated.h','BootstrapResources.generated.rc')) {
            $null=Hold-File (Join-Path $generated $generatedFile)
        }
        if($null -ne $script:alteredResource){$null=Hold-File $script:alteredResource}
        $outer=Build-Fixed 'Outer' '' $architecture "outer-$variant" $generated
        $null=Hold-File $outer
        # The no-UI fail-fast has a real nonzero OS status that is measured,
        # not guessed as a platform-independent numeric exit contract.
        $expected=if($variant -ceq 'success'){0}elseif($variant -ceq 'nonzero'){7}elseif($variant -ceq 'crash'){$null}else{8}
        $outerEnvironment=[Collections.Generic.Dictionary[string,string]]::new([StringComparer]::OrdinalIgnoreCase)
        foreach($key in $environment.Keys){$outerEnvironment[$key]=$environment[$key]}
        $outerEnvironment['PEGASUS_TEST_STAGE_ROOT']=$scenario
        $phase="outer-$architecture-$variant"
        Invoke-FixedOriginal $outer @('--functional-fixed-case') $caseRoot $outerEnvironment @($sourcePaths+$toolPaths+$outer) $phase $architecture $expected
        $receipt=Join-Path $scenario 'child-receipt.txt'
        if($variant -in @('success','nonzero','crash')) {
            if(-not [IO.File]::Exists($receipt)){throw 'An expected inert child handoff receipt is absent.'}
            $receiptBytes=[IO.File]::ReadAllBytes($receipt)
            if($receiptBytes.Length -le 0 -or $receiptBytes.Length -gt 16384){throw 'The inert child receipt is outside its bound.'}
            $receiptText=[Text.UTF8Encoding]::new($false,$true).GetString($receiptBytes)
            $expectedOriginal='"'+$outer+'" "--functional-fixed-case"'
            $expectedReceipt="original=$expectedOriginal`nparentIdentityMatched=1`nstageIdentityMatched=1`ncwdIdentityMatched=1`nenvironmentSentinelsMatched=1`n"
            if($receiptText -cne $expectedReceipt){
                throw 'The inert child did not report the exact argv, inherited handles, and restricted environment.'
            }
        } elseif([IO.File]::Exists($receipt)){throw 'A malformed resource reached a child.'}
        $stage=Join-Path $scenario 'stage'
        if([IO.Directory]::Exists($stage)) {
            # Nonzero/crash stages remain available for exact later review.
            if($variant -cne 'nonzero' -and $variant -cne 'crash'){throw 'An unexpected fixture stage remains; preserve this attempt and stop.'}
        }
        $control=Join-Path $scenario 'outer-control.bin'
        $controlExpected=$variant -notin @('missing103','length103','digest103')
        if([IO.File]::Exists($control) -ne $controlExpected){throw 'The test stage identity control appeared at the wrong resource boundary.'}
        $scenarios.Add([ordered]@{architecture=$architecture;mode=$variant;outerExit=$operations[$operations.Count-1].exit;
            inertChildReceipt=($variant -in @('success','nonzero','crash'));outerControlObserved=$controlExpected;
            testStageRetained=[IO.Directory]::Exists($stage);productionStagePositive=$false})
    }
    }
    foreach($stream in $held){
        $pin=$heldPins[$stream.Name]
        if($stream.Length -ne $pin.Bytes -or (Hash-Held $stream) -cne $pin.Sha){throw 'A retained original source, tool, or generated adapter changed.'}
    }
    foreach($lease in $leases){$lease.Lease.AssertAt($lease.Path)}
    $toolPostPassed=$true
} catch {$primary=$_.Exception}
finally {
    if(-not $toolPostPassed){
        try{
            foreach($stream in $held){
                $pin=$heldPins[$stream.Name]
                if($stream.Length -ne $pin.Bytes -or (Hash-Held $stream) -cne $pin.Sha){throw 'A retained input changed at failure settlement.'}
            }
            $toolPostPassed=$true
        }catch{$cleanup.Add($_.Exception)}
    }
    for($i=$held.Count-1;$i -ge 0;$i--){try{$held[$i].Dispose()}catch{$cleanup.Add($_.Exception)}}
    # A successful native root creation with failed root-handle admission is
    # preserved but cannot safely gain a by-name report writer.
    if($caseCreated -and $leasedPaths.Contains($caseRoot)){
        try{
            foreach($lease in $leases){$lease.Lease.AssertAt($lease.Path)}
            $cleanupTypes=@($cleanup|ForEach-Object{$_.GetType().Name})
            $compiled=@($operations|Where-Object{$_.label -clike 'compile-*'}).Count
            $outerRuns=@($operations|Where-Object{$_.label -clike 'outer-*'}).Count
            $stageRefusals=@($operations|Where-Object{$_.label -clike 'stage-refusal-*'}).Count
            if($null -eq $primary -and ($scenarios.Count -ne 24 -or $fixtureOutputs.Count -ne 32 -or $compiled -ne 32 -or $outerRuns -ne 24 -or
                $stageRefusals -ne 2 -or $operations.Count -ne 58)){
                $primary=[IO.InvalidDataException]::new('The fixed two-architecture matrix is incomplete.')
            }
            $outcome=if($null -eq $primary -and $cleanup.Count -eq 0){'candidate-pass-provisional'}else{'nonpass'}
            $errorType=if($null -eq $primary){$null}else{$primary.GetType().Name}
            $failedPhaseValue=if($outcome -ceq 'nonpass'){$phase}else{$null}
            $result=[ordered]@{
                schema='cerebral.native-bootstrap-functional-fixture/2';case='native-bootstrap-functional-inert/2';outcome=$outcome;
                failedPhase=$failedPhaseValue;primaryType=$errorType;cleanupTypes=$cleanupTypes;
                stageSubstitute=$true;productionProtectedStagePositive=$false;realStageRefusalOnly=$true;
                nativeFixtureOnly=$true;environmentSentinelsOnly=$true;exhaustiveEnvironment=$false;
                toolchainClosureProven=$false;resource103SemanticValidationProven=$false;
                signed=$false;trust=$false;install=$false;sourceAndToolPostPassed=$toolPostPassed;
                originalOperations=$operations.Count;compilerOriginals=$compiled;outerOriginals=$outerRuns;fixtureOutputCount=$fixtureOutputs.Count;
                stageRefusalOriginals=$stageRefusals;scenarioCount=$scenarios.Count;
                operations=@($operations);scenarios=@($scenarios);fixtureOutputs=@($fixtureOutputs);
                provisionalUntilActualExitZero=$true;actualScriptExitZeroRequired=$true
            }
            $bytes=[Text.UTF8Encoding]::new($false).GetBytes((ConvertTo-Json -InputObject $result -Depth 8 -Compress)+"`n")
            if($bytes.Length -gt 65536){throw 'Fixture report bound exceeded.'}
            $report=[IO.FileStream]::new($resultPath,[IO.FileMode]::CreateNew,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
            try{
                $report.Write($bytes);$report.Flush($true);$report.Position=0
                if($report.Length -ne $bytes.Length -or (Hash-Held $report) -cne [Convert]::ToHexStringLower([Security.Cryptography.SHA256]::HashData($bytes))){throw 'Report write changed.'}
                foreach($lease in $leases){$lease.Lease.AssertAt($lease.Path)}
            }finally{$report.Dispose()}
            $reportWritten=$true
        }catch{$cleanup.Add($_.Exception)}
    }
    for($i=$leases.Count-1;$i -ge 0;$i--){try{$leases[$i].Lease.Dispose()}catch{$cleanup.Add($_.Exception)}}
}
$allFailures=[Collections.Generic.List[Exception]]::new()
if($null -ne $primary){$allFailures.Add($primary)}
foreach($failure in $cleanup){$allFailures.Add($failure)}
if($allFailures.Count -eq 1){throw $allFailures[0]}
if($allFailures.Count -gt 1){throw [AggregateException]::new('Fixture primary, diagnostic, or cleanup failed; preserve all original evidence.', $allFailures.ToArray())}
if(-not $reportWritten){throw 'No actual report was written.'}
