#requires -Version 7.6
[CmdletBinding()]
param(
    [string]$PublishedConversationDll,
    [string]$ConversationDeps
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$builderPath = Join-Path $projectRoot 'scripts\build.ps1'
$tokens = $null
$errors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile($builderPath, [ref]$tokens, [ref]$errors)
if ($errors.Count -ne 0) { throw 'The current builder did not parse.' }
$definitions = @($ast.EndBlock.Statements | Where-Object {
    $_ -is [Management.Automation.Language.FunctionDefinitionAst] -and
    $_.Name -cin @('Resolve-IsolatedPublishRoot','Publish-ConversationCompanion')
})
if ($definitions.Count -ne 2 -or @($definitions | Select-Object -ExpandProperty Name -Unique).Count -ne 2) {
    throw 'The closed companion helper set is missing or ambiguous.'
}
foreach ($definition in $definitions) { . ([scriptblock]::Create($definition.Extent.Text)) }

$checks = 0
function Check([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }
    $script:checks++
}
function RefusesMessage([scriptblock]$Action, [string]$Expected) {
    try { & $Action | Out-Null }
    catch {
        $underlying = $_.Exception.GetBaseException()
        Check ($underlying.Message -ceq $Expected) "Unexpected refusal: $($underlying.Message)"
        return
    }
    throw "Expected refusal was absent: $Expected"
}
function RefusesMalformedPe([scriptblock]$Action) {
    try { & $Action | Out-Null }
    catch {
        $meaningful = $_.Exception
        for ($depth = 0; $depth -lt 4; $depth++) {
            if ($meaningful -is [Management.Automation.MethodInvocationException] -or
                $meaningful -is [Reflection.TargetInvocationException]) {
                if ($null -eq $meaningful.InnerException) { break }
                $meaningful = $meaningful.InnerException
                continue
            }
            break
        }
        Check ($meaningful -is [BadImageFormatException]) `
            "Malformed PE did not reach component metadata: $($meaningful.GetType().FullName)"
        return
    }
    throw 'Malformed PE was accepted.'
}

$ownedRoot = Join-Path ([IO.Path]::GetTempPath()) ('CerebralConversationCompanion-' + [Guid]::NewGuid().ToString('N'))
$builderRoot = Join-Path $ownedRoot 'builder'
$buildRoot = Join-Path $builderRoot 'build'
try {
    [IO.Directory]::CreateDirectory($buildRoot) | Out-Null
    $destination = Join-Path $buildRoot 'companion-1'
    Check ((Resolve-IsolatedPublishRoot -Candidate $destination -ProjectRoot $builderRoot `
        -Configuration Release -Publish -DesktopOnly) -ceq $destination) 'A fresh canonical companion destination was refused.'
    $modeRefusal = '-IsolatedPublishRoot requires unsigned Release -Publish, optionally -DesktopOnly, without installer, skip, WindowsOnly, or signing.'
    RefusesMessage { Resolve-IsolatedPublishRoot -Candidate $destination -ProjectRoot $builderRoot `
        -Configuration Release -Publish -DesktopOnly -SignWindows } $modeRefusal
    RefusesMessage { Resolve-IsolatedPublishRoot -Candidate $destination -ProjectRoot $builderRoot `
        -Configuration Release -Publish -DesktopOnly -Installer } $modeRefusal
    [IO.Directory]::CreateDirectory($destination) | Out-Null
    RefusesMessage { Resolve-IsolatedPublishRoot -Candidate $destination -ProjectRoot $builderRoot `
        -Configuration Release -Publish -DesktopOnly } '-IsolatedPublishRoot must not already exist.'
    [IO.Directory]::Delete($destination)
    $artifacts = Join-Path $ownedRoot 'artifacts'
    $candidateRoot = Join-Path $artifacts 'bin\Cerebral.Conversation\release_win-x64'
    $workerStage = Join-Path $ownedRoot 'stage'
    $workerDirectory = Join-Path $workerStage 'Applications\Worker'
    $manifestDirectory = Join-Path $builderRoot 'src\Cerebral.Conversation'
    [IO.Directory]::CreateDirectory($candidateRoot) | Out-Null
    [IO.Directory]::CreateDirectory($workerDirectory) | Out-Null
    [IO.Directory]::CreateDirectory($manifestDirectory) | Out-Null
    [IO.File]::Copy((Join-Path $projectRoot 'src\Cerebral.Conversation\service-plugin.json'),
        (Join-Path $manifestDirectory 'service-plugin.json'))
    [IO.File]::WriteAllBytes((Join-Path $candidateRoot 'Cerebral.Conversation.dll'), [byte[]](1,2,3))
    [IO.File]::WriteAllText((Join-Path $candidateRoot 'Cerebral.Conversation.deps.json'), '{}')
    [IO.File]::WriteAllBytes((Join-Path $workerDirectory 'Cerebral.Conversation.dll'), [byte[]](3,2,1))
    RefusesMessage { Publish-ConversationCompanion -ArtifactsRoot $artifacts -WorkerStage $workerStage `
        -DestinationRoot $destination -ProjectRoot $builderRoot } 'Conversation DLL and companion deps are absent or ambiguous in the same Worker publish.'
    Check (-not [IO.Directory]::Exists($destination)) 'Mismatched bytes created an output directory.'
    [IO.File]::WriteAllBytes((Join-Path $workerDirectory 'Cerebral.Conversation.dll'), [byte[]](1,2,3))
    RefusesMalformedPe { Publish-ConversationCompanion -ArtifactsRoot $artifacts -WorkerStage $workerStage `
        -DestinationRoot $destination -ProjectRoot $builderRoot }
    Check (-not [IO.Directory]::Exists($destination)) 'Malformed PE created an output directory.'
    $source = Get-Content -LiteralPath $builderPath -Raw
    Check ($source.Contains('CreateNew') -and $source.Contains('requiresBuilderExitZero=$true') -and
        $source.Contains('signingQualified=$false') -and $source.Contains('installationQualified=$false')) `
        'The output lost its create-only or data-only boundary.'
    Check ($source.Contains("if (`$conversationCompanionSelected)") -and
        $source.Contains('Publish-ConversationCompanion -ArtifactsRoot $publishArtifacts')) `
        'The optional producer is no longer connected to the Worker publish.'
    $positive = -not [string]::IsNullOrWhiteSpace($PublishedConversationDll) -or
        -not [string]::IsNullOrWhiteSpace($ConversationDeps)
    if ($positive) {
        if ([string]::IsNullOrWhiteSpace($PublishedConversationDll) -or [string]::IsNullOrWhiteSpace($ConversationDeps) -or
            -not [IO.Path]::IsPathFullyQualified($PublishedConversationDll) -or
            -not [IO.Path]::IsPathFullyQualified($ConversationDeps) -or
            [IO.Path]::GetFileName($PublishedConversationDll) -cne 'Cerebral.Conversation.dll' -or
            [IO.Path]::GetFileName($ConversationDeps) -cne 'Cerebral.Conversation.deps.json' -or
            -not [IO.Path]::GetDirectoryName($PublishedConversationDll).Equals(
                [IO.Path]::GetDirectoryName($ConversationDeps),[StringComparison]::OrdinalIgnoreCase)) {
            throw 'Positive input must be one explicit normal Conversation DLL and its sibling deps.'
        }
        $sourceDll = Get-Item -LiteralPath $PublishedConversationDll -Force -ErrorAction Stop
        $sourceDeps = Get-Item -LiteralPath $ConversationDeps -Force -ErrorAction Stop
        foreach ($input in @($sourceDll,$sourceDeps)) {
            if ($input.PSIsContainer -or ($input.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                -not [string]::IsNullOrEmpty([string]$input.LinkType)) { throw 'Positive input is linked or not a file.' }
        }
        $dllBefore = (Get-FileHash -LiteralPath $sourceDll.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        $depsBefore = (Get-FileHash -LiteralPath $sourceDeps.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        $manifestBefore = (Get-FileHash -LiteralPath (Join-Path $manifestDirectory 'service-plugin.json') -Algorithm SHA256).Hash.ToLowerInvariant()
        $positiveArtifacts = Join-Path $ownedRoot 'positive-artifacts'
        $positiveBin = Join-Path $positiveArtifacts 'bin\Cerebral.Conversation\release_win-x64'
        $positiveStage = Join-Path $ownedRoot 'positive-stage'
        $positiveWorker = Join-Path $positiveStage 'Applications\Worker'
        [IO.Directory]::CreateDirectory($positiveBin) | Out-Null
        [IO.Directory]::CreateDirectory($positiveWorker) | Out-Null
        [IO.File]::Copy($sourceDll.FullName,(Join-Path $positiveBin 'Cerebral.Conversation.dll'))
        [IO.File]::Copy($sourceDeps.FullName,(Join-Path $positiveBin 'Cerebral.Conversation.deps.json'))
        [IO.File]::Copy($sourceDll.FullName,(Join-Path $positiveWorker 'Cerebral.Conversation.dll'))
        $positiveOutput = Join-Path $buildRoot 'positive-companion-1'
        Publish-ConversationCompanion -ArtifactsRoot $positiveArtifacts -WorkerStage $positiveStage `
            -DestinationRoot $positiveOutput -ProjectRoot $builderRoot
        $package = Join-Path $positiveOutput 'package'
        $expected = [ordered]@{
            'Cerebral.Conversation.dll'=$dllBefore
            'Cerebral.Conversation.deps.json'=$depsBefore
            'service-plugin.json'=$manifestBefore
        }
        Check ((@((Get-ChildItem -LiteralPath $package -Force).Name | Sort-Object) -join '|') -ceq
            (@($expected.Keys | Sort-Object) -join '|')) 'Positive package membership changed.'
        foreach ($name in $expected.Keys) {
            Check ((Get-FileHash -LiteralPath (Join-Path $package $name) -Algorithm SHA256).Hash.ToLowerInvariant() -ceq $expected[$name]) `
                "Positive package bytes differ: $name"
        }
        $report = Get-Content -LiteralPath (Join-Path $positiveOutput 'companion-report.json') -Raw | ConvertFrom-Json
        Check ($report.schema -ceq 'cerebral.conversation-companion-output/1' -and
            $report.workerDllSha256 -ceq $dllBefore -and $report.requiresBuilderExitZero -eq $true -and
            $report.signingQualified -eq $false -and $report.installationQualified -eq $false -and
            @($report.package).Count -eq 3) 'Positive report overclaims or lost its byte cohort.'
        Check ((Get-FileHash -LiteralPath $sourceDll.FullName -Algorithm SHA256).Hash.ToLowerInvariant() -ceq $dllBefore -and
            (Get-FileHash -LiteralPath $sourceDeps.FullName -Algorithm SHA256).Hash.ToLowerInvariant() -ceq $depsBefore -and
            (Get-FileHash -LiteralPath (Join-Path $manifestDirectory 'service-plugin.json') -Algorithm SHA256).Hash.ToLowerInvariant() -ceq $manifestBefore) `
            'Positive input changed during owned-file checks.'
        RefusesMessage { Publish-ConversationCompanion -ArtifactsRoot $positiveArtifacts -WorkerStage $positiveStage `
            -DestinationRoot $positiveOutput -ProjectRoot $builderRoot } '-IsolatedPublishRoot must not already exist.'
        Check ((Get-FileHash -LiteralPath (Join-Path $package 'Cerebral.Conversation.dll') -Algorithm SHA256).Hash.ToLowerInvariant() -ceq $dllBefore) `
            'Collision attempt changed the original package.'
    }
    $positiveLabel = if ($positive) { 'owned-file positive' } else { 'positive not run' }
    Write-Output "PASS $checks focused companion controls; $positiveLabel. No normal publisher or signer ran."
} finally {
    if ([IO.Directory]::Exists($ownedRoot)) {
        # Only this fixture's GUID-named tree is removed; a failing real build is never cleaned here.
        [IO.Directory]::Delete($ownedRoot, $true)
    }
}
