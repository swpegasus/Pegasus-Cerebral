[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('cerebral')][string]$ProductRole,
    [Parameter(Mandatory)][string]$ReleaseVersion,
    [Parameter(Mandatory)][string]$ManagedVerifier,
    [Parameter(Mandatory)][string]$InnerInstaller,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [switch]$RenderOnly
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($ReleaseVersion -cnotmatch '^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$') { throw 'Invalid release version.' }
$out = [IO.Path]::GetFullPath($OutputDirectory)
$outItem = Get-Item -LiteralPath $out -Force -ErrorAction Stop
if (-not $outItem.PSIsContainer -or ($outItem.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Output must be an ordinary existing directory.' }
function Read-ResourceIdentity([string]$File, [int]$Id, [string]$Name) {
    $path = [IO.Path]::GetFullPath($File)
    if ($path.IndexOfAny([char[]]@('"', "`r", "`n")) -ge 0) { throw 'Resource path cannot be safely represented in an RC file.' }
    $item = Get-Item -LiteralPath $path -Force -ErrorAction Stop
    if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Resource must be an ordinary file.' }
    $stream = [IO.File]::Open($path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        if ($stream.Length -le 0 -or $stream.Length -gt 512MB) { throw 'Resource length is outside its bound.' }
        $length = $stream.Length
        $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)).ToLowerInvariant()
        if ($stream.Length -ne $length) { throw 'Resource changed during hashing.' }
    } finally { $stream.Dispose() }
    return [pscustomobject]@{ id=$Id; name=$Name; bytes=[long]$length; sha256=$hash; source=$path }
}
function Write-NewUtf8([string]$Path, [string]$Contents) {
    $bytes = [Text.UTF8Encoding]::new($false).GetBytes($Contents)
    $stream = [IO.File]::Open($Path, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try { $stream.Write($bytes, 0, $bytes.Length) } finally { $stream.Dispose() }
}
function HashArray([string]$Hex) {
    return (($Hex -split '(..)' | Where-Object { $_ -cmatch '^[0-9a-f]{2}$' } | ForEach-Object { '0x' + $_ }) -join ',')
}
$items = @(
    (Read-ResourceIdentity $ManagedVerifier 101 'managed-verifier.exe')
    (Read-ResourceIdentity $InnerInstaller 102 'inner-installer.exe')
)
$records = @($items | ForEach-Object { [ordered]@{ id=$_.id; name=$_.name; bytes=$_.bytes; sha256=$_.sha256 } })
$identity = [ordered]@{ contract='pegasus.windows-installer.bootstrap'; version=1; productRole=$ProductRole; releaseVersion=$ReleaseVersion; resources=$records }
$json = ($identity | ConvertTo-Json -Depth 5 -Compress) + "`n"
$identityBytes = [Text.UTF8Encoding]::new($false).GetBytes($json)
if ($identityBytes.Length -gt 65536) { throw 'Bootstrap identity is too large.' }
$identityHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($identityBytes)).ToLowerInvariant()
$identityPath = Join-Path $out 'bootstrap-identity.json'
$headerPath = Join-Path $out 'BootstrapIdentity.generated.h'
$resourcePath = Join-Path $out 'BootstrapResources.generated.rc'
foreach ($path in @($identityPath,$headerPath,$resourcePath)) { if (Test-Path -LiteralPath $path) { throw 'Bootstrap generated file already exists.' } }
$header = @"
#pragma once
#include <array>
#include <cstddef>
namespace PegasusBootstrapIdentity {
inline constexpr size_t ManagedLength = $($items[0].bytes);
inline constexpr size_t InnerLength = $($items[1].bytes);
inline constexpr size_t IdentityLength = $($identityBytes.Length);
inline constexpr std::array<unsigned char, 32> ManagedSha256 = { $(HashArray $items[0].sha256) };
inline constexpr std::array<unsigned char, 32> InnerSha256 = { $(HashArray $items[1].sha256) };
inline constexpr std::array<unsigned char, 32> IdentitySha256 = { $(HashArray $identityHash) };
}
"@
$rc = '101 RCDATA "' + $items[0].source.Replace('\','/') + '"' + "`n" +
      '102 RCDATA "' + $items[1].source.Replace('\','/') + '"' + "`n" +
      '103 RCDATA "' + $identityPath.Replace('\','/') + '"' + "`n"
if ($RenderOnly) {
    # The fixed profile owner performs create-only writes and retains the
    # actual files; these text values grant no compiler or publication rights.
    return [pscustomobject]@{ IdentityText=$json; HeaderText=$header; ResourceScriptText=$rc }
}
Write-NewUtf8 $identityPath $json
Write-NewUtf8 $headerPath $header
Write-NewUtf8 $resourcePath $rc
[pscustomobject]@{ Identity=$identityPath; Header=$headerPath; ResourceScript=$resourcePath; IdentitySha256=$identityHash; Inputs=$items }
