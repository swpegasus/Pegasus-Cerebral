[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
if ($MyInvocation.InvocationName -ne '.') {
    throw 'Dot-source this fixture entry in the reviewed retained ordinary-user PowerShell host.'
}

# The C-owned driver is the sole cache, compiler, process, and cleanup owner.
# Keep this reviewed leaf open without write/delete sharing while it verifies
# its own complete source and ancestor cohort and runs the fixed fixture.
$unicodeFixtureEntryDriverPath = 'C:\CodexProjects\Pegasus Cortex\tools\windows-installer\tests\Invoke-NoEffectUnicodeInterop.ps1'
$unicodeFixtureEntryExpectedBytes = 11974L
$unicodeFixtureEntryExpectedSha256 = '7ba763655a7b6942832c1bb177034119d76e6a32167a84c90aa2ac4ba560223d'
if (-not (Test-Path -LiteralPath $unicodeFixtureEntryDriverPath -PathType Leaf)) {
    throw 'The reviewed shared Unicode fixture driver is unavailable.'
}
if (((Get-Item -LiteralPath $unicodeFixtureEntryDriverPath).Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
    throw 'The reviewed shared Unicode fixture driver is a reparse point.'
}
$unicodeFixtureEntryDriverStream = [IO.FileStream]::new($unicodeFixtureEntryDriverPath, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
try {
    if ($unicodeFixtureEntryDriverStream.Length -ne $unicodeFixtureEntryExpectedBytes -or
        (Get-FileHash -InputStream $unicodeFixtureEntryDriverStream -Algorithm SHA256).Hash.ToLowerInvariant() -cne $unicodeFixtureEntryExpectedSha256) {
        throw 'The held shared Unicode fixture driver differs from its reviewed pin.'
    }
    $unicodeFixtureEntryDriverStream.Position = 0
    . $unicodeFixtureEntryDriverPath -ExpectedDriverSha256 $unicodeFixtureEntryExpectedSha256
} finally {
    $unicodeFixtureEntryDriverStream.Dispose()
}
