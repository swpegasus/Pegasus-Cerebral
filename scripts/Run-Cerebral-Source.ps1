param(
    [string]$DataDirectory = (Join-Path $env:LOCALAPPDATA 'Pegasus\Cerebral\Source'),
    [string]$ModelPath = 'C:\ProgramData\Pegasus\Cerebral\models\qwen35-9b.gguf',
    [string]$LlamaServerPath = 'C:\Program Files\Pegasus\Cerebral\Applications\Worker\runtime\llama-server.exe',
    [switch]$Tray,
    [string]$QualifiedCohortContract,
    [string]$QualifiedCohortContractSha256,
    [ValidateSet('Inspect', 'Plan', 'Launch')]
    [string]$CohortAction = 'Inspect'
)

$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot

# An explicit cohort is a separate, pinned attachment route. Its default only inspects.
$qualifiedCohortSelected = $PSBoundParameters.ContainsKey('QualifiedCohortContract') -or
    $PSBoundParameters.ContainsKey('QualifiedCohortContractSha256')
if ($qualifiedCohortSelected) {
    try {
        if ([string]::IsNullOrWhiteSpace($QualifiedCohortContract) -or
            [string]::IsNullOrWhiteSpace($QualifiedCohortContractSha256)) {
            @{ schema = 'pegasus.source-launch-result/1'; success = $false; outcome = 'refused';
                code = 'qualified_source_contract_and_sha_required'; action = $CohortAction } | ConvertTo-Json -Depth 4
            exit 2
        }
        $qualifiedLauncher = Join-Path $projectRoot 'build\Core\OwnerQuiescence\QualifiedSourceLauncher.ps1'
        . $qualifiedLauncher
        $qualifiedCohortParameters = @{
            Action = $CohortAction
            ContractPath = $QualifiedCohortContract
            ExpectedContractSha256 = $QualifiedCohortContractSha256
            ExplicitLegacyOptions = @($PSBoundParameters.Keys | Where-Object { $_ -in @('ModelPath', 'LlamaServerPath', 'Tray') })
        }
        if ($PSBoundParameters.ContainsKey('DataDirectory')) {
            $qualifiedCohortParameters.RequestedDataDirectory = $DataDirectory
        }
        $qualifiedCohortResult = Invoke-QualifiedSourceLauncher @qualifiedCohortParameters
        $qualifiedCohortResult | ConvertTo-Json -Depth 16
        if ($qualifiedCohortResult.success -ne $true) { exit 2 }
    }
    catch {
        # Runtime diagnostics belong to the helper's bounded result, never an arbitrary exception body.
        @{ schema = 'pegasus.source-launch-result/1'; success = $false; outcome = 'refused';
            code = 'qualified_source_entry_failed'; action = $CohortAction } | ConvertTo-Json -Depth 4
        exit 2
    }
    return
}
if ($PSBoundParameters.ContainsKey('CohortAction')) {
    throw 'CohortAction requires an explicit QualifiedCohortContract and its expected SHA256.'
}

$application = Join-Path $projectRoot 'src\Cerebral.Orchestrator\bin\Release\net10.0-windows\Cerebral.Orchestrator.exe'

foreach ($required in @(
    @{ Label = 'Release source build'; Path = $application },
    @{ Label = 'Local GGUF model'; Path = $ModelPath },
    @{ Label = 'llama.cpp runtime'; Path = $LlamaServerPath }
)) {
    if (-not (Test-Path -LiteralPath $required.Path -PathType Leaf)) {
        throw "$($required.Label) was not found at '$($required.Path)'. Build the source or supply the correct explicit path."
    }
}

$start = [System.Diagnostics.ProcessStartInfo]::new($application)
$start.UseShellExecute = $false
$start.WorkingDirectory = Split-Path -Parent $application
foreach ($argument in @('--source-local', $DataDirectory, '--model', $ModelPath, '--llama-server', $LlamaServerPath)) {
    [void]$start.ArgumentList.Add($argument)
}
if ($Tray) { [void]$start.ArgumentList.Add('--tray') }

$process = [System.Diagnostics.Process]::Start($start)
if ($null -eq $process) { throw 'Pegasus Cerebral did not start.' }
"Pegasus Cerebral source started as process $($process.Id)."
