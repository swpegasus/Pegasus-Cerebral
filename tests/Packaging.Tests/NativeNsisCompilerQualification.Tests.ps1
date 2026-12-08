[CmdletBinding()]
param()

# Execution is a separate Root allocation. Use a persistent ordinary host with
# no outer kill/deadline. This stages one fixed distribution and invokes ONE
# expected-error compiler child; it never executes an installer or deletes files.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not [OperatingSystem]::IsWindows() -or -not [Environment]::Is64BitProcess) { throw 'Use a fresh ordinary x64 Windows PowerShell 7 host.' }
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
try {
    if ([Diagnostics.Process]::GetCurrentProcess().SessionId -le 0 -or
        $identity.ImpersonationLevel -ne [Security.Principal.TokenImpersonationLevel]::None -or
        ([Security.Principal.WindowsPrincipal]::new($identity)).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Do not elevate or impersonate the NSIS qualification.' }
} finally { $identity.Dispose() }
$root = 'C:\CodexProjects\Pegasus Cerebral'
$expected = Join-Path $root 'tests\Packaging.Tests'
if (-not $PSScriptRoot.Equals($expected,[StringComparison]::OrdinalIgnoreCase)) { throw 'Use only the fixed task-owned fixture source path.' }
foreach ($name in @('Cerebral.NativeBootstrap.Qualification.NativeNsisCompilerQualification','Pegasus.InstallerBuild.Shared.OwnedBuildProcess','Pegasus.InstallerBuild.Shared.OwnedBuildJob','Pegasus.InstallerBuild.Shared.RetainedBuildInputs','Pegasus.InstallerBuild.Shared.RetainedWindowsPath')) {
    if ($name -as [type]) { throw 'A preloaded helper cannot be substituted; use a fresh host.' }
}
$shared = Join-Path $root 'tools\SharedInstallerNative\v1'
$sources = @(
    (Join-Path $shared 'RetainedWindowsPath.cs'), (Join-Path $shared 'RetainedBuildInputs.cs'),
    (Join-Path $shared 'OwnedBuildJob.cs'), (Join-Path $shared 'OwnedBuildProcess.cs'),
    (Join-Path $PSScriptRoot 'NativeNsisCompilerQualification.cs')
)
$pins = @(
    'db8724b2cd416cb309b392fb51c96d8231c3142fbc6de57bd9def0571452941f',
    '34ea0d954c58386b39bd84be8957fdab3b6df2e483bbe32197bf7276b47cdb69',
    'f0f5dffd63c30a3faa50b694c17141e27c542eabf1b00ff8b3abef5cf6de528d',
    'f2e7b9b8c00d5438c54faf25204f72fab20a8577630434495efb24e3e1088a41',
    'eecda4ecff972ea0a1b74fcff332c92b57bf16559d5b964eb40caf02bc47ac9c'
)
$holds = [Collections.Generic.List[IDisposable]]::new()
$owner = $null; $primary = $null; $settled = $false; $ownerClosed = $false
$instance = $null; $operation = $null; $json = $null; $actual = $null
function Warn-Retained([string]$Message) { try { [Console]::Error.WriteLine($Message) } catch {} }
function Require-OriginalObservation([object]$Value) {
    if ($Value.InstanceId -ne $script:instance -or $Value.OperationId -ne $script:operation) { throw 'The observation is not the original qualification instance and operation.' }
}
function Require-FixedRefusal([scriptblock]$Action) {
    $refusal = $null
    try { & $Action | Out-Null } catch { $refusal = $_.Exception }
    while ($null -ne $refusal -and $null -ne $refusal.InnerException) { $refusal = $refusal.InnerException }
    if ($refusal -isnot [InvalidOperationException]) { throw 'The original qualification did not refuse at its retained-operation boundary.' }
}
try {
    # Cooperative named-file source custody for Add-Type. The actual helper then
    # captures these same code files plus canonical ancestors before any staging.
    # This is not a complete compiled-byte, publisher or native-loader proof.
    for ($index = 0; $index -lt $sources.Count; $index++) {
        $item = Get-Item -LiteralPath $sources[$index] -Force
        if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'A fixed compilation source is redirected or is a directory.' }
        $stream = [IO.File]::Open($sources[$index],[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
        $holds.Add($stream)
        if ($stream.Length -le 0 -or $stream.Length -gt 131072) { throw 'A fixed qualification source exceeds its pre-hash byte bound.' }
        $sha = [Convert]::ToHexStringLower([Security.Cryptography.SHA256]::HashData($stream)); $stream.Position = 0
        if ($sha -cne $pins[$index]) { throw 'A fixed qualification source differs from the reviewed pin.' }
    }
    $holds.Add([IO.File]::Open($PSCommandPath,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read))
    Add-Type -LiteralPath $sources -ErrorAction Stop
    $owner = [Cerebral.NativeBootstrap.Qualification.NativeNsisCompilerQualification]::StageFixedArchive()
    $instance = $owner.InstanceId; $operation = $owner.OperationId
    if ($owner.StartExpectedCompilerError() -ne $operation) { throw 'The fixed start changed the original operation identity.' }
    # Cancellation must retain the original unobserved operation even if the
    # fast error child has already physically exited. This is not a live-child claim.
    $actual = $owner.Observe([TimeSpan]::FromSeconds(1),[Threading.CancellationToken]::new($true))
    Require-OriginalObservation $actual
    if ($actual.State -cne 'Unknown') { throw 'Canceled observation did not retain the original unobserved operation.' }
    Require-FixedRefusal { $owner.Dispose() }
    Require-FixedRefusal { $owner.StartExpectedCompilerError() }
    do {
        $actual = $owner.Observe([TimeSpan]::FromSeconds(20),[Threading.CancellationToken]::None)
        Require-OriginalObservation $actual
        if ($actual.State -ceq 'Unknown') { Warn-Retained 'The SAME NSIS qualification remains uncertain; retaining host, tool, archive, inputs and drains. No retry/termination.' }
    } while ($actual.State -in @('Unknown','Running'))
    $settled = $true
    $json = $owner.ValidateExpectedError()
}
catch { $primary = $_.Exception }
finally {
    if ($null -eq $owner -and ('Cerebral.NativeBootstrap.Qualification.NativeNsisCompilerQualification' -as [type])) {
        $owner = [Cerebral.NativeBootstrap.Qualification.NativeNsisCompilerQualification]::FindRetained()
        if ($null -ne $owner) { $instance = $owner.InstanceId; $operation = $owner.OperationId }
    }
    if ($null -ne $owner -and -not $settled) {
        while (-not $settled -and -not $ownerClosed) {
            try {
                $actual = $owner.Observe([TimeSpan]::FromSeconds(20),[Threading.CancellationToken]::None)
                Require-OriginalObservation $actual
                $settled = $actual.State -in @('Completed','CaptureFailed','NeverStarted')
            }
            catch {
                # This is the original owner's terminal-only release check,
                # never an inference from process absence, an ID or a deadline.
                try { $owner.Dispose(); $ownerClosed = $true }
                catch {
                    Warn-Retained 'Original NSIS settlement/release is unavailable; preserving this SAME host and all retained objects.'
                    [Threading.Thread]::Sleep(1000)
                }
            }
        }
    }
    $failures = [Collections.Generic.List[Exception]]::new()
    if ($null -ne $owner -and -not $ownerClosed) { try { $owner.Dispose() } catch { $failures.Add($_.Exception) } }
    foreach ($hold in $holds) { try { $hold.Dispose() } catch { $failures.Add($_.Exception) } }
    if ($failures.Count -ne 0) {
        if ($null -ne $primary) { $failures.Insert(0,$primary) }
        throw [AggregateException]::new('NSIS qualification close failed; preserve all staged tools/files and original evidence.',$failures)
    }
}
if ($null -ne $primary) {
    if ($null -ne $actual) {
        try {
            $outText = [string]$actual.Stdout; $errText = [string]$actual.Stderr
            Warn-Retained ('Original diagnostic only: '+$actual.State+'/'+$actual.ExitCode+' startError='+$actual.StartError+"`nstdout head:`n"+
                $outText.Substring(0,[Math]::Min(2048,$outText.Length))+"`nstderr head:`n"+$errText.Substring(0,[Math]::Min(2048,$errText.Length)))
        } catch {} # A presentation failure must not replace the original error.
    }
    throw $primary
}
Write-Output $json
Write-Output 'PASS fixed NSIS expected-error fixture: ONE compiler child intentionally exited1, job/drains settled, no installer admitted/executed. All staged tools and TEMP preserved.'
