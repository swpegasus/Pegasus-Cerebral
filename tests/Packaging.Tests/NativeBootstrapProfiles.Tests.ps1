# Source/custody fixture only: inert bytes, no PE execution, native compilation,
# NSIS, signing, registry, trust store, service or installation operations.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not [OperatingSystem]::IsWindows() -or [Diagnostics.Process]::GetCurrentProcess().SessionId -le 0) {
    throw 'This fixture requires an ordinary interactive Windows session.'
}
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
try {
    if ($identity.ImpersonationLevel -ne [Security.Principal.TokenImpersonationLevel]::None -or
        ([Security.Principal.WindowsPrincipal]::new($identity)).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Do not run this fixture elevated or impersonated.'
    }
} finally { $identity.Dispose() }
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$sourceFiles = @(
    (Join-Path $projectRoot 'tools\SharedInstallerPublication\v1\Pegasus.DirectoryIdentity.cs'),
    (Join-Path $projectRoot 'scripts\Cerebral.NativeBootstrapInputs.cs')
)
if ('Cerebral.NativeBootstrap.V1.NativeBootstrapInputs' -as [type] -or
    'Pegasus.SharedInstallerPublication.V1.DirectoryIdentityLease' -as [type]) {
    throw 'Use a fresh PowerShell 7 host; do not reuse an already compiled helper.'
}
# These are the two actual maintained sources, compiled together for this
# fixture. The production module deliberately has no runtime compiler fallback.
Add-Type -LiteralPath $sourceFiles -ErrorAction Stop
Import-Module (Join-Path $projectRoot 'scripts\Cerebral.NativeBootstrapProfiles.psm1') -Force
$testRoot = Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)) ('CerebralNativeProfiles-' + [Guid]::NewGuid().ToString('N'))
$createdFiles = [Collections.Generic.List[string]]::new()
$createdDirectories = [Collections.Generic.List[string]]::new()
$owners = [Collections.Generic.List[IDisposable]]::new()
$deltaCandidates = [Collections.Generic.List[IDisposable]]::new()
$success = $false
$primaryFailure = $null
$checks = 0
function Check([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }; $script:checks++
}
function Refuses([scriptblock]$Action, [type]$Expected) {
    $caught = $null
    try { & $Action | Out-Null } catch { $caught = $_.Exception }
    if ($null -eq $caught) { throw 'A refused operation unexpectedly succeeded.' }
    while ($null -ne $caught.InnerException) { $caught = $caught.InnerException }
    Check ($Expected.IsInstanceOfType($caught)) ('Wrong refusal type: ' + $caught.GetType().FullName)
}
function SharingDenied([scriptblock]$Action) {
    $caught = $null
    try { & $Action | Out-Null } catch { $caught = $_.Exception }
    if ($null -eq $caught) { throw 'Expected a real sharing denial.' }
    while ($null -ne $caught.InnerException) { $caught = $caught.InnerException }
    Check ($caught -is [IO.IOException] -and ($caught.HResult -band 0xffff) -in @(32,33)) 'Denial was not the expected sharing violation.'
}
function RefusesProfile([scriptblock]$Action) {
    $caught = $null
    try { & $Action | Out-Null } catch { $caught = $_ }
    Check ($null -ne $caught -and
        $caught.Exception -is [System.Management.Automation.ParameterBindingException] -and
        $caught.Exception.GetType().FullName -ceq 'System.Management.Automation.ParameterBindingValidationException' -and
        $caught.Exception.ParameterName -ceq 'Profile' -and
        $caught.FullyQualifiedErrorId -clike 'ParameterArgumentValidationError*') 'The exact Profile boundary did not reject the invalid spelling.'
}
function Open-RealManagedIdentityParser {
    # Compile only these three unchanged production bodies from their retained bytes.
    # The fixed namespace conversion supplies the project-style compiler context;
    # it does not copy or replace the managed identity parser.
    $rows = @(
        @{ Relative='tools\SharedInstallerBootstrap\v1\BootstrapContracts.cs'; Bytes=833; Sha='524e2024fea7832f7be38284c00a5602ffb7f29dc9afe13e7643779cfddfdd5b' },
        @{ Relative='tools\SharedInstallerBootstrap\v1\NativeHandoff.cs'; Bytes=23063; Sha='3da622cbf63932ebf527c416165ed315d2f38c4b2856b428115bfbeb9e34939d' },
        @{ Relative='tools\SharedInstallerBootstrap\v1\EmbeddedBootstrapIdentity.cs'; Bytes=12543; Sha='ae3b9e6f02df4d002042f587470dba8145c3d060a88d3f3f5a86d9c29a5383ad' }
    )
    $streams = [Collections.Generic.List[IO.FileStream]]::new()
    $cleanup = [Collections.Generic.List[Exception]]::new()
    $primary = $null; $types = $null
    try {
        $utf8 = [Text.UTF8Encoding]::new($false,$true)
        $namespace = 'namespace Pegasus.SetupBootstrap.Shared;'
        $imports = [Collections.Generic.List[string]]::new()
        $seenImports = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        foreach ($import in @('using System;','using System.Collections.Generic;','using System.IO;','using System.Linq;')) {
            if ($seenImports.Add($import)) { $imports.Add($import) }
        }
        $bodies = [Collections.Generic.List[string]]::new()
        foreach ($row in $rows) {
            $path = Join-Path $projectRoot $row.Relative
            $stream = [IO.File]::Open($path,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
            $streams.Add($stream)
            if ($stream.Length -ne $row.Bytes) { throw 'A managed identity parser source length differs.' }
            $bytes = [byte[]]::new([int]$stream.Length)
            $stream.ReadExactly($bytes)
            if ($stream.ReadByte() -ne -1 -or
                [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant() -cne $row.Sha) {
                throw 'A managed identity parser source differs from its pinned bytes.'
            }
            $text = $utf8.GetString($bytes)
            if (-not [Linq.Enumerable]::SequenceEqual([byte[]]$bytes,[byte[]]$utf8.GetBytes($text))) {
                throw 'A managed identity parser source is not strict UTF-8.'
            }
            $at = $text.IndexOf($namespace,[StringComparison]::Ordinal)
            if ($at -lt 0 -or $text.IndexOf($namespace,$at+$namespace.Length,[StringComparison]::Ordinal) -ge 0) {
                throw 'A managed identity parser source namespace differs.'
            }
            $header = $text.Substring(0,$at)
            foreach ($line in [regex]::Split($header,'\r?\n')) {
                $import = $line.Trim()
                if ($import.Length -eq 0) { continue }
                if ($import -cnotmatch '^using [A-Za-z][A-Za-z0-9_.]*;$') {
                    throw 'A managed identity parser source header differs.'
                }
                if ($seenImports.Add($import)) { $imports.Add($import) }
            }
            $bodies.Add("namespace Pegasus.SetupBootstrap.Shared {`n" +
                $text.Substring($at+$namespace.Length) + "`n}")
        }
        $compilerText = "#nullable enable`n" + [string]::Join("`n",$imports) + "`n" +
            [string]::Join("`n",$bodies)
        $types = @(Add-Type -TypeDefinition $compilerText -PassThru -ErrorAction Stop)
    } catch { $primary = $_.Exception }
    finally {
        for ($index=0; $index -lt $streams.Count; $index++) {
            $stream = $streams[$index]
            try {
                $stream.Position = 0
                if ($stream.Length -ne $rows[$index].Bytes -or
                    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)).ToLowerInvariant() -cne $rows[$index].Sha) {
                    throw 'An original managed identity parser source changed during compilation.'
                }
            } catch { $cleanup.Add($_.Exception) }
            try { $stream.Dispose() } catch { $cleanup.Add($_.Exception) }
        }
    }
    if ($null -ne $primary -or $cleanup.Count -ne 0) {
        $failures = [Collections.Generic.List[Exception]]::new()
        if ($null -ne $primary) { $failures.Add($primary) }
        foreach ($failure in $cleanup) { $failures.Add($failure) }
        throw [AggregateException]::new('The exact managed identity parser sources or their release failed.',$failures)
    }
    if ($null -eq $types -or $types.Count -lt 1) { throw 'The exact managed identity parser assembly is unavailable.' }
    $assembly = $types[0].Assembly
    foreach ($type in $types) {
        if (-not [object]::ReferenceEquals($type.Assembly,$assembly)) {
            throw 'The managed identity parser types came from different assemblies.'
        }
    }
    $parserType = $assembly.GetType('Pegasus.SetupBootstrap.Shared.EmbeddedBootstrapIdentity',$false,$false)
    $roleType = $assembly.GetType('Pegasus.SetupBootstrap.Shared.BootstrapProductRole',$false,$false)
    if ($null -eq $parserType -or $null -eq $roleType -or -not $roleType.IsEnum) {
        throw 'The exact managed identity parser types are unavailable.'
    }
    $flags = [Reflection.BindingFlags]::Static -bor [Reflection.BindingFlags]::NonPublic -bor [Reflection.BindingFlags]::DeclaredOnly
    $method = $parserType.GetMethod('Parse',$flags,$null,[type[]]@([byte[]],[string],$roleType),$null)
    if ($null -eq $method -or $method.ReturnType -ne $parserType -or $method.IsGenericMethod -or
        -not [object]::ReferenceEquals($method.DeclaringType,$parserType)) {
        throw 'The exact private managed identity parser signature changed.'
    }
    return [pscustomobject]@{ Method=$method; Type=$parserType; Role=[Enum]::Parse($roleType,'Cerebral',$false) }
}
function Invoke-RealManagedIdentityParse([byte[]]$IdentityBytes) {
    [object[]]$arguments = [object[]]::new(3)
    $arguments[0] = $IdentityBytes; $arguments[1] = '1.0-fixture'; $arguments[2] = $script:realIdentityParser.Role
    return $script:realIdentityParser.Method.Invoke($null,$arguments)
}
function Refuses-RealManagedIdentity([byte[]]$IdentityBytes) {
    $failure = $null
    try { $null = Invoke-RealManagedIdentityParse $IdentityBytes } catch { $failure = $_.Exception }
    if ($null -eq $failure) { throw 'A malformed resource 103 passed the real managed parser.' }
    if ($failure -is [Management.Automation.MethodInvocationException]) { $failure = $failure.InnerException }
    if ($failure -is [Reflection.TargetInvocationException]) { $failure = $failure.InnerException }
    Check ($null -ne $failure -and $failure.GetType() -eq [IO.InvalidDataException]) `
        'The real managed parser did not return its exact semantic InvalidData refusal.'
}
function New-Directory([string]$Path) {
    [IO.Directory]::CreateDirectory($Path) | Out-Null
    $createdDirectories.Add($Path)
}
function New-InertFile([string]$Path, [byte[]]$Bytes) {
    $stream = [IO.File]::Open($Path, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try { $stream.Write($Bytes) } finally { $stream.Dispose() }
    $createdFiles.Add($Path)
}
# Parser fixtures are resource-only PE data, intentionally not runnable images.
# They exercise the internal custody seam, never compiler-success admission.
function Set-Image16([byte[]]$Image, [int]$Offset, [uint16]$Value) { [BitConverter]::GetBytes($Value).CopyTo($Image,$Offset) }
function Set-Image32([byte[]]$Image, [int]$Offset, [uint32]$Value) { [BitConverter]::GetBytes($Value).CopyTo($Image,$Offset) }
function New-InertOuter([string]$Profile, [byte[]]$Managed, [byte[]]$Inner, [byte[]]$Identity, [uint16]$Language = 0) {
    $payloads = @($Managed,$Inner,$Identity,[Text.Encoding]::UTF8.GetBytes('<assembly/>'))
    $offsets = [Collections.Generic.List[int]]::new(); $position = 256
    foreach ($payload in $payloads) { $offsets.Add($position); $position = ($position + $payload.Length + 3) -band -4 }
    $rawBytes = ($position + 511) -band -512
    $image = [byte[]]::new(512+$rawBytes)
    Set-Image16 $image 0 0x5a4d; Set-Image32 $image 60 128
    Set-Image32 $image 128 0x4550
    $main = $Profile -ceq 'Main'; $optional = if ($main) { 240 } else { 224 }
    Set-Image16 $image 132 $(if ($main) { 0x8664 } else { 0x14c })
    Set-Image16 $image 134 1; Set-Image16 $image 148 $optional; Set-Image16 $image 150 2
    Set-Image16 $image 152 $(if ($main) { 0x20b } else { 0x10b })
    Set-Image32 $image 184 4096; Set-Image32 $image 188 512
    Set-Image32 $image 208 ((4096+$rawBytes+4095) -band -4096); Set-Image32 $image 212 512
    $directory = 152 + $(if ($main) { 112 } else { 96 })
    Set-Image32 $image ($directory-4) 16
    Set-Image32 $image ($directory+16) 4096; Set-Image32 $image ($directory+20) $position
    $section = 152+$optional
    [Text.Encoding]::ASCII.GetBytes('.rsrc').CopyTo($image,$section)
    Set-Image32 $image ($section+8) $position; Set-Image32 $image ($section+12) 4096
    Set-Image32 $image ($section+16) $rawBytes; Set-Image32 $image ($section+20) 512
    # Root types: RT_RCDATA plus a legitimate standard RT_MANIFEST.
    Set-Image16 $image 526 2
    Set-Image32 $image 528 10; Set-Image32 $image 532 (2147483648L+32)
    Set-Image32 $image 536 24; Set-Image32 $image 540 (2147483648L+144)
    Set-Image16 $image (512+32+14) 3
    for ($i=0; $i -lt 3; $i++) {
        Set-Image32 $image (512+48+$i*8) (101+$i)
        Set-Image32 $image (512+52+$i*8) (2147483648L+72+$i*24)
        Set-Image16 $image (512+72+$i*24+14) 1
        Set-Image32 $image (512+72+$i*24+16) $Language
        Set-Image32 $image (512+72+$i*24+20) (192+$i*16)
    }
    Set-Image16 $image (512+144+14) 1; Set-Image32 $image (512+160) 1
    Set-Image32 $image (512+164) (2147483648L+168)
    Set-Image16 $image (512+168+14) 1; Set-Image32 $image (512+184) $Language
    Set-Image32 $image (512+188) 240
    for ($i=0; $i -lt 4; $i++) {
        Set-Image32 $image (512+192+$i*16) (4096+$offsets[$i])
        Set-Image32 $image (512+196+$i*16) $payloads[$i].Length
        $payloads[$i].CopyTo($image,512+$offsets[$i])
    }
    return [pscustomobject]@{ Bytes=$image; PayloadOffsets=$offsets; DirectoryOffset=$directory; SectionOffset=$section }
}
function Use-InertOuterInspection($Inputs, [string]$Profile, [string]$Release,
    [Action[Cerebral.NativeBootstrap.V1.NativeBootstrapInputs+StructuralInspection]]$Inspect) {
    # Exact nonpublic test seam, not a replacement for the public compiler owner.
    $method = $Inputs.GetType().GetMethod('WithCapturedOuterInspection',
        ([Reflection.BindingFlags]::Instance -bor [Reflection.BindingFlags]::NonPublic -bor [Reflection.BindingFlags]::DeclaredOnly))
    if ($null -eq $method -or $method.GetParameters().Length -ne 4 -or $method.ReturnType -ne [void]) {
        throw 'The exact input-only structural fixture seam changed.'
    }
    $null = $method.Invoke($Inputs,[object[]]@($null,$Profile,$Release,$Inspect))
}
function New-InertOuterCase([string]$Case, [scriptblock]$Mutate, [switch]$Overlay,
    [ValidateSet('Main','Worker')][string]$Profile='Main') {
    $caseRoot = Join-Path $testRoot ('s-'+$Case); New-Directory $caseRoot
    foreach ($relative in @('main','main\guard','main\outer','worker','worker\guard','worker\outer')) {
        New-Directory (Join-Path $caseRoot $relative)
    }
    $caseOwner = Open-CerebralNativeBootstrapInputs $caseRoot $mainVerifier $workerVerifier; $owners.Add($caseOwner)
    New-CerebralNativeBootstrapGuardHeader $caseOwner $Profile
    $directory=if($Profile -ceq 'Main'){'main'}else{'worker'}
    $managed=if($Profile -ceq 'Main'){$mainVerifier}else{$workerVerifier}
    $managedBytes=if($Profile -ceq 'Main'){$mainBytes}else{$workerBytes}
    $base = Join-Path $caseRoot $directory; $createdFiles.Add((Join-Path $base 'guard\PegasusGuardIdentity.generated.h'))
    New-InertFile (Join-Path $base 'guard\PegasusBootstrap.dll') ([byte[]]@(11,12)); $caseOwner.RetainGuardOutput($Profile)
    New-InertFile (Join-Path $base 'inner-installer.exe') ([byte[]]@(21,22,23)); $caseOwner.RetainInnerOutput($Profile)
    $generated = & (Join-Path $projectRoot 'tools\SharedInstallerNative\v1\New-PegasusBootstrapResources.ps1') `
        -ProductRole cerebral -ReleaseVersion '1.0-fixture' -ManagedVerifier $managed `
        -InnerInstaller (Join-Path $base 'inner-installer.exe') -OutputDirectory (Join-Path $base 'outer') -RenderOnly
    if ($Case -ceq 'json-duplicate') { $generated.IdentityText = $generated.IdentityText.Replace('{"contract":','{"contract":"duplicate","contract":') }
    if ($Case -ceq 'json-role') { $generated.IdentityText = $generated.IdentityText.Replace('"productRole":"cerebral"','"productRole":"other"') }
    if ($Case -ceq 'json-version') { $generated.IdentityText = $generated.IdentityText.Replace('"version":1','"version":2') }
    if ($Case -ceq 'json-extra') { $generated.IdentityText = $generated.IdentityText.Replace('{"contract":','{"unexpected":0,"contract":') }
    if ($Case -ceq 'json-order') {
        $reordered = $generated.IdentityText | ConvertFrom-Json
        if ($reordered.resources.Count -ne 2 -or $reordered.resources[0].id -ne 101 -or $reordered.resources[1].id -ne 102) {
            throw 'The fixed resource-order fixture source differs.'
        }
        $first = $reordered.resources[0]
        $reordered.resources[0] = $reordered.resources[1]
        $reordered.resources[1] = $first
        $generated.IdentityText = ConvertTo-Json -InputObject $reordered -Compress -Depth 8
    }
    $caseOwner.CreateResources($Profile,$generated.IdentityText,$generated.HeaderText,$generated.ResourceScriptText)
    foreach ($name in @('bootstrap-identity.json','BootstrapIdentity.generated.h','BootstrapResources.generated.rc')) { $createdFiles.Add((Join-Path $base ('outer\'+$name))) }
    $built = New-InertOuter $Profile $managedBytes ([byte[]]@(21,22,23)) ([Text.Encoding]::UTF8.GetBytes($generated.IdentityText))
    if ($Overlay) {
        $withOverlay = [byte[]]::new($built.Bytes.Length+3)
        $built.Bytes.CopyTo($withOverlay,0)
        $withOverlay[$withOverlay.Length-3]=9; $withOverlay[$withOverlay.Length-2]=8; $withOverlay[$withOverlay.Length-1]=7
        $built.Bytes=$withOverlay
    }
    & $Mutate $built
    $outerName=if($Profile -ceq 'Main'){'Cerebral-Setup.exe'}else{'Cerebral-Worker-Setup.exe'}
    New-InertFile (Join-Path $base $outerName) $built.Bytes; $caseOwner.RetainOuterOutput($Profile)
    return [pscustomobject]@{ Owner=$caseOwner; Built=$built; Base=$base }
}
function Check-InvalidOuter([string]$Case, [scriptblock]$Mutate, [string]$ExpectedRelease = '1.0-fixture') {
    $fixture=New-InertOuterCase $Case $Mutate
    try {
        Refuses { Use-InertOuterInspection $fixture.Owner Main $ExpectedRelease ([Action[Cerebral.NativeBootstrap.V1.NativeBootstrapInputs+StructuralInspection]]{param($observation) throw 'Invalid outer reached callback.'}) } ([IO.InvalidDataException])
    } finally { $fixture.Owner.Dispose() }
}
function Invoke-DeltaMethod($Target, [string]$Name, [object[]]$Arguments) {
    # Only the exact nonpublic inert-fixture seam; no producer/signer is invoked.
    $method=$Target.GetType().GetMethod($Name,([Reflection.BindingFlags]::Instance -bor
        [Reflection.BindingFlags]::Public -bor [Reflection.BindingFlags]::NonPublic -bor [Reflection.BindingFlags]::DeclaredOnly))
    if ($null -eq $method) { throw 'The exact delta precondition seam changed.' }
    if ($method.ReturnType -eq [void]) {
        $null = $method.Invoke($Target, $Arguments)
        return
    }
    return $method.Invoke($Target,$Arguments)
}
function New-InertCertificateDelta($Built) {
    $offset=($Built.Bytes.Length+7) -band -8
    $bytes=[byte[]]::new($offset+16); $Built.Bytes.CopyTo($bytes,0)
    Set-Image32 $bytes 216 0x12345678 # precisely the optional-header checksum
    Set-Image32 $bytes ($Built.DirectoryOffset+32) $offset
    Set-Image32 $bytes ($Built.DirectoryOffset+36) 16
    Set-Image32 $bytes $offset 11
    Set-Image16 $bytes ($offset+4) 0x0200; Set-Image16 $bytes ($offset+6) 0x0002
    $bytes[$offset+8]=1; $bytes[$offset+9]=2; $bytes[$offset+10]=3
    # An opaque synthetic certificate BODY, deliberately not a valid signature.
    return [pscustomobject]@{Bytes=$bytes;CertificateOffset=$offset;DirectoryOffset=$Built.DirectoryOffset;Source=$Built}
}
function Refuses-NativeSharing([scriptblock]$Action) {
    $caught=$null
    try { & $Action | Out-Null } catch { $caught=$_.Exception }
    while ($null -ne $caught -and $null -ne $caught.InnerException) { $caught=$caught.InnerException }
    Check ($caught -is [ComponentModel.Win32Exception] -and $caught.NativeErrorCode -in @(32,33)) 'Expected the exact native sharing refusal.'
}
function Check-DeltaCase([string]$Case, [scriptblock]$Mutate, [switch]$Positive, [switch]$WriterOpen, [switch]$Aligned,
    [ValidateSet('Main','Worker')][string]$Profile='Main') {
    $fixture=New-InertOuterCase ('delta-'+$Case) {param($p)} -Overlay:(-not $Aligned) -Profile $Profile
    $candidate=Invoke-DeltaMethod $fixture.Owner CreateUnsignedDeltaCandidate ([object[]]@($null,$Profile,'1.0-fixture'))
    $deltaCandidates.Add($candidate)
    $path=Join-Path $fixture.Base 'outer-candidate.exe'; $createdFiles.Add($path)
    Check ($candidate.GetType().GetProperty('CandidatePath').GetValue($candidate) -ceq $path) 'Candidate name was not the fixed sibling.'
    Check (-not $candidate.GetType().IsVisible) 'Candidate precondition became a public producer type.'
    $createdIdentity=$candidate.GetType().GetField('nativeIdentity',
        ([Reflection.BindingFlags]::Instance -bor [Reflection.BindingFlags]::NonPublic)).GetValue($candidate)
    $sourcePath=Join-Path $fixture.Base $(if($Profile -ceq 'Main'){'Cerebral-Setup.exe'}else{'Cerebral-Worker-Setup.exe'})
    $originalHash=(Get-FileHash -LiteralPath $sourcePath -Algorithm SHA256).Hash.ToLowerInvariant()
    Check ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant() -ceq $originalHash) 'Initial candidate was not the complete held source copy.'
    SharingDenied { [IO.File]::Move($path,$path+'.moved') }
    Refuses { $fixture.Owner.Dispose() } ([InvalidOperationException])
    Refuses { Invoke-DeltaMethod $fixture.Owner AttachCompilerOwner ([object[]]@([object]::new())) } ([InvalidOperationException])
    $delta=New-InertCertificateDelta $fixture.Built; & $Mutate $delta
    [byte[]]$deltaBytes = $delta.Bytes
    $writer=[IO.File]::Open($path,[IO.FileMode]::Open,[IO.FileAccess]::Write,[IO.FileShare]::ReadWrite)
    try {
        $writer.SetLength($deltaBytes.Length); $writer.Write($deltaBytes,0,$deltaBytes.Length); $writer.Flush($true)
        if ($WriterOpen) {
            Refuses-NativeSharing { Invoke-DeltaMethod $candidate WithDeltaObservation ([object[]]@([Action[object]]{param($o) throw 'An open writer reached delta observation.'})) }
            Refuses-NativeSharing { $candidate.Dispose() }
        }
    } finally { $writer.Dispose() }
    if ($WriterOpen) {
        Refuses { Invoke-DeltaMethod $candidate WithDeltaObservation ([object[]]@([Action[object]]{param($o)})) } ([InvalidOperationException])
    } elseif ($Positive) {
        $script:expiredDelta=$null
        Invoke-DeltaMethod $candidate WithDeltaObservation ([object[]]@([Action[object]]{
            param($observation)
            $null=Invoke-DeltaMethod $observation RequireCurrent ([object[]]@())
            $script:expiredDelta=$observation
            Check ($observation.NativeFileIdentity -ceq $createdIdentity -and
                $observation.OriginalSha256 -ceq $originalHash -and $observation.OriginalLength -eq $fixture.Built.Bytes.Length -and
                $observation.CandidateLength -eq $delta.Bytes.Length -and $observation.CandidateSha256 -ceq
                [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($delta.Bytes)).ToLowerInvariant()) 'Delta observation lost whole-file identity.'
            Check ($observation.GetType().GetConstructors().Length -eq 0 -and
                @($observation.GetType().GetProperties().Name | Where-Object { $_ -in @('Signed','Trusted','ProductionQualified') }).Count -eq 0) 'Mechanical delta observation exposed a trust claim.'
            Refuses { $candidate.Dispose() } ([InvalidOperationException])
            Refuses { $fixture.Owner.Dispose() } ([InvalidOperationException])
            SharingDenied { $s=[IO.File]::Open($path,[IO.FileMode]::Open,[IO.FileAccess]::Write,[IO.FileShare]::ReadWrite); $s.Dispose() }
        }))
        Refuses { Invoke-DeltaMethod $script:expiredDelta RequireCurrent ([object[]]@()) } ([InvalidOperationException])
        Refuses { Invoke-DeltaMethod $candidate WithDeltaObservation ([object[]]@([Action[object]]{param($o)})) } ([InvalidOperationException])
    } else {
        Refuses { Invoke-DeltaMethod $candidate WithDeltaObservation ([object[]]@([Action[object]]{param($o) throw 'A changed image reached delta observation.'})) } ([IO.InvalidDataException])
        # Parser failure keeps the final read-only candidate and original held.
        SharingDenied { $s=[IO.File]::Open($path,[IO.FileMode]::Open,[IO.FileAccess]::Write,[IO.FileShare]::ReadWrite); $s.Dispose() }
        Refuses { Invoke-DeltaMethod $candidate WithDeltaObservation ([object[]]@([Action[object]]{param($o)})) } ([InvalidOperationException])
    }
    Check ((Get-FileHash -LiteralPath $sourcePath -Algorithm SHA256).Hash.ToLowerInvariant() -ceq $originalHash) 'Delta test changed the original outer.'
    $candidate.Dispose() # explicit abandonment, never a trust/signer result
    if($Positive){Refuses { Invoke-DeltaMethod $script:expiredDelta RequireCurrent ([object[]]@()) } ([ObjectDisposedException])}
    Refuses { Invoke-DeltaMethod $fixture.Owner CreateUnsignedDeltaCandidate ([object[]]@($null,$Profile,'1.0-fixture')) } ([InvalidOperationException])
    $fixture.Owner.Dispose()
}
function Check-DeltaPreparationRefusal([string]$Case, [scriptblock]$Mutate, [switch]$Collision) {
    $fixture=New-InertOuterCase ('delta-'+$Case) $Mutate -Overlay
    $path=Join-Path $fixture.Base 'outer-candidate.exe'
    if($Collision){New-InertFile $path ([byte[]]@(81,82));$expected=[IO.IOException]}else{$expected=[IO.InvalidDataException]}
    Refuses { Invoke-DeltaMethod $fixture.Owner CreateUnsignedDeltaCandidate ([object[]]@($null,'Main','1.0-fixture')) } $expected
    $candidate=Invoke-DeltaMethod $fixture.Owner FindUnsignedDeltaCandidate ([object[]]@($null,'Main'))
    Check ($null -ne $candidate) 'Failed preparation lost its retained candidate record.'
    $deltaCandidates.Add($candidate)
    if($Collision){Check ([IO.File]::ReadAllBytes($path)[0] -eq 81 -and (Get-Item -LiteralPath $path).Length -eq 2) 'Collision original changed.'}
    else{Check (-not [IO.File]::Exists($path)) 'Invalid unsigned precondition created a candidate.'}
    Refuses { $fixture.Owner.Dispose() } ([InvalidOperationException])
    Refuses { Invoke-DeltaMethod $fixture.Owner CreateUnsignedDeltaCandidate ([object[]]@($null,'Main','1.0-fixture')) } ([InvalidOperationException])
    $candidate.Dispose();$fixture.Owner.Dispose()
}
function Check-AttachedCandidateCustody([ValidateSet('Main','Worker')][string]$Profile) {
    # Input-seal mechanics only. These tokens are NOT CompilerOwner instances
    # and do not pretend that any process or actual owner stage succeeded.
    $fixture=New-InertOuterCase ('attached-'+$Profile) {param($p)} -Profile $Profile
    $token=[object]::new(); $foreign=[object]::new(); $attached=$false; $candidate=$null; $primary=$null
    try {
        Refuses { Invoke-DeltaMethod $fixture.Owner CreateCompilerOwnedCandidate ([object[]]@($token,$Profile,'1.0-fixture')) } ([InvalidOperationException])
        $null=Invoke-DeltaMethod $fixture.Owner AttachCompilerOwner ([object[]]@($token)); $attached=$true
        Refuses { Invoke-DeltaMethod $fixture.Owner CreateUnsignedDeltaCandidate ([object[]]@($null,$Profile,'1.0-fixture')) } ([InvalidOperationException])
        Refuses { Invoke-DeltaMethod $fixture.Owner FindUnsignedDeltaCandidate ([object[]]@($null,$Profile)) } ([InvalidOperationException])
        Refuses { Invoke-DeltaMethod $fixture.Owner CreateCompilerOwnedCandidate ([object[]]@($foreign,$Profile,'1.0-fixture')) } ([InvalidOperationException])
        Check ($null -eq (Invoke-DeltaMethod $fixture.Owner FindCompilerOwnedCandidate ([object[]]@($token,$Profile)))) 'Unattempted mechanical candidate was not absent.'
        $candidate=Invoke-DeltaMethod $fixture.Owner CreateCompilerOwnedCandidate ([object[]]@($token,$Profile,'1.0-fixture'))
        $deltaCandidates.Add($candidate); $createdFiles.Add($candidate.CandidatePath)
        Check ([object]::ReferenceEquals($candidate,(Invoke-DeltaMethod $fixture.Owner FindCompilerOwnedCandidate ([object[]]@($token,$Profile))))) 'Attached candidate lookup changed its original object.'
        Refuses { Invoke-DeltaMethod $fixture.Owner FindCompilerOwnedCandidate ([object[]]@($foreign,$Profile)) } ([InvalidOperationException])
        Refuses { Invoke-DeltaMethod $fixture.Owner RequireNoActiveCandidate ([object[]]@($token)) } ([InvalidOperationException])
        Refuses { Invoke-DeltaMethod $fixture.Owner ReleaseCompilerOwner ([object[]]@($token)) } ([InvalidOperationException])
        Refuses { $fixture.Owner.Dispose() } ([InvalidOperationException])
        Refuses { Invoke-DeltaMethod $candidate RequireRelease ([object[]]@('wrong-release')) } ([InvalidOperationException])
        $delta=New-InertCertificateDelta $fixture.Built
        [byte[]]$payload=$delta.Bytes
        $writer=[IO.File]::Open($candidate.CandidatePath,[IO.FileMode]::Open,[IO.FileAccess]::Write,[IO.FileShare]::ReadWrite)
        try { $writer.SetLength($payload.Length); $writer.Write($payload,0,$payload.Length); $writer.Flush($true) }
        finally { $writer.Dispose() }
        $script:expiredAttached=$null
        Invoke-DeltaMethod $candidate WithDeltaObservation ([object[]]@([Action[object]]{
            param($observation)
            $script:expiredAttached=$observation
            $null=Invoke-DeltaMethod $observation WithReadOnlyFile ([object[]]@([Action[Microsoft.Win32.SafeHandles.SafeFileHandle]]{
                param($handle)
                Check (-not $handle.IsInvalid -and -not $handle.IsClosed) 'Final mechanical borrow lost its retained handle.'
                $script:closedAttachedBorrow=$handle
                $handle.Dispose()
                $observation.RequireCurrent()
                SharingDenied { $s=[IO.File]::Open($candidate.CandidatePath,[IO.FileMode]::Open,[IO.FileAccess]::Write,[IO.FileShare]::ReadWrite);$s.Dispose() }
                SharingDenied { [IO.File]::Move($candidate.CandidatePath,$candidate.CandidatePath+'.moved') }
                Refuses { Invoke-DeltaMethod $fixture.Owner ReleaseCompilerOwner ([object[]]@($token)) } ([InvalidOperationException])
                Refuses { $candidate.Dispose() } ([InvalidOperationException])
            }))
            Check $script:closedAttachedBorrow.IsClosed 'Callback-disposed separate handle stayed open.'
            $null=Invoke-DeltaMethod $observation WithReadOnlyFile ([object[]]@([Action[Microsoft.Win32.SafeHandles.SafeFileHandle]]{
                param($handle)
                Check (-not $handle.IsClosed -and -not $handle.IsInvalid) 'Same live observation could not acquire a fresh separate reader.'
                $script:expiredAttachedBorrow=$handle
            }))
            Check $script:expiredAttachedBorrow.IsClosed 'Separate reader escaped its callback without closure.'
            Refuses { Invoke-DeltaMethod $observation WithReadOnlyFile ([object[]]@([Action[Microsoft.Win32.SafeHandles.SafeFileHandle]]{
                param($handle)
                $handle.Dispose()
                throw [IO.InvalidDataException]::new('inert callback disposed its separate borrower')
            })) } ([IO.InvalidDataException])
            $observation.RequireCurrent()
            SharingDenied { $s=[IO.File]::Open($candidate.CandidatePath,[IO.FileMode]::Open,[IO.FileAccess]::Write,[IO.FileShare]::ReadWrite);$s.Dispose() }
            SharingDenied { [IO.File]::Move($candidate.CandidatePath,$candidate.CandidatePath+'.moved') }
            Check (@($observation.GetType().GetProperties().Name | Where-Object { $_ -in @('Signed','Trusted','ProductionQualified') }).Count -eq 0) 'Attached mechanical custody exposed a trust claim.'
        }))
        Refuses { Invoke-DeltaMethod $script:expiredAttached WithReadOnlyFile ([object[]]@([Action[Microsoft.Win32.SafeHandles.SafeFileHandle]]{param($h) throw 'Expired final handle borrow ran.'})) } ([InvalidOperationException])
        $candidate.Dispose()
        $null=Invoke-DeltaMethod $fixture.Owner RequireNoActiveCandidate ([object[]]@($token))
        Refuses { Invoke-DeltaMethod $fixture.Owner CreateCompilerOwnedCandidate ([object[]]@($token,$Profile,'1.0-fixture')) } ([InvalidOperationException])
    }
    catch { $primary=$_.Exception; throw }
    finally {
        $errors=[Collections.Generic.List[Exception]]::new()
        if($null -ne $candidate){try{$candidate.Dispose()}catch{$errors.Add($_.Exception)}}
        if($attached){try{$null=Invoke-DeltaMethod $fixture.Owner ReleaseCompilerOwner ([object[]]@($token))}catch{$errors.Add($_.Exception)}}
        if($errors.Count -ne 0){if($null -ne $primary){$errors.Insert(0,$primary)};throw [AggregateException]::new('Preserve attached mechanical fixture and original failure.',$errors)}
    }
    Refuses { Invoke-DeltaMethod $fixture.Owner FindUnsignedDeltaCandidate ([object[]]@($null,$Profile)) } ([InvalidOperationException])
    $replacement=[object]::new()
    $null=Invoke-DeltaMethod $fixture.Owner AttachCompilerOwner ([object[]]@($replacement))
    try {
        Refuses { Invoke-DeltaMethod $fixture.Owner FindCompilerOwnedCandidate ([object[]]@($replacement,$Profile)) } ([InvalidOperationException])
        Refuses { Invoke-DeltaMethod $fixture.Owner CreateCompilerOwnedCandidate ([object[]]@($replacement,$Profile,'1.0-fixture')) } ([InvalidOperationException])
    } finally { $null=Invoke-DeltaMethod $fixture.Owner ReleaseCompilerOwner ([object[]]@($replacement)) }
    $fixture.Owner.Dispose()
}
function New-PassiveOuterCase([string]$Case, [ValidateSet('Main','Worker')][string]$Profile) {
    # Only four new inert files. No input owner, generated headers, capture flags
    # or compiler lineage is fabricated to admit these current-byte fixtures.
    $workspace = Join-Path $testRoot ('passive-'+$Case); New-Directory $workspace
    $base = Join-Path $workspace $Profile.ToLowerInvariant(); New-Directory $base
    $resourceRoot = Join-Path $base 'outer'; New-Directory $resourceRoot
    $managedRoot = Join-Path $workspace 'verifier'; New-Directory $managedRoot
    [byte[]]$managedBytes = if ($Profile -ceq 'Main') { @(31,33,35,37) } else { @(32,34,36) }
    [byte[]]$innerBytes = @(41,42,43)
    $managedSha = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($managedBytes)).ToLowerInvariant()
    $innerSha = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($innerBytes)).ToLowerInvariant()
    $identityText = [ordered]@{
        contract='pegasus.windows-installer.bootstrap'; version=1; productRole='cerebral'; releaseVersion='1.0-fixture'
        resources=@(
            [ordered]@{id=101;name='managed-verifier.exe';bytes=$managedBytes.Length;sha256=$managedSha},
            [ordered]@{id=102;name='inner-installer.exe';bytes=$innerBytes.Length;sha256=$innerSha}
        )
    } | ConvertTo-Json -Depth 4 -Compress
    [byte[]]$identityBytes = [Text.Encoding]::UTF8.GetBytes($identityText)
    $managed = Join-Path $managedRoot 'managed-verifier.exe'; New-InertFile $managed $managedBytes
    $inner = Join-Path $base 'inner-installer.exe'; New-InertFile $inner $innerBytes
    $identity = Join-Path $resourceRoot 'bootstrap-identity.json'; New-InertFile $identity $identityBytes
    $built = New-InertOuter $Profile $managedBytes $innerBytes $identityBytes
    $outer = Join-Path $base $(if ($Profile -ceq 'Main') { 'Cerebral-Setup.exe' } else { 'Cerebral-Worker-Setup.exe' })
    New-InertFile $outer $built.Bytes
    return [pscustomobject]@{Workspace=$workspace;Profile=$Profile;Managed=$managed;ManagedLength=[long]$managedBytes.Length
        ManagedSha=$managedSha;Outer=$outer;Inner=$inner;Identity=$identity;Base=$base;Built=$built}
}
function Use-PassiveCurrentOuter($Case, [scriptblock]$Inspect, [string]$Release='1.0-fixture',
    [long]$ExpectedLength=-1, [string]$ExpectedSha='') {
    $length=if($ExpectedLength -eq -1){$Case.ManagedLength}else{$ExpectedLength}
    $sha=if($ExpectedSha -ceq ''){$Case.ManagedSha}else{$ExpectedSha}
    [Cerebral.NativeBootstrap.V1.NativeBootstrapInputs]::WithPassiveCurrentOuterInspection(
        [string]$Case.Profile,[string]$Case.Workspace,[string]$Case.Managed,
        [string]$Release,[long]$length,[string]$sha,
        [Action[Cerebral.NativeBootstrap.V1.NativeBootstrapInputs+PassiveCurrentOuterObservation]]$Inspect)
}
function Check-PassiveCurrentOuter([ValidateSet('Main','Worker')][string]$Profile) {
    $case=New-PassiveOuterCase ($Profile.ToLowerInvariant()) $Profile
    Check (@([IO.Directory]::EnumerateFiles($case.Workspace,'*',[IO.SearchOption]::AllDirectories)).Count -eq 4) 'Passive fixture needs only four inert files.'
    $script:expiredPassive=$null; $script:escapedPassiveHandle=$null
    Use-PassiveCurrentOuter $case {
        param($observation)
        $observation.RequireCurrent(); $script:expiredPassive=$observation
        Check ($observation.GetType() -eq [Cerebral.NativeBootstrap.V1.NativeBootstrapInputs+PassiveCurrentOuterObservation] -and
            $observation.GetType().IsVisible -and
            $observation -isnot [Cerebral.NativeBootstrap.V1.NativeBootstrapInputs+StructuralInspection] -and
            $observation -isnot [Cerebral.NativeBootstrap.V1.NativeBootstrapInputs] -and
            $observation -isnot [IDisposable]) 'The public passive observation acquired compiler or disposal authority.'
        Refuses { New-CerebralNativeBootstrapGuardHeader -Inputs $observation -Profile $Profile } `
            ([System.Management.Automation.PSInvalidCastException])
        Check (@([IO.Directory]::EnumerateFiles($case.Workspace,'*',[IO.SearchOption]::AllDirectories)).Count -eq 4) `
            'Passing passive data to the guard API created an output before the typed input cast.'
        Check ($observation.Profile -ceq $Profile -and $observation.ReleaseVersion -ceq '1.0-fixture' -and
            $observation.Machine -ceq $(if($Profile -ceq 'Main'){'AMD64'}else{'I386'}) -and
            $observation.ManagedVerifierLength -eq $case.ManagedLength -and $observation.ManagedVerifierSha256 -ceq $case.ManagedSha -and
            $observation.Sha256 -ceq (Get-FileHash -LiteralPath $case.Outer -Algorithm SHA256).Hash.ToLowerInvariant()) 'Passive observation lost its exact current inert bytes.'
        foreach($kind in @('outer','managed','inner','identity')) {
            $expectedPath=switch($kind){'outer'{$case.Outer};'managed'{$case.Managed};'inner'{$case.Inner};'identity'{$case.Identity}}
            $observation.WithReadOnlyFile($kind,[Action[Microsoft.Win32.SafeHandles.SafeFileHandle]]{
                param($handle)
                $script:escapedPassiveHandle=$handle
                $reader=[IO.FileStream]::new($handle,[IO.FileAccess]::Read)
                try {
                    $sha=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($reader)).ToLowerInvariant()
                    Check ($sha -ceq (Get-FileHash -LiteralPath $expectedPath -Algorithm SHA256).Hash.ToLowerInvariant()) 'Read borrow was not the same retained input.'
                } finally { $reader.Dispose() }
                Check $handle.IsClosed 'Callback did not close its separately borrowed handle.'
                $observation.RequireCurrent()
                SharingDenied { $writer=[IO.File]::Open($expectedPath,[IO.FileMode]::Open,[IO.FileAccess]::Write,[IO.FileShare]::ReadWrite);$writer.Dispose() }
                SharingDenied { [IO.File]::Move($expectedPath,$expectedPath+'.moved') }
                Refuses { $observation.WithReadOnlyFile('outer',[Action[Microsoft.Win32.SafeHandles.SafeFileHandle]]{param($h)}) } ([InvalidOperationException])
            })
            Check $script:escapedPassiveHandle.IsClosed 'Escaped borrowed handle remained live.'
        }
        # A new borrow in the same scope remains usable after disposal of others.
        $observation.WithReadOnlyFile('outer',[Action[Microsoft.Win32.SafeHandles.SafeFileHandle]]{param($h) Check (-not $h.IsClosed) 'Fresh passive borrow was closed.'})
        Refuses { $observation.WithReadOnlyFile('../outer',[Action[Microsoft.Win32.SafeHandles.SafeFileHandle]]{param($h) throw 'Invalid kind reached callback.'}) } ([IO.InvalidDataException])
        SharingDenied { [IO.Directory]::Move($case.Base,$case.Base+'.moved') }
        Refuses { $observation.WithReadOnlyFile('outer',[Action[Microsoft.Win32.SafeHandles.SafeFileHandle]]{param($h) $h.Dispose();throw [InvalidOperationException]::new('passive_borrow_callback')}) } ([InvalidOperationException])
        $observation.RequireCurrent()
    }
    Refuses { $script:expiredPassive.RequireCurrent() } ([InvalidOperationException])
    # With a writer held, an expired borrow must still fail at expiry, not try
    # another path open. Successful writes/moves below also rule out ACL denial.
    $writer=[IO.File]::Open($case.Outer,[IO.FileMode]::Open,[IO.FileAccess]::Write,[IO.FileShare]::ReadWrite)
    try { Refuses { $script:expiredPassive.WithReadOnlyFile('outer',[Action[Microsoft.Win32.SafeHandles.SafeFileHandle]]{param($h) throw 'Expired borrow ran.'}) } ([InvalidOperationException]) }
    finally { $writer.Dispose() }
    [IO.File]::Move($case.Outer,$case.Outer+'.moved');[IO.File]::Move($case.Outer+'.moved',$case.Outer)
    Refuses { Use-PassiveCurrentOuter $case {param($o) throw 'Wrong release reached callback.'} -Release 'wrong-release' } ([IO.InvalidDataException])
    Refuses { Use-PassiveCurrentOuter $case {param($o) throw 'Wrong managed bytes reached callback.'} -ExpectedSha ('0'*64) } ([IO.InvalidDataException])
    Refuses { Use-PassiveCurrentOuter $case {param($o) throw 'Wrong length reached callback.'} -ExpectedLength ($case.ManagedLength+1) } ([IO.InvalidDataException])
    Refuses { Use-PassiveCurrentOuter $case {param($o) throw [InvalidOperationException]::new('passive_scope_callback')} } ([InvalidOperationException])
    Use-PassiveCurrentOuter $case {param($o) $o.RequireCurrent()}
    $writer=[IO.File]::Open($case.Outer,[IO.FileMode]::Open,[IO.FileAccess]::Write,[IO.FileShare]::ReadWrite)
    try { Refuses-NativeSharing { Use-PassiveCurrentOuter $case {param($o) throw 'Writer-open input reached callback.'} } }
    finally { $writer.Dispose() }
    return $case
}
try {
    # Profile declaration refusals happen before even fixture-directory effects.
    foreach ($invalidProfile in @('main','mAiN','Other')) {
        RefusesProfile { Get-CerebralNativeBootstrapProfile -Profile $invalidProfile }
    }
    Check (-not [IO.Directory]::Exists($testRoot)) 'Profile lookup created a fixture path.'
    $script:realIdentityParser = Open-RealManagedIdentityParser
    New-Directory $testRoot
    foreach ($relative in @('main','main\guard','main\outer','worker','worker\guard','worker\outer','verifier64','verifier32')) {
        New-Directory (Join-Path $testRoot $relative)
    }
    $mainVerifier = Join-Path $testRoot 'verifier64\managed-verifier.exe'
    $workerVerifier = Join-Path $testRoot 'verifier32\managed-verifier.exe'
    $mainBytes = [byte[]]@(1,3,5,7,9); $workerBytes = [byte[]]@(2,4,6,8)
    New-InertFile $mainVerifier $mainBytes; New-InertFile $workerVerifier $workerBytes
    $mainProfile = Get-CerebralNativeBootstrapProfile Main
    $workerProfile = Get-CerebralNativeBootstrapProfile Worker
    Check ($mainProfile.ManagedRuntimeIdentifier -ceq 'win-x64' -and $mainProfile.OuterPlatform -ceq 'x64') 'Main architecture profile changed.'
    Check ($workerProfile.ManagedRuntimeIdentifier -ceq 'win-x86' -and $workerProfile.OuterPlatform -ceq 'Win32') 'Worker architecture profile changed.'
    Check ($mainProfile.WireRole -eq 2 -and $workerProfile.WireRole -eq 2 -and $mainProfile.GuardPlatform -ceq 'Win32' -and $workerProfile.GuardCharset -ceq 'Unicode') 'Role/guard profile changed.'
    Check (-not $mainProfile.ProductionQualified -and -not $workerProfile.ProductionQualified) 'Profile data was mislabeled as production qualification.'
    Refuses { [Cerebral.NativeBootstrap.V1.NativeBootstrapInputs]::OpenPair($testRoot,$mainVerifier,$mainVerifier) } ([IO.InvalidDataException])
    $owner = Open-CerebralNativeBootstrapInputs $testRoot $mainVerifier $workerVerifier
    $owners.Add($owner)
    foreach ($invalidProfile in @('main','mAiN','Other')) {
        RefusesProfile { New-CerebralNativeBootstrapGuardHeader -Inputs $owner -Profile $invalidProfile }
        RefusesProfile { New-CerebralNativeBootstrapResources -Inputs $owner -Profile $invalidProfile -ReleaseVersion '1.0-fixture' }
    }
    foreach ($relative in @('main\guard','main\outer','worker\guard','worker\outer')) {
        Check ([IO.Directory]::GetFileSystemEntries((Join-Path $testRoot $relative)).Length -eq 0) 'Rejected profile spelling created a generated input.'
    }
    $mainHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($mainBytes)).ToLowerInvariant()
    $workerHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($workerBytes)).ToLowerInvariant()
    Check ($owner.GetManagedSha256('Main') -ceq $mainHash -and $owner.GetManagedSha256('Worker') -ceq $workerHash) 'Retained input digest did not match the actual inert bytes.'
    Refuses { $owner.WithProfileInputs('Other', [Action[Cerebral.NativeBootstrap.V1.NativeBootstrapInputs+ProfileInputs]]{param($p)}) } ([IO.InvalidDataException])
    $owner.WithProfileInputs('Main', [Action[Cerebral.NativeBootstrap.V1.NativeBootstrapInputs+ProfileInputs]]{
        param($p)
        Refuses { $owner.Dispose() } ([InvalidOperationException])
        Refuses { $owner.WithProfileInputs('Main', [Action[Cerebral.NativeBootstrap.V1.NativeBootstrapInputs+ProfileInputs]]{param($q)}) } ([InvalidOperationException])
    })
    Refuses { $owner.WithProfileInputs('Main', [Action[Cerebral.NativeBootstrap.V1.NativeBootstrapInputs+ProfileInputs]]{param($p) throw [IO.InvalidDataException]::new('fixture callback')}) } ([IO.InvalidDataException])
    $script:visited = $false
    $owner.WithProfileInputs('Worker', [Action[Cerebral.NativeBootstrap.V1.NativeBootstrapInputs+ProfileInputs]]{param($p) $script:visited = $true})
    Check $script:visited 'Callback failure did not reset the borrow fence.'
    SharingDenied { $stream = [IO.File]::Open($mainVerifier,[IO.FileMode]::Open,[IO.FileAccess]::Write,[IO.FileShare]::ReadWrite); $stream.Dispose() }
    SharingDenied { [IO.File]::Move($mainVerifier,$mainVerifier+'.moved') }
    SharingDenied { [IO.Directory]::Move((Join-Path $testRoot 'verifier64'),(Join-Path $testRoot 'verifier64-moved')) }
    # Mechanical sealing only: this token is not a compiler context or proof
    # that any process succeeded. Resolve only the actual two internal methods.
    $sealType = $owner.GetType()
    $sealFlags = [Reflection.BindingFlags]::Instance -bor [Reflection.BindingFlags]::NonPublic -bor [Reflection.BindingFlags]::DeclaredOnly
    $attachSeal = $sealType.GetMethod('AttachCompilerOwner', $sealFlags, $null, [type[]]@([object]), $null)
    $releaseSeal = $sealType.GetMethod('ReleaseCompilerOwner', $sealFlags, $null, [type[]]@([object]), $null)
    Check ($null -ne $attachSeal -and $null -ne $releaseSeal -and
        [object]::ReferenceEquals($attachSeal.DeclaringType,$sealType) -and
        [object]::ReferenceEquals($releaseSeal.DeclaringType,$sealType) -and
        $attachSeal.ReturnType -eq [string] -and $releaseSeal.ReturnType -eq [void] -and
        -not $attachSeal.IsGenericMethod -and -not $releaseSeal.IsGenericMethod) 'The exact mechanical seal method signatures differ.'
    $sealToken = [object]::new()
    foreach ($profile in @('Main','Worker')) {
        New-CerebralNativeBootstrapGuardHeader $owner $profile
        $base = Join-Path $testRoot $profile.ToLowerInvariant()
        $header = Join-Path $base 'guard\PegasusGuardIdentity.generated.h'; $createdFiles.Add($header)
        $text = [IO.File]::ReadAllText($header)
        $actualHash = -join @([regex]::Matches($text,'0x([0-9a-f]{2})') | ForEach-Object { $_.Groups[1].Value })
        $expected = if ($profile -ceq 'Main') { $mainHash } else { $workerHash }
        Check ($actualHash -ceq $expected -and $text.Contains('Role = 2;')) 'Generated guard header was not paired to its exact verifier.'
        SharingDenied { $stream = [IO.File]::Open($header,[IO.FileMode]::Open,[IO.FileAccess]::Write,[IO.FileShare]::ReadWrite); $stream.Dispose() }
        $guard = Join-Path $base 'guard\PegasusBootstrap.dll'
        $inner = Join-Path $base 'inner-installer.exe'
        New-InertFile $guard ([byte[]]@(11,12)); $owner.RetainGuardOutput($profile)
        New-InertFile $inner ([byte[]]@(21,22,23))
        $sealEntered = $false; $sealPrimary = $null
        try {
            # Mark before invocation so a reporting failure still attempts
            # release of this same token before the outer all-owner cleanup.
            $sealEntered = $true
            $null = $attachSeal.Invoke($owner, [object[]]@($sealToken))
            Refuses { $owner.RetainInnerOutput($profile) } ([InvalidOperationException])
        }
        catch { $sealPrimary = $_.Exception; throw }
        finally {
            if ($sealEntered) {
                try { $null = $releaseSeal.Invoke($owner, [object[]]@($sealToken)) }
                catch {
                    if ($null -ne $sealPrimary) {
                        throw [AggregateException]::new('Mechanical seal release failed; preserve the original fixture failure.', [Exception[]]@($sealPrimary,$_.Exception))
                    }
                    throw
                }
            }
        }
        # Original positive capture also proves the refusal consumed neither
        # the one-shot capture attempt nor adoption of the actual inert file.
        $owner.RetainInnerOutput($profile)
        New-CerebralNativeBootstrapResources $owner $profile '1.0-fixture'
        foreach ($name in @('bootstrap-identity.json','BootstrapIdentity.generated.h','BootstrapResources.generated.rc')) { $createdFiles.Add((Join-Path $base ('outer\'+$name))) }
        $json = [IO.File]::ReadAllText((Join-Path $base 'outer\bootstrap-identity.json')) | ConvertFrom-Json
        Check ($json.contract -ceq 'pegasus.windows-installer.bootstrap' -and $json.productRole -ceq 'cerebral' -and $json.resources.Count -eq 2 -and $json.resources[0].sha256 -ceq $expected) 'Resource identity did not bind the same held verifier.'
        Check ($json.resources[1].sha256 -ceq [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([byte[]]@(21,22,23))).ToLowerInvariant()) 'Resource identity did not bind the held inner bytes.'
        $built = New-InertOuter $profile $(if ($profile -ceq 'Main') { $mainBytes } else { $workerBytes }) `
            ([byte[]]@(21,22,23)) ([IO.File]::ReadAllBytes((Join-Path $base 'outer\bootstrap-identity.json'))) `
            $(if ($profile -ceq 'Main') { 0 } else { 1033 })
        $outerPath = Join-Path $base $(if ($profile -ceq 'Main') { 'Cerebral-Setup.exe' } else { 'Cerebral-Worker-Setup.exe' })
        New-InertFile $outerPath $built.Bytes; $owner.RetainOuterOutput($profile)
        $script:expiredInspection = $null
        Use-InertOuterInspection $owner $profile '1.0-fixture' ([Action[Cerebral.NativeBootstrap.V1.NativeBootstrapInputs+StructuralInspection]]{
            param($observation)
            $observation.RequireCurrent(); $script:expiredInspection = $observation
            Check ($observation.Profile -ceq $profile -and $observation.ReleaseVersion -ceq '1.0-fixture' -and
                $observation.ManagedVerifierSha256 -ceq $expected -and $observation.Length -eq $built.Bytes.Length -and
                $observation.Sha256 -ceq [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($built.Bytes)).ToLowerInvariant()) 'Structural observation lost its exact held inert profile/outer bytes.'
            Refuses { $owner.Dispose() } ([InvalidOperationException])
            Refuses { $owner.WithProfileInputs($profile,[Action[Cerebral.NativeBootstrap.V1.NativeBootstrapInputs+ProfileInputs]]{param($p)}) } ([InvalidOperationException])
        })
        Refuses { $script:expiredInspection.RequireCurrent() } ([InvalidOperationException])
        Check ($script:expiredInspection.GetType().GetConstructors().Length -eq 0) 'Observation exposed a public construction/qualification shortcut.'
        Refuses { Use-InertOuterInspection $owner $profile 'wrong-release' ([Action[Cerebral.NativeBootstrap.V1.NativeBootstrapInputs+StructuralInspection]]{param($o)}) } ([IO.InvalidDataException])
        SharingDenied { $stream=[IO.File]::Open($outerPath,[IO.FileMode]::Open,[IO.FileAccess]::Write,[IO.FileShare]::ReadWrite); $stream.Dispose() }
        Refuses { New-CerebralNativeBootstrapGuardHeader $owner $profile } ([InvalidOperationException])
        Refuses { $owner.CreateResources($profile, '{}', 'header', 'rc') } ([InvalidOperationException])
    }
    # The managed parser is a separate production boundary. These two valid
    # generated identities must pass before any semantic refusal can count.
    foreach ($profile in @('Main','Worker')) {
        $validBytes = [IO.File]::ReadAllBytes((Join-Path $testRoot ($profile.ToLowerInvariant()+'\outer\bootstrap-identity.json')))
        $parsed = Invoke-RealManagedIdentityParse $validBytes
        Check ($null -ne $parsed -and $parsed.GetType() -eq $script:realIdentityParser.Type -and
            $parsed.ReleaseVersion -ceq '1.0-fixture' -and $parsed.Managed.Id -eq 101 -and
            $parsed.Inner.Id -eq 102) 'The real managed parser rejected a valid generated resource identity.'
    }
    $validUtf8 = [Text.UTF8Encoding]::new($false,$true)
    $validText = $validUtf8.GetString([IO.File]::ReadAllBytes(
        (Join-Path $testRoot 'main\outer\bootstrap-identity.json')))
    foreach ($mutation in @(
        [pscustomobject]@{ From='"contract":"pegasus.windows-installer.bootstrap"'; To='"contract":"other"' },
        [pscustomobject]@{ From='"productRole":"cerebral"'; To='"productRole":"other"' },
        [pscustomobject]@{ From='"releaseVersion":"1.0-fixture"'; To='"releaseVersion":"other"' },
        [pscustomobject]@{ From='{"contract":'; To='{"contract":"duplicate","contract":' }
    )) {
        if (([regex]::Matches($validText,[regex]::Escape($mutation.From))).Count -ne 1) {
            throw 'A fixed managed resource-103 mutation source differs.'
        }
        Refuses-RealManagedIdentity ($validUtf8.GetBytes($validText.Replace($mutation.From,$mutation.To)))
    }
    # The structural inspector accepts the exact two resources by ID in either
    # order. The real managed parser requires the fixed 101,102 order. This
    # resource-only PE has matching actual 103 bytes; neither outer is run.
    $orderCase = New-InertOuterCase 'json-order' {param($p)}
    $orderPrimary = $null
    try {
        $script:orderedStructuralSeen = $false
        Use-InertOuterInspection $orderCase.Owner Main '1.0-fixture' `
            ([Action[Cerebral.NativeBootstrap.V1.NativeBootstrapInputs+StructuralInspection]]{
                param($observation)
                $observation.RequireCurrent()
                $script:orderedStructuralSeen = $true
            })
        Check $script:orderedStructuralSeen 'The actual structural inspector did not admit the byte-consistent reordered identity.'
        Refuses-RealManagedIdentity ([IO.File]::ReadAllBytes((Join-Path $orderCase.Base 'outer\bootstrap-identity.json')))
    } catch { $orderPrimary = $_.Exception; throw }
    finally {
        try { $orderCase.Owner.Dispose() }
        catch {
            if ($null -ne $orderPrimary) {
                throw [AggregateException]::new('Ordered resource fixture release failed; preserve the original semantic or structural failure.',
                    [Exception[]]@($orderPrimary,$_.Exception))
            }
            throw
        }
    }
    Check-InvalidOuter nonpe { param($p) $p.Bytes[0]=0 }
    Check-InvalidOuter direct-inner { param($p) Set-Image32 $p.Bytes ($p.DirectoryOffset+16) 0; Set-Image32 $p.Bytes ($p.DirectoryOffset+20) 0 }
    Check-InvalidOuter profile { param($p) Set-Image16 $p.Bytes 132 0x14c }
    Check-InvalidOuter rva { param($p) Set-Image32 $p.Bytes (512+192) ([uint32]::MaxValue) }
    Check-InvalidOuter length { param($p) Set-Image32 $p.Bytes (512+196) ([uint32]::MaxValue) }
    Check-InvalidOuter duplicate { param($p) Set-Image32 $p.Bytes (512+56) 101 }
    Check-InvalidOuter language { param($p) Set-Image32 $p.Bytes (512+88) 999 }
    Check-InvalidOuter directory-loop { param($p) Set-Image32 $p.Bytes 532 2147483648L }
    Check-InvalidOuter metadata-overlap { param($p) Set-Image32 $p.Bytes (512+92) 32 }
    Check-InvalidOuter payload-overlap { param($p) Set-Image32 $p.Bytes (512+208) (4096+$p.PayloadOffsets[0]) }
    Check-InvalidOuter section-overlap { param($p) Set-Image16 $p.Bytes 134 2; [Array]::Copy($p.Bytes,$p.SectionOffset,$p.Bytes,($p.SectionOffset+40),40) }
    Check-InvalidOuter headers { param($p) Set-Image32 $p.Bytes 60 ([uint32]::MaxValue) }
    Check-InvalidOuter language-mixed { param($p) Set-Image32 $p.Bytes (512+112) 1033 }
    Check-InvalidOuter verifier { param($p) $p.Bytes[512+$p.PayloadOffsets[0]]=99 }
    Check-InvalidOuter inner { param($p) $p.Bytes[512+$p.PayloadOffsets[1]]=99 }
    Check-InvalidOuter identity { param($p) $p.Bytes[512+$p.PayloadOffsets[2]]=0 }
    Check-InvalidOuter json-duplicate { param($p) }
    Check-InvalidOuter json-role { param($p) }
    Check-InvalidOuter json-version { param($p) }
    Check-InvalidOuter json-extra { param($p) }
    Check-InvalidOuter truncated { param($p) $p.Bytes=$p.Bytes[0..($p.Bytes.Length-2)] }
    # Nonpublic PE delta/candidate preconditions only. Synthetic certificate
    # bodies never become signer, publisher, signature or production evidence.
    Check-DeltaCase main {param($p)} -Positive
    Check-DeltaCase worker {param($p)} -Positive -Profile Worker -Aligned
    Check-AttachedCandidateCustody Main
    Check-AttachedCandidateCustody Worker
    Check-DeltaCase open-writer {param($p)} -WriterOpen
    Check-DeltaCase dos-stub {param($p) $p.Bytes[70]=1}
    Check-DeltaCase subsystem {param($p) $p.Bytes[220]=1}
    Check-DeltaCase resource {param($p) $p.Bytes[512+$p.Source.PayloadOffsets[0]]=99}
    Check-DeltaCase overlay {param($p) $p.Bytes[$p.Source.Bytes.Length-1]=99}
    Check-DeltaCase old-padding {param($p) $p.Bytes[$p.Source.Bytes.Length-4]=99}
    Check-DeltaCase alignment-gap {param($p) $p.Bytes[$p.Source.Bytes.Length]=1}
    Check-DeltaCase certificate-padding {param($p) $p.Bytes[$p.Bytes.Length-1]=1}
    Check-DeltaCase certificate-overlap {param($p) Set-Image32 $p.Bytes ($p.DirectoryOffset+32) ($p.CertificateOffset-8)}
    Check-DeltaCase certificate-length {param($p) Set-Image32 $p.Bytes $p.CertificateOffset 8}
    Check-DeltaCase certificate-revision {param($p) Set-Image16 $p.Bytes ($p.CertificateOffset+4) 0x0100}
    Check-DeltaCase certificate-type {param($p) Set-Image16 $p.Bytes ($p.CertificateOffset+6) 1}
    Check-DeltaCase certificate-size-overflow {param($p) Set-Image32 $p.Bytes ($p.DirectoryOffset+36) ([uint32]::MaxValue)}
    Check-DeltaCase certificate-duplicate {param($p)
        $copy=[byte[]]::new($p.Bytes.Length+16);$p.Bytes.CopyTo($copy,0)
        [Array]::Copy($p.Bytes,$p.CertificateOffset,$copy,($p.CertificateOffset+16),16);$p.Bytes=$copy
        Set-Image32 $p.Bytes ($p.DirectoryOffset+36) 32
    }
    Check-DeltaCase trailing {param($p) $copy=[byte[]]::new($p.Bytes.Length+1);$p.Bytes.CopyTo($copy,0);$p.Bytes=$copy}
    Check-DeltaCase certificate-truncated {param($p) $p.Bytes=$p.Bytes[0..($p.Bytes.Length-2)]}
    Check-DeltaPreparationRefusal already-certified {param($p) Set-Image32 $p.Bytes ($p.DirectoryOffset+32) $p.Bytes.Length;Set-Image32 $p.Bytes ($p.DirectoryOffset+36) 16}
    Check-DeltaPreparationRefusal absent-security-directory {param($p) Set-Image32 $p.Bytes ($p.DirectoryOffset-4) 4}
    Check-DeltaPreparationRefusal collision {param($p)} -Collision
    $lengthMethod=([Cerebral.NativeBootstrap.V1.NativeBootstrapInputs]).GetMethod('RequireFileLength',
        ([Reflection.BindingFlags]::Static -bor [Reflection.BindingFlags]::NonPublic -bor [Reflection.BindingFlags]::DeclaredOnly))
    $null=$lengthMethod.Invoke($null,[object[]]@([long]536870912,$false))
    Check ($true) 'The exact whole-file upper bound remains admitted.'
    Refuses {$lengthMethod.Invoke($null,[object[]]@([long]536870913,$false))} ([IO.InvalidDataException])
    Refuses {$lengthMethod.Invoke($null,[object[]]@([long]0,$false))} ([IO.InvalidDataException])
    # A second mechanical owner must not overwrite an earlier generated input.
    $second = Open-CerebralNativeBootstrapInputs $testRoot $mainVerifier $workerVerifier; $owners.Add($second)
    Refuses { New-CerebralNativeBootstrapGuardHeader $second Main } ([IO.IOException])
    Refuses { New-CerebralNativeBootstrapGuardHeader $second Main } ([InvalidOperationException])
    $second.Dispose(); $owner.Dispose()
    Refuses { $script:expiredInspection.RequireCurrent() } ([ObjectDisposedException])
    Refuses { Use-InertOuterInspection $owner Main '1.0-fixture' ([Action[Cerebral.NativeBootstrap.V1.NativeBootstrapInputs+StructuralInspection]]{param($o)}) } ([ObjectDisposedException])
    Refuses { $owner.GetManagedSha256('Main') } ([ObjectDisposedException])
    # Same operations succeed with all custody released, so ACL denial did not
    # accidentally satisfy the sharing tests. Opening for write changes no bytes.
    $stream = [IO.File]::Open($mainVerifier,[IO.FileMode]::Open,[IO.FileAccess]::Write,[IO.FileShare]::ReadWrite); $stream.Dispose()
    [IO.File]::Move($mainVerifier,$mainVerifier+'.moved'); [IO.File]::Move($mainVerifier+'.moved',$mainVerifier)
    [IO.Directory]::Move((Join-Path $testRoot 'verifier64'),(Join-Path $testRoot 'verifier64-moved'))
    [IO.Directory]::Move((Join-Path $testRoot 'verifier64-moved'),(Join-Path $testRoot 'verifier64'))
    Check ((Get-FileHash -LiteralPath $mainVerifier -Algorithm SHA256).Hash.ToLowerInvariant() -ceq $mainHash) 'Fixture mutated its original source input.'
    # NEW passive-current-byte unit/owned-file checks only. No old captured
    # owner is reused, and no retained fixture output is a functional image.
    $passiveMain=Check-PassiveCurrentOuter Main
    $passiveWorker=Check-PassiveCurrentOuter Worker
    $script:expiredNestedPassive=$null
    Use-PassiveCurrentOuter $passiveMain {
        param($mainObservation)
        Use-PassiveCurrentOuter $passiveWorker {
            param($workerObservation)
            $mainObservation.RequireCurrent();$workerObservation.RequireCurrent()
            $script:expiredNestedPassive=$workerObservation
            foreach($case in @($passiveMain,$passiveWorker)) {
                foreach($path in @($case.Outer,$case.Managed,$case.Inner,$case.Identity)) {
                    SharingDenied { $writer=[IO.File]::Open($path,[IO.FileMode]::Open,[IO.FileAccess]::Write,[IO.FileShare]::ReadWrite);$writer.Dispose() }
                }
            }
        }
        Refuses { $script:expiredNestedPassive.RequireCurrent() } ([InvalidOperationException])
        $mainObservation.RequireCurrent()
    }
    # Import only the private, complete function definition. The kit builder's
    # top-level signing/staging code and its public hold are never evaluated.
    $kitSourcePath = Join-Path $projectRoot 'scripts\build-installation-kit.ps1'
    $kitTokens = $null; $kitErrors = $null
    $kitAst = [Management.Automation.Language.Parser]::ParseFile($kitSourcePath,[ref]$kitTokens,[ref]$kitErrors)
    $kitFunctions = @($kitAst.EndBlock.Statements | Where-Object {
        $_ -is [Management.Automation.Language.FunctionDefinitionAst] -and
        $_.Name -ceq 'Assert-CerebralFinalNativeOuterPair'
    })
    Check ($kitErrors.Count -eq 0 -and $kitFunctions.Count -eq 1) 'The private final-pair boundary is not a single complete function.'
    . ([scriptblock]::Create($kitFunctions[0].Extent.Text))
    $pairWorkspace = $passiveMain.Workspace
    $pairedWorkerRoot = Join-Path $pairWorkspace 'worker'; New-Directory $pairedWorkerRoot
    $pairedWorkerResources = Join-Path $pairedWorkerRoot 'outer'; New-Directory $pairedWorkerResources
    [IO.File]::Copy($passiveWorker.Outer,(Join-Path $pairedWorkerRoot 'Cerebral-Worker-Setup.exe'))
    $createdFiles.Add((Join-Path $pairedWorkerRoot 'Cerebral-Worker-Setup.exe'))
    [IO.File]::Copy($passiveWorker.Inner,(Join-Path $pairedWorkerRoot 'inner-installer.exe'))
    $createdFiles.Add((Join-Path $pairedWorkerRoot 'inner-installer.exe'))
    [IO.File]::Copy($passiveWorker.Identity,(Join-Path $pairedWorkerResources 'bootstrap-identity.json'))
    $createdFiles.Add((Join-Path $pairedWorkerResources 'bootstrap-identity.json'))
    $pairDeploy = Join-Path $testRoot 'passive-pair-deploy'; New-Directory $pairDeploy
    [IO.File]::Copy($passiveMain.Outer,(Join-Path $pairDeploy 'Cerebral-Setup.exe'))
    $createdFiles.Add((Join-Path $pairDeploy 'Cerebral-Setup.exe'))
    [IO.File]::Copy($passiveWorker.Outer,(Join-Path $pairDeploy 'Cerebral-Worker-Setup.exe'))
    $createdFiles.Add((Join-Path $pairDeploy 'Cerebral-Worker-Setup.exe'))
    $stageParent = Join-Path $testRoot 'passive-pair-stage-parent'; New-Directory $stageParent
    $pairStage = Join-Path $stageParent 'stage'
    $script:expiredFinalPair = $null
    Assert-CerebralFinalNativeOuterPair -FinalWorkspace $pairWorkspace `
        -MainManagedVerifier $passiveMain.Managed -MainVerifierLength $passiveMain.ManagedLength -MainVerifierSha256 $passiveMain.ManagedSha `
        -WorkerManagedVerifier $passiveWorker.Managed -WorkerVerifierLength $passiveWorker.ManagedLength -WorkerVerifierSha256 $passiveWorker.ManagedSha `
        -ReleaseVersion '1.0-fixture' -DeployDirectory $pairDeploy -StagingDirectory $pairStage -WithinHeldPair {
            param($main,$worker)
            $main.RequireCurrent(); $worker.RequireCurrent()
            $script:expiredFinalPair = $worker
            New-Directory $pairStage
            [IO.File]::Copy((Join-Path $pairDeploy 'Cerebral-Setup.exe'),(Join-Path $pairStage 'Cerebral-Setup.exe'))
            $createdFiles.Add((Join-Path $pairStage 'Cerebral-Setup.exe'))
            [IO.File]::Copy((Join-Path $pairDeploy 'Cerebral-Worker-Setup.exe'),(Join-Path $pairStage 'Cerebral-Worker-Setup.exe'))
            $createdFiles.Add((Join-Path $pairStage 'Cerebral-Worker-Setup.exe'))
        }
    Check (([IO.File]::ReadAllBytes((Join-Path $pairStage 'Cerebral-Setup.exe')).Length -eq $passiveMain.Built.Bytes.Length) -and
        ([IO.File]::ReadAllBytes((Join-Path $pairStage 'Cerebral-Worker-Setup.exe')).Length -eq $passiveWorker.Built.Bytes.Length)) `
        'The final-pair callback did not stage the exact two inert profiles.'
    Refuses { $script:expiredFinalPair.RequireCurrent() } ([InvalidOperationException])
    $substitution = Join-Path $testRoot 'passive-substituted-deploy'; New-Directory $substitution
    [IO.File]::Copy($passiveWorker.Outer,(Join-Path $substitution 'Cerebral-Setup.exe'))
    $createdFiles.Add((Join-Path $substitution 'Cerebral-Setup.exe'))
    [IO.File]::Copy($passiveWorker.Outer,(Join-Path $substitution 'Cerebral-Worker-Setup.exe'))
    $createdFiles.Add((Join-Path $substitution 'Cerebral-Worker-Setup.exe'))
    $substitutedStage = Join-Path $stageParent 'substituted-stage'
    $script:substitutedCallbackEntered = $false
    Refuses {
        Assert-CerebralFinalNativeOuterPair -FinalWorkspace $pairWorkspace `
            -MainManagedVerifier $passiveMain.Managed -MainVerifierLength $passiveMain.ManagedLength -MainVerifierSha256 $passiveMain.ManagedSha `
            -WorkerManagedVerifier $passiveWorker.Managed -WorkerVerifierLength $passiveWorker.ManagedLength -WorkerVerifierSha256 $passiveWorker.ManagedSha `
            -ReleaseVersion '1.0-fixture' -DeployDirectory $substitution -StagingDirectory $substitutedStage -WithinHeldPair {
                $script:substitutedCallbackEntered = $true
                throw 'A substituted pair reached the staging callback.'
            }
    } ([Management.Automation.RuntimeException])
    Check (-not $script:substitutedCallbackEntered -and -not [IO.Directory]::Exists($substitutedStage)) `
        'Substituted pair reached staging before refusal.'
    $driftStage = Join-Path $stageParent 'drift-stage'
    Refuses {
        Assert-CerebralFinalNativeOuterPair -FinalWorkspace $pairWorkspace `
            -MainManagedVerifier $passiveMain.Managed -MainVerifierLength $passiveMain.ManagedLength -MainVerifierSha256 $passiveMain.ManagedSha `
            -WorkerManagedVerifier $passiveWorker.Managed -WorkerVerifierLength $passiveWorker.ManagedLength -WorkerVerifierSha256 $passiveWorker.ManagedSha `
            -ReleaseVersion '1.0-fixture' -DeployDirectory $pairDeploy -StagingDirectory $driftStage -WithinHeldPair {
                param($main,$worker)
                $main.RequireCurrent(); $worker.RequireCurrent()
                New-Directory $driftStage
                [IO.File]::Copy((Join-Path $pairDeploy 'Cerebral-Setup.exe'),(Join-Path $driftStage 'Cerebral-Setup.exe'))
                $createdFiles.Add((Join-Path $driftStage 'Cerebral-Setup.exe'))
                $altered = [IO.File]::ReadAllBytes((Join-Path $pairDeploy 'Cerebral-Worker-Setup.exe'))
                $altered[0] = $altered[0] -bxor 1
                [IO.File]::WriteAllBytes((Join-Path $driftStage 'Cerebral-Worker-Setup.exe'),$altered)
                $createdFiles.Add((Join-Path $driftStage 'Cerebral-Worker-Setup.exe'))
            }
    } ([Management.Automation.RuntimeException])
    Check ([IO.File]::Exists((Join-Path $driftStage 'Cerebral-Worker-Setup.exe'))) `
        'The staged drift control did not preserve its owned refused bytes.'
    $passiveBad=New-PassiveOuterCase 'changed-resource' Main
    $passiveBad.Built.Bytes[512+$passiveBad.Built.PayloadOffsets[0]]=99
    [IO.File]::WriteAllBytes($passiveBad.Outer,[byte[]]$passiveBad.Built.Bytes)
    Refuses { Use-PassiveCurrentOuter $passiveBad {param($o) throw 'Changed resource reached callback.'} } ([IO.InvalidDataException])
    $passiveWrongMachine=New-PassiveOuterCase 'wrong-machine' Worker
    Set-Image16 $passiveWrongMachine.Built.Bytes 132 0x8664
    [IO.File]::WriteAllBytes($passiveWrongMachine.Outer,[byte[]]$passiveWrongMachine.Built.Bytes)
    Refuses { Use-PassiveCurrentOuter $passiveWrongMachine {param($o) throw 'Wrong machine reached callback.'} } ([IO.InvalidDataException])
    # Deterministic injection into the inert scope's real failure latch only:
    # swallowing a custody failure must not make the enclosing scope succeed.
    $script:passivePoison=[IO.IOException]::new('injected_inert_custody_failure')
    Refuses {
        Use-PassiveCurrentOuter $passiveMain {
            param($observation)
            $scope=$observation.GetType().GetField('owner',([Reflection.BindingFlags]::Instance -bor [Reflection.BindingFlags]::NonPublic)).GetValue($observation)
            $remember=$scope.GetType().GetMethod('RememberCustodyFailure',([Reflection.BindingFlags]::Instance -bor [Reflection.BindingFlags]::NonPublic -bor [Reflection.BindingFlags]::DeclaredOnly))
            $null=$remember.Invoke($scope,[object[]]@($script:passivePoison))
            Refuses { $observation.RequireCurrent() } ([IO.IOException])
        }
    } ([IO.IOException])
    Use-PassiveCurrentOuter $passiveMain {param($o) $o.RequireCurrent()}
    # Deterministic failure-composition check; no I/O failure is manufactured on
    # the real files merely to exercise aggregation of primary+recheck+release.
    $compose=([Cerebral.NativeBootstrap.V1.NativeBootstrapInputs]).GetMethod('ThrowPassiveFailures',
        ([Reflection.BindingFlags]::Static -bor [Reflection.BindingFlags]::NonPublic -bor [Reflection.BindingFlags]::DeclaredOnly))
    Check ($null -ne $compose -and $compose.ReturnType -eq [void] -and $compose.GetParameters().Length -eq 2) 'The exact passive failure-composition seam changed.'
    $marker=[InvalidOperationException]::new('passive_primary')
    $recheck=[IO.IOException]::new('passive_recheck');$release=[IO.IOException]::new('passive_release')
    $failures=[Collections.Generic.List[Exception]]::new();$failures.Add($recheck);$failures.Add($release)
    $composed=$null
    try { $null=$compose.Invoke($null,[object[]]@($marker,$failures)) } catch { $composed=$_.Exception }
    while($null -ne $composed -and $composed -isnot [AggregateException] -and $null -ne $composed.InnerException){$composed=$composed.InnerException}
    Check ($composed -is [AggregateException] -and $composed.InnerExceptions.Count -eq 3 -and
        [object]::ReferenceEquals($composed.InnerExceptions[0],$marker) -and
        [object]::ReferenceEquals($composed.InnerExceptions[1],$recheck) -and
        [object]::ReferenceEquals($composed.InnerExceptions[2],$release)) 'Passive failure composition lost an original outcome.'
    $success = $true
}
catch { $primaryFailure = $_.Exception; throw }
finally {
    $closeErrors = [Collections.Generic.List[Exception]]::new()
    foreach ($candidate in $deltaCandidates) { try { $candidate.Dispose() } catch { $closeErrors.Add($_.Exception) } }
    foreach ($owner in $owners) { try { $owner.Dispose() } catch { $closeErrors.Add($_.Exception) } }
    if ($closeErrors.Count -ne 0) {
        if ($null -ne $primaryFailure) { $closeErrors.Insert(0, $primaryFailure) }
        throw [AggregateException]::new('Fixture close failed; preserve scratch and original failure.', $closeErrors)
    }
    if ($success) {
        # Only this UUID child and its recorded leaves, individually, after ALL
        # observers close. No recursive cleanup or failure-output deletion.
        if ([IO.Path]::GetDirectoryName($testRoot) -cne [Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)) { throw 'Scratch parent changed.' }
        foreach ($path in $createdFiles) { [IO.File]::Delete($path) }
        for ($index=$createdDirectories.Count-1; $index -ge 0; $index--) { [IO.Directory]::Delete($createdDirectories[$index], $false) }
    } else { Write-Warning "Fixture failed; preserve its task-owned inert scratch: $testRoot" }
}
Write-Output "NativeBootstrapProfiles.Tests PASS ($checks source/custody checks; inert bytes, no compiler or installer execution)"
