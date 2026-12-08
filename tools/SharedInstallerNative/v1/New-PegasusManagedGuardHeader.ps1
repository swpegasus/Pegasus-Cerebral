[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('cerebral')][string]$ProductRole,
    [Parameter(Mandatory)][string]$ManagedVerifier,
    [Parameter(Mandatory)][string]$OutputHeader,
    [switch]$RenderOnly
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$path = [IO.Path]::GetFullPath($ManagedVerifier)
$item = Get-Item -LiteralPath $path -Force -ErrorAction Stop
if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Managed payload must be an ordinary file.' }
$stream = [IO.File]::Open($path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
try {
    if ($stream.Length -le 0 -or $stream.Length -gt 512MB) { throw 'Managed payload length is outside its bound.' }
    $length = $stream.Length
    $hashBytes = [Security.Cryptography.SHA256]::HashData($stream)
    if ($stream.Length -ne $length) { throw 'Managed payload changed during hashing.' }
} finally { $stream.Dispose() }
$hash = (($hashBytes | ForEach-Object { '0x' + $_.ToString('x2') }) -join ',')
$role = 2
$text = @"
#pragma once
#include <array>
#include <cstddef>
#include <cstdint>
namespace PegasusGuardIdentity {
inline constexpr std::uint16_t Version = 1;
inline constexpr std::uint16_t Role = $role;
inline constexpr size_t ManagedLength = $length;
inline constexpr std::array<unsigned char, 32> ManagedSha256 = { $hash };
}
"@
$out = [IO.Path]::GetFullPath($OutputHeader)
if ($RenderOnly) {
    # The fixed profile owner writes and retains the returned bytes. This
    # rendering result is generation data, never file custody or admission.
    return [pscustomobject]@{ HeaderText=$text; ProductRole=$ProductRole; ManagedLength=$length; ManagedSha256=[Convert]::ToHexString($hashBytes).ToLowerInvariant() }
}
$file = [IO.File]::Open($out, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
try { $bytes = [Text.UTF8Encoding]::new($false).GetBytes($text); $file.Write($bytes, 0, $bytes.Length) } finally { $file.Dispose() }
[pscustomobject]@{ Header=$out; ProductRole=$ProductRole; ManagedLength=$length; ManagedSha256=[Convert]::ToHexString($hashBytes).ToLowerInvariant() }
