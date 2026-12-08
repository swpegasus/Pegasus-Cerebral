[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$SourceRoot,
    [string]$OutputRoot = (Join-Path $PSScriptRoot '..\deploy\Plugins'),
    [string]$PackageVersion
)

$ErrorActionPreference = 'Stop'
$SourceRoot = [IO.Path]::GetFullPath($SourceRoot)
$OutputRoot = [IO.Path]::GetFullPath($OutputRoot)
if (-not (Test-Path -LiteralPath $SourceRoot -PathType Container)) { throw "Feature source folder does not exist: $SourceRoot" }
$surfaces = @(
    [pscustomobject]@{ Relative='Plugins\Service'; Manifest='service-plugin.json'; MaximumId=100 },
    [pscustomobject]@{ Relative='Plugins\Desktop'; Manifest='desktop-plugin.json'; MaximumId=64 }
)
$parsedPackageVersion = $null
if ($PSBoundParameters.ContainsKey('PackageVersion') -and
    ([string]::IsNullOrWhiteSpace($PackageVersion) -or $PackageVersion.Length -gt 64 -or
        -not [Version]::TryParse($PackageVersion, [ref]$parsedPackageVersion) -or $PackageVersion -cne $parsedPackageVersion.ToString())) {
    throw 'PackageVersion must be an explicit valid version for the existing v1 envelope.'
}
$plugins = @{}
foreach ($surface in $surfaces) {
    $root = Join-Path $SourceRoot $surface.Relative
    if (-not (Test-Path -LiteralPath $root -PathType Container)) { continue }
    if ((Get-Item -LiteralPath $root -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Feature source cannot be a reparse point: $root" }
    foreach ($directory in Get-ChildItem -LiteralPath $root -Directory) {
        if ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Feature source cannot be a reparse point: $($directory.FullName)" }
        $manifestPath = Join-Path $directory.FullName $surface.Manifest
        if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) { throw "Feature payload lacks $($surface.Manifest): $($directory.FullName)" }
        $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
        $parsedVersion = $null
        if ($manifest.id -cne $directory.Name -or $manifest.id -cnotmatch '^[a-z0-9]+(?:[.-][a-z0-9]+)*$' -or
            $manifest.id.Length -gt $surface.MaximumId -or
            -not [Version]::TryParse([string]$manifest.version, [ref]$parsedVersion)) {
            throw "Feature ID/version does not match its payload directory: $manifestPath"
        }
        if (-not $plugins.ContainsKey($manifest.id)) {
            $plugins[$manifest.id] = [pscustomobject]@{ Id=[string]$manifest.id; Name=[string]$manifest.name; Version=[string]$manifest.version; Sources=[Collections.Generic.List[object]]::new() }
        }
        $plugin = $plugins[$manifest.id]
        if ($plugin.Id -cne $manifest.id) { throw "Feature surfaces must have the same exact component ID: $manifestPath" }
        # v1 permits differing role versions. The runtime admits each inner role.
        $plugin.Sources.Add([pscustomobject]@{ Surface=$surface; Directory=$directory.FullName })
    }
}
Add-Type -AssemblyName System.IO.Compression
[IO.Directory]::CreateDirectory($OutputRoot) | Out-Null
$built = @()
foreach ($plugin in $plugins.Values | Sort-Object Id) {
    $version = if ($PSBoundParameters.ContainsKey('PackageVersion')) { $PackageVersion } else { $plugin.Version }
    $destination = Join-Path $OutputRoot ($plugin.Id + '-' + $version + '.CerebralFeature')
    if (Test-Path -LiteralPath $destination) { throw "Package output already exists; preserve it and use a new version or output folder: $destination" }
    $files = [Collections.Generic.List[object]]::new()
    $names = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    [long]$expanded = 0
    foreach ($source in $plugin.Sources) {
        foreach ($item in Get-ChildItem -LiteralPath $source.Directory -Recurse -Force) {
            if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Feature source contains a link: $($item.FullName)" }
            if ($item.PSIsContainer) { continue }
            $relative = [IO.Path]::GetRelativePath($source.Directory, $item.FullName).Replace('\','/')
            $entry = $source.Surface.Relative.Replace('\','/') + '/' + $plugin.Id + '/' + $relative
            if (-not $names.Add($entry) -or $relative.Contains(':') -or
                @($relative.Split('/') | Where-Object { $_ -in @('', '.', '..') -or $_.TrimEnd(' ','.') -cne $_ }).Count) {
                throw "Feature source has an invalid or colliding path: $entry"
            }
            $expanded += $item.Length
            if ($files.Count -ge 2047 -or $expanded -gt 1GB -or $entry.Split('/').Count -gt 16) { throw 'Feature package exceeds its file, depth or byte bound.' }
            $files.Add([pscustomobject]@{ Path=$item.FullName; Entry=$entry })
        }
    }
    $temporary = $destination + '.' + [Guid]::NewGuid().ToString('N') + '.partial'
    try {
        $output = [IO.File]::Open($temporary, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
        try {
            $archive = [IO.Compression.ZipArchive]::new($output, [IO.Compression.ZipArchiveMode]::Create, $true)
            try {
                $manifest = [ordered]@{ contract='pegasus.cerebral.installer-feature'; schemaVersion=1; id=$plugin.Id; name=$plugin.Name; version=$version; surfaces=@($plugin.Sources | ForEach-Object { $_.Surface.Relative.Replace('\','/') }) }
                $writer = [IO.StreamWriter]::new($archive.CreateEntry('feature.json').Open(), [Text.UTF8Encoding]::new($false))
                try { $writer.Write(($manifest | ConvertTo-Json -Depth 4)) } finally { $writer.Dispose() }
                foreach ($file in $files) {
                    $input = [IO.File]::Open($file.Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
                    try {
                        $target = $archive.CreateEntry($file.Entry).Open()
                        try { $input.CopyTo($target) } finally { $target.Dispose() }
                    } finally { $input.Dispose() }
                }
            } finally { $archive.Dispose() }
        } finally { $output.Dispose() }
        [IO.File]::Move($temporary, $destination)
        $built += Get-Item -LiteralPath $destination
    } finally {
        # Only this invocation's unfinished file is disposable; prior archives stay intact.
        if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary -Force }
    }
}
$built | Select-Object Name, Length
