Set-StrictMode -Version Latest

# SOURCE ADAPTATION / INCOMPLETE PRODUCER. Import and pure profile declarations
# invoke no child. Explicit review-owner operations below may start a fixed
# compiler; they never sign, publish or execute its generated images.
# The reviewed caller must compile NativeBootstrapInputs
# together with existing SharedInstallerPublication/v1/Pegasus.DirectoryIdentity.cs.
# Do not silently Add-Type code or substitute a DTO/type-name as input authority.
$script:NativeSource = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\tools\SharedInstallerNative\v1'))

function Get-CerebralNativeBootstrapProfile {
    [CmdletBinding()]
    param([Parameter(Mandatory)][ValidateSet('Main','Worker', IgnoreCase=$false)][string]$Profile)
    if ($Profile -ceq 'Main') {
        return [pscustomobject]@{
            Profile='Main'; ProductRole='cerebral'; WireRole=2
            ManagedProject='src/Cerebral.SetupBootstrap/Cerebral.SetupBootstrap.csproj'
            ManagedRuntimeIdentifier='win-x64'; GuardPlatform='Win32'; GuardCharset='Unicode'; OuterPlatform='x64'
            OuterName='Cerebral-Setup.exe'; NativeProductProfile='Main'; ProductionQualified=$false
        }
    }
    return [pscustomobject]@{
        Profile='Worker'; ProductRole='cerebral'; WireRole=2
        ManagedProject='src/Cerebral.WorkerSetupBootstrap/Cerebral.WorkerSetupBootstrap.csproj'
        ManagedRuntimeIdentifier='win-x86'; GuardPlatform='Win32'; GuardCharset='Unicode'; OuterPlatform='Win32'
        OuterName='Cerebral-Worker-Setup.exe'; NativeProductProfile='Worker'; ProductionQualified=$false
    }
}

function Open-CerebralNativeBootstrapInputs {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$Workspace,
        [Parameter(Mandatory)][string]$MainVerifier,
        [Parameter(Mandatory)][string]$WorkerVerifier
    )
    # Fixed pre-existing workspace children: main/{guard,outer}, worker/{guard,outer}.
    # Opening these retains native namespace continuity, not ACL/toolchain trust.
    return [Cerebral.NativeBootstrap.V1.NativeBootstrapInputs]::OpenPair($Workspace, $MainVerifier, $WorkerVerifier)
}

function New-CerebralNativeBootstrapGuardHeader {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][object]$Inputs,
        [Parameter(Mandatory)][ValidateSet('Main','Worker', IgnoreCase=$false)][string]$Profile
    )
    # Resolve the exact sealed owner only on this explicitly selected action;
    # pure profile declarations remain importable without loading a helper.
    [Cerebral.NativeBootstrap.V1.NativeBootstrapInputs]$owner = $Inputs
    $owner.WithProfileInputs($Profile, [Action[Cerebral.NativeBootstrap.V1.NativeBootstrapInputs+ProfileInputs]]{
        param($held)
        $rendered = & (Join-Path $script:NativeSource 'New-PegasusManagedGuardHeader.ps1') `
            -ProductRole cerebral -ManagedVerifier $held.ManagedVerifier `
            -OutputHeader (Join-Path $held.GuardDirectory 'PegasusGuardIdentity.generated.h') -RenderOnly
        $owner.CreateGuardHeader($Profile, $rendered.HeaderText)
    })
}

function New-CerebralNativeBootstrapResources {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][object]$Inputs,
        [Parameter(Mandatory)][ValidateSet('Main','Worker', IgnoreCase=$false)][string]$Profile,
        [Parameter(Mandatory)][ValidatePattern('^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$')][string]$ReleaseVersion
    )
    [Cerebral.NativeBootstrap.V1.NativeBootstrapInputs]$owner = $Inputs
    $owner.WithProfileInputs($Profile, [Action[Cerebral.NativeBootstrap.V1.NativeBootstrapInputs+ProfileInputs]]{
        param($held)
        $rendered = & (Join-Path $script:NativeSource 'New-PegasusBootstrapResources.ps1') `
            -ProductRole cerebral -ReleaseVersion $ReleaseVersion -ManagedVerifier $held.ManagedVerifier `
            -InnerInstaller $held.InnerInstaller -OutputDirectory $held.OuterDirectory -RenderOnly
        $owner.CreateResources($Profile, $rendered.IdentityText, $rendered.HeaderText, $rendered.ResourceScriptText)
    })
}

function Open-CerebralNativeBootstrapCompilerOwner {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][object]$Inputs,
        [Parameter(Mandatory)][string]$ProjectRoot,
        [switch]$MainInner
    )
    if ($MainInner.IsPresent) {
        return [Cerebral.NativeBootstrap.V1.NativeBootstrapCompilerOwner]::OpenMainReview(
            [Cerebral.NativeBootstrap.V1.NativeBootstrapInputs]$Inputs, $ProjectRoot)
    }
    return [Cerebral.NativeBootstrap.V1.NativeBootstrapCompilerOwner]::OpenReview(
        [Cerebral.NativeBootstrap.V1.NativeBootstrapInputs]$Inputs, $ProjectRoot)
}

function Start-CerebralNativeBootstrapReviewOperation {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][object]$Owner,
        [Parameter(Mandatory)][ValidateSet('MainGuard','WorkerGuard','MainInner','WorkerInner','MainOuter','WorkerOuter', IgnoreCase=$false)][string]$Operation
    )
    [Cerebral.NativeBootstrap.V1.NativeBootstrapCompilerOwner]$fixed = $Owner
    switch -CaseSensitive ($Operation) {
        'MainGuard' { return $fixed.StartMainGuard() }
        'WorkerGuard' { return $fixed.StartWorkerGuard() }
        'MainInner' { return $fixed.StartMainInner() }
        'WorkerInner' { return $fixed.StartWorkerInner() }
        'MainOuter' { return $fixed.StartMainOuter() }
        'WorkerOuter' { return $fixed.StartWorkerOuter() }
        default { throw 'The fixed native review operation is unknown.' }
    }
}

function Get-CerebralNativeBootstrapReviewObservation {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][object]$Owner,
        [ValidateRange(1,3600)][int]$SoftDeadlineSeconds = 20,
        [Threading.CancellationToken]$CancellationToken = [Threading.CancellationToken]::None
    )
    return ([Cerebral.NativeBootstrap.V1.NativeBootstrapCompilerOwner]$Owner).Observe(
        [TimeSpan]::FromSeconds($SoftDeadlineSeconds), $CancellationToken)
}

function Save-CerebralNativeBootstrapReviewOutput {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][object]$Owner,
        [Parameter(Mandatory)][ValidateSet('MainGuard','WorkerGuard','MainInner','WorkerInner','MainOuter','WorkerOuter', IgnoreCase=$false)][string]$Operation
    )
    [Cerebral.NativeBootstrap.V1.NativeBootstrapCompilerOwner]$fixed = $Owner
    switch -CaseSensitive ($Operation) {
        'MainGuard' { $fixed.CaptureMainGuard(); return }
        'WorkerGuard' { $fixed.CaptureWorkerGuard(); return }
        'MainInner' { $fixed.CaptureMainInner(); return }
        'WorkerInner' { $fixed.CaptureWorkerInner(); return }
        'MainOuter' { $fixed.CaptureMainOuter(); return }
        'WorkerOuter' { $fixed.CaptureWorkerOuter(); return }
        default { throw 'The fixed native review operation is unknown.' }
    }
}

# This opt-in surface is review-only, never called by public build.ps1.
# Cancellation/deadline means retain/reobserve in the SAME live host; throwing
# out of pwsh -File is not settlement. No image execution or publication API.
function Invoke-CerebralNativeOuterStructuralInspection {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][object]$Owner,
        [Parameter(Mandatory)][ValidateSet('Main','Worker', IgnoreCase=$false)][string]$Profile,
        [Parameter(Mandatory)][ValidatePattern('^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$')][string]$ReleaseVersion,
        [Parameter(Mandatory)][object]$Inspect
    )
    # Resolve types only on this explicit action. Import/profile declarations
    # still compile or execute nothing. The callback must be synchronous.
    [Cerebral.NativeBootstrap.V1.NativeBootstrapCompilerOwner]$fixed = $Owner
    [Action[Cerebral.NativeBootstrap.V1.NativeBootstrapInputs+StructuralInspection]]$callback = $Inspect
    $fixed.WithOuterInspection($Profile, $ReleaseVersion, $callback)
}

# The three public producer refusals remain the release boundary.
Export-ModuleMember -Function Get-CerebralNativeBootstrapProfile,Open-CerebralNativeBootstrapInputs,New-CerebralNativeBootstrapGuardHeader,New-CerebralNativeBootstrapResources,Open-CerebralNativeBootstrapCompilerOwner,Start-CerebralNativeBootstrapReviewOperation,Get-CerebralNativeBootstrapReviewObservation,Save-CerebralNativeBootstrapReviewOutput,Invoke-CerebralNativeOuterStructuralInspection
