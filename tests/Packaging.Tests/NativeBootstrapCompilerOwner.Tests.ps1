[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Workspace,
    [ValidateSet('Main','Worker', IgnoreCase=$false)][string]$Profile = 'Main',
    [switch]$OuterInspectionOnly,
    [switch]$UsePublishedMainVerifier,
    [switch]$UsePublishedWorkerVerifier
)

# ONE selected ordinary pipeline: guard -> maintained fixed inner -> outer.
# Main remains the default. Verifier data is inert unless a closed published
# input is selected; no generated image or verifier payload is executed,
# signed or published. The other profile is not compiled in this run.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
# Native resource/inspection release; published verifier bytes retain their separate fixed identities.
$fixtureRelease = '0.2.23'
if ($OuterInspectionOnly -and $Profile -cne 'Main' -and -not $UsePublishedWorkerVerifier) {
    throw 'OuterInspectionOnly requires the fixed Main profile.'
}
if ($UsePublishedMainVerifier -and ($Profile -cne 'Main' -or -not $OuterInspectionOnly)) {
    throw 'UsePublishedMainVerifier requires Main and OuterInspectionOnly.'
}
if ($UsePublishedWorkerVerifier -and ($Profile -cne 'Worker' -or -not $OuterInspectionOnly)) {
    throw 'UsePublishedWorkerVerifier requires Worker and OuterInspectionOnly.'
}
if (-not [OperatingSystem]::IsWindows() -or -not [Environment]::Is64BitProcess -or
    [Diagnostics.Process]::GetCurrentProcess().SessionId -le 0) { throw 'A fresh ordinary x64 Windows PowerShell 7 host is required.' }
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
try {
    if ($identity.ImpersonationLevel -ne [Security.Principal.TokenImpersonationLevel]::None -or
        ([Security.Principal.WindowsPrincipal]::new($identity)).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Do not run the compiler-owner fixture elevated or impersonated.'
    }
} finally { $identity.Dispose() }
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
# Fixed qualification input from the separately admitted publishes. These
# constants select no arbitrary payload and confer no execution/signing grant.
$usePublishedVerifier = $UsePublishedMainVerifier -or $UsePublishedWorkerVerifier
if ($UsePublishedWorkerVerifier) {
    $publishedVerifier = Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)) 'CerebralManagedWorker023-Root01a12d3c-0ce7f91d51644c96947934a93e6b3b25\publish\managed-verifier.exe'
    [long]$publishedVerifierBytes = 164066415
    $publishedVerifierSha = '1453b035fb9bffe80b0f8f0c95814f64e75cc8f7583a40d6c18e117ba37d6662'
} else {
    $publishedVerifier = Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)) 'CerebralManagedMain023Dev-Root01a12d3c-98f930c4e2264a74a2c86f72f81570ce\publish\managed-verifier.exe'
    [long]$publishedVerifierBytes = 173098095
    $publishedVerifierSha = '53b13cb65d1551547a715f3fa15829610f44e6f5a9efdae10589ea61c9e8b501'
}
$Workspace = [IO.Path]::GetFullPath($Workspace)
$local = [IO.Path]::GetFullPath([Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData))
if ([IO.Path]::GetDirectoryName($Workspace) -cne $local -or
    [IO.Path]::GetFileName($Workspace) -cnotmatch '^CerebralNativeOwner-[0-9a-f]{32}$' -or
    [IO.Directory]::Exists($Workspace) -or [IO.File]::Exists($Workspace)) {
    throw 'Supply one absent direct LocalAppData child named CerebralNativeOwner-<new GuidN>; preserve prior attempts.'
}
$native = Join-Path $projectRoot 'tools\SharedInstallerNative\v1'
foreach ($name in @('Cerebral.NativeBootstrap.V1.NativeBootstrapCompilerOwner','Cerebral.NativeBootstrap.V1.NativeBootstrapInputs','Cerebral.NativeBootstrap.V1.NativeBootstrapNsisInputs','Pegasus.InstallerBuild.Shared.OwnedBuildProcess','Pegasus.SharedInstallerPublication.V1.DirectoryIdentityLease')) {
    if ($name -as [type]) { throw 'Use a fresh host, not a preloaded helper definition.' }
}
$sources = @(
    (Join-Path $projectRoot 'tools\SharedInstallerPublication\v1\Pegasus.DirectoryIdentity.cs'),
    (Join-Path $projectRoot 'scripts\Cerebral.NativeBootstrapInputs.cs'),
    (Join-Path $native 'RetainedWindowsPath.cs'), (Join-Path $native 'RetainedBuildInputs.cs'),
    (Join-Path $native 'OwnedBuildJob.cs'), (Join-Path $native 'OwnedBuildProcess.cs'),
    (Join-Path $projectRoot 'scripts\Cerebral.NativeBootstrapNsisInputs.cs'),
    (Join-Path $projectRoot 'scripts\Cerebral.NativeBootstrapCompilerOwner.cs')
)
Add-Type -LiteralPath $sources -ErrorAction Stop
Import-Module (Join-Path $projectRoot 'scripts\Cerebral.NativeBootstrapProfiles.psm1') -Force
$checks = 0; $inputs = $null; $owner = $null; $startEntered = $false
$primary = $null; $settled = $false; $ownerClosed = $false
$candidate = $null; $candidateAttempted = $false
$script:partialOriginalDiagnosticShown = $false
# All operation names and relative coordinates come only from this closed profile.
if ($Profile -ceq 'Main') {
    $guardOperation = 'MainGuard'; $innerOperation = 'MainInner'; $outerOperation = 'MainOuter'
    $otherGuardOperation = 'WorkerGuard'; $profileDirectory = 'main'; $otherDirectory = 'worker'
} else {
    $guardOperation = 'WorkerGuard'; $innerOperation = 'WorkerInner'; $outerOperation = 'WorkerOuter'
    $otherGuardOperation = 'MainGuard'; $profileDirectory = 'worker'; $otherDirectory = 'main'
}
function Write-PartialOriginalDiagnostic([object]$Observation) {
    if ($Observation.State -cne 'Unknown' -or $script:partialOriginalDiagnosticShown) { return }
    $stdout = [string]$Observation.Stdout; $stderr = [string]$Observation.Stderr
    if (-not $stdout.Contains(': error ') -and $stderr.Length -eq 0) { return }
    $script:partialOriginalDiagnosticShown = $true
    $stdoutHead = $stdout.Substring(0,[Math]::Min(2048,$stdout.Length))
    $stderrHead = $stderr.Substring(0,[Math]::Min(2048,$stderr.Length))
    Write-Warning ("partial original diagnostic, not terminal proof`nstdout (first up to 2048 chars):`n" + $stdoutHead +
        "`nstderr (first up to 2048 chars):`n" + $stderrHead)
}
function Check([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }; $script:checks++
}
# The new normal-build boundary is review-only source until its separate pair
# run is admitted. Keep the original owner terminal/capture checks below.
$normalBuilderSource = Get-Content -LiteralPath (Join-Path $projectRoot 'scripts\build.ps1') -Raw
$pairBoundary = $normalBuilderSource.IndexOf('function Invoke-CerebralNativeOuterReviewPair {',[StringComparison]::Ordinal)
$pairEnd = $normalBuilderSource.IndexOf('$isolatedPublishSelected =',[StringComparison]::Ordinal)
$publicHold = $normalBuilderSource.IndexOf("throw 'The native outer bootstrap pipeline is incomplete; -Installer cannot publish an inner NSIS binary.'",[StringComparison]::Ordinal)
Check ($pairBoundary -ge 0 -and $pairEnd -gt $pairBoundary -and $publicHold -gt $pairEnd) `
    'The private pair boundary or unchanged public installer hold is missing.'
$pairSource = $normalBuilderSource.Substring($pairBoundary,$pairEnd - $pairBoundary)
Check ($pairSource.Contains('[object]$Inputs') -and $pairSource.Contains('[object]$CompilerOwner') -and
    $pairSource.Contains('FindRetained($Inputs),$CompilerOwner') -and
    $pairSource.Contains('FindRetained($inputs),$owner') -and
    -not $pairSource.Contains('Open-CerebralNativeBootstrapInputs') -and
    -not $pairSource.Contains('Open-CerebralNativeBootstrapCompilerOwner') -and
    -not $pairSource.Contains('.Dispose(')) `
    'The private pair review did not retain caller-owned input and compiler custody.'
Check ($pairSource.Contains("'Main','Worker'") -and
    $pairSource.Contains("'Guard','Inner','Outer'") -and
    $pairSource.Contains('Start-CerebralNativeBootstrapReviewOperation') -and
    $pairSource.Contains('Get-CerebralNativeBootstrapReviewObservation') -and
    $pairSource.Contains('Save-CerebralNativeBootstrapReviewOutput') -and
    $pairSource.Contains('WithOuterInspection') -and
    $pairSource.Contains('The original native compiler child is not confirmed completely successful.')) `
    'The sequential original-child capture and observation controls are missing.'
function Refuses([scriptblock]$Action, [string]$Message = '') {
    $caught = $null
    try { & $Action | Out-Null } catch { $caught = $_.Exception }
    if ($null -eq $caught) { throw 'Expected the actual owner to refuse.' }
    while ($null -ne $caught.InnerException) { $caught = $caught.InnerException }
    Check ($caught -is [InvalidOperationException] -and ($Message.Length -eq 0 -or $caught.Message -ceq $Message)) 'The refusal came from a different boundary.'
}
function New-InertFile([string]$Path, [string]$Text) {
    $stream = [IO.File]::Open($Path, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try { $bytes = [Text.UTF8Encoding]::new($false).GetBytes($Text); $stream.Write($bytes) } finally { $stream.Dispose() }
}
function RefusesIo([scriptblock]$Action) {
    $caught = $null
    try { & $Action | Out-Null } catch { $caught = $_.Exception }
    while ($null -ne $caught -and $null -ne $caught.InnerException) { $caught = $caught.InnerException }
    Check ($caught -is [IO.IOException]) 'An existing output was not refused at the collision boundary.'
}
function RefusesCandidateSharing([scriptblock]$Action) {
    $caught=$null
    try { & $Action | Out-Null } catch { $caught=$_.Exception }
    while($null -ne $caught -and $null -ne $caught.InnerException){$caught=$caught.InnerException}
    Check ($caught -is [IO.IOException] -and ($caught.HResult -band 0xffff) -in @(32,33)) 'Original final custody lost its write/delete sharing exclusion.'
}
function RefusesLiteralCoordinate([scriptblock]$Action) {
    $caught = $null
    try { & $Action | Out-Null } catch { $caught = $_.Exception }
    while ($null -ne $caught -and $null -ne $caught.InnerException) { $caught = $caught.InnerException }
    Check ($caught -is [IO.InvalidDataException] -and
        $caught.Message -ceq 'Caller compiler coordinates must be MSBuild-literal paths.') 'The caller coordinate was not rejected at the pre-effect literal boundary.'
}
function Invoke-OwnerCandidateMethod($Target, [string]$Name, [object[]]$Arguments) {
    # Internal fixture access, not a production export or fabricated owner.
    $method=$Target.GetType().GetMethod($Name,([Reflection.BindingFlags]::Instance -bor
        [Reflection.BindingFlags]::NonPublic -bor [Reflection.BindingFlags]::DeclaredOnly))
    if($null -eq $method){throw 'The exact internal owner candidate seam changed.'}
    if ($method.ReturnType -eq [void]) {
        $null = $method.Invoke($Target, $Arguments)
        return
    }
    return $method.Invoke($Target,$Arguments)
}
function Add-SyntheticCandidateTail($Candidate) {
    # New candidate ONLY. Read field positions from its existing admitted
    # parser result, never load/map the original executable or parse a new PE.
    $flags=[Reflection.BindingFlags]::Instance -bor [Reflection.BindingFlags]::NonPublic
    $fields=$Candidate.GetType().GetField('originalFields',$flags).GetValue($Candidate)
    [long]$checksum=$fields.GetType().GetField('Checksum',$flags).GetValue($fields)
    [long]$security=$fields.GetType().GetField('SecurityDirectory',$flags).GetValue($fields)
    $writer=[IO.File]::Open($Candidate.CandidatePath,[IO.FileMode]::Open,[IO.FileAccess]::ReadWrite,[IO.FileShare]::ReadWrite)
    try {
        [long]$original=$writer.Length; [long]$certificate=($original+7) -band -8L
        $writer.Position=$original
        $padding=[byte[]]::new([int]($certificate-$original)); $writer.Write($padding,0,$padding.Length)
        $tail=[byte[]]@(11,0,0,0,0,2,2,0,1,2,3,0,0,0,0,0)
        $writer.Write($tail,0,$tail.Length); $writer.SetLength($certificate+$tail.Length)
        foreach($pair in @(@($checksum,0x12345678),@($security,$certificate),@(($security+4),16))){
            $writer.Position=[long]$pair[0]; $value=[BitConverter]::GetBytes([uint32]$pair[1]); $writer.Write($value,0,$value.Length)
        }
        $writer.Flush($true)
    } finally { $writer.Dispose() }
}
try {
    [IO.Directory]::CreateDirectory($Workspace) | Out-Null
    foreach ($relative in @('main','main\guard','main\outer','worker','worker\guard','worker\outer','verifier64','verifier32')) {
        [IO.Directory]::CreateDirectory((Join-Path $Workspace $relative)) | Out-Null
    }
    $main = if ($UsePublishedMainVerifier) { $publishedVerifier } else { Join-Path $Workspace 'verifier64\managed-verifier.exe' }
    $worker = if ($UsePublishedWorkerVerifier) { $publishedVerifier } else { Join-Path $Workspace 'verifier32\managed-verifier.exe' }
    if (-not $UsePublishedMainVerifier) { New-InertFile $main 'INERT MAIN VERIFIER DATA - NEVER EXECUTE' }
    if (-not $UsePublishedWorkerVerifier) { New-InertFile $worker 'INERT WORKER VERIFIER DATA - NEVER EXECUTE' }
    $inputs = Open-CerebralNativeBootstrapInputs $Workspace $main $worker
    if ($usePublishedVerifier) {
        $inputs.WithProfileInputs($Profile, [Action[Cerebral.NativeBootstrap.V1.NativeBootstrapInputs+ProfileInputs]]{
            param($held)
            # GetManagedSha256 comes from the actual retained file. Length is
            # secondary metadata under that same no-write/no-delete namespace.
            Check ($held.ManagedVerifier -ceq $publishedVerifier -and $inputs.GetManagedSha256($Profile) -ceq $publishedVerifierSha) "The retained $Profile input differs from the admitted publish."
            Check ([IO.FileInfo]::new($held.ManagedVerifier).Length -eq $publishedVerifierBytes) "The retained $Profile input has the wrong length."
        })
    }
    # Focused mode skips test controls only; both modes use the same actual
    # compiler admission, successful three-stage capture and settlement below.
    if (-not $OuterInspectionOnly) {
        foreach ($suffix in @(';Injected',',Injected','%3bInjected','$Injected','@Injected')) {
            RefusesLiteralCoordinate { [Cerebral.NativeBootstrap.V1.NativeBootstrapCompilerOwner]::OpenReview($inputs,$projectRoot+$suffix) }
            Check ($null -eq [Cerebral.NativeBootstrap.V1.NativeBootstrapCompilerOwner]::FindRetained($inputs) -and
                -not [IO.Directory]::Exists((Join-Path $Workspace 'compiler-temp')) -and
                -not [IO.Directory]::Exists((Join-Path $Workspace 'compiler-user'))) 'Rejected project coordinates registered a compiler or created compiler directories.'
        }
        $inputs.Dispose() # rejection must not have attached an input seal
        $inputs = Open-CerebralNativeBootstrapInputs $Workspace $main $worker
        # One actual Inputs object with a Windows-valid but MSBuild-active workspace
        # proves the other branch uses the held workspace, not a caller assertion.
        $badWorkspace = Join-Path $Workspace 'bad;Injected'
        foreach ($relative in @('','main','main\guard','main\outer','worker','worker\guard','worker\outer')) {
            [IO.Directory]::CreateDirectory($(if ($relative.Length -eq 0) { $badWorkspace } else { Join-Path $badWorkspace $relative })) | Out-Null
        }
        $badInputs = Open-CerebralNativeBootstrapInputs $badWorkspace $main $worker
        $badPrimary = $null
        try {
            RefusesLiteralCoordinate { [Cerebral.NativeBootstrap.V1.NativeBootstrapCompilerOwner]::OpenReview($badInputs,$projectRoot) }
            Check ($null -eq [Cerebral.NativeBootstrap.V1.NativeBootstrapCompilerOwner]::FindRetained($badInputs) -and
                -not [IO.Directory]::Exists((Join-Path $badWorkspace 'compiler-temp')) -and
                -not [IO.Directory]::Exists((Join-Path $badWorkspace 'compiler-user'))) 'Rejected actual workspace registered a compiler or created compiler directories.'
        }
        catch { $badPrimary = $_.Exception; throw }
        finally {
            try { $badInputs.Dispose() } catch {
                if ($null -ne $badPrimary) { throw [AggregateException]::new($badPrimary,$_.Exception) }
                throw
            }
        }
    }
    New-CerebralNativeBootstrapGuardHeader $inputs Main
    New-CerebralNativeBootstrapGuardHeader $inputs Worker
    if (-not $OuterInspectionOnly) {
        $inputs.WithProfileInputs($Profile, [Action[Cerebral.NativeBootstrap.V1.NativeBootstrapInputs+ProfileInputs]]{
            param($p)
            Refuses { [Cerebral.NativeBootstrap.V1.NativeBootstrapCompilerOwner]::OpenReview($inputs,$projectRoot) } 'A compiler entry cannot run from an input borrow.'
        })
        Check (-not [IO.Directory]::Exists((Join-Path $Workspace 'compiler-temp'))) 'Borrow reentry created compiler coordinates.'
    }
    # The Main opening now admits the real fixed NSIS tool/source cohort and
    # private projection before any compiler child. This machine/compiler
    # fixture is not an inert source-only test in that branch.
    try {
        $owner = if ($Profile -ceq 'Main') {
            Open-CerebralNativeBootstrapCompilerOwner $inputs $projectRoot -MainInner
        } else {
            Open-CerebralNativeBootstrapCompilerOwner $inputs $projectRoot
        }
    } catch {
        $openFailure = $_.Exception
        # OpenMainReview may fail after registering the same partial owner.
        # Recover that exact object for the existing independent cleanup.
        while ($true) {
            try {
                $owner = [Cerebral.NativeBootstrap.V1.NativeBootstrapCompilerOwner]::FindRetained($inputs)
                break
            } catch { Start-Sleep -Seconds 1 }
        }
        throw $openFailure
    }
    Check ([object]::ReferenceEquals($owner,[Cerebral.NativeBootstrap.V1.NativeBootstrapCompilerOwner]::FindRetained($inputs))) 'The actual session is not strongly retained by the same Inputs instance.'
    if ($Profile -ceq 'Main') {
        $noAttempt = $false
        try { $null = $owner.Observe([TimeSpan]::FromSeconds(1),[Threading.CancellationToken]::None) }
        catch {
            $failure = $_.Exception.GetBaseException()
            $noAttempt = $failure -is [InvalidOperationException] -and
                $failure.Message -ceq 'No fixed compiler was attempted.'
            if (-not $noAttempt) { throw }
        }
        Check $noAttempt 'OpenMainReview did not prepare the fixed cohort before any compiler attempt.'
    }
    Refuses { Invoke-OwnerCandidateMethod $owner CreateCapturedCandidate ([object[]]@($Profile,$fixtureRelease)) }
    if (-not $OuterInspectionOnly) {
        $inputs.WithProfileInputs($Profile, [Action[Cerebral.NativeBootstrap.V1.NativeBootstrapInputs+ProfileInputs]]{
            param($p)
            Refuses { $owner.Observe([TimeSpan]::FromSeconds(1),[Threading.CancellationToken]::None) } 'A compiler entry cannot run from an input borrow.'
        })
        if ($Profile -ceq 'Worker') {
            Refuses { $owner.StartMainInner() } 'Main inner compilation requires the original named OpenMainReview owner.'
        }
        Refuses { $inputs.Dispose() }
        Refuses { $inputs.RetainGuardOutput($Profile) }
        Refuses { Save-CerebralNativeBootstrapReviewOutput $owner $guardOperation }
        Refuses { Start-CerebralNativeBootstrapReviewOperation $owner $innerOperation }
        Refuses { Start-CerebralNativeBootstrapReviewOperation $owner $outerOperation }
        # Exercise create-only refusal on the OTHER fixed profile so the original
        # collision stays untouched and no second compiler is needed for a control.
        $collision = Join-Path $Workspace "$otherDirectory\guard\PegasusBootstrap.dll"
        New-InertFile $collision 'INERT ORIGINAL COLLISION - PRESERVE'
        $collisionHash = (Get-FileHash -LiteralPath $collision -Algorithm SHA256).Hash
        RefusesIo { Start-CerebralNativeBootstrapReviewOperation $owner $otherGuardOperation }
        Check ((Get-FileHash -LiteralPath $collision -Algorithm SHA256).Hash -ceq $collisionHash -and
            -not [IO.Directory]::Exists((Join-Path $Workspace "$otherDirectory\obj-guard"))) 'Collision refusal changed the original output or created compiler intermediates.'
    }
    $startEntered = $true
    $operation = Start-CerebralNativeBootstrapReviewOperation $owner $guardOperation
    if (-not $OuterInspectionOnly) {
        $cancelled = [Threading.CancellationToken]::new($true)
        $first = $owner.Observe([TimeSpan]::FromSeconds(1),$cancelled)
        Check ($first.OperationId -eq $operation -and $first.State -ceq 'Unknown') 'Canceled observation did not retain the original unobserved operation.'
        Refuses { $owner.Dispose() }
        Refuses { $inputs.Dispose() }
        Refuses { Start-CerebralNativeBootstrapReviewOperation $owner $guardOperation }
        Refuses { Save-CerebralNativeBootstrapReviewOutput $owner $guardOperation }
        $header = Join-Path $Workspace "$profileDirectory\guard\PegasusGuardIdentity.generated.h"
        $sharing = $null
        try { $stream = [IO.File]::Open($header,[IO.FileMode]::Open,[IO.FileAccess]::Write,[IO.FileShare]::ReadWrite); $stream.Dispose() }
        catch { $sharing = $_.Exception }
        while ($null -ne $sharing -and $null -ne $sharing.InnerException) { $sharing = $sharing.InnerException }
        Check ($sharing -is [IO.IOException] -and ($sharing.HResult -band 0xffff) -in @(32,33)) 'Unknown observation lost actual generated-input custody.'
    }
    do {
        $last = $owner.Observe([TimeSpan]::FromSeconds(20),[Threading.CancellationToken]::None)
        Check ($last.OperationId -eq $operation -and $last.Operation -ceq $guardOperation) 'Reobserve switched to another compiler operation/profile.'
        Write-PartialOriginalDiagnostic $last
        if ($last.State -ceq 'Unknown') { Write-Warning 'The original compiler is still uncertain; retaining this SAME host and all custody for observation.' }
    } while ($last.State -ceq 'Unknown' -or $last.State -ceq 'Running')
    $settled = $true
    Check ($last.State -ceq 'Completed' -and $last.ExitCode -eq 0) ('The ONE actual compiler failed: ' + $last.State + ' / ' + $last.ExitCode + "`n" + $last.Stdout + "`n" + $last.Stderr)
    Check (-not $last.StdoutTruncated -and -not $last.StderrTruncated) 'The actual compiler diagnostic capture was truncated.'
    Save-CerebralNativeBootstrapReviewOutput $owner $guardOperation
    if (-not $OuterInspectionOnly) {
        Refuses { Save-CerebralNativeBootstrapReviewOutput $owner $guardOperation }
        Refuses { $inputs.RetainGuardOutput($Profile) }
    }
    $guardPath = Join-Path $Workspace "$profileDirectory\guard\PegasusBootstrap.dll"
    $stream = [IO.File]::Open($guardPath,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
    try {
        $pe = [Reflection.PortableExecutable.PEReader]::new($stream,[Reflection.PortableExecutable.PEStreamOptions]::LeaveOpen)
        try { Check ($pe.PEHeaders.CoffHeader.Machine -eq [Reflection.PortableExecutable.Machine]::I386) 'The actual guard output is not I386.' }
        finally { $pe.Dispose() }
    } finally { $stream.Dispose() }
    if (-not $OuterInspectionOnly) {
        Refuses { Start-CerebralNativeBootstrapReviewOperation $owner $guardOperation }
        Refuses { Start-CerebralNativeBootstrapReviewOperation $owner $outerOperation }
        # The public byte-custody API cannot splice an inner into an attached owner.
        Refuses { $inputs.RetainInnerOutput($Profile) }
    }
    $settled = $false
    $operation = Start-CerebralNativeBootstrapReviewOperation $owner $innerOperation
    do {
        $last = $owner.Observe([TimeSpan]::FromSeconds(20),[Threading.CancellationToken]::None)
        Check ($last.OperationId -eq $operation -and $last.Operation -ceq $innerOperation) 'Inner observation changed its actual operation/profile.'
        Write-PartialOriginalDiagnostic $last
        if ($last.State -ceq 'Unknown') { Write-Warning "The SAME $Profile inner compiler remains uncertain; retaining this host and all inputs." }
    } while ($last.State -in @('Unknown','Running'))
    $settled = $true
    Check ($last.State -ceq 'Completed' -and $last.ExitCode -eq 0) ("The ONE actual $Profile inner failed: "+$last.State+'/'+$last.ExitCode+"`n"+$last.Stdout+"`n"+$last.Stderr)
    Check (-not $last.StdoutTruncated -and -not $last.StderrTruncated) 'The actual inner compiler capture was truncated.'
    Save-CerebralNativeBootstrapReviewOutput $owner $innerOperation
    if (-not $OuterInspectionOnly) {
        Refuses { Save-CerebralNativeBootstrapReviewOutput $owner $innerOperation }
        Refuses { Start-CerebralNativeBootstrapReviewOperation $owner $innerOperation }
        Refuses { $inputs.RetainInnerOutput($Profile) }
    }
    New-CerebralNativeBootstrapResources -Inputs $inputs -Profile $Profile -ReleaseVersion $fixtureRelease
    if ($usePublishedVerifier) {
        $inputs.WithProfileInputs($Profile, [Action[Cerebral.NativeBootstrap.V1.NativeBootstrapInputs+ProfileInputs]]{
            param($held)
            [long]$managedBytes = [IO.FileInfo]::new($held.ManagedVerifier).Length
            [long]$innerBytes = [IO.FileInfo]::new($held.InnerInstaller).Length
            [long]$identityBytes = [IO.FileInfo]::new((Join-Path $held.OuterDirectory 'bootstrap-identity.json')).Length
            [long]$lowerBound = $managedBytes + $innerBytes + $identityBytes
            # Payload sum is only a lower bound: native code/alignment still
            # have to fit. Capture and final observation check the actual outer.
            Check ($managedBytes -eq $publishedVerifierBytes -and $innerBytes -gt 0 -and $identityBytes -gt 0 -and
                $lowerBound -lt 536870912) 'The held payload lower bound cannot fit the whole-outer limit.'
        })
    }
    $settled = $false
    $operation = Start-CerebralNativeBootstrapReviewOperation $owner $outerOperation
    do {
        $last = $owner.Observe([TimeSpan]::FromSeconds(20),[Threading.CancellationToken]::None)
        Check ($last.OperationId -eq $operation -and $last.Operation -ceq $outerOperation) 'Outer observation changed its actual operation/profile.'
        Write-PartialOriginalDiagnostic $last
        if ($last.State -ceq 'Unknown') { Write-Warning "The SAME $Profile outer compiler remains uncertain; retaining this host and all inputs." }
    } while ($last.State -in @('Unknown','Running'))
    $settled = $true
    Check ($last.State -ceq 'Completed' -and $last.ExitCode -eq 0) ("The ONE actual $Profile outer failed: "+$last.State+'/'+$last.ExitCode+"`n"+$last.Stdout+"`n"+$last.Stderr)
    Check (-not $last.StdoutTruncated -and -not $last.StderrTruncated) 'The actual outer compiler capture was truncated.'
    Save-CerebralNativeBootstrapReviewOutput $owner $outerOperation
    if (-not $OuterInspectionOnly) {
        Refuses { Save-CerebralNativeBootstrapReviewOutput $owner $outerOperation }
        Refuses { Start-CerebralNativeBootstrapReviewOperation $owner $outerOperation }
        Refuses { $inputs.RetainOuterOutput($Profile) }
    }
    # Authoring this coverage does not authorize a compiler-fixture rerun. When
    # Root selects the existing actual pipeline, inspection is over its captured
    # output only; generated images remain unexecuted and production-held.
    $script:outerObservation = $null
    Invoke-CerebralNativeOuterStructuralInspection -Owner $owner -Profile $Profile -ReleaseVersion $fixtureRelease -Inspect `
        ([Action[Cerebral.NativeBootstrap.V1.NativeBootstrapInputs+StructuralInspection]]{
            param($observation)
            $observation.RequireCurrent(); $script:outerObservation = $observation
            Check ($observation.Profile -ceq $Profile -and $observation.ReleaseVersion -ceq $fixtureRelease -and
                $observation.ManagedVerifierSha256 -ceq $inputs.GetManagedSha256($Profile) -and
                $observation.Machine -ceq $(if ($Profile -ceq 'Main') { 'AMD64' } else { 'I386' })) 'Actual captured outer inspection lost its profile/input pairing.'
            if ($usePublishedVerifier) {
                [long]$resources = $observation.ManagedVerifierLength + $observation.InnerInstallerLength + $observation.IdentityLength
                Check ($observation.ManagedVerifierLength -eq $publishedVerifierBytes -and
                    $observation.ManagedVerifierSha256 -ceq $publishedVerifierSha -and
                    $observation.Length -ge $resources -and $observation.Length -le 536870912) "The captured outer did not retain the actual $Profile payload within its aggregate limit."
            }
            Refuses { $owner.Dispose() }
        })
    Refuses { $script:outerObservation.RequireCurrent() }
    $releaseFailure = $null
    try {
        $owner.WithOuterInspection($Profile,'wrong-release',[Action[Cerebral.NativeBootstrap.V1.NativeBootstrapInputs+StructuralInspection]]{
            param($o) throw 'A mismatched release reached the inspection callback.'
        })
    } catch { $releaseFailure = $_.Exception }
    while ($null -ne $releaseFailure -and $null -ne $releaseFailure.InnerException) { $releaseFailure = $releaseFailure.InnerException }
    Check ($null -ne $releaseFailure -and $releaseFailure.GetType() -eq [IO.InvalidDataException] -and
        $releaseFailure.Message -ceq 'The held native outer has invalid or ambiguous PE/bootstrap resources.') 'Release mismatch was not refused by the exact structural parser boundary.'
    # These assertions are authored for ONE future admitted original lineage;
    # prior Main109/Worker109 owners and artifacts are never reopened/reused.
    $opposite=if($Profile -ceq 'Main'){'Worker'}else{'Main'}
    Refuses { Invoke-OwnerCandidateMethod $owner CreateCapturedCandidate ([object[]]@($opposite,$fixtureRelease)) }
    Refuses { Invoke-OwnerCandidateMethod $inputs CreateCompilerOwnedCandidate ([object[]]@([object]::new(),$Profile,$fixtureRelease)) }
    $candidateAttempted=$true
    $candidate=Invoke-OwnerCandidateMethod $owner CreateCapturedCandidate ([object[]]@($Profile,$fixtureRelease))
    Check ([object]::ReferenceEquals($candidate,(Invoke-OwnerCandidateMethod $owner FindCapturedCandidate ([object[]]@($Profile))))) 'Actual owner lookup lost its original candidate.'
    Refuses { $owner.Dispose() }
    Refuses { $inputs.Dispose() }
    Refuses { Invoke-OwnerCandidateMethod $inputs ReleaseCompilerOwner ([object[]]@($owner)) }
    Refuses { Start-CerebralNativeBootstrapReviewOperation $owner $otherGuardOperation }
    Refuses { Invoke-OwnerCandidateMethod $owner CreateCapturedCandidate ([object[]]@($Profile,$fixtureRelease)) }
    Refuses { Invoke-OwnerCandidateMethod $owner WithCapturedCandidateInspection ([object[]]@($Profile,'wrong-release',[Action[object]]{param($o) throw 'Wrong release reached candidate borrow.'})) }
    Add-SyntheticCandidateTail $candidate
    $script:finalCandidateObservation=$null
    Invoke-OwnerCandidateMethod $owner WithCapturedCandidateInspection ([object[]]@($Profile,$fixtureRelease,[Action[object]]{
        param($observation)
        $observation.RequireCurrent(); $script:finalCandidateObservation=$observation
        $null=Invoke-OwnerCandidateMethod $observation WithReadOnlyFile ([object[]]@([Action[Microsoft.Win32.SafeHandles.SafeFileHandle]]{
            param($handle)
            Check (-not $handle.IsInvalid -and -not $handle.IsClosed) 'Actual owner final borrow lost its retained read-only handle.'
            $script:closedOwnerBorrow=$handle
            $handle.Dispose()
            $observation.RequireCurrent()
            RefusesCandidateSharing { $s=[IO.File]::Open($candidate.CandidatePath,[IO.FileMode]::Open,[IO.FileAccess]::Write,[IO.FileShare]::ReadWrite);$s.Dispose() }
            RefusesCandidateSharing { [IO.File]::Move($candidate.CandidatePath,$candidate.CandidatePath+'.moved') }
            Refuses { $owner.Dispose() }
            Refuses { $candidate.Dispose() }
        }))
        Check $script:closedOwnerBorrow.IsClosed 'Callback-disposed owner borrower stayed open.'
        $null=Invoke-OwnerCandidateMethod $observation WithReadOnlyFile ([object[]]@([Action[Microsoft.Win32.SafeHandles.SafeFileHandle]]{
            param($handle)
            Check (-not $handle.IsClosed -and -not $handle.IsInvalid) 'Actual owner live observation could not acquire a fresh separate reader.'
            $script:expiredOwnerBorrow=$handle
        }))
        Check $script:expiredOwnerBorrow.IsClosed 'Owner borrower escaped callback closure.'
        $borrowFailure=$null
        try {
            Invoke-OwnerCandidateMethod $observation WithReadOnlyFile ([object[]]@([Action[Microsoft.Win32.SafeHandles.SafeFileHandle]]{
                param($handle)
                $handle.Dispose()
                throw [IO.InvalidDataException]::new('actual owner fixture disposed its separate borrower')
            }))
        } catch {$borrowFailure=$_.Exception}
        while($null -ne $borrowFailure -and $null -ne $borrowFailure.InnerException){$borrowFailure=$borrowFailure.InnerException}
        Check ($borrowFailure -is [IO.InvalidDataException]) 'Borrower callback failure was lost or replaced.'
        $observation.RequireCurrent()
        RefusesCandidateSharing { $s=[IO.File]::Open($candidate.CandidatePath,[IO.FileMode]::Open,[IO.FileAccess]::Write,[IO.FileShare]::ReadWrite);$s.Dispose() }
        RefusesCandidateSharing { [IO.File]::Move($candidate.CandidatePath,$candidate.CandidatePath+'.moved') }
        Check (@($observation.GetType().GetProperties().Name|Where-Object{$_ -in @('Signed','Trusted','ProductionQualified')}).Count -eq 0) 'Mechanical candidate acquired a trust flag.'
    }))
    Refuses { $script:finalCandidateObservation.RequireCurrent() }
    Refuses { Invoke-OwnerCandidateMethod $script:finalCandidateObservation WithReadOnlyFile ([object[]]@([Action[Microsoft.Win32.SafeHandles.SafeFileHandle]]{param($h) throw 'Expired handle borrow ran.'})) }
    Refuses { Invoke-OwnerCandidateMethod $owner WithCapturedCandidateInspection ([object[]]@($Profile,$fixtureRelease,[Action[object]]{param($o)})) }
    $candidate.Dispose()
    Refuses { Invoke-OwnerCandidateMethod $owner CreateCapturedCandidate ([object[]]@($Profile,$fixtureRelease)) }
}
catch { $primary = $_.Exception }
finally {
    # A failed assertion must not throw out of pwsh -File while an original
    # child/descendant/drain is active or Unknown. Never kill or start another.
    if ($null -ne $owner -and $startEntered -and -not $settled) {
        while (-not $settled -and -not $ownerClosed) {
            try {
                $actual = $owner.Observe([TimeSpan]::FromSeconds(20),[Threading.CancellationToken]::None)
                Write-PartialOriginalDiagnostic $actual
                $settled = $actual.State -in @('Completed','CaptureFailed','NeverStarted','PreparationFailed')
            }
            catch {
                # Dispose independently consults actual owned-process terminal
                # state. Success here can only be pre-dispatch or terminal.
                try { $owner.Dispose(); $ownerClosed = $true } catch {
                    Write-Warning 'The original owner cannot settle yet; preserving host, handles and workspace.'
                    Start-Sleep -Seconds 1
                }
            }
        }
    }
    # Same candidate recovery/explicit mechanical abandonment only. If closing
    # its writer-excluding custody is uncertain, retain this foreground; do not
    # discard the original owner/input seal or start a replacement candidate.
    if($candidateAttempted -and $null -ne $owner -and -not $ownerClosed){
        while($null -eq $candidate){
            try{$candidate=Invoke-OwnerCandidateMethod $owner FindCapturedCandidate ([object[]]@($Profile));break}
            catch{Write-Warning 'Original candidate lookup is uncertain; retaining the same owner.';Start-Sleep -Seconds 1}
        }
        if($null -ne $candidate){
            while($true){
                try{$candidate.Dispose();break}
                catch{Write-Warning 'Original candidate cannot release yet; retaining its same handles.';Start-Sleep -Seconds 1}
            }
        }
    }
    $errors = [Collections.Generic.List[Exception]]::new()
    if ($null -ne $owner -and -not $ownerClosed) { try { $owner.Dispose() } catch { $errors.Add($_.Exception) } }
    if ($null -ne $inputs) { try { $inputs.Dispose() } catch { $errors.Add($_.Exception) } }
    if ($errors.Count -ne 0) {
        if ($null -ne $primary) { $errors.Insert(0,$primary) }
        throw [AggregateException]::new('Preserve compiler workspace and original failure; release failed.', $errors)
    }
}
if ($null -ne $primary) { throw $primary }
$mode = if ($OuterInspectionOnly) { "$Profile outer inspection only" } else { 'full profile controls' }
$otherProfile = if ($Profile -ceq 'Main') { 'Worker' } else { 'Main' }
$verifierEvidence = if ($usePublishedVerifier) { "actual unsigned $Profile verifier retained and embedded; inert $otherProfile pair" } else { 'inert verifier' }
Write-Output "NativeBootstrapCompilerOwner.Tests PASS ($checks checks; $mode; ONE actual ordinary generic $Profile guard/inner/outer pipeline; $verifierEvidence; mechanical candidate with synthetic certificate data only, no signer; generated images NEVER executed; other profile not executed in this run; outputs preserved at $Workspace)"
