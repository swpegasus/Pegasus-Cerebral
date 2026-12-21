[CmdletBinding()]
param(
    [string]$DestinationRoot = (Join-Path $PSScriptRoot '..\.runtime\prerequisites'),
    [string]$ManifestPath = (Join-Path $PSScriptRoot '..\setup\prerequisites.json'),
    [switch]$SkipVisualStudioLayout,
    [switch]$LinksOnly,
    [switch]$RequiredOnly
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$destination = [IO.Path]::GetFullPath($DestinationRoot)
$manifestFile = [IO.Path]::GetFullPath($ManifestPath)
if ($RequiredOnly -and $manifestFile -ine [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\setup\prerequisites.json'))) {
    throw 'The required-only profile uses the authored setup/prerequisites.json manifest.'
}
$manifest = Get-Content -LiteralPath $manifestFile -Raw | ConvertFrom-Json
if ($manifest.contract -cne 'pegasus.cerebral.prerequisites' -or $manifest.schemaVersion -ne 1) { throw 'Unsupported prerequisite manifest.' }

function New-ReferenceLink([string]$Url, [string]$Label) {
    $uri = $null
    if (-not [Uri]::TryCreate($Url, [UriKind]::Absolute, [ref]$uri) -or $uri.Scheme -ne 'https' -or $uri.UserInfo) {
        throw "Invalid prerequisite reference URL for $Label."
    }
    '<a href="{0}">{1}</a>' -f [Net.WebUtility]::HtmlEncode($uri.AbsoluteUri), [Net.WebUtility]::HtmlEncode($Label)
}

$coverage = 'The Windows kit includes the versions below. Setup offers the applicable components.'
$versionLabel = 'Kit version'
$distributionHeader = ''
if ($RequiredOnly) {
    $coverage = 'The kit includes the .NET SDK and Visual C++ x64 runtime. Download any of the eight optional tools directly from its publisher.'
    $versionLabel = 'Version'
    $distributionHeader = '<th>Availability</th>'
}
$rows = foreach ($item in $manifest.components) {
    $name = [Net.WebUtility]::HtmlEncode([string]$item.name)
    $version = [Net.WebUtility]::HtmlEncode([string]$item.version)
    $reference = New-ReferenceLink ([string]$item.source) 'Publisher reference'
    $download = New-ReferenceLink ([string]$item.download) 'Download'
    $availability = ''
    if ($RequiredOnly) {
        $availability = if ($item.required) { '<td>Bundled</td>' } else { '<td>Optional download</td>' }
    }
    "<tr><th scope=`"row`">$name</th><td>$version</td>$availability<td>$reference</td><td>$download</td></tr>"
}
$linksPage = @"
<!doctype html>
<html lang="en">
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>Pegasus Cerebral downloads and prerequisites</title>
<style>
  body { font: 1rem/1.5 "Segoe UI", sans-serif; margin: 2rem auto; max-width: 55rem; padding: 0 1rem; }
  td, th { padding: .45rem .75rem; text-align: left; border-bottom: 1px solid GrayText; }
  table { border-collapse: collapse; }
  .downloads { margin: 1rem 0; }
  a { text-underline-offset: .15em; }
</style>
<main>
  <h1>Pegasus Cerebral downloads and prerequisites</h1>
  <ul class="downloads">
    <li><a href="https://github.com/swpegasus/Pegasus-Cerebral/releases">Signed Windows kit on GitHub Releases</a></li>
    <li><a href="https://cerebral.shaynewinter.com/">Pegasus Cerebral website</a></li>
    <li><a href="https://github.com/swpegasus/Pegasus-Cerebral/blob/main/docs/INSTALLATION.md">Cerebral installation guide</a></li>
    <li><a href="https://cerebral.shaynewinter.com/cortex/">Cortex product guide</a></li>
    <li><a href="https://github.com/swpegasus/Pegasus-Cortex/">Cortex source code</a></li>
  </ul>
  <p>Keep the extracted kit together and run Cerebral-Setup.exe. The kit includes the signed Cortex prerequisite in Pegasus-Cortex-Setup. A compatible installed Cortex is reused.</p>
  <h2>Third-party prerequisites</h2>
  <p>$coverage</p>
  <table>
    <thead><tr><th>Component</th><th>$versionLabel</th>$distributionHeader<th>Reference</th><th>Download</th></tr></thead>
    <tbody>
$($rows -join "`n")
    </tbody>
  </table>
</main>
</html>
"@

function AssertInstallerPayload([string]$Path, [string]$ExpectedExtension = '') {
    $stream = [IO.File]::OpenRead($Path)
    try {
        if ($stream.Length -lt 8) { throw "Downloaded installer is empty or truncated: $Path" }
        $magic = [byte[]]::new(8)
        [void]$stream.Read($magic, 0, $magic.Length)
    } finally { $stream.Dispose() }
    $extension = if ($ExpectedExtension) { $ExpectedExtension } else { [IO.Path]::GetExtension($Path) }
    switch ($extension.ToLowerInvariant()) {
        '.exe' { if ($magic[0] -ne 0x4d -or $magic[1] -ne 0x5a) { throw "Downloaded .exe is not a Windows PE image: $Path" } }
        '.msi' {
            $ole = [byte[]](0xd0,0xcf,0x11,0xe0,0xa1,0xb1,0x1a,0xe1)
            for ($index = 0; $index -lt $ole.Length; $index++) {
                if ($magic[$index] -ne $ole[$index]) { throw "Downloaded .msi is not an OLE installer image: $Path" }
            }
        }
        default { throw "Unsupported prerequisite payload extension: $Path" }
    }
}

function Download([string]$Url, [string]$Path, $RequiredComponent = $null) {
    if (Test-Path -LiteralPath $Path -PathType Leaf) {
        if ($null -ne $RequiredComponent) { throw "Required-only installer appeared during preparation: $Path" }
        try { AssertInstallerPayload $Path; return }
        catch { Remove-Item -LiteralPath $Path -Force }
    }
    $temporary = $Path + '.' + [Guid]::NewGuid().ToString('N') + '.partial'
    if ($null -ne $RequiredComponent) { $temporary += '.exe' }
    try {
        if ($Url.Contains('sourceforge.net/', [StringComparison]::OrdinalIgnoreCase)) {
            $curl = Join-Path $env:SystemRoot 'System32\curl.exe'
            if (-not (Test-Path -LiteralPath $curl -PathType Leaf)) { throw 'Windows curl.exe is required to resolve the SourceForge mirror safely.' }
            & $curl '--fail' '--location' '--silent' '--show-error' '--retry' '3' '--output' $temporary $Url
            if ($LASTEXITCODE -ne 0) { throw "curl.exe could not download $Url (exit $LASTEXITCODE)." }
        } else {
            Invoke-WebRequest -Uri $Url -OutFile $temporary -MaximumRedirection 10
        }
        if ((Get-Item -LiteralPath $temporary).Length -lt 32768) { throw "Downloaded payload is unexpectedly small: $Url" }
        if ($null -ne $RequiredComponent) { Assert-RequiredMicrosoftInstaller $RequiredComponent $temporary }
        else { AssertInstallerPayload $temporary ([IO.Path]::GetExtension($Path)) }
        Move-Item -LiteralPath $temporary -Destination $Path
    } finally { if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary -Force } }
}

function Assert-RequiredMicrosoftInstaller($Item, [string]$Path) {
    AssertInstallerPayload $Path
    $signature = Get-AuthenticodeSignature -LiteralPath $Path
    if ($signature.Status -ne 'Valid' -or $signature.SignatureType -ne 'Authenticode' -or
        $signature.SignerCertificate.Subject -notmatch '(?:^|, )O=Microsoft Corporation(?:,|$)') {
        throw "A valid Microsoft Authenticode signature is required for $($Item.id)."
    }
    $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($Path)
    if ($info.CompanyName -cne 'Microsoft Corporation' -or $info.OriginalFilename -ine $Item.file -or
        ($Item.id -eq 'dotnet-sdk' -and $info.ProductName -cne "Microsoft .NET SDK $($Item.version) (x64)") -or
        ($Item.id -eq 'vc-redist' -and ($info.ProductName -notmatch '^Microsoft Visual C\+\+ .*Redistributable \(x64\)' -or
            $info.ProductVersion -notmatch '^14\.'))) {
        throw "The signed Microsoft installer does not match $($Item.id) for Windows x64."
    }
}

function New-RequiredPrerequisiteCache {
    # The public profile always derives its two rows and all ten references from
    # the reviewed manifest. Leave custom manifests to the full cache workflow.
    $bundled = @($manifest.components | Where-Object required -eq $true)
    if ($manifest.architecture -cne 'win-x64' -or @($manifest.components).Count -ne 10 -or
        $bundled.Count -ne 2 -or $bundled[0].id -cne 'dotnet-sdk' -or $bundled[1].id -cne 'vc-redist' -or
        $bundled[0].version -notmatch '^10\.0\.\d+$' -or $bundled[0].file -cne "dotnet-sdk-$($bundled[0].version)-win-x64.exe" -or
        $bundled[1].file -cne 'vc_redist.x64.exe' -or $bundled[1].version -cne '14.x' -or
        @($bundled | Where-Object { $_.required -isnot [bool] -or $_.default -isnot [bool] -or -not $_.default }).Count) {
        throw 'The required-only profile needs the reviewed Windows x64 .NET SDK and Visual C++ runtime.'
    }
    $publicManifest = [ordered]@{
        contract = $manifest.contract
        schemaVersion = $manifest.schemaVersion
        architecture = $manifest.architecture
        distribution = 'required-only'
        components = $bundled
    } | ConvertTo-Json -Depth 10
    $metadata = [ordered]@{
        'Downloads.html' = [Text.Encoding]::UTF8.GetBytes($linksPage)
        'manifest.json' = [Text.Encoding]::UTF8.GetBytes($publicManifest)
    }
    foreach ($name in 'Install-CerebralPrerequisites.ps1','Cerebral.PrerequisiteDiscovery.ps1') {
        $metadata[$name] = [IO.File]::ReadAllBytes((Join-Path $PSScriptRoot "..\setup\$name"))
    }
    $allowed = @($metadata.Keys) + @($bundled.file)
    # Check ancestors before creating anything, including when only rendering links.
    $chain = [Collections.Generic.Stack[IO.DirectoryInfo]]::new()
    for ($part = [IO.DirectoryInfo]::new($destination); $null -ne $part; $part = $part.Parent) { $chain.Push($part) }
    foreach ($part in $chain) {
        if ($part.Attributes -ne -1 -and ($part.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'Required-only cache paths cannot traverse reparse points.'
        }
    }
    [void][IO.Directory]::CreateDirectory($destination)
    function Get-RequiredCacheFiles {
        $present = @(Get-ChildItem -LiteralPath $destination -Force)
        foreach ($file in $present) {
            if ($file.PSIsContainer -or $file.LinkType -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                $file.Name -cnotin $allowed) {
                throw "Unexpected or linked required-only cache entry: $($file.Name)"
            }
            if ($metadata.Contains($file.Name) -and ($file.Length -ne $metadata[$file.Name].Length -or
                -not [Linq.Enumerable]::SequenceEqual([IO.File]::ReadAllBytes($file.FullName), $metadata[$file.Name]))) {
                throw "Stale required-only cache entry: $($file.Name). Use a fresh directory."
            }
        }
        $present
    }
    $present = @(Get-RequiredCacheFiles)
    $names = @($present | ForEach-Object Name)
    $existing = @($bundled | Where-Object { $_.file -cin $names })
    # A new directory may be seeded with the exact pair, with or without
    # a page generated by -LinksOnly. Never silently repair a partial kit.
    if ($existing.Count -eq 1 -or ($names.Count -ne $allowed.Count -and
        @($names | Where-Object { $_ -cin $metadata.Keys -and $_ -cne 'Downloads.html' }).Count)) {
        throw 'Incomplete required-only cache. Use a fresh directory or seed both Microsoft installers.'
    }
    foreach ($item in $bundled) {
        $target = Join-Path $destination $item.file
        if ($existing.Count -eq 0) {
            if ($LinksOnly) { continue }
            Download $item.download $target $item
            continue
        }
        Assert-RequiredMicrosoftInstaller $item $target
    }
    foreach ($name in $metadata.Keys) {
        if ($name -cin $names -or ($LinksOnly -and $name -cne 'Downloads.html')) { continue }
        $stream = [IO.File]::Open((Join-Path $destination $name), 'CreateNew', 'Write', 'None')
        try { $stream.Write($metadata[$name], 0, $metadata[$name].Length) }
        finally { $stream.Dispose() }
    }
    if ($LinksOnly) {
        [pscustomobject]@{ links = Join-Path $destination 'Downloads.html'; components = @($manifest.components).Count }
        return
    }
    $files = @(Get-RequiredCacheFiles)
    if ($files.Count -ne $allowed.Count) { throw 'Required-only cache inventory changed during preparation.' }
    [pscustomobject]@{ root=$destination; files=$files.Count; bytes=[long](($files | Measure-Object Length -Sum).Sum); complete=$true; distribution='required-only' }
}

if ($RequiredOnly) { New-RequiredPrerequisiteCache; return }

[IO.Directory]::CreateDirectory($destination) | Out-Null
$linksPath = Join-Path $destination 'Downloads.html'
if (-not (Test-Path -LiteralPath $linksPath -PathType Leaf) -or [IO.File]::ReadAllText($linksPath) -cne $linksPage) {
    $temporaryLinks = $linksPath + '.' + [Guid]::NewGuid().ToString('N') + '.partial'
    try {
        [IO.File]::WriteAllText($temporaryLinks, $linksPage)
        [IO.File]::Move($temporaryLinks, $linksPath, $true)
    } finally {
        if (Test-Path -LiteralPath $temporaryLinks -PathType Leaf) { Remove-Item -LiteralPath $temporaryLinks -Force }
    }
}
if ($LinksOnly) {
    [pscustomobject]@{ links = $linksPath; components = @($manifest.components).Count }
    return
}
Copy-Item -LiteralPath $manifestFile -Destination (Join-Path $destination 'manifest.json') -Force
Copy-Item -LiteralPath (Join-Path $PSScriptRoot '..\setup\Install-CerebralPrerequisites.ps1') -Destination (Join-Path $destination 'Install-CerebralPrerequisites.ps1') -Force
Copy-Item -LiteralPath (Join-Path $PSScriptRoot '..\setup\Cerebral.PrerequisiteDiscovery.ps1') -Destination (Join-Path $destination 'Cerebral.PrerequisiteDiscovery.ps1') -Force

foreach ($item in $manifest.components) {
    if ($item.id -eq 'vs-buildtools') { continue }
    $target = Join-Path $destination ([string]$item.file)
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target)) | Out-Null
    Download ([string]$item.download) $target
    $signature = Get-AuthenticodeSignature -LiteralPath $target
    if ($signature.Status -ne 'Valid') { Write-Warning "$($item.id) is not Authenticode-valid ($($signature.Status)); retain the official source metadata and review before public distribution." }
}

if (-not $SkipVisualStudioLayout) {
    $vs = @($manifest.components | Where-Object id -eq 'vs-buildtools')[0]
    $layout = Join-Path $destination 'vs-buildtools-layout'
    [IO.Directory]::CreateDirectory($layout) | Out-Null
    $bootstrapper = Join-Path $layout 'vs_BuildTools.exe'
    Download ([string]$vs.download) $bootstrapper
    $signature = Get-AuthenticodeSignature -LiteralPath $bootstrapper
    if ($signature.Status -ne 'Valid') { throw "Visual Studio Build Tools bootstrapper is not Authenticode-valid: $($signature.Status)" }
    # Windows PowerShell's Start-Process flattens an ArgumentList array without preserving
    # quotes around paths containing spaces. Pass one deliberately quoted command line.
    $layoutArguments = '--layout "{0}" --lang en-US --add Microsoft.VisualStudio.Workload.VCTools --includeRecommended --quiet --wait --norestart' -f $layout.Replace('"', '')
    $process = Start-Process -FilePath $bootstrapper -ArgumentList $layoutArguments -Wait -PassThru
    if ($process.ExitCode -ne 0) { throw "Visual Studio offline layout failed with exit code $($process.ExitCode)." }
    if (-not (Test-Path -LiteralPath (Join-Path $layout 'channelManifest.json') -PathType Leaf)) { throw 'Visual Studio offline layout did not produce channelManifest.json.' }
}

$files = Get-ChildItem -LiteralPath $destination -File -Recurse
[pscustomobject]@{ root=$destination; files=$files.Count; bytes=[long](($files | Measure-Object Length -Sum).Sum); complete=(-not $SkipVisualStudioLayout) }
