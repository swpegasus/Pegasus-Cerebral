[CmdletBinding()]
param([switch]$ManifestCompatibilityOnly)

$ErrorActionPreference = 'Stop'
$projectRoot = [IO.Path]::GetFullPath([IO.Path]::Combine($PSScriptRoot, '..', '..'))
Import-Module ([IO.Path]::Combine($projectRoot, 'setup', 'Cerebral.DesktopPluginPackage.psm1')) -Force
Add-Type -AssemblyName System.IO.Compression
$utf8 = [Text.UTF8Encoding]::new($false, $true)

function Read-ManifestFixture([byte[]]$Bytes) {
    $manifestStream = [IO.MemoryStream]::new($Bytes, $false)
    try { return Read-CerebralDesktopPluginPackageManifest -Stream $manifestStream } finally { $manifestStream.Dispose() }
}
function Assert-ManifestRefusal([byte[]]$Bytes, [string]$Label, [string]$Message, [type]$Cause) {
    $failure = $null
    try { [void](Read-ManifestFixture $Bytes) } catch { $failure = $_.Exception }
    if ($null -eq $failure) { throw "Manifest guard admitted $Label." }
    if ($null -ne $Cause) {
        $current = $failure
        while ($null -ne $current -and -not $Cause.IsInstanceOfType($current)) { $current = $current.InnerException }
        if ($null -eq $current) { throw "Manifest $Label refused for an unexpected cause: $($failure.GetType().Name)" }
    } elseif (-not $failure.Message.Contains($Message)) {
        throw "Manifest $Label refused for an unexpected reason: $($failure.Message)"
    }
}
function New-ResourceFixturePackage([string]$Path, [byte[]]$Manifest) {
    $output = [IO.File]::Open($Path, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try {
        $zip = [IO.Compression.ZipArchive]::new($output, [IO.Compression.ZipArchiveMode]::Create, $false)
        try {
            $manifestOutput = $zip.CreateEntry('cerebral-plugin.json').Open()
            try { $manifestOutput.Write($Manifest, 0, $Manifest.Length) } finally { $manifestOutput.Dispose() }
            $resourceOutput = $zip.CreateEntry('plugin/Resources/Runtime/tool.exe').Open()
            $bytes = [Text.Encoding]::UTF8.GetBytes('controlled resource')
            try { $resourceOutput.Write($bytes, 0, $bytes.Length) } finally { $resourceOutput.Dispose() }
        } finally { $zip.Dispose() }
    } finally { $output.Dispose() }
}
function Invoke-ManifestCompatibilityChecks([string]$Scratch) {
    $one = '{"schemaVersion":1,"contract":"pegasus.cerebral.plugin","kind":"desktop","id":"test.plugin","name":"Test","version":"1.0.0","description":"Test","payload":"plugin/desktop-plugin.json","settingsMode":"none"}'
    $resource = '{"id":"runtime","kind":"tool","source":"Resources/Runtime","destination":"Test/Runtime"}'
    $two = $one.Replace('"schemaVersion":1', '"schemaVersion":2').TrimEnd('}') + ',"resources":[' + $resource + ']}'
    $facet = 'cerebral.desktop.text-entry-submission-lifecycle/1'
    $three = $two.Replace('"schemaVersion":2', '"schemaVersion":3').TrimEnd('}') + ',"requiredHostFacets":["' + $facet + '"]}'
    foreach ($item in @($one, $two, $three)) {
        $value = Read-ManifestFixture ($utf8.GetBytes($item))
        if ($value.id -cne 'test.plugin') { throw 'A supported manifest failed to retain its identity.' }
    }
    $escapedRoot = $three.Replace('"schemaVersion":', '"schema\u0056ersion":')
    if ((Read-ManifestFixture ($utf8.GetBytes($escapedRoot))).schemaVersion -ne 3) { throw 'A valid escaped root member was refused.' }
    $escapedResource = $three.Replace('"source":', '"sour\u0063e":')
    if ((Read-ManifestFixture ($utf8.GetBytes($escapedResource))).resources[0].source -cne 'Resources/Runtime') { throw 'A valid escaped resource member was refused.' }
    $emptyResources = $three.Replace('[' + $resource + ']', '[]')
    if ((Read-ManifestFixture ($utf8.GetBytes($emptyResources))).schemaVersion -ne 3) { throw 'Facet-only schema 3 was refused.' }
    foreach ($mode in @('defaults','current')) {
        $settings = $one.Replace('"none"', ('"' + $mode + '"')).TrimEnd('}') + ',"settingsEntry":"settings.json"}'
        if ((Read-ManifestFixture ($utf8.GetBytes($settings))).settingsMode -cne $mode) { throw 'Supported settings mode changed.' }
        Assert-ManifestRefusal ($utf8.GetBytes($settings.Replace('settings.json', 'portable-settings.json'))) ($mode + ' wrong settings entry') 'settings entry is invalid' $null
    }
    [void](Read-ManifestFixture ($utf8.GetBytes($one.TrimEnd('}') + ',"settingsEntry":null}')))
    Assert-ManifestRefusal ($utf8.GetBytes($one.TrimEnd('}') + ',"settingsEntry":"settings.json"}')) 'none with settings entry' 'cannot declare a settings entry' $null
    $boundaryId = 'a' * 64
    if ((Read-ManifestFixture ($utf8.GetBytes($one.Replace('test.plugin', $boundaryId)))).id -cne $boundaryId) { throw 'A valid 64-character plugin ID was refused.' }
    $boundaryResource = $three.Replace('"id":"runtime"', ('"id":"' + $boundaryId + '"'))
    if ((Read-ManifestFixture ($utf8.GetBytes($boundaryResource))).resources[0].id -cne $boundaryId) { throw 'A valid 64-character resource ID was refused.' }
    foreach ($invalidId in @(('a' * 65), 'con', 'con.dll', 'trailing.')) {
        Assert-ManifestRefusal ($utf8.GetBytes($one.Replace('test.plugin', $invalidId))) 'invalid plugin ID' 'Native plugin IDs use 1-64' $null
        $invalidResource = $three.Replace('"id":"runtime"', ('"id":"' + $invalidId + '"'))
        Assert-ManifestRefusal ($utf8.GetBytes($invalidResource)) 'invalid resource ID' 'Native plugin IDs use 1-64' $null
    }

    $cases = @(
        @($three.Replace('"schemaVersion":3', '"schemaVersion":3.0'), 'fractional schema', 'schema version'),
        @($three.Replace('"schemaVersion":3', '"schemaVersion":"3"'), 'string schema', 'schema version'),
        @($three.Replace('"schemaVersion":3', '"schemaVersion":true'), 'boolean schema', 'schema version'),
        @($three.Replace('"schemaVersion":3', '"schemaVersion":3,"schema\u0056ersion":3'), 'escaped duplicate', 'duplicate JSON'),
        @($three.Replace('"schemaVersion":3', '"_x0073_chemaVersion":3'), 'literal encoded alias', 'unsupported member'),
        @($three.Replace('"schemaVersion":3', '"SchemaVersion":3'), 'case alias', 'unsupported member'),
        @($three.Replace('"schemaVersion":3', '"__type":"Unknown","schemaVersion":3'), 'root type hint', 'mapping attribute'),
        @($three.Replace('"schemaVersion":3', '"\u005f_type":"Unknown","schemaVersion":3'), 'escaped root type hint', 'mapping attribute'),
        @($three.Replace($resource, $resource.Replace('"id":', '"__type":"Unknown","id":')), 'resource type hint', 'mapping attribute'),
        @($three.Replace($resource, $resource.Replace('"id":', '"\u005f_type":"Unknown","id":')), 'escaped resource type hint', 'mapping attribute'),
        @($three.Replace('"description":"Test"', '"description":null'), 'null string', 'string is required'),
        @($three.Replace('[' + $resource + ']', 'null'), 'null resources', 'resources must be an array'),
        @($three.Replace('[' + $resource + ']', $resource), 'object resources', 'resources must be an array'),
        @($three.Replace($resource, $resource.Replace('"id":', '"id":"runtime","id":')), 'duplicate resource field', 'duplicate JSON'),
        @($three.Replace($resource, $resource.Replace('"id":"runtime"', '"id":1')), 'resource field kind', 'string is required'),
        @($three.Replace('["' + $facet + '"]', 'null'), 'null facets', 'one to eight'),
        @($three.Replace('["' + $facet + '"]', '"' + $facet + '"'), 'string facets', 'one to eight'),
        @($three.Replace('["' + $facet + '"]', '[]'), 'empty facets', 'one to eight'),
        @($three.Replace('["' + $facet + '"]', '[1]'), 'facet item kind', 'string is required'),
        @($three.Replace($facet, 'unknown.desktop.facet/1'), 'unknown facet', 'unsupported host facet'),
        @($three.Replace('["' + $facet + '"]', '["' + $facet + '","' + $facet + '"]'), 'duplicate facet', 'unsupported host facet'),
        @($three.Replace($facet, ('x' * 97)), 'overlength facet', 'unsupported host facet'),
        @($three.Replace('["' + $facet + '"]', '[' + ((1..9 | ForEach-Object { '"' + $facet + '"' }) -join ',') + ']'), 'excess facets', 'one to eight'),
        @($three.Replace(',"requiredHostFacets":["' + $facet + '"]', ''), 'missing facets', 'missing a required'),
        @(($one.TrimEnd('}') + ',"requiredHostFacets":["' + $facet + '"]}'), 'legacy facet field', 'unsupported member')
    )
    foreach ($case in $cases) { Assert-ManifestRefusal ($utf8.GetBytes($case[0])) $case[1] $case[2] $null }
    $invalidUtf8 = [byte[]]@(0xff)
    Assert-ManifestRefusal $invalidUtf8 'invalid UTF8' '' ([Text.DecoderFallbackException])
    $deep = '{"x":' * 20 + '0' + '}' * 20
    Assert-ManifestRefusal ($utf8.GetBytes($deep)) 'depth' '' ([Xml.XmlException])
    $padded = $one.PadRight(65536, ' ')
    [void](Read-ManifestFixture ($utf8.GetBytes($padded)))
    $oversized = [IO.MemoryStream]::new($utf8.GetBytes($one.PadRight(70000, ' ')), $false)
    try {
        $failure = $null
        try { [void](Read-CerebralDesktopPluginPackageManifest -Stream $oversized) } catch { $failure = $_.Exception }
        if ($null -eq $failure -or -not $failure.Message.Contains('64 KiB') -or $oversized.Position -ne 65537) {
            throw 'The manifest stream byte bound/overflow probe was not enforced.'
        }
    } finally { $oversized.Dispose() }

    [IO.Directory]::CreateDirectory($Scratch) | Out-Null
    $installer = [IO.Path]::Combine($projectRoot, 'setup', 'Install-CerebralPluginResources.ps1')
    $validPackage = [IO.Path]::Combine($Scratch, 'schema3.CerebralPlugin')
    New-ResourceFixturePackage $validPackage ($utf8.GetBytes($three))
    $installed = [IO.Path]::Combine($Scratch, 'schema3-installed')
    & $installer -PackagePath $validPackage -ToolsDirectory ([IO.Path]::Combine($installed, 'Tools')) -ModelsDirectory ([IO.Path]::Combine($installed, 'Models')) -DataDirectory ([IO.Path]::Combine($installed, 'Data')) -SharedDirectory ([IO.Path]::Combine($installed, 'Shared')) | Out-Null
    if ([IO.File]::ReadAllText([IO.Path]::Combine($installed, 'Tools', 'Test', 'Runtime', 'tool.exe')) -cne 'controlled resource') {
        throw 'The schema 3 resource contract was not installed in controlled scratch.'
    }
    $invalidManifests = @($three.Replace($facet, 'unknown.desktop.facet/1'),
        $three.Replace('"schemaVersion":3', '"schemaVersion":3,"schema\u0056ersion":3'),
        $three.Replace('"schemaVersion":3', '"__type":"Unknown","schemaVersion":3'))
    for ($index = 0; $index -lt $invalidManifests.Count; $index++) {
        $package = [IO.Path]::Combine($Scratch, ('invalid-' + $index + '.CerebralPlugin'))
        New-ResourceFixturePackage $package ($utf8.GetBytes($invalidManifests[$index]))
        $blocked = [IO.Path]::Combine($Scratch, ('must-not-write-' + $index))
        $failure = $null
        try { & $installer -PackagePath $package -ToolsDirectory ([IO.Path]::Combine($blocked, 'Tools')) -ModelsDirectory ([IO.Path]::Combine($blocked, 'Models')) -DataDirectory ([IO.Path]::Combine($blocked, 'Data')) -SharedDirectory ([IO.Path]::Combine($blocked, 'Shared')) | Out-Null } catch { $failure = $_.Exception }
        $expected = @('unsupported host facet', 'duplicate JSON', 'mapping attribute')[$index]
        $blockedExists = [IO.Directory]::Exists($blocked)
        if ($null -eq $failure -or -not $failure.Message.Contains($expected) -or $blockedExists) {
            $actualType = if ($null -eq $failure) { 'none' } else { $failure.GetType().Name }
            $actualMessage = if ($null -eq $failure) { 'none' } else { $failure.Message }
            $actualMessage = $actualMessage.Replace($Scratch, '<scratch>').Replace($projectRoot, '<project>')
            $actualMessage = [Text.RegularExpressions.Regex]::Replace($actualMessage, '(?i)(?:[a-z]:[\\/]|\\\\)[^\s"''<>]*', '<path>')
            $actualMessage = [Text.RegularExpressions.Regex]::Replace($actualMessage, '(?s)\{.*\}|\[.*\]', '<data>')
            $actualMessage = $actualMessage.Substring(0, [Math]::Min(256, $actualMessage.Length))
            throw "An invalid schema 3 manifest did not refuse before resource writes: index=$index expected=$expected actualType=$actualType actualMessage=$actualMessage blockedExists=$blockedExists"
        }
    }
    # Reporting failure must preserve the refusal, and cannot admit resources.
    $receiptParent = [IO.Path]::Combine($Scratch, 'receipt-parent-is-file')
    $receiptParentFile = [IO.File]::Open($receiptParent, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    $receiptParentFile.Dispose()
    $badReceipt = [IO.Path]::Combine($receiptParent, 'receipt.json')
    $receiptBlocked = [IO.Path]::Combine($Scratch, 'receipt-failure-must-not-write')
    $failure = $null
    try {
        & $installer -PackagePath ([IO.Path]::Combine($Scratch, 'invalid-0.CerebralPlugin')) -ReceiptPath $badReceipt -ToolsDirectory ([IO.Path]::Combine($receiptBlocked, 'Tools')) -ModelsDirectory ([IO.Path]::Combine($receiptBlocked, 'Models')) -DataDirectory ([IO.Path]::Combine($receiptBlocked, 'Data')) -SharedDirectory ([IO.Path]::Combine($receiptBlocked, 'Shared')) | Out-Null
    } catch { $failure = $_.Exception }
    $aggregate = $failure
    while ($null -ne $aggregate -and $aggregate -isnot [AggregateException]) { $aggregate = $aggregate.InnerException }
    if ($null -eq $aggregate -or $aggregate.InnerExceptions.Count -ne 2 -or
        -not $aggregate.InnerExceptions[0].Message.Contains('unsupported host facet') -or [IO.Directory]::Exists($receiptBlocked)) {
        throw 'Receipt reporting did not retain the original refusal and secondary failure without resource writes.'
    }
    $receiptFailure = $aggregate.InnerExceptions[1]
    while ($null -ne $receiptFailure -and $receiptFailure -isnot [IO.IOException]) { $receiptFailure = $receiptFailure.InnerException }
    if ($null -eq $receiptFailure) { throw 'The controlled receipt-parent failure did not retain its IO cause.' }
}

function Invoke-Schema4PackagingChecks([string]$Scratch, [string]$BindingsPath) {
    # The assembly is deliberately inert for this structural test. An entryType
    # string in a package is not proof that a plugin class can be loaded.
    $goalText = [IO.File]::ReadAllText((Join-Path $projectRoot 'examples\Cerebral.GoalCardPlugin\desktop-plugin.json'), $utf8)
    $planningText = [IO.File]::ReadAllText((Join-Path $projectRoot 'examples\Cerebral.PlanningPlugin\Native\desktop-plugin.json'), $utf8)
    function Prepare-Schema4Source([string]$Text, [string]$Id, [string]$Label) {
        $source = Join-Path $Scratch ("schema4-source-$Label")
        $folder = Join-Path $source $Id
        [IO.Directory]::CreateDirectory($folder) | Out-Null
        $manifest = Join-Path $folder 'desktop-plugin.json'
        [IO.File]::WriteAllText($manifest, $Text, $utf8)
        $name = if ($Id -ceq 'pegasus.planning') { 'Cerebral.PlanningPlugin.Native.dll' } else { 'Cerebral.GoalCardPlugin.dll' }
        [IO.File]::Copy([object].Assembly.Location, (Join-Path $folder $name))
        return [pscustomobject]@{Source=$source;Manifest=$manifest;Assembly=(Join-Path $folder $name)}
    }
    function Assert-Schema4Success([string]$Text, [string]$Id, [string]$Label, [bool]$HasFeatures, [int]$RequirementCount) {
        $input = Prepare-Schema4Source $Text $Id $Label
        $output = Join-Path $Scratch ("schema4-output-$Label")
        & (Join-Path $projectRoot 'scripts\package-desktop-plugins.ps1') `
            -SourceRoot $input.Source -OutputRoot $output -ProjectRoot $Scratch -ResourceBindingsPath $BindingsPath | Out-Null
        $packages = @(Get-ChildItem -LiteralPath $output -File -Filter '*.CerebralPlugin')
        if ($packages.Count -ne 1) { throw "Schema four $Label did not produce exactly one archive." }
        $archive = [IO.Compression.ZipFile]::OpenRead($packages[0].FullName)
        try {
            $outerEntry = $archive.GetEntry('cerebral-plugin.json')
            $innerEntry = $archive.GetEntry('plugin/desktop-plugin.json')
            if ($null -eq $outerEntry -or $null -eq $innerEntry) { throw "Schema four $Label lost a manifest." }
            $reader = [IO.StreamReader]::new($outerEntry.Open(), $utf8)
            try { $outer = $reader.ReadToEnd() | ConvertFrom-Json } finally { $reader.Dispose() }
            $bytes = [IO.MemoryStream]::new()
            try {
                $innerStream = $innerEntry.Open()
                try { $innerStream.CopyTo($bytes) } finally { $innerStream.Dispose() }
                $sourceBytes = [IO.File]::ReadAllBytes($input.Manifest)
                if ([Convert]::ToHexString($bytes.ToArray()) -cne [Convert]::ToHexString($sourceBytes)) {
                    throw "Schema four $Label changed the raw inner manifest bytes."
                }
            } finally { $bytes.Dispose() }
            $facets = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
            foreach ($facet in @($outer.requiredHostFacets)) { [void]$facets.Add([string]$facet) }
            if ($outer.schemaVersion -ne 3 -or $facets.Count -ne 2 -or
                -not $facets.Contains('plugin-feature-invocation/1') -or
                -not $facets.Contains('plugin-feature-input-snapshots/1') -or
                $null -eq $outer.PSObject.Properties['resources'] -or @($outer.resources).Count -ne 0 -or
                $null -ne $outer.PSObject.Properties['featureRequirements']) {
                throw "Schema four $Label did not retain the distinct outer-three facet/resource contract."
            }
            $inner = [IO.File]::ReadAllText($input.Manifest, $utf8) | ConvertFrom-Json
            if (($null -ne $inner.PSObject.Properties['featureRequirements']) -ne $HasFeatures -or
                $(if ($HasFeatures) { @($inner.featureRequirements).Count } else { 0 }) -ne $RequirementCount) {
                throw "Schema four $Label did not retain the original inner feature requirements."
            }
        } finally { $archive.Dispose() }
    }
    function Assert-Schema4Refusal([string]$Text, [string]$Label) {
        $input = Prepare-Schema4Source $Text 'pegasus.goal-card' $Label
        $output = Join-Path $Scratch ("schema4-refusal-$Label")
        $failure = $null
        try {
            & (Join-Path $projectRoot 'scripts\package-desktop-plugins.ps1') `
                -SourceRoot $input.Source -OutputRoot $output -ProjectRoot $Scratch -ResourceBindingsPath $BindingsPath | Out-Null
        } catch { $failure = $_.Exception }
        if ($null -eq $failure -or ([IO.Directory]::Exists($output) -and
            @(Get-ChildItem -LiteralPath $output -File -Filter '*.CerebralPlugin').Count -ne 0)) {
            throw "Schema four $Label was not refused before archive publication."
        }
    }
    Assert-Schema4Success $goalText 'pegasus.goal-card' 'goal-optional' $true 1
    Assert-Schema4Success $planningText 'pegasus.planning' 'planning-required' $true 3
    $withoutFeatures = [Text.Json.Nodes.JsonNode]::Parse($goalText)
    [void]$withoutFeatures.AsObject().Remove('featureRequirements')
    Assert-Schema4Success ($withoutFeatures.ToJsonString()) 'pegasus.goal-card' 'goal-no-features' $false 0

    $badSchema = [Text.RegularExpressions.Regex]::Replace($goalText, '"schemaVersion"\s*:\s*4', '"schemaVersion":5')
    Assert-Schema4Refusal $badSchema 'unsupported-five'
    Assert-Schema4Refusal ($goalText.TrimEnd().TrimEnd('}') + ',"unknownRoot":true}') 'unknown-root'
    Assert-Schema4Refusal ($goalText.Replace('"id": "pegasus.goal-card"', '"id": "pegasus.goal-card","id":"pegasus.goal-card"')) 'duplicate-root'
    Assert-Schema4Refusal ($goalText.Replace('plugin-feature-invocation/1','unknown.desktop.facet/1')) 'unknown-facet'
    Assert-Schema4Refusal ($goalText.Replace('"plugin-feature-input-snapshots/1"',
        '"plugin-feature-input-snapshots/1","plugin-feature-input-snapshots/1"')) 'duplicate-facet'
    $missingFacets = [Text.Json.Nodes.JsonNode]::Parse($goalText)
    [void]$missingFacets.AsObject().Remove('requiredHostFacets')
    Assert-Schema4Refusal ($missingFacets.ToJsonString()) 'missing-required-facets'
    Assert-Schema4Refusal ($goalText.Replace('"dependencies": []', '"dependencies":[{"id":"../bad","optional":false}]')) 'unsafe-dependency'
    Assert-Schema4Refusal ($goalText.Replace('"entryType": "Cerebral.GoalCardPlugin.GoalCardPlugin"', '"entryType":1')) 'entry-type-kind'
    Assert-Schema4Refusal ($goalText.Replace('"exactVersion": "0.1.0"', '"exactVersion":"bad"')) 'feature-version'
    Assert-Schema4Refusal ($goalText.Replace('102834c4562017da9c04d48533f5b1f08bf7da1c00872b35ea4538b87cd82313', '0')) 'feature-schema-hash'
    Assert-Schema4Refusal ($goalText.Replace('"optional": true', '"optional":"yes"')) 'feature-field-kind'
    Assert-Schema4Refusal ($goalText.Replace('"key": "create-plan",', '"key": "create-plan","unknownFeature":true,')) 'unknown-feature-field'
    $duplicatedFeature = [Text.Json.Nodes.JsonNode]::Parse($goalText)
    $duplicatedFeature['featureRequirements'].AsArray().Add($duplicatedFeature['featureRequirements'][0].DeepClone())
    Assert-Schema4Refusal ($duplicatedFeature.ToJsonString()) 'duplicate-feature-key'
}

$tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd([char[]]@('\','/'))
$scratch = [IO.Path]::Combine($tempRoot, ('cerebral-plugin-package-test-' + [Guid]::NewGuid().ToString('N')))
$fixtureFailure = $null
try {
    Invoke-ManifestCompatibilityChecks $scratch
    if ($ManifestCompatibilityOnly) { Write-Output 'PluginResourcePackage manifest compatibility PASS (controlled scratch; no plugin execution)'; return }
    $sourceRoot = Join-Path $scratch 'source'
    $pluginRoot = Join-Path $sourceRoot 'test.plugin'
    $outputRoot = Join-Path $scratch 'output'
    $resourceRoot = Join-Path $scratch 'resource'
    [IO.Directory]::CreateDirectory($pluginRoot) | Out-Null
    [IO.Directory]::CreateDirectory($outputRoot) | Out-Null
    [IO.Directory]::CreateDirectory($resourceRoot) | Out-Null
    Set-Content -LiteralPath (Join-Path $pluginRoot 'desktop-plugin.json') -Encoding utf8NoBOM -Value '{"schemaVersion":3,"contract":"pegasus.cerebral.desktop","apiVersion":1,"id":"test.plugin","name":"Test","version":"1.0.0","description":"Test","assembly":"Test.dll","entryType":"Test.Plugin","dependencies":[],"defaultEnabled":true,"exclusiveGroup":"fixture.input","exclusivePriority":100}'
    [IO.File]::Copy([object].Assembly.Location, (Join-Path $pluginRoot 'Test.dll'))
    Set-Content -LiteralPath (Join-Path $pluginRoot 'plugin-resources.json') -Encoding utf8NoBOM -Value '{"schemaVersion":1,"resources":[{"id":"runtime","kind":"tool","source":"Resources/Runtime","destination":"Test/Runtime"}]}'
    Set-Content -LiteralPath (Join-Path $resourceRoot 'tool.exe') -Encoding utf8NoBOM -Value 'resource'
    $bindingsPath = Join-Path $scratch 'bindings.json'
    [ordered]@{
        schemaVersion = 1
        bindings = @([ordered]@{ pluginId='test.plugin'; resourceId='runtime'; source='resource' })
    } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $bindingsPath -Encoding utf8NoBOM

    & (Join-Path $projectRoot 'scripts\package-desktop-plugins.ps1') `
        -SourceRoot $sourceRoot -OutputRoot $outputRoot -ProjectRoot $scratch -ResourceBindingsPath $bindingsPath | Out-Null
    $package = Get-ChildItem -LiteralPath $outputRoot -File -Filter '*.CerebralPlugin' | Select-Object -First 1
    if ($null -eq $package) { throw 'Package script did not create a package.' }
    Add-Type -AssemblyName System.IO.Compression
    $archive = [IO.Compression.ZipFile]::OpenRead($package.FullName)
    try {
        $entry = $archive.GetEntry('cerebral-plugin.json')
        if ($null -eq $entry) { throw 'Package manifest is missing.' }
        $reader = [IO.StreamReader]::new($entry.Open())
        try { $manifest = $reader.ReadToEnd() | ConvertFrom-Json } finally { $reader.Dispose() }
        if ($manifest.schemaVersion -ne 2 -or $manifest.resources[0].id -cne 'runtime' -or
            $null -eq $archive.GetEntry('plugin/Resources/Runtime/tool.exe')) {
            throw 'Self-contained resource package validation failed.'
        }
    } finally { $archive.Dispose() }
    $tools = Join-Path $scratch 'installed\Tools'
    $models = Join-Path $scratch 'installed\Models'
    $data = Join-Path $scratch 'installed\Data'
    $shared = Join-Path $scratch 'installed\Shared'
    & (Join-Path $projectRoot 'setup\Install-CerebralPluginResources.ps1') `
        -PackagePath $package.FullName -ToolsDirectory $tools -ModelsDirectory $models `
        -DataDirectory $data -SharedDirectory $shared | Out-Null
    $installedResource = Join-Path $tools 'Test\Runtime\tool.exe'
    if ((Get-Content -LiteralPath $installedResource -Raw).Trim() -cne 'resource') {
        throw 'The plugin resource installer did not publish the declared tool resource.'
    }
    # Explicit producers create versioned archives and never prune operator files.
    $unrelatedPackage = Join-Path $outputRoot 'unrelated-0.1.CerebralPlugin'
    [IO.File]::WriteAllText($unrelatedPackage, 'preserve unrelated operator archive')
    $originalHash = (Get-FileHash -LiteralPath $package.FullName -Algorithm SHA256).Hash
    $collisionRefused = $false
    try {
        & (Join-Path $projectRoot 'scripts\package-desktop-plugins.ps1') `
            -SourceRoot $sourceRoot -OutputRoot $outputRoot -ProjectRoot $scratch -ResourceBindingsPath $bindingsPath | Out-Null
    } catch { $collisionRefused = $_.Exception.Message -like '*already exists*' }
    if (-not $collisionRefused -or (Get-FileHash -LiteralPath $package.FullName -Algorithm SHA256).Hash -cne $originalHash) {
        throw 'Create-only packaging did not preserve an existing version.'
    }
    if ([IO.File]::ReadAllText($unrelatedPackage) -cne 'preserve unrelated operator archive') { throw 'Packaging changed an unrelated archive.' }

    $booksRoot = Join-Path $scratch 'explicit-component-source'
    $booksSource = Join-Path $booksRoot 'pegasus.books'
    [IO.Directory]::CreateDirectory($booksSource) | Out-Null
    Set-Content -LiteralPath (Join-Path $booksSource 'desktop-plugin.json') -Encoding utf8NoBOM -Value '{"schemaVersion":3,"contract":"pegasus.cerebral.desktop","apiVersion":1,"id":"pegasus.books","name":"Books","version":"1.0.0","description":"Synthetic Books fixture","assembly":"Book.dll","entryType":"Books.Plugin","dependencies":[],"defaultEnabled":true}'
    [IO.File]::Copy([object].Assembly.Location, (Join-Path $booksSource 'Book.dll'))
    & (Join-Path $projectRoot 'scripts\package-desktop-plugins.ps1') `
        -SourceRoot $booksRoot -OutputRoot $outputRoot -ProjectRoot $scratch -ResourceBindingsPath $bindingsPath | Out-Null
    $oldBooksPackage = Join-Path $outputRoot 'pegasus.books-1.0.0.CerebralPlugin'
    if (-not (Test-Path -LiteralPath $oldBooksPackage -PathType Leaf)) { throw 'An explicitly supplied ordinary component was not packaged.' }
    $legacyInput = [IO.File]::OpenRead($oldBooksPackage)
    try {
        $legacyArchive = [IO.Compression.ZipArchive]::new($legacyInput, [IO.Compression.ZipArchiveMode]::Read, $false)
        try {
            $legacyManifestInput = $legacyArchive.GetEntry('cerebral-plugin.json').Open()
            try { $legacyManifest = Read-CerebralDesktopPluginPackageManifest -Stream $legacyManifestInput } finally { $legacyManifestInput.Dispose() }
            if ($legacyManifest.schemaVersion -ne 1 -or $null -ne $legacyManifest.PSObject.Properties['resources']) {
                throw 'Legacy no-resource schema 1 output changed.'
            }
        } finally { $legacyArchive.Dispose() }
    } finally { $legacyInput.Dispose() }
    Invoke-Schema4PackagingChecks $scratch $bindingsPath
    Write-Output 'PluginResourcePackage.Tests PASS'
} catch {
    $fixtureFailure = $_.Exception
    throw
} finally {
    try {
        if (Test-Path -LiteralPath $scratch) {
            $resolvedScratch = [IO.Path]::GetFullPath($scratch)
            $item = Get-Item -LiteralPath $resolvedScratch -Force
            if ([IO.Path]::GetDirectoryName($resolvedScratch) -cne $tempRoot -or
                [IO.Path]::GetFileName($resolvedScratch) -cnotmatch '^cerebral-plugin-package-test-[a-f0-9]{32}$' -or
                -not $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                throw 'Refusing cleanup of an unexpected packaging fixture directory.'
            }
            Remove-Item -LiteralPath $resolvedScratch -Recurse -Force
        }
    } catch {
        if ($null -ne $fixtureFailure) {
            throw [AggregateException]::new('The packaging fixture and its cleanup both failed.', [Exception[]]@($fixtureFailure, $_.Exception))
        }
        throw
    }
}
