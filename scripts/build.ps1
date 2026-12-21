[CmdletBinding()]
param(
    [ValidateSet('Release','Debug')][string]$Configuration = 'Release',
    [switch]$Publish,
    [switch]$Installer,
    [switch]$SkipAcceptance,
    [switch]$SkipPublish,
    [switch]$WindowsOnly,
    [switch]$DesktopOnly,
    [switch]$Offline,
    [string]$IsolatedPublishRoot,
    [string]$ConversationCompanionRoot,
    [string]$DotnetExecutable,
    [string]$NsisCompiler,
    [string]$MainBootstrapGuardDirectory,
    [string]$MainBootstrapGuardSha256,
    [string]$WorkerBootstrapGuardDirectory,
    [string]$WorkerBootstrapGuardSha256,
    [string]$LlamaRuntimeDirectory,
    [string]$LinuxArm64LlamaRuntimeDirectory,
    [string]$StarterModelPath,
    [string]$StarterVisionProjectorPath,
    [switch]$ExcludeStarterModel,
    [string]$StarterModelManifest,
    [string]$CortexInstallerPath,
    [switch]$SignWindows,
    [ValidateSet('Pipe','Release')][string]$SigningScope = 'Pipe',
    [string]$SigningModule,
    [string]$SigningTrustBundleRoot,
    [string]$PublisherThumbprint,
    [string]$SigningProvider = 'Microsoft Software Key Storage Provider'
)
$ErrorActionPreference = 'Stop'
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$deployRoot = Join-Path $projectRoot 'deploy'
function Resolve-IsolatedPublishRoot {
    param(
        [string]$Candidate, [string]$ProjectRoot, [string]$Configuration,
        [switch]$Publish, [switch]$Installer, [switch]$SkipPublish,
        [switch]$DesktopOnly, [switch]$WindowsOnly, [switch]$SignWindows
    )
    # This mode prepares unsigned payload data. It never grants kit or launch admission.
    if ($Configuration -cne 'Release' -or -not $Publish -or $Installer -or $SkipPublish -or
        $WindowsOnly -or $SignWindows) {
        throw '-IsolatedPublishRoot requires unsigned Release -Publish, optionally -DesktopOnly, without installer, skip, WindowsOnly, or signing.'
    }
    if ([string]::IsNullOrWhiteSpace($Candidate) -or -not [IO.Path]::IsPathFullyQualified($Candidate)) {
        throw '-IsolatedPublishRoot must be an absolute new direct child of the workspace build directory.'
    }
    $canonical = [IO.Path]::GetFullPath($Candidate)
    $buildRoot = [IO.Path]::GetFullPath((Join-Path $ProjectRoot 'build'))
    $parent = [IO.Path]::GetDirectoryName($canonical)
    if ($canonical -cne $Candidate -or $null -eq $parent -or
        -not $parent.Equals($buildRoot, [StringComparison]::OrdinalIgnoreCase)) {
        throw '-IsolatedPublishRoot must use its canonical direct-child spelling under the workspace build directory.'
    }
    $leaf = [IO.Path]::GetFileName($canonical)
    if ($leaf -cnotmatch '^[A-Za-z0-9][A-Za-z0-9._-]{0,95}$' -or $leaf.EndsWith('.') -or
        $leaf -match '^(?i:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\.|$)') {
        throw '-IsolatedPublishRoot requires one ordinary directory name.'
    }
    for ($cursor = $buildRoot; $null -ne $cursor; $cursor = [IO.Path]::GetDirectoryName($cursor)) {
        $attributes = [IO.File]::GetAttributes($cursor)
        if (($attributes -band [IO.FileAttributes]::Directory) -eq 0 -or
            ($attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw '-IsolatedPublishRoot requires a plain existing build parent and plain ancestors.'
        }
    }
    try {
        # Literal Get-Item also observes an existing link whose target is absent.
        $null = Get-Item -LiteralPath $canonical -Force -ErrorAction Stop
        throw '-IsolatedPublishRoot must not already exist.'
    } catch [System.Management.Automation.ItemNotFoundException] {
        # Missing is the only accepted leaf state; later publication must re-admit its bytes.
    }
    return $canonical
}
# Review infrastructure only. The public -Installer gate below remains closed.
# The caller retains the exact live Inputs and CompilerOwner before its first
# stage. This function never opens, replaces, disposes or reconstructs either.
function Invoke-CerebralNativeOuterReviewPair {
    param(
        [Parameter(Mandatory)][object]$Inputs,
        [Parameter(Mandatory)][object]$CompilerOwner,
        [Parameter(Mandatory)][string]$ProfileModulePath,
        [Parameter(Mandatory)][string]$ReleaseVersion,
        [Parameter(Mandatory)][scriptblock]$InspectCapturedPair,
        [ValidateRange(1,3600)][int]$SoftDeadlineSeconds = 3600
    )
    if ($ReleaseVersion -cnotmatch '^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$' -or
        -not ('Cerebral.NativeBootstrap.V1.NativeBootstrapInputs' -as [type]) -or
        -not ('Cerebral.NativeBootstrap.V1.NativeBootstrapCompilerOwner' -as [type])) {
        throw 'The fixed native review helper and release are required before pair review.'
    }
    if ($Inputs -isnot [Cerebral.NativeBootstrap.V1.NativeBootstrapInputs] -or
        $CompilerOwner -isnot [Cerebral.NativeBootstrap.V1.NativeBootstrapCompilerOwner] -or
        -not [object]::ReferenceEquals(
            [Cerebral.NativeBootstrap.V1.NativeBootstrapCompilerOwner]::FindRetained($Inputs),$CompilerOwner)) {
        throw 'The original retained native input and compiler owner are required.'
    }
    $inputs = [Cerebral.NativeBootstrap.V1.NativeBootstrapInputs]$Inputs
    $owner = [Cerebral.NativeBootstrap.V1.NativeBootstrapCompilerOwner]$CompilerOwner
    if (-not [IO.Path]::IsPathFullyQualified($ProfileModulePath)) {
        throw 'The fixed native profile module path must be absolute.'
    }
    $profileModule = [IO.Path]::GetFullPath($ProfileModulePath)
    if ([IO.Path]::GetFileName($profileModule) -cne 'Cerebral.NativeBootstrapProfiles.psm1') {
        throw 'The fixed native profile module name changed.'
    }
    foreach ($name in @('New-CerebralNativeBootstrapGuardHeader','New-CerebralNativeBootstrapResources',
        'Start-CerebralNativeBootstrapReviewOperation','Get-CerebralNativeBootstrapReviewObservation',
        'Save-CerebralNativeBootstrapReviewOutput')) {
        $command = Get-Command -Name $name -CommandType Function -ErrorAction Stop
        if ($null -eq $command.Module -or $command.Module.Path -cne $profileModule) {
            throw 'The fixed native profile module must be imported by the reviewed caller.'
        }
    }
    foreach ($profile in @('Main','Worker')) {
        New-CerebralNativeBootstrapGuardHeader -Inputs $inputs -Profile $profile
        foreach ($kind in @('Guard','Inner','Outer')) {
            if ($kind -ceq 'Outer') {
                New-CerebralNativeBootstrapResources -Inputs $inputs -Profile $profile -ReleaseVersion $ReleaseVersion
            }
            $operation = $profile + $kind
            $id = Start-CerebralNativeBootstrapReviewOperation -Owner $owner -Operation $operation
            $observed = Get-CerebralNativeBootstrapReviewObservation -Owner $owner `
                -SoftDeadlineSeconds $SoftDeadlineSeconds
            if ($observed.OperationId -ne $id -or $observed.Operation -cne $operation -or
                $observed.State -cne 'Completed' -or $observed.ExitCode -ne 0 -or
                $observed.StdoutTruncated -or $observed.StderrTruncated -or
                $observed.StartError -ne 0 -or $null -ne $observed.StartCause -or
                $observed.CleanupErrors.Count -ne 0) {
                throw 'The original native compiler child is not confirmed completely successful.'
            }
            Save-CerebralNativeBootstrapReviewOutput -Owner $owner -Operation $operation
        }
    }
    # These borrows are sequential: Inputs refuses a second compiler entry
    # inside an active borrow. The returned scalars are review data only.
    $pair = [ordered]@{ ReviewOnly = $true; Main = $null; Worker = $null }
    foreach ($profile in @('Main','Worker')) {
        $selectedProfile = $profile
        $owner.WithOuterInspection($selectedProfile, $ReleaseVersion,
            [Action[Cerebral.NativeBootstrap.V1.NativeBootstrapInputs+StructuralInspection]]{
                param($observation)
                $observation.RequireCurrent()
                $pair[$selectedProfile] = [pscustomobject]@{
                    Profile = $observation.Profile; ReleaseVersion = $observation.ReleaseVersion
                    Machine = $observation.Machine; OuterPath = $observation.OuterPath
                    NativeFileIdentity = $observation.NativeFileIdentity
                    Length = $observation.Length; Sha256 = $observation.Sha256
                    ManagedVerifierLength = $observation.ManagedVerifierLength
                    ManagedVerifierSha256 = $observation.ManagedVerifierSha256
                    InnerInstallerLength = $observation.InnerInstallerLength
                    InnerInstallerSha256 = $observation.InnerInstallerSha256
                    IdentityLength = $observation.IdentityLength; IdentitySha256 = $observation.IdentitySha256
                }
            })
    }
    if ($null -eq $pair.Main -or $null -eq $pair.Worker) {
        throw 'The original native compiler owner did not observe both profile outers.'
    }
    $null = & $InspectCapturedPair ([pscustomobject]$pair)
    # Reinspect both original held objects after the caller's synchronous
    # review. Detached scalar metadata never becomes a final-byte grant.
    foreach ($profile in @('Main','Worker')) {
        $owner.WithOuterInspection($profile, $ReleaseVersion,
            [Action[Cerebral.NativeBootstrap.V1.NativeBootstrapInputs+StructuralInspection]]{
                param($observation) $observation.RequireCurrent()
            })
    }
    if (-not [object]::ReferenceEquals(
        [Cerebral.NativeBootstrap.V1.NativeBootstrapCompilerOwner]::FindRetained($inputs),$owner)) {
        throw 'The original retained native owner changed during pair review.'
    }
    # Caller-owned references remain live on success, refusal and ambiguity.
    # That SAME host must settle the original children and release them later.
}
$isolatedPublishSelected = $PSBoundParameters.ContainsKey('IsolatedPublishRoot')
if ($isolatedPublishSelected) {
    $deployRoot = Resolve-IsolatedPublishRoot -Candidate $IsolatedPublishRoot -ProjectRoot $projectRoot `
        -Configuration $Configuration -Publish:$Publish -Installer:$Installer -SkipPublish:$SkipPublish `
        -DesktopOnly:$DesktopOnly -WindowsOnly:$WindowsOnly -SignWindows:$SignWindows
}
$conversationCompanionSelected = $PSBoundParameters.ContainsKey('ConversationCompanionRoot')
if ($conversationCompanionSelected) {
    if (-not $isolatedPublishSelected -or -not $DesktopOnly) {
        throw '-ConversationCompanionRoot requires -IsolatedPublishRoot and the coherent x64 -DesktopOnly Release publish.'
    }
    $ConversationCompanionRoot = Resolve-IsolatedPublishRoot -Candidate $ConversationCompanionRoot -ProjectRoot $projectRoot `
        -Configuration $Configuration -Publish:$Publish -Installer:$Installer -SkipPublish:$SkipPublish `
        -DesktopOnly:$DesktopOnly -WindowsOnly:$WindowsOnly -SignWindows:$SignWindows
    if ($ConversationCompanionRoot.Equals($deployRoot, [StringComparison]::OrdinalIgnoreCase)) {
        throw '-ConversationCompanionRoot must be a distinct new build child.'
    }
}
if ($Installer) {
    # Main win-x64 and Worker win-x86 verifiers have different bytes. Each
    # needs its own verifier-pinned x86 Unicode guard, even with the same name.
    foreach ($guard in @(
        @{ Directory=$MainBootstrapGuardDirectory; Sha256=$MainBootstrapGuardSha256 },
        @{ Directory=$WorkerBootstrapGuardDirectory; Sha256=$WorkerBootstrapGuardSha256 }
    )) {
        if ([string]::IsNullOrWhiteSpace($guard.Directory) -or
            [string]::IsNullOrWhiteSpace($guard.Sha256) -or
            $guard.Sha256 -cnotmatch '^[0-9A-Fa-f]{64}$' -or
            -not [IO.Path]::IsPathFullyQualified($guard.Directory)) {
            throw '-Installer requires separate absolute -MainBootstrapGuardDirectory/-WorkerBootstrapGuardDirectory and exact matching Sha256 parameters.'
        }
        $directory = [IO.Path]::GetFullPath($guard.Directory)
        $guardDirectoryItem = Get-Item -LiteralPath $directory -ErrorAction Stop
        $guardPath = Join-Path $directory 'PegasusBootstrap.dll'
        $guardItem = Get-Item -LiteralPath $guardPath -ErrorAction Stop
        if (-not $guardDirectoryItem.PSIsContainer -or $guardItem.PSIsContainer -or
            ($guardDirectoryItem.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            ($guardItem.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            (Get-FileHash -LiteralPath $guardPath -Algorithm SHA256).Hash -cne $guard.Sha256.ToUpperInvariant()) {
            throw 'A declared x86 Unicode bootstrap guard does not match its exact file and SHA-256 pin.'
        }
    }
    $MainBootstrapGuardDirectory = [IO.Path]::GetFullPath($MainBootstrapGuardDirectory)
    $WorkerBootstrapGuardDirectory = [IO.Path]::GetFullPath($WorkerBootstrapGuardDirectory)
    if ($MainBootstrapGuardDirectory.Equals($WorkerBootstrapGuardDirectory, [StringComparison]::OrdinalIgnoreCase) -or
        $MainBootstrapGuardSha256.Equals($WorkerBootstrapGuardSha256, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Main and Worker require distinct verifier-pinned guard builds.'
    }
    # The guarded NSIS output is an inner coordinator. Until the native outer
    # resource/signing pipeline is bound, never publish it as Cerebral-Setup.exe.
    throw 'The native outer bootstrap pipeline is incomplete; -Installer cannot publish an inner NSIS binary.'
}
# Local in-place updates need only the installed Windows applications. Keep the
# same payload destination without building standalone Workers or an installer.
if ($DesktopOnly -and (-not $Publish -or $Installer -or $SkipPublish)) {
    throw '-DesktopOnly requires -Publish and cannot be combined with -Installer or -SkipPublish.'
}
if ([string]::IsNullOrWhiteSpace($StarterModelManifest)) {
    $StarterModelManifest = Join-Path $projectRoot 'setup\starter-model.json'
}

if (-not $DotnetExecutable) {
    $dotnetCommand = Get-Command dotnet -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($dotnetCommand) {
        $DotnetExecutable = $dotnetCommand.Source
    } else {
        $programFiles = [Environment]::GetFolderPath([Environment+SpecialFolder]::ProgramFiles)
        $installedDotnet = Join-Path $programFiles 'dotnet\dotnet.exe'
        if (Test-Path -LiteralPath $installedDotnet -PathType Leaf) { $DotnetExecutable = $installedDotnet }
    }
}
if (-not $DotnetExecutable -or -not [IO.Path]::IsPathFullyQualified($DotnetExecutable) -or
    -not (Test-Path -LiteralPath $DotnetExecutable -PathType Leaf)) {
    throw 'Could not locate dotnet. Supply -DotnetExecutable with an existing absolute dotnet executable path.'
}
$DotnetExecutable = [IO.Path]::GetFullPath($DotnetExecutable)

function Invoke-Checked([string]$Executable, [string[]]$Arguments) {
    $start = [Diagnostics.ProcessStartInfo]::new($Executable)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    foreach ($argument in $Arguments) { $start.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::Start($start)
    try {
        $output = $process.StandardOutput.ReadToEndAsync()
        $errorOutput = $process.StandardError.ReadToEndAsync()
        $process.WaitForExit()
        $stdout = $output.GetAwaiter().GetResult()
        $stderr = $errorOutput.GetAwaiter().GetResult()
        if ($stdout) { Write-Host $stdout.TrimEnd() }
        if ($stderr) { Write-Warning $stderr.TrimEnd() }
        if ($process.ExitCode -ne 0) {
            throw "$Executable failed with exit code $($process.ExitCode). Review the failed action. The fixed Windows payload is replaced only after all application publishes and layout checks succeed."
        }
    } finally { $process.Dispose() }
}

function Copy-LlamaRuntime([string]$SourceDirectory, [string]$DestinationDirectory) {
    if ([string]::IsNullOrWhiteSpace($SourceDirectory)) {
        $SourceDirectory = Join-Path $projectRoot '.runtime\llama'
    }
    if (-not [IO.Path]::IsPathFullyQualified($SourceDirectory)) {
        $SourceDirectory = Join-Path $projectRoot $SourceDirectory
    }
    $SourceDirectory = [IO.Path]::GetFullPath($SourceDirectory)
    if (-not (Test-Path -LiteralPath $SourceDirectory -PathType Container)) {
        throw "The Windows llama.cpp runtime was not found at $SourceDirectory. Supply -LlamaRuntimeDirectory with the extracted runtime folder."
    }

    # llama.cpp selects the best CPU backend at runtime, while the CUDA backend
    # loads its companion libraries from the same folder. Keep that shared DLL
    # set together and omit unrelated sample, benchmark and conversion programs.
    $required = @(
        'llama-server.exe',
        'llama-server-impl.dll',
        'llama-common.dll',
        'llama.dll',
        'ggml.dll',
        'ggml-base.dll',
        'ggml-cuda.dll',
        'cublas64_13.dll',
        'cublasLt64_13.dll',
        'cudart64_13.dll',
        'llama-fit-params.exe',
        'llama-fit-params-impl.dll',
        'libomp.dll',
        'LICENSE-LLVM-OpenMP'
    )
    foreach ($name in $required) {
        if (-not (Test-Path -LiteralPath (Join-Path $SourceDirectory $name) -PathType Leaf)) {
            throw "The llama.cpp runtime is incomplete: $name is missing from $SourceDirectory."
        }
    }

    New-Item -ItemType Directory -Path $DestinationDirectory -Force | Out-Null
    foreach ($file in Get-ChildItem -LiteralPath $SourceDirectory -File -Filter '*.dll') {
        Copy-Item -LiteralPath $file.FullName -Destination (Join-Path $DestinationDirectory $file.Name) -Force
    }
    foreach ($name in @('llama-server.exe','llama-fit-params.exe','LICENSE-LLVM-OpenMP')) {
        Copy-Item -LiteralPath (Join-Path $SourceDirectory $name) -Destination (Join-Path $DestinationDirectory $name) -Force
    }
}

function Copy-LinuxArm64LlamaRuntime([string]$SourceDirectory, [string]$DestinationDirectory) {
    if ([string]::IsNullOrWhiteSpace($SourceDirectory)) {
        $SourceDirectory = Join-Path $projectRoot '.runtime\llama-linux-arm64'
    }
    if (-not [IO.Path]::IsPathFullyQualified($SourceDirectory)) {
        $SourceDirectory = Join-Path $projectRoot $SourceDirectory
    }
    $SourceDirectory = [IO.Path]::GetFullPath($SourceDirectory)
    if (-not (Test-Path -LiteralPath $SourceDirectory -PathType Container)) {
        throw "The Linux ARM64 llama.cpp runtime was not found at $SourceDirectory. Supply -LinuxArm64LlamaRuntimeDirectory with the verified runtime folder built for the target host."
    }

    foreach ($name in @('llama-server','llama-fit-params','LICENSE')) {
        if (-not (Test-Path -LiteralPath (Join-Path $SourceDirectory $name) -PathType Leaf)) {
            throw "The Linux ARM64 llama.cpp runtime is incomplete: $name is missing from $SourceDirectory."
        }
    }
    $libraries = @(Get-ChildItem -LiteralPath $SourceDirectory -File | Where-Object Name -Match '\.so($|\.)')
    foreach ($prefix in @('libggml','libllama','libmtmd')) {
        if (-not $libraries.Where({ $_.Name.StartsWith($prefix, [StringComparison]::Ordinal) }, 'First')) {
            throw "The Linux ARM64 llama.cpp runtime is incomplete: no $prefix shared library was found in $SourceDirectory."
        }
    }

    New-Item -ItemType Directory -Path $DestinationDirectory -Force | Out-Null
    foreach ($name in @('llama-server','llama-fit-params','LICENSE')) {
        Copy-Item -LiteralPath (Join-Path $SourceDirectory $name) -Destination (Join-Path $DestinationDirectory $name) -Force
    }
    foreach ($file in Get-ChildItem -LiteralPath $SourceDirectory -File | Where-Object Name -Match '\.so($|\.)') {
        Copy-Item -LiteralPath $file.FullName -Destination (Join-Path $DestinationDirectory $file.Name) -Force
    }
}

function Convert-CortexReleaseVersion([string]$Value) {
    if ($Value -notmatch '^(?<major>[0-9]+)\.(?<year>[0-9]{4})\.(?<month>[0-9]{2})\.(?<day>[0-9]{2})\.(?<hour>[0-9]{2})\.(?<minute>[0-9]{2})\.(?<revision>[A-D])$') {
        throw "The Cortex release version is invalid: $Value"
    }
    return @(
        [int]$Matches.major, [int]$Matches.year, [int]$Matches.month,
        [int]$Matches.day, [int]$Matches.hour, [int]$Matches.minute,
        [int][char]$Matches.revision
    )
}

function Compare-CortexReleaseVersion([string]$Left, [string]$Right) {
    $leftParts = Convert-CortexReleaseVersion $Left
    $rightParts = Convert-CortexReleaseVersion $Right
    for ($index = 0; $index -lt $leftParts.Count; $index++) {
        if ($leftParts[$index] -lt $rightParts[$index]) { return -1 }
        if ($leftParts[$index] -gt $rightParts[$index]) { return 1 }
    }
    return 0
}

function Assert-CorePluginIsolation([string]$ApplicationDirectory) {
    foreach ($relative in @('desktop-plugin.json','service-plugin.json','Plugins\\Desktop','Plugins\\Service')) {
        $path = Join-Path $ApplicationDirectory $relative
        if (Test-Path -LiteralPath $path) {
            throw "Core output contains a component payload: $path. Build and package components separately."
        }
    }
}

function Merge-PublishedApplication([string]$SourceDirectory, [string]$DestinationDirectory, [string]$ProgramRoot) {
    $source = [IO.Path]::GetFullPath($SourceDirectory)
    $destination = [IO.Path]::GetFullPath($DestinationDirectory)
    if (-not (Test-Path -LiteralPath $source -PathType Container)) {
        throw "Published application directory is missing: $source"
    }
    [IO.Directory]::CreateDirectory($destination) | Out-Null
    foreach ($file in Get-ChildItem -LiteralPath $source -File -Recurse | Sort-Object FullName) {
        $relative = [IO.Path]::GetRelativePath($source, $file.FullName)
        $targetRoot = if ($relative.StartsWith('Plugins\', [StringComparison]::OrdinalIgnoreCase)) { $ProgramRoot } else { $destination }
        $target = [IO.Path]::GetFullPath((Join-Path $targetRoot $relative))
        if (-not $target.StartsWith([IO.Path]::GetFullPath($ProgramRoot).TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
            throw "Published file escaped the merged application directory: $relative"
        }
        [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target)) | Out-Null
        if (Test-Path -LiteralPath $target -PathType Leaf) {
            $existing = Get-Item -LiteralPath $target
            if ($existing.Length -ne $file.Length -or
                (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -cne
                (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash) {
                throw "Published applications contain different files at the shared path '$relative'. Give the app-specific file a unique name or keep it inside its plugin ID directory."
            }
            continue
        }
        Copy-Item -LiteralPath $file.FullName -Destination $target
    }
}

function Initialize-HostSqlitePackagingGate([string]$ProjectRoot) {
    if ('Cerebral.Worker.HostSqlitePackagingCohort' -as [type]) { throw 'A packaging cohort type was loaded before its fixed source admission.' }
    $sourceRows = @(
        @{ Path=(Join-Path $ProjectRoot 'src\Cerebral.Worker\HostSqliteProfileAdmission.cs'); Bytes=7997; Sha='8f51ddfb8c3d90b1522f2b3342be9b2ef5c171cd65f206e0a3fa943b56c58cbc' },
        @{ Path=(Join-Path $ProjectRoot 'src\Cerebral.Worker\HostPhysicalResourceCustody.cs'); Bytes=29664; Sha='c21236ed45a006da24e6fc9ced58a1a8f83492d8e1a7bc8942fd0c1c7f0df4b9' },
        @{ Path=(Join-Path $ProjectRoot 'src\Cerebral.Core\CanonicalLocalPathValidation.cs'); Bytes=1844; Sha='fa30535bc4779dba8e0ef4323df18e154a0695ef4f5e168c50429f00c7dbcdc1' }
    )
    $sourceStreams = [Collections.Generic.List[IO.FileStream]]::new()
    $primary = $null
    $cleanup = [Collections.Generic.List[Exception]]::new()
    try {
        foreach ($row in $sourceRows) {
            $item = Get-Item -LiteralPath $row.Path -Force -ErrorAction Stop
            if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                -not [string]::IsNullOrEmpty([string]$item.LinkType)) { throw 'A packaging admission source is not an ordinary file.' }
            $sourceInput = [IO.FileStream]::new($row.Path,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
            $sourceStreams.Add($sourceInput)
            if ($sourceInput.Length -ne $row.Bytes -or
                [Convert]::ToHexStringLower([Security.Cryptography.SHA256]::HashData($sourceInput)) -cne $row.Sha) {
                throw 'A shared packaging admission source differs from its fixed bytes.'
            }
            $sourceInput.Position = 0
        }
        $usingLines = [Collections.Generic.SortedSet[string]]::new([StringComparer]::Ordinal)
        $compilerBodies = [Collections.Generic.List[string]]::new()
        $expectedNamespaces = @('Cerebral.Worker','Cerebral.Worker','Cerebral.Core')
        $strictUtf8 = [Text.UTF8Encoding]::new($false,$true)
        foreach ($index in 0..2) {
            $sourceInput = $sourceStreams[$index]
            $sourceInput.Position = 0
            $originalBytes = [byte[]]::new([int]$sourceInput.Length)
            $sourceInput.ReadExactly($originalBytes)
            $sourceInput.Position = 0
            $sourceText = $strictUtf8.GetString($originalBytes)
            if ([Convert]::ToHexString($originalBytes) -cne [Convert]::ToHexString($strictUtf8.GetBytes($sourceText))) {
                throw 'A held packaging source failed strict UTF-8 roundtrip.'
            }
            $header = [regex]::Match($sourceText,
                '\A(?<imports>(?:using [A-Za-z][A-Za-z0-9_.]*;\n)+)\nnamespace (?<space>Cerebral.Worker|Cerebral.Core);\n\n(?<body>[\s\S]*)\z')
            if (-not $header.Success -or $header.Groups['space'].Value -cne $expectedNamespaces[$index] -or
                -not $header.Groups['body'].Value.EndsWith("`n",[StringComparison]::Ordinal)) {
                throw 'A fixed file-scoped source header differs from its checked form.'
            }
            foreach ($line in $header.Groups['imports'].Value.Split([char]10)) {
                if ($line.Length) { $null = $usingLines.Add($line) }
            }
            $compilerBodies.Add(('namespace ' + $expectedNamespaces[$index] + " {`n" + $header.Groups['body'].Value + "}`n"))
        }
        $wrapperSource = @'
namespace Cerebral.Worker {
public sealed class HostSqlitePackagingCohort : IDisposable {
    private static readonly object FailureGate = new();
    private static readonly List<IDisposable> Unresolved = new();
    private readonly List<IDisposable> acquired;
    private readonly List<HostPhysicalResourceCustody> custody;
    private readonly List<FileStream> streams;
    private readonly HostSqliteProfileAdmission.ProfileRows profile;
    private readonly byte[] manifestBytes;
    private bool disposed;
    private HostSqlitePackagingCohort(List<IDisposable> acquired, List<HostPhysicalResourceCustody> custody,
        List<FileStream> streams, HostSqliteProfileAdmission.ProfileRows profile, byte[] manifestBytes)
    { this.acquired=acquired; this.custody=custody; this.streams=streams; this.profile=profile; this.manifestBytes=manifestBytes; }
    public static HostSqlitePackagingCohort Open(string root, string targetRid) {
        if (targetRid != "win-x64" || string.IsNullOrWhiteSpace(root) ||
            !Path.IsPathFullyQualified(root) || Path.GetFullPath(root) != root)
            throw new InvalidDataException("A fixed canonical x64 Worker payload root is required.");
        var acquired=new List<IDisposable>(); var custody=new List<HostPhysicalResourceCustody>();
        var streams=new List<FileStream>();
        try {
            FileStream Hold(string path) {
                var native=HostPhysicalResourceCustody.OpenExistingFile(path);
                acquired.Add(native); custody.Add(native);
                var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
                acquired.Add(stream); streams.Add(stream);
                native.RequireHeld(); return stream;
            }
            var manifest=Hold(Path.Combine(root,HostSqliteProfileAdmission.FileName));
            if (manifest.Length is < 1 or > 16384) throw new InvalidDataException("Profile length differs.");
            var bytes=new byte[checked((int)manifest.Length)]; manifest.ReadExactly(bytes); manifest.Position=0;
            var profile=HostSqliteProfileAdmission.Parse(bytes,targetRid);
            foreach(var row in profile.Managed.Append(profile.Native)) {
                var path=Path.Combine(root,row.RelativePath.Replace('/',Path.DirectorySeparatorChar));
                var file=Hold(path); HostSqliteProfileAdmission.Verify(row,file);
            }
            var result=new HostSqlitePackagingCohort(acquired,custody,streams,profile,bytes);
            result.RequireCurrent(); return result;
        } catch(Exception primary) {
            var errors=new List<Exception>{primary};
            for(int i=acquired.Count-1;i>=0;i--) try { acquired[i].Dispose(); }
                catch(Exception error) { errors.Add(error); lock(FailureGate) Unresolved.Add(acquired[i]); }
            if(errors.Count>1) throw new AggregateException("Packaging cohort admission and release failed.",errors);
            throw;
        }
    }
    public void RequireCurrent() {
        if(disposed || streams.Count!=6 || custody.Count!=6) throw new InvalidOperationException("Packaging cohort custody is unavailable.");
        for(int i=0;i<6;i++) custody[i].RequireHeld();
        var manifest=streams[0]; manifest.Position=0;
        if(manifest.Length!=manifestBytes.Length ||
            !SHA256.HashData(manifest).SequenceEqual(SHA256.HashData(manifestBytes)))
            throw new InvalidDataException("The held SQLite profile changed.");
        manifest.Position=0;
        int index=1;
        foreach(var row in profile.Managed.Append(profile.Native))
            HostSqliteProfileAdmission.Verify(row,streams[index++]);
    }
    public void Dispose() {
        if(disposed) return;
        var errors=new List<Exception>();
        for(int i=acquired.Count-1;i>=0;i--) try { acquired[i].Dispose(); }
            catch(Exception error) { errors.Add(error); lock(FailureGate) Unresolved.Add(acquired[i]); }
        disposed=true;
        if(errors.Count>0) throw new AggregateException("Packaging cohort release failed.",errors);
    }
}
}
'@
        $imports = [Collections.Generic.List[string]]::new()
        foreach ($line in $usingLines) { $imports.Add($line) }
        $compilerText = "#nullable enable`n" + [string]::Join("`n",$imports.ToArray()) + "`n`n" +
            [string]::Join("`n",$compilerBodies.ToArray()) + "`n" + $wrapperSource
        Add-Type -TypeDefinition $compilerText -ErrorAction Stop
        foreach ($index in 0..2) {
            $sourceInput = $sourceStreams[$index];$sourceInput.Position=0
            if ($sourceInput.Length -ne $sourceRows[$index].Bytes -or
                [Convert]::ToHexStringLower([Security.Cryptography.SHA256]::HashData($sourceInput)) -cne $sourceRows[$index].Sha) {
                throw 'A shared packaging admission source changed during compilation.'
            }
        }
    } catch { $primary=$_.Exception }
    finally {
        foreach ($sourceInput in $sourceStreams) { try { $sourceInput.Dispose() } catch { $cleanup.Add($_.Exception) } }
    }
    if ($null -ne $primary -or $cleanup.Count) {
        $errors=[Collections.Generic.List[Exception]]::new()
        if ($null -ne $primary) { $errors.Add($primary) }
        foreach ($error in $cleanup) { $errors.Add($error) }
        throw [AggregateException]::new('Packaging admission compilation or cleanup failed.',$errors)
    }
}
function Assert-HostSqlitePackagingRoot([string]$Root) {
    $cohort=$null;$primary=$null;$cleanup=$null
    try {
        $cohort=[Cerebral.Worker.HostSqlitePackagingCohort]::Open($Root,'win-x64')
        $cohort.RequireCurrent()
    } catch { $primary=$_.Exception }
    finally { if ($null -ne $cohort) { try { $cohort.Dispose() } catch { $cleanup=$_.Exception } } }
    if ($null -ne $primary -or $null -ne $cleanup) {
        $errors=[Collections.Generic.List[Exception]]::new()
        if ($null -ne $primary) { $errors.Add($primary) }
        if ($null -ne $cleanup) { $errors.Add($cleanup) }
        throw [AggregateException]::new('A fixed x64 SQLite payload or its release differs.',$errors)
    }
}
function Invoke-HostSqlitePackagingCopy([string]$Source,[string]$Destination,[scriptblock]$Copy) {
    $sourceCohort=$null;$destinationCohort=$null;$primary=$null
    $cleanup=[Collections.Generic.List[Exception]]::new();$result=$null
    try {
        $sourceCohort=[Cerebral.Worker.HostSqlitePackagingCohort]::Open($Source,'win-x64')
        $sourceCohort.RequireCurrent()
        $result=& $Copy
        $destinationCohort=[Cerebral.Worker.HostSqlitePackagingCohort]::Open($Destination,'win-x64')
        $sourceCohort.RequireCurrent();$destinationCohort.RequireCurrent()
    } catch { $primary=$_.Exception }
    finally {
        if ($null -ne $destinationCohort) { try { $destinationCohort.Dispose() } catch { $cleanup.Add($_.Exception) } }
        if ($null -ne $sourceCohort) { try { $sourceCohort.Dispose() } catch { $cleanup.Add($_.Exception) } }
    }
    if ($null -ne $primary -or $cleanup.Count) {
        $errors=[Collections.Generic.List[Exception]]::new()
        if ($null -ne $primary) { $errors.Add($primary) }
        foreach ($error in $cleanup) { $errors.Add($error) }
        throw [AggregateException]::new('Fixed x64 SQLite payload copying or release failed.',$errors)
    }
    return $result
}
function Publish-ConversationCompanion([string]$ArtifactsRoot, [string]$WorkerStage, [string]$DestinationRoot, [string]$ProjectRoot) {
    # This is data for a later reviewed component stage. It never admits an installer or signs a file.
    function Open-CompanionInput([string]$Path, [long]$Maximum) {
        $item = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
        if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            -not [string]::IsNullOrEmpty([string]$item.LinkType) -or $item.Length -lt 1 -or $item.Length -gt $Maximum) {
            throw "Conversation companion input is not a bounded ordinary file: $Path"
        }
        $streams = @(Get-Item -LiteralPath $Path -Stream * -ErrorAction Stop)
        if ($streams.Count -ne 1 -or $streams[0].Stream -cne ':$DATA') { throw 'Conversation companion input has an alternate stream.' }
        return [IO.FileStream]::new($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    }
    function Hash-CompanionStream([IO.FileStream]$Stream) {
        $Stream.Position = 0
        $hash = [Convert]::ToHexStringLower([Security.Cryptography.SHA256]::HashData($Stream))
        $Stream.Position = 0
        return $hash
    }
    function Read-CompanionText([IO.FileStream]$Stream) {
        $bytes = [byte[]]::new([int]$Stream.Length)
        $Stream.ReadExactly($bytes)
        $Stream.Position = 0
        return [Text.UTF8Encoding]::new($false, $true).GetString($bytes)
    }
    function Require-CompanionDirectory([string]$Path) {
        $item = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
        if (-not $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            -not [string]::IsNullOrEmpty([string]$item.LinkType)) { throw "Conversation companion directory is linked: $Path" }
    }
    $binRoot = Join-Path $ArtifactsRoot 'bin\Cerebral.Conversation'
    Require-CompanionDirectory $binRoot
    $publishedPath = Join-Path $WorkerStage 'Cerebral.Conversation.dll'
    $manifestPath = Join-Path $ProjectRoot 'src\Cerebral.Conversation\service-plugin.json'
    $opened = [Collections.Generic.List[IO.FileStream]]::new()
    $primary = $null
    try {
        $published = Open-CompanionInput $publishedPath 268435456; $opened.Add($published)
        $publishedHash = Hash-CompanionStream $published
        $pending = [Collections.Generic.Stack[object]]::new()
        $pending.Push([pscustomobject]@{Path=$binRoot;Depth=0})
        $matches = [Collections.Generic.List[object]]::new()
        $seen = 0
        while ($pending.Count -ne 0) {
            $current = $pending.Pop()
            if ($current.Depth -gt 12) { throw 'Conversation artifact depth exceeds its bound.' }
            Require-CompanionDirectory $current.Path
            foreach ($item in @(Get-ChildItem -LiteralPath $current.Path -Force -ErrorAction Stop)) {
                $seen++
                if ($seen -gt 2048 -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                    -not [string]::IsNullOrEmpty([string]$item.LinkType)) { throw 'Conversation artifact tree is linked or exceeds its bound.' }
                if ($item.PSIsContainer) { $pending.Push([pscustomobject]@{Path=$item.FullName;Depth=($current.Depth+1)}); continue }
                if ($item.Name -cne 'Cerebral.Conversation.dll') { continue }
                $candidate = Open-CompanionInput $item.FullName 268435456
                try {
                    $depsPath = Join-Path $item.DirectoryName 'Cerebral.Conversation.deps.json'
                    if ((Hash-CompanionStream $candidate) -ceq $publishedHash -and (Test-Path -LiteralPath $depsPath -PathType Leaf)) {
                        $matches.Add([pscustomobject]@{Dll=$item.FullName;Deps=$depsPath})
                    }
                } finally { $candidate.Dispose() }
            }
        }
        if ($matches.Count -ne 1) { throw 'Conversation DLL and companion deps are absent or ambiguous in the same Worker publish.' }
        $dll = Open-CompanionInput $matches[0].Dll 268435456; $opened.Add($dll)
        $deps = Open-CompanionInput $matches[0].Deps 4194304; $opened.Add($deps)
        $manifest = Open-CompanionInput $manifestPath 65536; $opened.Add($manifest)
        if ((Hash-CompanionStream $dll) -cne $publishedHash) { throw 'Conversation compiler and Worker publish bytes differ.' }
        $identity = [Reflection.AssemblyName]::GetAssemblyName($matches[0].Dll)
        $version = [Diagnostics.FileVersionInfo]::GetVersionInfo($matches[0].Dll)
        if ($identity.Version.ToString() -cne '1.0.21.0' -or $version.FileVersion -cne '1.0.21.0' -or
            $version.ProductVersion -cne '1.0.21') { throw 'Conversation component version differs from the Worker publish.' }
        $dependencies = Read-CompanionText $deps | ConvertFrom-Json -AsHashtable
        if ($null -eq $dependencies.libraries -or -not $dependencies.libraries.ContainsKey('Cerebral.Conversation/1.0.21')) {
            throw 'Conversation companion deps do not identify the published component.'
        }
        foreach ($key in @($dependencies.libraries.Keys | Where-Object { $_ -cmatch '^Cerebral\.' })) {
            $project = $key.Split('/')[0]
            $expected = if ($project -ceq 'Cerebral.Conversation') { '1.0.21' } elseif ($project -ceq 'Cerebral.Engine.Contracts') { '1.0.0' } else { '0.2.23' }
            if ($key -cne "$project/$expected") { throw 'Conversation companion has a mixed Cerebral dependency version.' }
        }
        $manifestHash = Hash-CompanionStream $manifest
        if ($manifestHash -cne 'f57668d5bc969415a7dcb51e50fc4a89a5c7ed96cd6a6287317cafb1daab86b9') {
            throw 'Conversation source manifest changed from its reviewed pin.'
        }
        $definition = Read-CompanionText $manifest | ConvertFrom-Json -AsHashtable
        if ($definition.schemaVersion -ne 2 -or $definition.contract -cne 'pegasus.cerebral.service' -or
            $definition.apiVersion -ne 1 -or $definition.id -cne 'pegasus.conversation' -or
            $definition.version -cne '1.0.21' -or $definition.assembly -cne 'Cerebral.Conversation.dll' -or
            $definition.entryType -cne 'Cerebral.Conversation.LocalGenerationConversationServicePlugin' -or
            @($definition.requiredHostFacets).Count -ne 1 -or
            $definition.requiredHostFacets[0] -cne 'plugin-feature-invocation/1') {
            throw 'Conversation source manifest identity or host facet changed.'
        }
        # CreateDirectoryW refuses an existing leaf; recheck the shared parent after the publishes.
        if ((Resolve-IsolatedPublishRoot -Candidate $DestinationRoot -ProjectRoot $ProjectRoot `
            -Configuration Release -Publish -DesktopOnly) -cne $DestinationRoot) {
            throw 'Conversation companion destination changed after preflight.'
        }
        if ('CerebralBuild.CompanionDirectory' -as [type]) { throw 'Conversation directory creator type is already loaded.' }
        Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
namespace CerebralBuild {
    public static class CompanionDirectory {
        [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
        public static extern bool CreateDirectory(string path, IntPtr securityAttributes);
    }
}
'@
        if (-not [CerebralBuild.CompanionDirectory]::CreateDirectory($DestinationRoot, [IntPtr]::Zero)) {
            throw 'Conversation companion destination already exists or cannot be created.'
        }
        Require-CompanionDirectory $DestinationRoot
        $packageRoot = Join-Path $DestinationRoot 'package'
        if (-not [CerebralBuild.CompanionDirectory]::CreateDirectory($packageRoot, [IntPtr]::Zero)) {
            throw 'Conversation companion package directory already exists or cannot be created.'
        }
        Require-CompanionDirectory $packageRoot
        $rows = @(
            [pscustomobject]@{Name='Cerebral.Conversation.dll';Input=$dll;Sha=$publishedHash},
            [pscustomobject]@{Name='Cerebral.Conversation.deps.json';Input=$deps;Sha=(Hash-CompanionStream $deps)},
            [pscustomobject]@{Name='service-plugin.json';Input=$manifest;Sha=$manifestHash}
        )
        foreach ($row in $rows) {
            $target = Join-Path $packageRoot $row.Name
            $output = [IO.FileStream]::new($target, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
            try { $row.Input.Position = 0; $row.Input.CopyTo($output); $output.Flush($true) } finally { $output.Dispose() }
            if ((Get-Item -LiteralPath $target -Force).Length -ne $row.Input.Length -or
                (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash.ToLowerInvariant() -cne $row.Sha) {
                throw 'Conversation companion copy differs from its retained input.'
            }
        }
        $actual = @(Get-ChildItem -LiteralPath $packageRoot -Force -ErrorAction Stop)
        if ($actual.Count -ne 3 -or @($actual | Where-Object { $_.PSIsContainer -or $_.Name -cnotin @($rows.Name) }).Count) {
            throw 'Conversation companion package membership changed.'
        }
        foreach ($row in $rows) {
            if ((Hash-CompanionStream $row.Input) -cne $row.Sha -or
                (Get-FileHash -LiteralPath (Join-Path $packageRoot $row.Name) -Algorithm SHA256).Hash.ToLowerInvariant() -cne $row.Sha) {
                throw 'Conversation companion input or output changed before report.'
            }
        }
        if ((Hash-CompanionStream $published) -cne $publishedHash) { throw 'Worker publish Conversation bytes changed.' }
        $report = [ordered]@{schema='cerebral.conversation-companion-output/1';profile='win-x64';version='1.0.21';
            source='same-worker-publish';package=@($rows | ForEach-Object { [ordered]@{name=$_.Name;bytes=$_.Input.Length;sha256=$_.Sha} });
            workerDllSha256=$publishedHash;requiresBuilderExitZero=$true;signingQualified=$false;installationQualified=$false}
        $reportBytes = [Text.UTF8Encoding]::new($false).GetBytes(($report | ConvertTo-Json -Depth 5 -Compress) + "`n")
        if ($reportBytes.Length -gt 4096) { throw 'Conversation companion report exceeds its bound.' }
        $reportFile = [IO.FileStream]::new((Join-Path $DestinationRoot 'companion-report.json'), [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
        try { $reportFile.Write($reportBytes); $reportFile.Flush($true) } finally { $reportFile.Dispose() }
        $rootItems = @(Get-ChildItem -LiteralPath $DestinationRoot -Force -ErrorAction Stop)
        if ($rootItems.Count -ne 2 -or @($rootItems | Where-Object {
            ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            -not [string]::IsNullOrEmpty([string]$_.LinkType) -or
            ($_.Name -ceq 'package' -and -not $_.PSIsContainer) -or
            ($_.Name -ceq 'companion-report.json' -and $_.PSIsContainer) -or
            $_.Name -cnotin @('package','companion-report.json')
        }).Count) {
            throw 'Conversation companion output membership changed.'
        }
    } catch {
        $primary = $_.Exception
    }
    $failures = [Collections.Generic.List[Exception]]::new()
    if ($null -ne $primary) { $failures.Add($primary) }
    foreach ($stream in $opened) {
        try { $stream.Dispose() } catch { $failures.Add($_.Exception) }
    }
    if ($failures.Count -eq 1) {
        [Runtime.ExceptionServices.ExceptionDispatchInfo]::Capture($failures[0]).Throw()
    }
    if ($failures.Count -gt 1) {
        throw [AggregateException]::new('Conversation companion operation and retained-input cleanup failed.',
            [Exception[]]$failures.ToArray())
    }
}

function Invoke-WindowsSigning([string]$PackageRoot, [string]$Scope, [string[]]$AdditionalOwnedFile = @()) {
    if (-not $SignWindows) { return }
    foreach ($required in @($SigningModule, $SigningTrustBundleRoot, $PublisherThumbprint)) {
        if ([string]::IsNullOrWhiteSpace($required)) {
            throw 'Signing requires -SigningModule, -SigningTrustBundleRoot and -PublisherThumbprint.'
        }
    }
    $parameters = @{
        PackageRoot = $PackageRoot
        TrustBundleRoot = $SigningTrustBundleRoot
        SigningModule = $SigningModule
        PublisherThumbprint = $PublisherThumbprint
        Provider = $SigningProvider
        Scope = $Scope
    }
    if ($AdditionalOwnedFile.Count -ne 0) { $parameters.AdditionalOwnedFile = $AdditionalOwnedFile }
    & (Join-Path $PSScriptRoot 'sign-windows-deploy.ps1') @parameters
}

# Routine development builds locally. Packaging is an explicit installation action.
if (-not $Publish -and -not $Installer) {
    foreach ($project in @('Cerebral.Worker','Cerebral.Integrator','Cerebral.Orchestrator')) {
        Invoke-Checked $DotnetExecutable @('build', (Join-Path $projectRoot "src/$project/$project.csproj"), '-c', $Configuration)
    }
    return
}

if ($Installer -and -not $SkipAcceptance) {
    & (Join-Path $PSScriptRoot 'test-release-readiness.ps1') -Configuration $Configuration -DotnetExecutable $DotnetExecutable
}
Initialize-HostSqlitePackagingGate $projectRoot
if ($isolatedPublishSelected) {
    # The preflight requires absence; do not adopt an existing output on creation.
    New-Item -ItemType Directory -Path $deployRoot -ErrorAction Stop | Out-Null
} else {
    New-Item -ItemType Directory -Path $deployRoot -Force | Out-Null
}

if (-not $SkipPublish) {
    $restoreArguments = @()
    if ($Configuration -eq 'Release') {
        # The default CodeView record includes the developer's absolute
        # intermediate directory even when the .pdb is removed later.
        $restoreArguments += @('-p:DebugType=None','-p:DebugSymbols=false')
    }
    if ($Offline) {
        # Existing packages still resolve from the user's NuGet cache. An empty,
        # local-only feed makes a missing package fail instead of downloading it.
        $offlineFeed = Join-Path $projectRoot '.tmp\nuget-offline'
        [IO.Directory]::CreateDirectory($offlineFeed) | Out-Null
        $restoreArguments += @("-p:RestoreSources=$offlineFeed", '-p:NuGetAudit=false')
    }
    # Keep compiler intermediates outside source bin/obj directories. A running
    # source application may legitimately hold those files while a deployable
    # payload is prepared. The temporary tree is never part of deployment.
    $publishArtifacts = Join-Path ([IO.Path]::GetTempPath()) ('Pegasus-Cerebral-publish-' + [Guid]::NewGuid().ToString('N'))
    # Prepared payload and rollback renames share the fixed output's volume.
    $publicationStage = Join-Path $deployRoot ('.win-x64-stage-' + [Guid]::NewGuid().ToString('N'))
    $publicationRecoveryRequired = $false
    try {
        # Prepare and validate the entire Windows payload before replacing the one
        # fixed output. A compiler failure must leave the previous payload usable.
        $windowsStage = Join-Path $publicationStage 'payload'
        foreach ($app in @('Worker','Integrator','Orchestrator')) {
            $applicationStage = Join-Path $publishArtifacts "applications\$app"
            # The Windows installer requires the pinned .NET SDK/runtime prerequisite.
            # Keep one machine runtime instead of duplicating the framework in every
            # Cerebral application directory; only product-private assemblies remain.
            Invoke-Checked $DotnetExecutable (@('publish', (Join-Path $projectRoot "src\Cerebral.$app\Cerebral.$app.csproj"), '-c', $Configuration, '-r', 'win-x64', '--self-contained', 'false', '--artifacts-path', $publishArtifacts, '-o', $applicationStage) + $restoreArguments)
            if ($app -eq 'Worker') {
                # The Browser plugin is a build-order-only project reference, but
                # Playwright's transitive MSBuild target also places its driver in
                # the referring publish root. Keep that runtime solely inside the
                # isolated pegasus.browser plugin copied by Directory.Build.targets.
                foreach ($pluginOwned in @('.playwright','playwright.ps1')) {
                    $leak = Join-Path $applicationStage $pluginOwned
                    if (Test-Path -LiteralPath $leak) { Remove-Item -LiteralPath $leak -Recurse -Force }
                }
            }
            if ($app -eq 'Worker') {
                $null = Invoke-HostSqlitePackagingCopy -Source $applicationStage -Destination $windowsStage -Copy {
                    Merge-PublishedApplication $applicationStage $windowsStage $windowsStage
                }
            } else {
                Merge-PublishedApplication $applicationStage $windowsStage $windowsStage
            }
        }
        # Keep the reusable brand package beside the installed applications as one
        # shared resource set. The desktop assembly embeds the active splash for
        # reliable startup, while plugins, installers and future theme tooling can
        # consume the same named derivatives without copying assets per process.
        $brandingSource = Join-Path $projectRoot 'assets\branding\cerebral'
        $brandingDestination = Join-Path $windowsStage 'Resources\Branding\Cerebral'
        if (-not (Test-Path -LiteralPath $brandingSource -PathType Container)) {
            throw "The Cerebral branding resource package is missing: $brandingSource"
        }
        if (Test-Path -LiteralPath $brandingDestination) { Remove-Item -LiteralPath $brandingDestination -Recurse -Force }
        New-Item -ItemType Directory -Path ([IO.Path]::GetDirectoryName($brandingDestination)) -Force | Out-Null
        Copy-Item -LiteralPath $brandingSource -Destination $brandingDestination -Recurse
        Assert-CorePluginIsolation $windowsStage
        foreach ($pluginOwned in @('.playwright','playwright.ps1')) {
            if (Test-Path -LiteralPath (Join-Path $windowsStage "$pluginOwned")) {
                throw "Browser plugin payload escaped its isolated directory: $pluginOwned"
            }
        }
        Copy-LlamaRuntime $LlamaRuntimeDirectory (Join-Path $windowsStage 'runtime')
        if ($conversationCompanionSelected) {
            Publish-ConversationCompanion -ArtifactsRoot $publishArtifacts -WorkerStage $windowsStage `
                -DestinationRoot $ConversationCompanionRoot -ProjectRoot $projectRoot
        }
        Assert-HostSqlitePackagingRoot $windowsStage
        $windowsOutput = Join-Path $deployRoot 'win-x64'
        $previousWindows = Join-Path $publicationStage 'previous'
        $publicationRecoveryRequired = $true
        if (Test-Path -LiteralPath $windowsOutput) {
            Move-Item -LiteralPath $windowsOutput -Destination $previousWindows
        }
        try {
            Move-Item -LiteralPath $windowsStage -Destination $windowsOutput
            Assert-HostSqlitePackagingRoot $windowsOutput
            $publicationRecoveryRequired = $false
        } catch {
            $publicationError = $_
            if ((Test-Path -LiteralPath $previousWindows) -and -not (Test-Path -LiteralPath $windowsOutput)) {
                Move-Item -LiteralPath $previousWindows -Destination $windowsOutput
                $publicationRecoveryRequired = $false
            }
            throw $publicationError
        }
        # Invalidate the old installer only after a new fixed Windows payload exists.
        $staleInstaller = Join-Path $deployRoot 'Cerebral-Setup.exe'
        if (Test-Path -LiteralPath $staleInstaller) { Remove-Item -LiteralPath $staleInstaller -Force }
        if (-not $DesktopOnly) {
            foreach ($relative in @('Workers','linux-arm64')) {
                $replaceable = [IO.Path]::GetFullPath((Join-Path $deployRoot $relative))
                if (-not $replaceable.StartsWith([IO.Path]::GetFullPath($deployRoot).TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
                    throw 'A generated Worker output escaped the deployment directory.'
                }
                if (Test-Path -LiteralPath $replaceable) { Remove-Item -LiteralPath $replaceable -Recurse -Force }
            }

            # The desktop is deliberately Windows x64-only. Standalone Workers are
            # self-contained native payloads so remote Windows machines do not need
            # the full Cerebral desktop or a preinstalled .NET runtime.
            $standaloneWorkers = Join-Path $deployRoot 'Workers'
            New-Item -ItemType Directory -Path $standaloneWorkers -Force | Out-Null
            foreach ($rid in @('win-x64','win-arm64')) {
                $workerStage = Join-Path $publishArtifacts "workers\$rid"
                Invoke-Checked $DotnetExecutable (@('publish', (Join-Path $projectRoot 'src\Cerebral.Worker\Cerebral.Worker.csproj'), '-c', $Configuration, '-r', $rid, '--self-contained', 'true', '--artifacts-path', $publishArtifacts, '-o', $workerStage) + $restoreArguments)
                foreach ($pluginOwned in @('.playwright','playwright.ps1')) {
                    $leak = Join-Path $workerStage $pluginOwned
                    if (Test-Path -LiteralPath $leak) { Remove-Item -LiteralPath $leak -Recurse -Force }
                }
                Assert-CorePluginIsolation $workerStage
                if ($rid -eq 'win-x64') { Copy-LlamaRuntime $LlamaRuntimeDirectory (Join-Path $workerStage 'runtime') }
                if ($rid -eq 'win-x64') { Assert-HostSqlitePackagingRoot $workerStage }
                Move-Item -LiteralPath $workerStage -Destination (Join-Path $standaloneWorkers $rid)
                if ($rid -eq 'win-x64') { Assert-HostSqlitePackagingRoot (Join-Path $standaloneWorkers $rid) }
            }
            if (-not $WindowsOnly) {
                $linuxArm64Root = Join-Path $standaloneWorkers 'linux-arm64'
                Invoke-Checked $DotnetExecutable (@('publish', (Join-Path $projectRoot 'src\Cerebral.Worker\Cerebral.Worker.csproj'), '-c', $Configuration, '-r', 'linux-arm64', '--self-contained', 'true', '--artifacts-path', $publishArtifacts, '-o', (Join-Path $linuxArm64Root 'Worker')) + $restoreArguments)
                Assert-CorePluginIsolation (Join-Path $linuxArm64Root 'Worker')
                Copy-LinuxArm64LlamaRuntime $LinuxArm64LlamaRuntimeDirectory (Join-Path $linuxArm64Root 'Worker\runtime')
                Copy-Item -LiteralPath (Join-Path $projectRoot 'setup\install-linux.sh') -Destination (Join-Path $linuxArm64Root 'install-linux.sh') -Force
            }
        }
    } finally {
        if ($publicationRecoveryRequired) {
            Write-Warning "Windows payload publication was not reconciled. Preserve recovery files at $publicationStage and $publishArtifacts."
        } else {
            foreach ($cleanup in @(
                @{ Path=$publicationStage; Parent=$deployRoot; Prefix='.win-x64-stage-' },
                @{ Path=$publishArtifacts; Parent=[IO.Path]::GetTempPath(); Prefix='Pegasus-Cerebral-publish-' }
            )) {
                $absolute = [IO.Path]::GetFullPath($cleanup.Path)
                $parent = [IO.Path]::GetFullPath($cleanup.Parent).TrimEnd('\','/')
                if (-not [IO.Path]::GetDirectoryName($absolute).Equals($parent, [StringComparison]::OrdinalIgnoreCase) -or
                    -not [IO.Path]::GetFileName($absolute).StartsWith($cleanup.Prefix, [StringComparison]::Ordinal)) {
                    throw 'Generated publish cleanup escaped its declared parent.'
                }
                if (Test-Path -LiteralPath $absolute) { Remove-Item -LiteralPath $absolute -Recurse -Force }
            }
        }
    }
}
Assert-HostSqlitePackagingRoot (Join-Path $deployRoot 'win-x64')
if (-not $DesktopOnly) { Assert-HostSqlitePackagingRoot (Join-Path $deployRoot 'Workers\win-x64') }
Invoke-WindowsSigning (Join-Path $deployRoot 'win-x64') $SigningScope
foreach ($rid in $(if ($DesktopOnly) { @() } else { @('win-x64','win-arm64') })) {
    $standaloneWorkerRoot = Join-Path $deployRoot "Workers\$rid"
    if ($SigningScope -eq 'Release') {
        Invoke-WindowsSigning $standaloneWorkerRoot 'WorkerRelease'
    } else {
        Invoke-WindowsSigning $standaloneWorkerRoot 'Explicit' @(
            'Cerebral.Worker.exe'
            'Cerebral.Worker.dll'
            'Cerebral.Tools.dll'
            'Cerebral.Client.dll'
            'Cerebral.Core.dll'
        )
    }
}
Assert-HostSqlitePackagingRoot (Join-Path $deployRoot 'win-x64')
if (-not $DesktopOnly) { Assert-HostSqlitePackagingRoot (Join-Path $deployRoot 'Workers\win-x64') }
if (-not $Installer) { return }
foreach ($app in @('Worker','Integrator','Orchestrator')) {
    if (-not (Test-Path -LiteralPath (Join-Path $deployRoot "win-x64\Cerebral.$app.exe"))) { throw "Missing $app publish output. Run build.ps1 without -SkipPublish." }
}

$cortexCompanion = Join-Path $deployRoot 'Pegasus-Cortex-Setup'
if ($CortexInstallerPath) {
    if (-not [IO.Path]::IsPathFullyQualified($CortexInstallerPath) -or -not (Test-Path -LiteralPath $CortexInstallerPath -PathType Leaf) -or
        [IO.Path]::GetFileName($CortexInstallerPath) -cne 'PegasusCortexInstaller.exe') {
        throw 'Supply -CortexInstallerPath with the absolute PegasusCortexInstaller.exe from its canonical release directory.'
    }
    $cortexRelease = [IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($CortexInstallerPath))
    $cortexReleaseFiles = @(
        'installer-contract.v7.json',
        'package-manifest.json',
        'package-manifest.p7s',
        'PegasusCortexInstaller.exe',
        'product',
        'trust\pegasus-prod-alpha-publisher.cer',
        'trust\pegasus-prod-alpha-root.cer',
        'trust\trust-bundle.json'
    )
    foreach ($relative in $cortexReleaseFiles) {
        if (-not (Test-Path -LiteralPath (Join-Path $cortexRelease $relative))) {
            throw "The Cortex release directory is incomplete; missing $relative. Copy the canonical release directory without repacking it."
        }
    }
    $minimumCortexRelease = '1.2026.09.27.23.39.A'
    try {
        $cortexContract = Get-Content -LiteralPath (Join-Path $cortexRelease 'installer-contract.v7.json') -Raw | ConvertFrom-Json
        $cortexManifest = Get-Content -LiteralPath (Join-Path $cortexRelease 'package-manifest.json') -Raw | ConvertFrom-Json
    } catch { throw "The Cortex installer contract or package manifest is invalid JSON: $($_.Exception.Message)" }
    if ($cortexContract.contract -cne 'pegasus-cortex-nsis-installer' -or $cortexContract.version -ne 7 -or
        $cortexContract.payloadLayout -cne 'adjacent-uncompressed-product-directory' -or
        $cortexManifest.schema -cne 'pegasus.cortex.local-operational-package/1.2' -or
        $cortexManifest.role -cne 'product-installer' -or $cortexManifest.channel -cne 'Prod Alpha' -or
        $cortexManifest.releaseVersion -cne $cortexContract.releaseVersion -or
        (Compare-CortexReleaseVersion ([string]$cortexContract.releaseVersion) $minimumCortexRelease) -lt 0) {
        throw "The Cortex companion is not a compatible Prod Alpha installer release $minimumCortexRelease or later."
    }
    $installerRecord = @($cortexManifest.files).Where({ $_.path -ceq 'PegasusCortexInstaller.exe' }, 'First')
    if (-not $installerRecord -or [string]::IsNullOrWhiteSpace($installerRecord.sha256)) {
        throw 'The Cortex package manifest does not identify its installer payload.'
    }
    $installerHash = (Get-FileHash -LiteralPath $CortexInstallerPath -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($installerHash -cne ([string]$installerRecord.sha256).ToLowerInvariant()) {
        throw 'The Cortex installer does not match the package manifest. Use the untouched canonical release directory.'
    }
    if (Test-Path -LiteralPath $cortexCompanion) { Remove-Item -LiteralPath $cortexCompanion -Recurse -Force }
    Copy-Item -LiteralPath $cortexRelease -Destination $cortexCompanion -Recurse
    $legacyCortexCompanion = Join-Path $deployRoot 'Pegasus-Cortex-Setup.exe'
    if (Test-Path -LiteralPath $legacyCortexCompanion) { Remove-Item -LiteralPath $legacyCortexCompanion -Force }
    Write-Host "Cortex prerequisite companion directory: $cortexCompanion"
} elseif (Test-Path -LiteralPath (Join-Path $cortexCompanion 'PegasusCortexInstaller.exe') -PathType Leaf) {
    Write-Host "Keeping current Cortex prerequisite companion directory: $cortexCompanion"
}

# Model packages remain external to NSIS because the installer has a 2 GB payload
# limit. Setup imports every current package from this independently replaceable folder.
$releaseModels = Join-Path $deployRoot 'Models'
$starterPackage = Join-Path $releaseModels 'Pegasus-Cerebral-Starter.CerebralLLM'
$legacyStarterPackage = Join-Path $deployRoot 'Pegasus-Cerebral-Starter.cerebral-model.zip'
$oldStarterPackage = Join-Path $deployRoot 'Pegasus-Cerebral-Starter.CerebralLLM'
if ($ExcludeStarterModel) {
    foreach ($package in @($starterPackage, $oldStarterPackage, $legacyStarterPackage)) {
        if (Test-Path -LiteralPath $package) { Remove-Item -LiteralPath $package -Force }
    }
    if ((Test-Path -LiteralPath $releaseModels -PathType Container) -and
        -not (Get-ChildItem -LiteralPath $releaseModels -Force | Select-Object -First 1)) {
        Remove-Item -LiteralPath $releaseModels -Force
    }
    Write-Host 'No starter model package will accompany this installer.'
} elseif ($StarterModelPath) {
    if (-not [IO.Path]::IsPathFullyQualified($StarterModelPath) -or -not (Test-Path -LiteralPath $StarterModelPath -PathType Leaf)) {
        throw 'Supply -StarterModelPath with an existing absolute GGUF path.'
    }
    if (-not [IO.Path]::IsPathFullyQualified($StarterModelManifest)) { $StarterModelManifest = Join-Path $projectRoot $StarterModelManifest }
    $StarterModelManifest = [IO.Path]::GetFullPath($StarterModelManifest)
    New-Item -ItemType Directory -Path $releaseModels -Force | Out-Null
    foreach ($package in @($starterPackage, $oldStarterPackage, $legacyStarterPackage)) {
        if (Test-Path -LiteralPath $package) { Remove-Item -LiteralPath $package -Force }
    }
    $packageArguments = @{ ModelPath = $StarterModelPath; ManifestPath = $StarterModelManifest; OutputPath = $starterPackage }
    if ($StarterVisionProjectorPath) { $packageArguments.VisionProjectorPath = $StarterVisionProjectorPath }
    & (Join-Path $PSScriptRoot 'package-model.ps1') @packageArguments
    if (-not (Test-Path -LiteralPath $starterPackage -PathType Leaf)) { throw 'Starter model packaging did not produce the expected output.' }
} elseif (Test-Path -LiteralPath $starterPackage -PathType Leaf) {
    Write-Host "Keeping current starter model package in the release Models folder: $starterPackage"
} else {
    Write-Warning 'No starter model package was built. Supply -StarterModelPath to create Models\Pegasus-Cerebral-Starter.CerebralLLM.'
}

# Prepackaged components are independent inputs. Core builds never compile,
# overwrite or prune deploy/Plugins or the legacy deploy/Features folder.
# The kit exposes its sibling Plugins inbox to ordinary Configuration for review.

# The small installer bootstrap references these adjacent helpers at install time.
$supportRoot = Join-Path $deployRoot 'Support'
New-Item -ItemType Directory -Path $supportRoot -Force | Out-Null
foreach ($helper in @('Install-CerebralCore.ps1','Install-CerebralWorker.ps1','Install-CerebralFeature.ps1','Install-CerebralPluginResources.ps1','Register-CerebralOwnerPipe.ps1','Register-CerebralUserWorker.ps1','Cache-CerebralInstallationSource.ps1','Get-CerebralInstallerState.ps1')) {
    Copy-Item -LiteralPath (Join-Path $projectRoot "setup\$helper") -Destination (Join-Path $supportRoot $helper) -Force
}
# The selection page reads the same discovery functions as the offline kit.
$probeRoot = Join-Path $deployRoot 'Prerequisites'
New-Item -ItemType Directory -Path $probeRoot -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $projectRoot 'setup\Cerebral.PrerequisiteDiscovery.ps1') -Destination $probeRoot -Force

