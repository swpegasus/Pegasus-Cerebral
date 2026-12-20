[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PackageRoot,
    [Parameter(Mandatory)][string]$TrustBundleRoot,
    [Parameter(Mandatory)][string]$SigningModule,
    [Parameter(Mandatory)][string]$PublisherThumbprint,
    [string]$Provider = 'Microsoft Software Key Storage Provider',
    [ValidateSet('Pipe', 'Release', 'WorkerRelease', 'Explicit')][string]$Scope = 'Pipe',
    [string[]]$AdditionalOwnedFile = @()
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$root = [IO.Path]::GetFullPath($PackageRoot).TrimEnd('\', '/')
$trustRoot = [IO.Path]::GetFullPath($TrustBundleRoot).TrimEnd('\', '/')
$module = [IO.Path]::GetFullPath($SigningModule)
if (-not (Test-Path -LiteralPath $root -PathType Container)) { throw "PackageRoot does not exist: $root" }
if (-not (Test-Path -LiteralPath $module -PathType Leaf)) { throw "SigningModule does not exist: $module" }

Import-Module $module -Force
Assert-PegasusNoPrivateKeyMaterial -Root $root
$trust = Read-PegasusTrustBundle -PackageRoot $trustRoot
$publisher = Get-PegasusStoreCertificate `
    -Thumbprint $PublisherThumbprint `
    -StoreLocation CurrentUser `
    -Provider $Provider `
    -RequirePrivateKey
$expectedThumbprint = ConvertTo-PegasusThumbprint $publisher.Thumbprint
if ($expectedThumbprint -cne (ConvertTo-PegasusThumbprint $trust.Publisher.Thumbprint)) {
    throw 'The selected publisher key does not match the public trust bundle.'
}

$files = @(Get-ChildItem -LiteralPath $root -Recurse -Force -File -ErrorAction Stop |
    Where-Object { $_.Extension -in @('.exe', '.dll') } |
    Sort-Object FullName)
if ($files.Count -eq 0) { throw 'The deployment contains no executable files.' }

$additionalOwnedPaths = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($relative in $AdditionalOwnedFile) {
    $parts = @($relative -split '[\\/]')
    if ([string]::IsNullOrWhiteSpace($relative) -or [IO.Path]::IsPathFullyQualified($relative) -or
        @($parts | Where-Object { $_ -in @('', '.', '..') }).Count -ne 0) {
        throw "AdditionalOwnedFile must be a confined relative file path: '$relative'"
    }
    $path = [IO.Path]::GetFullPath((Join-Path $root $relative))
    if (-not $path.StartsWith($root + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -or
        -not (Test-Path -LiteralPath $path -PathType Leaf)) {
        throw "AdditionalOwnedFile is missing or escaped PackageRoot: '$relative'"
    }
    $null = $additionalOwnedPaths.Add($path)
}

$requiredPaths = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$requiredRelatives = if ($Scope -eq 'Pipe') {
    @(
        'Cerebral.Worker.exe'
        'Cerebral.Worker.dll'
        'Cerebral.Tools.dll'
        'Cerebral.Client.dll'
        'Cerebral.Core.dll'
    )
} else {
    @()
}
foreach ($relative in $requiredRelatives) {
    $path = [IO.Path]::GetFullPath((Join-Path $root $relative))
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Required secure-pipe file is missing: $relative" }
    $null = $requiredPaths.Add($path)
}
foreach ($path in $additionalOwnedPaths) { $null = $requiredPaths.Add($path) }

# Authenticode changes the engine's bytes. Check its original binding before
# signing anything, then publish the digest of the signed binary before the
# enclosing kit inventory is sealed. Never bless an existing mismatch.
$release = $Scope -in 'Release','WorkerRelease'
if ($release) {
    # Vendor executables keep their original bytes. Pin the two unsigned
    # llama.cpp launchers shipped with the current x64 runtime.
    $runtime = @{
        'runtime\llama-server.exe' = '362AE0B89F8F383BEF38581B638F3DF00F23302B95DB79F158BFA55A2F98EE1B'
        'runtime\llama-fit-params.exe' = 'A1DC7F085BD6C4CE151A7C4F8936EC35A01864773068BD5F00D6E24A1AE7E87E'
    }
    $apps = @('Cerebral.Worker.exe')
    if ($Scope -eq 'Release') { $apps += 'Cerebral.Integrator.exe','Cerebral.Orchestrator.exe' }
    foreach ($file in $files) {
        if ($file.Extension -ine '.exe') { continue }
        $relative = [IO.Path]::GetRelativePath($root,$file.FullName)
        if ($relative -in $apps) { continue }
        if ($additionalOwnedPaths.Contains($file.FullName)) { throw "Cannot re-sign a vendor program in a release: $relative" }
        if ($runtime.ContainsKey($relative)) {
            if ((Get-FileHash -LiteralPath $file.FullName).Hash -ine $runtime[$relative]) {
                throw "Unexpected runtime executable digest: $relative"
            }
        } elseif ($relative -ieq 'createdump.exe') {
            $vendor = Get-AuthenticodeSignature -LiteralPath $file.FullName
            if ($vendor.Status -ne 'Valid' -or $vendor.SignerCertificate.GetNameInfo('SimpleName',$false) -cne '.NET') {
                throw 'Unrecognized .NET crash reporter signature.'
            }
        } else { throw "Unexpected executable in the Windows application payload: $relative" }
    }
}
$engine = Join-Path $root 'Engines\A\Cerebral.Engine.Default.dll'
$signEngine = $release -or $requiredPaths.Contains($engine)
if ($signEngine) {
    $ini = Join-Path $root 'Engines\A\engine.ini'
    $settings = Join-Path $root 'Engines\A\engine-settings.ini'
    foreach ($item in @($root,(Join-Path $root 'Engines'),(Join-Path $root 'Engines\A'),$ini,$engine,$settings)) {
        if ([IO.File]::GetAttributes($item) -band [IO.FileAttributes]::ReparsePoint) { throw 'Redirected engine package.' }
    }
    if ((Get-Item -LiteralPath $ini).Length -gt 65536) { throw 'Oversized default engine manifest.' }
    $engineBefore = (Get-FileHash -LiteralPath $engine).Hash
    $settingsBefore = (Get-FileHash -LiteralPath $settings).Hash
    $encoding = [Text.UTF8Encoding]::new($true,$true)
    $original = [IO.File]::ReadAllText($ini,$encoding)
    $lines = $original.TrimEnd([char]13,[char]10) -split '\r?\n'
    if ($lines.Count -ne 8 -or $lines[0] -cne '[engine]' -or $lines[1] -cne 'id=pegasus.default-engine' -or
        $lines[2] -cnotmatch '^version=\d+\.\d+\.\d+$' -or $lines[3] -cne 'protocol=pegasus.cerebral.engine/1' -or
        $lines[4] -cne 'assembly=Cerebral.Engine.Default.dll' -or $lines[5] -ine "assembly-sha256=$engineBefore" -or
        $lines[6] -cne 'entry-type=Cerebral.Engine.Default.DefaultEnginePlugin' -or $lines[7] -ine "configuration-sha256=$settingsBefore") {
        throw 'Default engine manifest or digest differs before signing.'
    }
}

$signed = 0
$preservedOwned = 0
$preservedVendor = 0
$unsignedThirdParty = 0
foreach ($file in $files) {
    $owned = $requiredPaths.Contains($file.FullName) -or ($release -and $file.Name.StartsWith('Cerebral.', [StringComparison]::OrdinalIgnoreCase))
    $current = Get-AuthenticodeSignature -LiteralPath $file.FullName
    if (-not $owned) {
        if ($current.Status -eq [Management.Automation.SignatureStatus]::Valid) { $preservedVendor++ }
        else { $unsignedThirdParty++ }
        continue
    }
    if ($current.Status -eq [Management.Automation.SignatureStatus]::Valid -and
        $null -ne $current.SignerCertificate -and
        (ConvertTo-PegasusThumbprint $current.SignerCertificate.Thumbprint) -ceq $expectedThumbprint) {
        $preservedOwned++
        continue
    }

    $result = $null
    for ($attempt = 1; $attempt -le 50; $attempt++) {
        try {
            $result = Set-AuthenticodeSignature `
                -LiteralPath $file.FullName `
                -Certificate $publisher `
                -HashAlgorithm SHA256 `
                -ErrorAction Stop
            break
        }
        catch [IO.IOException] {
            if ($attempt -eq 50) { throw }
            [Threading.Thread]::Sleep(100)
        }
    }
    if ($null -eq $result.SignerCertificate -or
        (ConvertTo-PegasusThumbprint $result.SignerCertificate.Thumbprint) -cne $expectedThumbprint -or
        $result.Status -ne [Management.Automation.SignatureStatus]::Valid) {
        throw "Authenticode signing failed for '$($file.FullName)': $($result.Status) $($result.StatusMessage)"
    }
    $signed++
}

$invalidOwned = @()
foreach ($file in $files) {
    $owned = $requiredPaths.Contains($file.FullName) -or ($release -and $file.Name.StartsWith('Cerebral.', [StringComparison]::OrdinalIgnoreCase))
    if (-not $owned) { continue }
    $signature = Get-AuthenticodeSignature -LiteralPath $file.FullName
    if ($signature.Status -ne [Management.Automation.SignatureStatus]::Valid -or
        $null -eq $signature.SignerCertificate -or
        (ConvertTo-PegasusThumbprint $signature.SignerCertificate.Thumbprint) -cne $expectedThumbprint) {
        $invalidOwned += [pscustomobject]@{ path = $file.FullName; status = [string]$signature.Status }
    }
}
if ($invalidOwned.Count -ne 0) {
    throw "The deployment still contains $($invalidOwned.Count) Cerebral-owned executable file(s) without the selected publisher signature."
}

if ($signEngine) {
    $engineAfter = (Get-FileHash -LiteralPath $engine).Hash
    if ([IO.File]::ReadAllText($ini,$encoding) -cne $original -or (Get-FileHash -LiteralPath $settings).Hash -cne $settingsBefore) {
        throw 'Default engine metadata changed during signing.'
    }
    $updated = $original.Replace($lines[5],"assembly-sha256=$engineAfter")
    if ($original -cne $updated) {
        $temporary = $ini + '.' + [guid]::NewGuid().ToString('N')
        try {
            [IO.File]::WriteAllText($temporary,$updated,$encoding)
            [IO.File]::Move($temporary,$ini,$true)
        } finally {
            if ([IO.File]::Exists($temporary)) { [IO.File]::Delete($temporary) }
        }
    }
    if ([IO.File]::ReadAllText($ini,$encoding) -cne $updated -or (Get-FileHash -LiteralPath $engine).Hash -cne $engineAfter) {
        throw 'Default engine digest publication failed.'
    }
}

$ownedApplications = if ($release) {
    foreach ($app in $apps) { Join-Path $root $app }
} elseif ($Scope -eq 'Pipe') {
    @((Join-Path $root 'Cerebral.Worker.exe'))
} else {
    @()
}
foreach ($application in @($ownedApplications) + @($additionalOwnedPaths)) {
    if (-not (Test-Path -LiteralPath $application -PathType Leaf)) { throw "Owned application is missing: $application" }
    $signature = Get-AuthenticodeSignature -LiteralPath $application
    if ($signature.Status -ne [Management.Automation.SignatureStatus]::Valid -or
        (ConvertTo-PegasusThumbprint $signature.SignerCertificate.Thumbprint) -cne $expectedThumbprint) {
        throw "Owned application does not use the selected Pegasus publisher: $application"
    }
}

[pscustomobject]@{
    PackageRoot = $root
    Scope = $Scope
    PublisherThumbprint = $expectedThumbprint
    ExecutableFiles = $files.Count
    SignedNow = $signed
    PreservedOwnedSignatures = $preservedOwned
    PreservedVendorSignatures = $preservedVendor
    UnsignedThirdPartyLibraries = $unsignedThirdParty
    RequiredApplicationsVerified = @($ownedApplications).Count + $additionalOwnedPaths.Count
    RequiredSecurePipeFiles = $requiredPaths.Count
} | ConvertTo-Json -Compress
