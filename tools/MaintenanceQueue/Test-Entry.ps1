# Parser and actual unelevated refusal; no runtime/service effects.
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$errorsFound=@()
foreach ($file in @(Get-ChildItem -LiteralPath $PSScriptRoot -File | Where-Object Extension -in @('.ps1','.psm1'))) {
    $tokens=$null; $errors=$null
    [void][Management.Automation.Language.Parser]::ParseFile($file.FullName,[ref]$tokens,[ref]$errors)
    $errorsFound += @($errors)
}
if ($errorsFound.Count) { throw 'PowerShell parser errors.' }
$temporaryRoot=Join-Path 'C:\CodexProjects\Pegasus Cerebral\.tmp' "maintenance-refusal-$([guid]::NewGuid().ToString('N'))"
$output=@(& (Join-Path $PSHOME 'pwsh.exe') -NoLogo -NoProfile -NonInteractive -File (Join-Path $PSScriptRoot 'Start-MaintenanceQueue.ps1') -Root $temporaryRoot 2>&1) -join "`n"
$refusalExit=$LASTEXITCODE
if ($refusalExit -ne 1 -or -not $output.Contains('Administrator elevation is required') -or -not $output.Contains('Run Cerebral Maintenance Queue (Administrator)')) { throw 'Expected actionable elevation refusal not observed.' }
if (Test-Path -LiteralPath $temporaryRoot) { throw 'Unelevated entry created runtime files.' }
[ordered]@{ passed=$true; parserErrors=0; actualUnelevatedExit=$refusalExit; actionableMessage=$true; runtimeCreated=$false; elevatedAcceptance=$false } | ConvertTo-Json
