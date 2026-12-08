[CmdletBinding()]
param(
    [ValidateSet('Release','Debug')][string]$Configuration = 'Release',
    [switch]$SkipBuild,
    [switch]$Full,
    [ValidateRange(10,2000)][int]$DesktopPluginIterations = 100,
    [ValidateRange(10,10000)][int]$ServicePluginIterations = 500,
    [string]$DotnetExecutable,
    [string]$DesktopPluginManifest,
    [string[]]$DesktopSuiteManifests = @()
)

$ErrorActionPreference = 'Stop'
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if (-not $DotnetExecutable) {
    $command = Get-Command dotnet -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($command) { $DotnetExecutable = $command.Source }
    else {
        $installed = Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::ProgramFiles)) 'dotnet\dotnet.exe'
        if (Test-Path -LiteralPath $installed -PathType Leaf) { $DotnetExecutable = $installed }
    }
}
if (-not $DotnetExecutable -or -not (Test-Path -LiteralPath $DotnetExecutable -PathType Leaf)) {
    throw 'Could not locate dotnet for release-readiness acceptance.'
}

# Optional component tests take explicit already-produced inputs. Core readiness
# never discovers or builds a named plugin as a side effect.
if ($Full -and ($DesktopSuiteManifests.Count -ne 4 -or [string]::IsNullOrWhiteSpace($DesktopPluginManifest))) {
    throw 'Full component acceptance requires -DesktopPluginManifest and exactly four -DesktopSuiteManifests in the desktop suite order.'
}
foreach ($manifest in @($DesktopPluginManifest) + @($DesktopSuiteManifests)) {
    if ($manifest -and (-not [IO.Path]::IsPathFullyQualified($manifest) -or -not (Test-Path -LiteralPath $manifest -PathType Leaf))) {
        throw "Explicit component acceptance input is missing or not absolute: $manifest"
    }
}

function Invoke-Checked([string]$Label, [string[]]$Arguments, [int]$TimeoutSeconds = 900) {
    Write-Host "[$Label]"
    $start = [Diagnostics.ProcessStartInfo]::new($DotnetExecutable)
    $start.WorkingDirectory = $projectRoot
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    foreach ($argument in $Arguments) { $start.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::Start($start)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit($TimeoutSeconds * 1000)) {
            $process.Kill($true); $process.WaitForExit()
            throw "$Label exceeded the bounded $TimeoutSeconds second acceptance limit."
        }
        $output = $stdout.GetAwaiter().GetResult()
        $errors = $stderr.GetAwaiter().GetResult()
        if ($output) { Write-Host $output.TrimEnd() }
        if ($errors) { Write-Warning $errors.TrimEnd() }
        if ($process.ExitCode -ne 0) { throw "$Label failed with exit code $($process.ExitCode)." }
    } finally { $process.Dispose() }
}

if (-not $SkipBuild) {
    foreach ($project in @('Cerebral.Worker','Cerebral.Integrator','Cerebral.Orchestrator')) {
        Invoke-Checked "Core build $project" @('build', (Join-Path $projectRoot "src/$project/$project.csproj"), '-c', $Configuration, '--disable-build-servers') 1200
    }
    if ($Full) {
        foreach ($project in @('Cerebral.Desktop.Tests','Cerebral.Worker.Tests')) {
            Invoke-Checked "Explicit component acceptance build $project" @('build', (Join-Path $projectRoot "tests/$project/$project.csproj"), '-c', $Configuration, '--disable-build-servers') 1200
        }
    }
}

$desktopTfm = 'net10.0-windows'
$workerTfm = 'net10.0'
$orchestrator = Join-Path $projectRoot "src\Cerebral.Orchestrator\bin\$Configuration\$desktopTfm\Cerebral.Orchestrator.dll"
$configurationApp = Join-Path $projectRoot "src\Cerebral.Integrator\bin\$Configuration\$desktopTfm\Cerebral.Integrator.dll"
$desktopTests = Join-Path $projectRoot "tests\Cerebral.Desktop.Tests\bin\$Configuration\$desktopTfm\Cerebral.Desktop.Tests.dll"
$workerTests = Join-Path $projectRoot "tests\Cerebral.Worker.Tests\bin\$Configuration\$workerTfm\Cerebral.Worker.Tests.dll"
foreach ($required in @($orchestrator, $configurationApp)) {
    if (-not (Test-Path -LiteralPath $required -PathType Leaf)) { throw "Acceptance input is missing: $required" }
}

Invoke-Checked 'Source startup contract' @($orchestrator, '--check-source-local-options') 60
Invoke-Checked 'Configuration recovery surface' @($configurationApp, '--check-ui') 120
Invoke-Checked 'Retained tray lifecycle and splash diagnostics' @($orchestrator, '--check-desktop-lifecycle') 180
if ($Full) {
    foreach ($required in @($desktopTests, $workerTests)) {
        if (-not (Test-Path -LiteralPath $required -PathType Leaf)) { throw "Explicit component acceptance assembly is missing: $required" }
    }
    Invoke-Checked 'Service plugin failure stress' @($workerTests, '--plugin-stress', $ServicePluginIterations.ToString()) 300
    Invoke-Checked 'Desktop plugin failure stress' @($desktopTests, '--plugin-stress', $DesktopPluginManifest, $DesktopPluginIterations.ToString()) 300
    Invoke-Checked 'Desktop deterministic suite' (@($desktopTests) + $DesktopSuiteManifests) 900
    Invoke-Checked 'Worker deterministic suite' @($workerTests) 1800
}

Write-Host "Pegasus Cerebral core release readiness passed ($Configuration; ExplicitComponentSuite=$($Full.IsPresent))."
