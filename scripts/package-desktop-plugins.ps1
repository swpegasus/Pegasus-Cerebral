[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$SourceRoot,
    [string]$OutputRoot = (Join-Path $PSScriptRoot '..\deploy\Plugins'),
    [string]$ProjectRoot = (Join-Path $PSScriptRoot '..'),
    [string]$ResourceBindingsPath = (Join-Path $PSScriptRoot '..\setup\plugin-package-resources.json')
)

$ErrorActionPreference = 'Stop'
$SourceRoot = [IO.Path]::GetFullPath($SourceRoot)
$OutputRoot = [IO.Path]::GetFullPath($OutputRoot)
$ProjectRoot = [IO.Path]::GetFullPath($ProjectRoot)
$ResourceBindingsPath = [IO.Path]::GetFullPath($ResourceBindingsPath)
$maximumEntries = 2048
$maximumDirectories = 512
$maximumDepth = 16
$maximumExpandedBytes = 4GB

# Compile the same BCL-only metadata policy used by Desktop from this checkout;
# there is no caller-supplied code path and no plugin assembly is loaded.
$facetMetadataSource = [IO.Path]::GetFullPath([IO.Path]::Combine($PSScriptRoot, '..', 'shared', 'DesktopPluginHostFacetMetadata.cs'))
Add-Type -Path $facetMetadataSource -ErrorAction Stop

if (-not (Test-Path -LiteralPath $SourceRoot -PathType Container)) {
    throw "Desktop plugin source folder does not exist: $SourceRoot"
}
[IO.Directory]::CreateDirectory($OutputRoot) | Out-Null

function Assert-OrdinaryPath([IO.FileSystemInfo]$Item) {
    if (($Item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw "Plugin packages cannot contain links or reparse points: $($Item.FullName)"
    }
}

function Resolve-ContainedPath([string]$Root, [string]$Relative, [string]$Label) {
    if ([string]::IsNullOrWhiteSpace($Relative) -or [IO.Path]::IsPathRooted($Relative) -or $Relative.Contains(':')) {
        throw "$Label must be a contained relative path."
    }
    $segments = $Relative.Split([char[]]@('/', '\'))
    if ($segments.Where({ $_ -in @('', '.', '..') }, 'First')) { throw "$Label must be a contained relative path." }
    $rootPath = [IO.Path]::GetFullPath($Root)
    $candidate = [IO.Path]::GetFullPath((Join-Path $rootPath $Relative))
    $prefix = $rootPath.TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    if (-not $candidate.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) { throw "$Label escaped its configured root." }
    return $candidate
}

function Assert-PlainAssemblyPath([string]$Path) {
    for ($part = $Path; $null -ne $part; $part = [IO.Path]::GetDirectoryName($part)) {
        $attributes = [IO.File]::GetAttributes($part)
        if (($attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw 'The fixed Core inspection assembly cohort cannot traverse a link or junction.'
        }
    }
}
function Open-AssemblyPin([string]$Path, [string]$Name) {
    Assert-PlainAssemblyPath $Path
    $stream = [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        if ($stream.Length -lt 1024 -or $stream.Length -gt 16MB) { throw 'The fixed Core inspection assembly exceeds its file bound.' }
        $sha = [Convert]::ToHexStringLower([Security.Cryptography.SHA256]::HashData($stream))
        $stream.Position = 0
        $pe = [Reflection.PortableExecutable.PEReader]::new($stream, [Reflection.PortableExecutable.PEStreamOptions]::LeaveOpen)
        try {
            if (-not $pe.HasMetadata) { throw 'The fixed Core inspection assembly has no metadata.' }
            $metadata = [Reflection.Metadata.PEReaderExtensions]::GetMetadataReader(
                $pe, [Reflection.Metadata.MetadataReaderOptions]::Default)
            $definition = $metadata.GetAssemblyDefinition()
            if ($metadata.GetString($definition.Name) -cne $Name) { throw 'The fixed Core inspection assembly has the wrong identity.' }
            $module = $metadata.GetModuleDefinition()
            $mvid = $metadata.GetGuid($module.Mvid)
            $version = $definition.Version
        } finally { $pe.Dispose() }
        $stream.Position = 0
        return [pscustomobject]@{Path=$Path;Name=$Name;Stream=$stream;Length=$stream.Length;
            Sha256=$sha;Mvid=$mvid;Version=$version}
    } catch { $stream.Dispose(); throw }
}
function Assert-LoadedAssembly($Pin) {
    $matches = @([AppDomain]::CurrentDomain.GetAssemblies() | Where-Object { $_.GetName().Name -ceq $Pin.Name })
    if ($matches.Count -gt 1) { throw 'Conflicting Core inspection assemblies are loaded.' }
    $assembly = if ($matches.Count -eq 1) { $matches[0] } else { [Reflection.Assembly]::LoadFrom($Pin.Path) }
    if ($assembly.IsDynamic -or [string]::IsNullOrWhiteSpace($assembly.Location) -or
        -not ([IO.Path]::GetFullPath($assembly.Location)).Equals($Pin.Path, [StringComparison]::OrdinalIgnoreCase) -or
        $assembly.GetName().Name -cne $Pin.Name -or $assembly.GetName().Version -ne $Pin.Version -or
        $assembly.ManifestModule.ModuleVersionId -ne $Pin.Mvid) {
        throw 'The loaded Core inspection assembly differs from its fixed normal Release image.'
    }
    return $assembly
}
function Inspect-Schema4Desktop([string]$ManifestPath) {
    # This is a packaging-time structural inspector. It admits neither executable
    # plugin entryType nor source-to-binary currentness and never selects a DLL from input.
    $root = [IO.Path]::GetFullPath([IO.Path]::Combine($PSScriptRoot, '..'))
    $contractsPath = Join-Path $root 'src\Cerebral.Contracts\bin\Release\net10.0\Cerebral.Contracts.dll'
    $coreRoot = Join-Path $root 'src\Cerebral.Core\bin\Release\net10.0'
    $corePath = Join-Path $coreRoot 'Cerebral.Core.dll'
    $coreContractsPath = Join-Path $coreRoot 'Cerebral.Contracts.dll'
    $pins = [Collections.Generic.List[object]]::new()
    $failure = $null; $identity = $null
    try {
        foreach ($candidate in @(@($contractsPath,'Cerebral.Contracts'),
                @($coreContractsPath,'Cerebral.Contracts'),@($corePath,'Cerebral.Core'))) {
            if (-not [IO.File]::Exists($candidate[0])) {
                throw 'Schema four packaging requires the fixed normal Core and Contracts Release/net10.0 outputs; build those projects first.'
            }
            $pins.Add((Open-AssemblyPin $candidate[0] $candidate[1]))
        }
        if ($pins[0].Length -ne $pins[1].Length -or $pins[0].Sha256 -cne $pins[1].Sha256 -or
            $pins[0].Mvid -ne $pins[1].Mvid) { throw 'The normal Core and Contracts output copies are not one assembly cohort.' }
        $contracts = Assert-LoadedAssembly $pins[0]
        $core = Assert-LoadedAssembly $pins[2]
        $loadedContracts = @([AppDomain]::CurrentDomain.GetAssemblies() | Where-Object { $_.GetName().Name -ceq 'Cerebral.Contracts' })
        $coreContractReferences = @($core.GetReferencedAssemblies() | Where-Object { $_.Name -ceq 'Cerebral.Contracts' })
        if ($loadedContracts.Count -ne 1 -or -not [object]::ReferenceEquals($loadedContracts[0],$contracts) -or
            $coreContractReferences.Count -ne 1 -or $coreContractReferences[0].Version -ne $contracts.GetName().Version) {
            throw 'The loaded Core and Contracts inspection cohort is inconsistent.'
        }
        $identity = [Cerebral.Core.NativeDesktopPluginPackage]::InspectWithHostFacetRequirements($ManifestPath)
        foreach ($pin in $pins) {
            Assert-PlainAssemblyPath $pin.Path
            if ($pin.Stream.Length -ne $pin.Length) { throw 'The fixed Core inspection assembly changed during inspection.' }
            $pin.Stream.Position = 0
            if ([Convert]::ToHexStringLower([Security.Cryptography.SHA256]::HashData($pin.Stream)) -cne $pin.Sha256) {
                throw 'The fixed Core inspection assembly changed during inspection.'
            }
        }
    } catch { $failure = $_.Exception }
    $releaseFailures = [Collections.Generic.List[Exception]]::new()
    foreach ($pin in $pins) { try { $pin.Stream.Dispose() } catch { $releaseFailures.Add($_.Exception) } }
    if ($null -ne $failure -and $releaseFailures.Count -ne 0) {
        throw [AggregateException]::new('Core inspection and assembly release both failed.',([Exception[]]@($failure)+$releaseFailures.ToArray()))
    }
    if ($null -ne $failure) { throw $failure }
    if ($releaseFailures.Count -ne 0) { throw [AggregateException]::new('Core inspection assembly release failed.',$releaseFailures.ToArray()) }
    return $identity
}

$bindings = @()
if (Test-Path -LiteralPath $ResourceBindingsPath -PathType Leaf) {
    $bindingDocument = Get-Content -LiteralPath $ResourceBindingsPath -Raw | ConvertFrom-Json
    if ($bindingDocument.schemaVersion -ne 1 -or $null -eq $bindingDocument.bindings) {
        throw 'Unsupported plugin resource binding manifest.'
    }
    $bindings = @($bindingDocument.bindings)
}

$built = @()
foreach ($directory in Get-ChildItem -LiteralPath $SourceRoot -Directory | Sort-Object Name) {
    Assert-OrdinaryPath $directory
    $manifestPath = Join-Path $directory.FullName 'desktop-plugin.json'
    if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
        throw "Desktop plugin $($directory.Name) is missing desktop-plugin.json."
    }
    $desktop = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
    if ($desktop.schemaVersion -notin 1, 2, 3, 4 -or $desktop.contract -cne 'pegasus.cerebral.desktop' -or
        $desktop.apiVersion -ne 1 -or [string]::IsNullOrWhiteSpace($desktop.id) -or
        $desktop.id -cne $directory.Name -or [string]::IsNullOrWhiteSpace($desktop.name) -or
        [string]::IsNullOrWhiteSpace($desktop.version) -or [string]::IsNullOrWhiteSpace($desktop.description)) {
        throw "Desktop plugin identity is invalid or does not match its folder: $($directory.FullName)"
    }

    $assemblyPath = Resolve-ContainedPath $directory.FullName ([string]$desktop.assembly) 'Plugin assembly'
    $requiredHostFacets = @([Cerebral.Packaging.DesktopPluginHostFacetMetadata]::ReadRequiredHostFacets($assemblyPath))
    if ($desktop.schemaVersion -eq 4) {
        $identity = Inspect-Schema4Desktop $manifestPath
        if ($identity.SchemaVersion -ne 4 -or $identity.Id -cne $desktop.id -or
            $identity.Assembly -cne $desktop.assembly -or
            -not $identity.AssemblyPath.Equals($assemblyPath,[StringComparison]::OrdinalIgnoreCase)) {
            throw 'The schema four Core inspection differs from the selected desktop package.'
        }
        $union = [Collections.Generic.SortedSet[string]]::new([StringComparer]::Ordinal)
        foreach ($facet in @($identity.RequiredHostFacets) + $requiredHostFacets) { [void]$union.Add([string]$facet) }
        if ($union.Count -lt 1 -or $union.Count -gt 8) { throw 'Schema four requires one to eight declared or metadata-derived host facets.' }
        $requiredHostFacets = @($union)
    }

    $files = @(Get-ChildItem -LiteralPath $directory.FullName -File -Recurse | Sort-Object FullName)
    $resourceManifestPath = Join-Path $directory.FullName 'plugin-resources.json'
    $resources = @()
    if (Test-Path -LiteralPath $resourceManifestPath -PathType Leaf) {
        $resourceDocument = Get-Content -LiteralPath $resourceManifestPath -Raw | ConvertFrom-Json
        if ($resourceDocument.schemaVersion -ne 1 -or $null -eq $resourceDocument.resources) {
            throw "Unsupported plugin resource manifest: $resourceManifestPath"
        }
        $resources = @($resourceDocument.resources)
    }

    $archiveSources = [Collections.Generic.List[object]]::new()
    foreach ($file in $files) {
        Assert-OrdinaryPath $file
        $relative = [IO.Path]::GetRelativePath($directory.FullName, $file.FullName).Replace('\', '/')
        $archiveSources.Add([pscustomobject]@{ Entry = "plugin/$relative"; Path = $file.FullName; Resource = $false })
    }

    $resourceIds = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($resource in $resources) {
        if ([string]::IsNullOrWhiteSpace($resource.id) -or -not $resourceIds.Add([string]$resource.id) -or
            $resource.kind -notin @('tool','model','data','shared')) {
            throw "Plugin $($desktop.id) has an invalid or duplicate resource declaration."
        }
        $resourceSource = [string]$resource.source
        [void](Resolve-ContainedPath $directory.FullName $resourceSource 'Plugin resource source')
        [void](Resolve-ContainedPath $directory.FullName ([string]$resource.destination) 'Plugin resource destination')
        $matchingBindings = @($bindings | Where-Object { $_.pluginId -ceq $desktop.id -and $_.resourceId -ceq $resource.id })
        if ($matchingBindings.Count -ne 1) {
            throw "Plugin resource $($desktop.id)/$($resource.id) requires exactly one build binding."
        }
        $binding = $matchingBindings[0]
        $source = Resolve-ContainedPath $ProjectRoot ([string]$binding.source) 'Plugin resource build source'
        if (-not (Test-Path -LiteralPath $source -PathType Container)) { throw "Plugin resource source is missing: $source" }
        Assert-OrdinaryPath (Get-Item -LiteralPath $source)
        foreach ($file in Get-ChildItem -LiteralPath $source -File -Recurse | Sort-Object FullName) {
            Assert-OrdinaryPath $file
            $relative = [IO.Path]::GetRelativePath($source, $file.FullName).Replace('\', '/')
            $archiveSources.Add([pscustomobject]@{ Entry = "plugin/$($resourceSource.TrimEnd([char[]]@('/','\')))/$relative"; Path = $file.FullName; Resource = $true })
        }
        $additionalFiles = if ($null -eq $binding.PSObject.Properties['additionalFiles']) { @() } else { @($binding.additionalFiles) }
        foreach ($additional in $additionalFiles) {
            $additionalSource = Resolve-ContainedPath $ProjectRoot ([string]$additional.source) 'Additional plugin resource source'
            if (-not (Test-Path -LiteralPath $additionalSource -PathType Leaf)) { throw "Additional plugin resource file is missing: $additionalSource" }
            Assert-OrdinaryPath (Get-Item -LiteralPath $additionalSource)
            $additionalDestination = [string]$additional.destination
            [void](Resolve-ContainedPath $directory.FullName $additionalDestination 'Additional plugin resource destination')
            $archiveSources.Add([pscustomobject]@{ Entry = "plugin/$($resourceSource.TrimEnd([char[]]@('/','\')))/$($additionalDestination.Replace('\','/'))"; Path = $additionalSource; Resource = $true })
        }
    }

    if ($archiveSources.Count -lt 1 -or $archiveSources.Count -gt ($maximumEntries - 1)) {
        throw "Desktop plugin $($desktop.id) has an unsupported file count."
    }
    $entryNames = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $directories = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $expanded = [long]0
    foreach ($source in $archiveSources) {
        if (-not $entryNames.Add([string]$source.Entry)) { throw "Desktop plugin $($desktop.id) has overlapping package entries." }
        $parts = ([string]$source.Entry).Split('/')
        if ($parts.Count -gt $maximumDepth) { throw "Desktop plugin $($desktop.id) exceeds the package depth limit." }
        for ($index = 1; $index -lt $parts.Count; $index++) { [void]$directories.Add(($parts[0..($index - 1)] -join '/')) }
        if ($directories.Count -gt $maximumDirectories) { throw "Desktop plugin $($desktop.id) exceeds the package directory limit." }
        $expanded += [long](Get-Item -LiteralPath $source.Path).Length
        if ($expanded -gt $maximumExpandedBytes) { throw "Desktop plugin $($desktop.id) exceeds 4 GiB expanded." }
    }

    $safeId = $desktop.id -replace '[^A-Za-z0-9._-]', '-'
    $safeVersion = $desktop.version -replace '[^A-Za-z0-9._-]', '-'
    $destination = Join-Path $OutputRoot "$safeId-$safeVersion.CerebralPlugin"
    if (Test-Path -LiteralPath $destination) { throw "Package output already exists; preserve it and use a new version or output folder: $destination" }
    $temporary = "$destination.$([Guid]::NewGuid().ToString('N')).partial"
    try {
        $stream = [IO.File]::Open($temporary, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
        try {
            $archive = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Create, $false)
            try {
                $outer = [ordered]@{
                    schemaVersion = $(if ($requiredHostFacets.Count -ne 0) { 3 } elseif ($resources.Count -eq 0) { 1 } else { 2 })
                    contract = 'pegasus.cerebral.plugin'
                    kind = 'desktop'
                    id = [string]$desktop.id
                    name = [string]$desktop.name
                    version = [string]$desktop.version
                    description = [string]$desktop.description
                    payload = 'plugin/desktop-plugin.json'
                    settingsMode = 'none'
                }
                if ($desktop.schemaVersion -eq 4 -or $resources.Count -ne 0 -or $requiredHostFacets.Count -ne 0) { $outer.resources = $resources }
                if ($requiredHostFacets.Count -ne 0) { $outer.requiredHostFacets = $requiredHostFacets }
                $entry = $archive.CreateEntry('cerebral-plugin.json', [IO.Compression.CompressionLevel]::Optimal)
                $writer = [IO.StreamWriter]::new($entry.Open(), [Text.UTF8Encoding]::new($false))
                try { $writer.Write(($outer | ConvertTo-Json -Depth 8)) } finally { $writer.Dispose() }
                foreach ($source in $archiveSources) {
                    $compression = if ($source.Resource) { [IO.Compression.CompressionLevel]::NoCompression } else { [IO.Compression.CompressionLevel]::Optimal }
                    $entry = $archive.CreateEntry([string]$source.Entry, $compression)
                    $input = [IO.File]::OpenRead([string]$source.Path)
                    $target = $entry.Open()
                    try { $input.CopyTo($target) } finally { $target.Dispose(); $input.Dispose() }
                }
            } finally { $archive.Dispose() }
        } finally { $stream.Dispose() }
        [IO.File]::Move($temporary, $destination)
    } finally {
        if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary -Force }
    }
    $built += Get-Item -LiteralPath $destination
}

$built | Select-Object FullName, Length
