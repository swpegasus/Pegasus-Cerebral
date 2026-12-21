$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$module = Join-Path $projectRoot 'scripts\Cerebral.InstallationKit.psm1'
Import-Module $module -Force
Import-Module (Join-Path $projectRoot 'tools\SharedInstallerPublication\v1\Pegasus.InstallerPublication.psm1') -Force

$testRoot = Join-Path ([IO.Path]::GetTempPath()) ('Cerebral-Kit-Publisher-' + [Guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($testRoot) | Out-Null

function Assert-True([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }
}

function New-TestKit([string]$Path, [string]$Tag, [switch]$Legacy, [switch]$PreManifest, [switch]$PreDetached, [switch]$FrozenSeeds) {
    [IO.Directory]::CreateDirectory($Path) | Out-Null
    $directories = if ($Legacy) {
        @('Features','Models','Plugins','Pegasus-Cortex-Setup','Prerequisites')
    } else {
        @('BehaviorPacks','Core','Models','Pegasus-Cortex-Setup','Prerequisites','Support','Workers')
    }
    if ($FrozenSeeds -and -not $Legacy) { $directories += @('Features','Plugins') }
    foreach ($name in $directories) {
        $directory = Join-Path $Path $name
        [IO.Directory]::CreateDirectory($directory) | Out-Null
        Set-Content -LiteralPath (Join-Path $directory 'payload.txt') -Value "$Tag/$name" -Encoding utf8NoBOM
    }
    Set-Content -LiteralPath (Join-Path $Path 'Cerebral-Setup.exe') -Value "$Tag/setup" -Encoding utf8NoBOM
    if (-not $Legacy) {
        Set-Content -LiteralPath (Join-Path $Path 'Cerebral-Worker-Setup.exe') -Value "$Tag/worker-setup" -Encoding utf8NoBOM
        if (-not $PreManifest) {
            # Root-shape fixture only; real signing and payload hashes belong to the manifest tests.
            Set-Content -LiteralPath (Join-Path $Path 'installation-manifest.ps1') -Value "$Tag/manifest" -Encoding utf8NoBOM
            if (-not $PreDetached) {
                Set-Content -LiteralPath (Join-Path $Path 'installation-manifest.p7s') -Value "$Tag/signature" -Encoding utf8NoBOM
            }
        }
    }
    Set-Content -LiteralPath (Join-Path $Path 'README.txt') -Value "$Tag/readme" -Encoding utf8NoBOM
    $marker = if ($Legacy) { 'kit.json' } else { 'kit.ini' }
    Set-Content -LiteralPath (Join-Path $Path $marker) -Value "$Tag/marker" -Encoding utf8NoBOM
}

try {
    if ($IsWindows) {
        Import-Module (Join-Path $projectRoot 'scripts\Cerebral.InstallationManifest.psm1') -Force
        $deepKit = Join-Path $testRoot 'deep'
        $deep = Join-Path (Join-Path $deepKit ('a' * 115)) ('b' * 115)
        [void][IO.Directory]::CreateDirectory($deep)
        foreach ($exe in 'Cerebral-Setup.exe','Cerebral-Worker-Setup.exe') {
            [IO.File]::WriteAllText((Join-Path $deepKit $exe), 'fixture')
        }
        $payload = Join-Path $deep 'payload.vsix'
        [IO.File]::WriteAllText($payload, 'fixture')
        $unsigned = New-CerebralInstallationManifest -Root $deepKit -ReleaseVersion '0.0.1'
        Assert-CerebralInstallationManifestInventory -Manifest $unsigned
        foreach ($target in $deep,$payload) {
            $ads = '\\?\' + $target + ':test'
            [IO.File]::WriteAllText($ads, 'unlisted')
            try {
                Assert-CerebralInstallationManifestInventory -Manifest $unsigned
                throw 'Deep layout alternate stream was accepted.'
            } catch {
                if ($_.Exception.Message -notmatch 'must not contain alternate data streams') { throw }
            } finally { [IO.File]::Delete($ads) }
        }
    }
    $rootFiles = @(foreach ($entry in 'PegasusCortex','PegasusCortex.Setup','pao','PegasusCortex.Semantics',
        'PegasusCortex.Host','PegasusCortex.ExecutionService','Pegasus.AgentOps.ProcessHost','Pegasus.AgentOps.UiHost') {
        foreach ($ext in 'exe','dll','deps.json','runtimeconfig.json') { "$entry.$ext" }
    })
    $kitModule = Get-Module -Name Cerebral.InstallationKit
    $validate = { param([string[]]$files) Assert-CerebralCortexRootPrograms -Paths $files }
    & $kitModule $validate $rootFiles
    foreach ($remove in $rootFiles) {
        $refused = $false
        try { & $kitModule $validate @($rootFiles -cne $remove) }
        catch { $refused = $_.Exception.Message -like '*product lacks*' }
        Assert-True $refused "A release cannot omit the Cortex root program file $remove."
    }
    foreach ($leak in 'bin/host/PegasusCortex.Host.exe','coreclr.dll') {
        $refused = $false
        try { & $kitModule $validate ($rootFiles + $leak) }
        catch { $refused = $_.Exception.Message -like '*split program tree*' }
        Assert-True $refused "A release cannot contain $leak."
    }

    $iniFixture = @{
        ReleaseVersion='0.2.23'; CreatedAt='2026-12-03T00:00:00.0000000Z'
        PayloadBytes=[long]1000; InstallerBytes=[long]11; WorkerInstallerBytes=[long]12
        CoreBytes=[long]13; CortexReleaseVersion='1.2026.10'; CortexBytes=[long]14
        Models=@(@{ Name='small.CerebralLLM'; Bytes=[long]23 })
        BehaviorPacks=@(@{ PackId='pegasus-cerebral-guides-v1'; PackRevision='4'; Bytes=[long]31
            Directory='guides'; Records=2; Namespace='knowledge.shared'; SelectedByDefault=$true })
        Support=@(@{ Name='Get-CerebralInstallerState.ps1'; Bytes=[long]7 })
        Prerequisites=@(@{ Id='dotnet-sdk'; Name='.NET 10 SDK and desktop runtime'; Version='10.0'
            Bytes=[long]41; File='dotnet.exe'; Required=$true; Default=$true })
    }
    $beforePure = @(Get-ChildItem -LiteralPath $testRoot -Force).Count
    $iniOutput = @(New-CerebralInstallationKitIniContent @iniFixture)
    Assert-True ($iniOutput.Count -eq 1 -and $iniOutput[0] -is [string]) 'The INI formatter must return one string.'
    $links = $iniFixture.Clone()
    $links.Prerequisites += @{ Id='vc-redist'; Name='Visual C++ runtime'; Version='14.x'
        Bytes=[long]45; File='vc_redist.x64.exe'; Required=$true; Default=$true }
    $publicIni = New-CerebralInstallationKitIniContent @links -RequiredOnly
    Assert-True ($publicIni -match '\[developerTools\]\r?\nsource=links\r?\n' -and
        $publicIni -match '\[prerequisites\]\r?\ncount=2\r?\n' -and
        $publicIni.Contains('item1.metadata=id=vc-redist|version=14.x|required=True|selectedByDefault=True')) 'The public kit must identify both required packages and link the optional ones.'
    $withTool = $links.Clone()
    $withTool.Prerequisites += @{ Id='git'; Name='Git'; Version='2'; Bytes=[long]1; File='git.exe'; Required=$false; Default=$false }
    foreach ($bad in @($iniFixture, $links.Clone(), $withTool)) {
        if ($bad.Prerequisites.Count -eq 2) {
            $bad.Prerequisites = @($bad.Prerequisites[0], $bad.Prerequisites[1].Clone())
            $bad.Prerequisites[1].Default = $false
        }
        $refused = $false
        try { New-CerebralInstallationKitIniContent @bad -RequiredOnly | Out-Null }
        catch { if ($_.Exception.Message -notmatch 'Required-only kits') { throw }; $refused = $true }
        Assert-True $refused 'An incomplete or optional package cannot qualify the required-only profile.'
    }
    $golden = @'
[kit]
contract=pegasus.cerebral.installation-kit
schemaVersion=2
cerebralVersion=0.2.23
createdAt=2026-12-03T00:00:00.0000000Z
payloadBytes=1000
checksums=omitted-by-design

[installer]
path=Cerebral-Setup.exe
bytes=11

[workerInstaller]
path=Cerebral-Worker-Setup.exe
bytes=12
desktopArchitecture=x64
windowsRuntimes=win-x64,win-arm64
optionalRuntimes=linux-arm64

[core]
path=Core/win-x64
bytes=13
compressed=false

[cortex]
path=Pegasus-Cortex-Setup/PegasusCortexInstaller.exe
bundledCompanion=true

[component.cerebral-core]
name=Pegasus Cerebral application
version=0.2.23
bytes=13
sizeKib=1
description=Required Cerebral desktop, local worker, shared contracts and default configuration. Updates replace program files while preserving projects, models, conversations and settings.

[component.cortex-core]
name=Pegasus Cortex continuity service
version=1.2026.10
bytes=14
sizeKib=1
description=Required local continuity and AgentOps service for retained project knowledge and bounded system operations.

[component.cortex-trust]
name=Windows trust certificate
version=1.2026.10
bytes=0
sizeKib=0
description=Recommended trust registration for Pegasus-signed binaries. The private Cerebral-to-Cortex pipe also authenticates the signed application identity.

[component.pegasus-cerebral-guides-v1]
name=pegasus-cerebral-guides-v1
version=4
bytes=31
sizeKib=1
description=Current Cerebral contracts and operating guidance for bounded agent retrieval.

[component.dotnet-sdk]
name=.NET 10 SDK and desktop runtime
version=10.0
bytes=41
sizeKib=1
description=Required shared .NET desktop runtime and SDK used to run Cerebral and build, test and package .NET projects and extensions without duplicating the framework under each application.

[component.cortex-codex-registration]
name=Register Cortex with Codex
version=0.2.23
bytes=0
sizeKib=0
description=Registers the installed Cortex MCP and PAO tools with Codex on this computer.

[component.cortex-codex-guidance]
name=Add Cortex guidance to Codex
version=0.2.23
bytes=0
sizeKib=0
description=Adds the managed Cortex guidance block to the user Codex AGENTS.md file.

[component.installation-source-cache]
name=Offline repair source
version=0.2.23
bytes=1000
sizeKib=1
description=Keeps a local copy of this installation source for repair or reinstall without the original USB drive or download.

[models]
count=1
item0.path=Models/small.CerebralLLM
item0.bytes=23

[behaviorPacks]
count=1
item0.path=BehaviorPacks/guides
item0.bytes=31
item0.metadata=id=pegasus-cerebral-guides-v1|revision=4|records=2|namespace=knowledge.shared|selectedByDefault=True

[support]
count=1
item0.path=Support/Get-CerebralInstallerState.ps1
item0.bytes=7

[prerequisites]
count=1
item0.path=Prerequisites/dotnet.exe
item0.bytes=41
item0.metadata=id=dotnet-sdk|version=10.0|required=True|selectedByDefault=True

[componentPackages]
location=external-sibling
relativePath=..\Plugins
selection=review-required
'@
    $golden = $golden.TrimEnd([char[]]@([char]13,[char]10)).Replace("`r`n", "`n").Replace("`n", [Environment]::NewLine)
    Assert-True ($iniOutput[0] -ceq $golden) 'The shared formatter changed the complete current kit.ini schema or order.'
    Assert-True (@(Get-ChildItem -LiteralPath $testRoot -Force).Count -eq $beforePure) 'The pure INI formatter changed the test workspace.'
    $goldenPath = Join-Path $testRoot 'formatter-golden.ini'
    $iniOutput[0] | Set-Content -LiteralPath $goldenPath -Encoding utf8NoBOM
    $expectedFileBytes = [Text.UTF8Encoding]::new($false).GetBytes($golden + "`r`n")
    Assert-True ([Convert]::ToHexString([IO.File]::ReadAllBytes($goldenPath)) -ceq [Convert]::ToHexString($expectedFileBytes)) 'The shared formatter changed the UTF-8 kit.ini file bytes or final newline.'
    [IO.File]::Delete($goldenPath)
    $emptyModels = $iniFixture.Clone()
    $emptyModels.Models = @()
    $emptyModelIni = New-CerebralInstallationKitIniContent @emptyModels
    Assert-True ($emptyModelIni.Contains("[models]`r`ncount=0`r`n") -and -not $emptyModelIni.Contains('item0.path=Models/')) 'An empty model inventory changed the current zero-count layout.'
    foreach ($invalid in @(
        @{ ReleaseVersion="0.2`n23" },
        @{ PayloadBytes=[long]-1 },
        @{ Prerequisites=@(@{ Id='unknown'; Name='Unknown'; Version='1'; Bytes=[long]1; File='x.exe'; Required=$true; Default=$true }) },
        @{ Models=@(@{ Name='x'; Bytes=[long]1; Extra='unexpected' }) }
    )) {
        $fields = $iniFixture.Clone()
        foreach ($key in $invalid.Keys) { $fields[$key] = $invalid[$key] }
        $refused = $false
        try { New-CerebralInstallationKitIniContent @fields | Out-Null } catch { $refused = $true }
        Assert-True $refused 'The INI formatter admitted invalid or unclosed metadata.'
    }

    $createStage = Join-Path $testRoot '.create.staging'
    $createDestination = Join-Path $testRoot 'create'
    New-TestKit $createStage 'create-new'
    $created = Invoke-CerebralInstallationKitPublish -StagingRoot $createStage -DestinationRoot $createDestination
    Assert-True ($created.Mode -ceq 'AtomicCreate') 'A missing destination must publish with one atomic create rename.'
    Assert-True ((Get-Content -LiteralPath (Join-Path $createDestination 'kit.ini') -Raw).Contains('create-new')) 'Atomic create did not publish the new marker.'
    Assert-True ((Get-Content -LiteralPath (Join-Path $createDestination 'installation-manifest.ps1') -Raw).Contains('create-new')) 'Atomic create did not publish the manifest.'
    Assert-True ((Get-Content -LiteralPath (Join-Path $createDestination 'installation-manifest.p7s') -Raw).Contains('create-new')) 'Atomic create did not publish the detached signature.'

    $missingSignatureStage = Join-Path $testRoot '.missing-signature.staging'
    $missingSignatureDestination = Join-Path $testRoot 'missing-signature'
    New-TestKit $missingSignatureStage 'missing-signature' -PreDetached
    $refused = $false
    try { Invoke-CerebralInstallationKitPublish -StagingRoot $missingSignatureStage -DestinationRoot $missingSignatureDestination | Out-Null } catch { $refused = $true }
    Assert-True $refused 'A new kit without its detached signature was admitted.'
    Assert-True (-not (Test-Path -LiteralPath $missingSignatureDestination)) 'A rejected kit changed the destination.'

    $replaceStage = Join-Path $testRoot '.replace.staging'
    $replaceDestination = Join-Path $testRoot 'replace'
    New-TestKit $replaceDestination 'replace-old' -PreManifest -FrozenSeeds
    New-TestKit $replaceStage 'replace-new'
    $replaced = Invoke-CerebralInstallationKitPublish -StagingRoot $replaceStage -DestinationRoot $replaceDestination
    Assert-True ($replaced.Mode -ceq 'AtomicReplace') 'An available destination root must use atomic replacement.'
    Assert-True ((Get-Content -LiteralPath (Join-Path $replaceDestination 'kit.ini') -Raw).Contains('replace-new')) 'Atomic replacement retained the old marker.'

    Assert-True (-not (Test-Path -LiteralPath (Join-Path $replaceDestination 'Plugins')) -and
        -not (Test-Path -LiteralPath (Join-Path $replaceDestination 'Features'))) 'Atomic replacement stranded old frozen package directories in the new core.'

    $sharedStage = Join-Path $testRoot '.shared.staging'
    $sharedDestination = Join-Path $testRoot 'shared'
    [IO.Directory]::CreateDirectory($sharedStage) | Out-Null
    [IO.Directory]::CreateDirectory($sharedDestination) | Out-Null
    Set-Content -LiteralPath (Join-Path $sharedStage 'payload.bin') -Value 'shared-new' -Encoding utf8NoBOM
    Set-Content -LiteralPath (Join-Path $sharedDestination 'payload.bin') -Value 'shared-old' -Encoding utf8NoBOM
    $oneLeaf = [ordered]@{ 'payload.bin'='Leaf' }
    $wrongOld = [ordered]@{ 'other.bin'='Leaf' }
    $refused = $false
    try {
        Invoke-PegasusStagedDirectoryPublish -StagingRoot $sharedStage -DestinationRoot $sharedDestination `
            -ExpectedNewEntries $oneLeaf -ExpectedPreviousEntries $wrongOld | Out-Null
    } catch { $refused = $true }
    Assert-True $refused 'The shared publisher accepted an unadmitted previous root shape.'
    Assert-True ((Get-Content -LiteralPath (Join-Path $sharedDestination 'payload.bin') -Raw).Contains('shared-old') -and
        (Test-Path -LiteralPath $sharedStage -PathType Container)) 'The rejected shared plan changed either root.'
    $shared = Invoke-PegasusStagedDirectoryPublish -StagingRoot $sharedStage -DestinationRoot $sharedDestination `
        -ExpectedNewEntries $oneLeaf -ExpectedPreviousEntries $oneLeaf
    Assert-True ($shared.Mode -ceq 'AtomicReplace' -and @($shared.CleanupPending).Count -eq 0) 'The shared publisher did not complete the admitted atomic replacement.'
    Assert-True ((Get-Content -LiteralPath (Join-Path $sharedDestination 'payload.bin') -Raw).Contains('shared-new')) 'The shared publisher did not publish the new root.'

    $leasedStage = Join-Path $testRoot '.leased.staging'
    $leasedDestination = Join-Path $testRoot 'leased'
    [IO.Directory]::CreateDirectory($leasedStage) | Out-Null
    [IO.Directory]::CreateDirectory($leasedDestination) | Out-Null
    Set-Content -LiteralPath (Join-Path $leasedStage 'payload.bin') -Value 'leased-new' -Encoding utf8NoBOM
    Set-Content -LiteralPath (Join-Path $leasedDestination 'payload.bin') -Value 'leased-old' -Encoding utf8NoBOM
    $preacquired = [Pegasus.SharedInstallerPublication.V1.DirectoryPublicationCustody]::Open(
        $testRoot, $leasedStage, $leasedDestination)
    try {
        $leased = Invoke-PegasusStagedDirectoryPublish -StagingRoot $leasedStage -DestinationRoot $leasedDestination `
            -ExpectedNewEntries $oneLeaf -ExpectedPreviousEntries $oneLeaf -PreacquiredIdentityCustody $preacquired
        Assert-True ($leased.Mode -ceq 'AtomicReplace') 'The borrowed native custody did not publish the admitted root.'
        $preacquired.AssertNamespace()
        $preacquired.Stage.AssertAt($leasedDestination)
        Assert-True ((Get-Content -LiteralPath (Join-Path $leasedDestination 'payload.bin') -Raw).Contains('leased-new')) 'The borrowed custody was disposed or the new root was not published.'
    } finally { $preacquired.Dispose() }

    $identityParent = Join-Path $testRoot 'identity-parent'
    $renamedParent = Join-Path $testRoot 'identity-parent-moved'
    [IO.Directory]::CreateDirectory($identityParent) | Out-Null
    $identityStage = Join-Path $identityParent '.identity.staging'
    $identityDestination = Join-Path $identityParent 'identity'
    $renamedStage = Join-Path $identityParent '.identity.renamed'
    [IO.Directory]::CreateDirectory($identityStage) | Out-Null
    [IO.Directory]::CreateDirectory($identityDestination) | Out-Null
    $identity = [Pegasus.SharedInstallerPublication.V1.DirectoryPublicationCustody]::Open(
        $identityParent, $identityStage, $identityDestination)
    try {
        $parentRenameDenied = $false
        try { [IO.Directory]::Move($identityParent, $renamedParent) }
        catch { $parentRenameDenied = $true }
        Assert-True ($parentRenameDenied -and (Test-Path -LiteralPath $identityParent -PathType Container) -and
            -not (Test-Path -LiteralPath $renamedParent)) 'The held namespace parent was renameable.'
        [IO.Directory]::Move($identityStage, $renamedStage)
        [IO.Directory]::CreateDirectory($identityStage) | Out-Null
        $refused = $false
        try { $identity.AssertOriginal($identityParent, $identityStage, $identityDestination) }
        catch { $refused = $true }
        Assert-True $refused 'A replacement directory at the original stage path passed held native identity.'
    } finally { $identity.Dispose() }

    $containedStage = Join-Path $testRoot '.contained.staging'
    $containedDestination = Join-Path $testRoot 'contained'
    New-TestKit $containedDestination 'contained-old' -FrozenSeeds -PreManifest
    New-TestKit $containedStage 'contained-new'
    $contained = Invoke-CerebralInstallationKitPublish -StagingRoot $containedStage -DestinationRoot $containedDestination -SimulatedRenameFailure AccessDenied
    Assert-True ($contained.Mode -ceq 'Contained') 'An access-denied root rename must use the contained swap.'
    Assert-True ((Get-Content -LiteralPath (Join-Path $containedDestination 'kit.ini') -Raw).Contains('contained-new')) 'Contained replacement did not publish the new marker.'
    Assert-True ((Get-Content -LiteralPath (Join-Path $containedDestination 'installation-manifest.ps1') -Raw).Contains('contained-new')) 'Contained replacement did not publish the new manifest.'
    Assert-True ((Get-Content -LiteralPath (Join-Path $containedDestination 'installation-manifest.p7s') -Raw).Contains('contained-new')) 'Contained replacement did not publish the detached signature.'
    Assert-True (@(Get-ChildItem -LiteralPath $testRoot -Directory -Force | Where-Object Name -Like '.contained.previous-*').Count -eq 0) 'Successful contained replacement retained a rollback directory.'

    Assert-True (-not (Test-Path -LiteralPath (Join-Path $containedDestination 'Plugins')) -and
        -not (Test-Path -LiteralPath (Join-Path $containedDestination 'Features'))) 'Contained replacement stranded old frozen package directories in the new core.'

    $legacyStage = Join-Path $testRoot '.legacy.staging'
    $legacyDestination = Join-Path $testRoot 'legacy'
    New-TestKit $legacyDestination 'legacy-old' -Legacy
    New-TestKit $legacyStage 'legacy-new'
    $legacy = Invoke-CerebralInstallationKitPublish -StagingRoot $legacyStage -DestinationRoot $legacyDestination -SimulatedRenameFailure AccessDenied
    Assert-True ($legacy.Mode -ceq 'Contained') 'A legacy JSON kit must support the one-way contained upgrade.'
    Assert-True ((Test-Path -LiteralPath (Join-Path $legacyDestination 'kit.ini') -PathType Leaf) -and
        -not (Test-Path -LiteralPath (Join-Path $legacyDestination 'kit.json'))) 'Legacy replacement did not switch its outer marker to kit.ini.'

    $failureStage = Join-Path $testRoot '.failure.staging'
    $failureDestination = Join-Path $testRoot 'failure'
    New-TestKit $failureDestination 'failure-old' -Legacy
    New-TestKit $failureStage 'failure-new'
    $failed = $false
    try {
        Invoke-CerebralInstallationKitPublish -StagingRoot $failureStage -DestinationRoot $failureDestination `
            -SimulatedRenameFailure AccessDenied -FailContainedSwapAt AfterNewPayload | Out-Null
    } catch { $failed = $true }
    Assert-True $failed 'The injected contained-swap failure did not fail.'
    Assert-True ((Get-Content -LiteralPath (Join-Path $failureDestination 'kit.json') -Raw).Contains('failure-old')) 'Contained-swap rollback did not restore the legacy marker.'
    Assert-True ((Get-Content -LiteralPath (Join-Path $failureDestination 'Models\payload.txt') -Raw).Contains('failure-old')) 'Contained-swap rollback did not restore the previous payload.'

    $preManifestFailureStage = Join-Path $testRoot '.premanifest-failure.staging'
    $preManifestFailureDestination = Join-Path $testRoot 'premanifest-failure'
    New-TestKit $preManifestFailureDestination 'premanifest-old' -PreManifest
    New-TestKit $preManifestFailureStage 'premanifest-new'
    $failed = $false
    try {
        Invoke-CerebralInstallationKitPublish -StagingRoot $preManifestFailureStage -DestinationRoot $preManifestFailureDestination `
            -SimulatedRenameFailure AccessDenied -FailContainedSwapAt AfterNewPayload | Out-Null
    } catch { $failed = $true }
    Assert-True $failed 'The pre-manifest contained-swap failure did not fail.'
    Assert-True ((Get-Content -LiteralPath (Join-Path $preManifestFailureDestination 'kit.ini') -Raw).Contains('premanifest-old')) 'Pre-manifest rollback did not restore the old marker.'
    Assert-True (-not (Test-Path -LiteralPath (Join-Path $preManifestFailureDestination 'installation-manifest.ps1'))) 'Pre-manifest rollback retained the new manifest.'
    Assert-True (-not (Test-Path -LiteralPath (Join-Path $preManifestFailureDestination 'installation-manifest.p7s'))) 'Pre-manifest rollback retained the new detached signature.'

    $preDetachedFailureStage = Join-Path $testRoot '.predetached-failure.staging'
    $preDetachedFailureDestination = Join-Path $testRoot 'predetached-failure'
    New-TestKit $preDetachedFailureDestination 'predetached-old' -PreDetached -FrozenSeeds
    New-TestKit $preDetachedFailureStage 'predetached-new'
    $failed = $false
    try {
        Invoke-CerebralInstallationKitPublish -StagingRoot $preDetachedFailureStage -DestinationRoot $preDetachedFailureDestination `
            -SimulatedRenameFailure AccessDenied -FailContainedSwapAt AfterNewPayload | Out-Null
    } catch { $failed = $true }
    Assert-True $failed 'The pre-detached contained-swap failure did not fail.'
    Assert-True ((Get-Content -LiteralPath (Join-Path $preDetachedFailureDestination 'kit.ini') -Raw).Contains('predetached-old')) 'Pre-detached rollback did not restore the old marker.'
    Assert-True ((Get-Content -LiteralPath (Join-Path $preDetachedFailureDestination 'installation-manifest.ps1') -Raw).Contains('predetached-old')) 'Pre-detached rollback lost the old manifest.'
    Assert-True (-not (Test-Path -LiteralPath (Join-Path $preDetachedFailureDestination 'installation-manifest.p7s'))) 'Pre-detached rollback retained the new detached signature.'

    foreach ($folder in @('Features','Plugins')) {
        Assert-True ((Get-Content -LiteralPath (Join-Path $preDetachedFailureDestination "$folder\\payload.txt") -Raw).Contains('predetached-old')) 'Rollback lost an optional frozen package folder.'
    }

    $unsignedDestination = Join-Path $testRoot 'signing-gate\kit'
    $refused = $false
    try { & (Join-Path $projectRoot 'scripts\build-installation-kit.ps1') -DestinationRoot $unsignedDestination | Out-Null } catch { $refused = $true }
    Assert-True $refused 'The release builder admitted missing signing inputs.'
    Assert-True (-not (Test-Path -LiteralPath (Split-Path -Parent $unsignedDestination))) 'The signing gate created a destination parent before refusing.'

    $kitBuilderSource = Get-Content -LiteralPath (Join-Path $projectRoot 'scripts\build-installation-kit.ps1') -Raw
    # Exercise the real preflight in isolation with inert ZIP entries. No setup
    # program, compiler or download is run by this layout-shape fixture.
    $kitErrors = $null
    $kitAst = [Management.Automation.Language.Parser]::ParseInput($kitBuilderSource,[ref]$null,[ref]$kitErrors)
    Assert-True ($kitErrors.Count -eq 0) 'The installation kit builder must parse.'
    $vsGate = $kitAst.Find({ param($node)
        $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq 'Assert-CerebralVisualStudioLayout'
    },$false).Body.GetScriptBlock()
    Assert-True ($kitBuilderSource.Contains('Assert-CerebralVisualStudioLayout -Root $PrerequisiteRoot -Components $prerequisiteMetadata.components')) 'The builder must check the Visual Studio cache before staging.'
    $vsRoot = Join-Path $testRoot 'prerequisites'
    $layout = Join-Path $vsRoot 'vs-buildtools-layout'
    $component = [pscustomobject]@{ id='vs-buildtools'; file='vs-buildtools-layout/vs_BuildTools.exe' }
    [void][IO.Directory]::CreateDirectory($layout)
    [IO.File]::WriteAllText((Join-Path $vsRoot $component.file),'MZ-inert-bootstrapper')
    function Assert-VsRefused([string]$Case) {
        $refused = $false
        try { & $vsGate $vsRoot @($component) } catch { $refused = $true }
        Assert-True $refused "Visual Studio layout admitted $Case."
    }
    function New-InertZip([string]$Path, [string[]]$Entries) {
        $zip = [IO.Compression.ZipFile]::Open($Path, [IO.Compression.ZipArchiveMode]::Create)
        try {
            foreach ($name in $Entries) {
                $part = $zip.CreateEntry($name).Open()
                try { $part.WriteByte(1) } finally { $part.Dispose() }
            }
        } finally { $zip.Dispose() }
    }
    Assert-VsRefused 'only a bootstrapper'
    $layoutPath = Join-Path $layout 'Layout.json'
    $request = '{"productId":"Microsoft.VisualStudio.Product.BuildTools","installChannelUri":".\\ChannelManifest.json","installCatalogUri":".\\Catalog.json","add":["Microsoft.VisualStudio.Workload.VCTools;includeRecommended"]}'
    [IO.File]::WriteAllText($layoutPath, $request)
    $channelPath = Join-Path $layout 'ChannelManifest.json'
    $channelContents = '{"info":{"buildVersion":"18.1.2.3"},"channelItems":[{"type":"ChannelProduct","id":"Microsoft.VisualStudio.Product.BuildTools","version":"18.1.2.3"}]}'
    [IO.File]::WriteAllText($channelPath, $channelContents)
    [IO.File]::WriteAllText((Join-Path $layout 'Catalog.json'), '{"info":{"buildVersion":"18.1.2.3"},"packages":[{"id":"Microsoft.VisualCpp.Tools.HostX64.TargetX64","chip":"x64","dependencies":{"Microsoft.VC.14.50.Tools.HostX64.TargetX64.base":"14.50.1"}}]}')
    New-InertZip (Join-Path $layout 'vs_installer.opc') @('Contents/setup.exe')
    Assert-VsRefused 'metadata without the compiler payload'
    $vc = Join-Path $layout 'Microsoft.VC.14.50.Tools.HostX64.TargetX64.base,version=14.50.1,chip=x64'
    [void][IO.Directory]::CreateDirectory($vc)
    $bin = 'Contents/VC/Tools/MSVC/14.50.1/bin/Hostx64/x64'
    $archive = Join-Path $vc 'payload.vsix'
    New-InertZip $archive @("$bin/cl.exe")
    Assert-VsRefused 'a compiler without the linker'
    [IO.File]::Move($archive, (Join-Path $vc 'incomplete.zip'))
    New-InertZip $archive @("$bin/cl.exe","$bin/link.exe")
    & $vsGate $vsRoot @($component)
    [IO.File]::Move($channelPath, (Join-Path $layout 'previous.json'))
    Assert-VsRefused 'a missing channel manifest'
    [IO.File]::WriteAllText($channelPath, $channelContents.Replace('18.1.2.3','18.1.2.4'))
    Assert-VsRefused 'a channel manifest from another build'
    [IO.File]::WriteAllText($channelPath, $channelContents)
    [IO.File]::WriteAllText($layoutPath, $request.Replace(';includeRecommended', ''))
    Assert-VsRefused 'an incomplete workload selection'
    $finalPairBoundary = $kitBuilderSource.IndexOf('function Assert-CerebralFinalNativeOuterPair {',[StringComparison]::Ordinal)
    $pairGate = $kitBuilderSource.IndexOf("throw 'The two native outer entrypoints and their embedded bootstrap resources must be qualified before a version 2 installation kit can be staged or signed.'",[StringComparison]::Ordinal)
    Assert-True ($finalPairBoundary -ge 0 -and $pairGate -gt $finalPairBoundary -and
        $kitBuilderSource.Contains('Assert-CerebralFinalNativeOuterPair @pairRequest -WithinHeldPair') -and
        $kitBuilderSource.Contains('-MainInspection $mainObservation -WorkerInspection $workerObservation') -and
        $kitBuilderSource.Contains('WithPassiveCurrentOuterInspection') -and
        $kitBuilderSource.Contains('The held Main final outer differs from the deploy source.') -and
        $kitBuilderSource.Contains('The held Worker final outer differs from the deploy source.') -and
        $kitBuilderSource.Contains('A staged final outer differs from the held deploy source.')) `
        'The two inspected native installers must be bound to the release signature.'
    $refused = $false
    try {
        & (Join-Path $projectRoot 'scripts\build-installation-kit.ps1') -DestinationRoot $unsignedDestination -SigningModule 'absent' -SigningTrustBundleRoot 'absent' -PublisherThumbprint 'absent' | Out-Null
    } catch { $refused = $_.Exception.Message -like 'The two native outer entrypoints*' }
    Assert-True ($refused -and -not (Test-Path -LiteralPath $unsignedDestination)) 'Missing native inputs reached staging or signing.'

    # Source-only regression checks: the real NSIS compiler and installer are a separate release gate.
    $installerSource = Get-Content -LiteralPath (Join-Path $projectRoot 'setup\Cerebral.nsi') -Raw
    $init = [regex]::Match($installerSource, '(?ms)^Function \.onInit\r?\n(?<body>.*?)^FunctionEnd\s*$').Groups['body'].Value
    $bootstrap = [regex]::Match($installerSource, '(?ms)^Function AdmitBootstrapSource\r?\n(?<body>.*?)^FunctionEnd\s*$').Groups['body'].Value
    $selection = [regex]::Match($installerSource, '(?ms)^Function ApplyRequestedTrustSelection\r?\n(?<body>.*?)^FunctionEnd\s*$').Groups['body'].Value
    $components = [regex]::Match($installerSource, '(?ms)^Function PrepareComponentsPage\r?\n(?<body>.*?)^FunctionEnd\s*$').Groups['body'].Value
    $main = [regex]::Match($installerSource, '(?ms)^Section "-Pegasus Cerebral core" Main\r?\n(?<body>.*?)^SectionEnd\s*$').Groups['body'].Value
    Assert-True ($init.Length -gt 0 -and $bootstrap.Length -gt 0 -and $selection.Length -gt 0 -and $components.Length -gt 0 -and $main.Length -gt 0) 'The bounded NSIS source blocks are missing.'
    Assert-True ($init -match '^\s*Call AdmitBootstrapSource\s*\r?\n') 'Bootstrap admission must be the first .onInit instruction.'
    Assert-True ($bootstrap.Contains('StrCpy $KitSourceRoot ""') -and
        $bootstrap -match '(?s)ClearErrors\s+PegasusBootstrap::Admit\s+IfErrors bootstrap_source_refused\s+Pop \$KitSourceRoot\s+IfErrors bootstrap_source_refused\s+StrCmp \$KitSourceRoot "" bootstrap_source_refused bootstrap_source_admitted\s+bootstrap_source_refused:\s+MessageBox .*?SetErrorLevel 1603\s+Quit') 'Guard errors must be checked before Pop; an absent or empty stack result must fail before kit reads.'
    Assert-True ($installerSource.Contains('!addplugindir /x86-unicode "${CEREBRAL_BOOTSTRAP_GUARD_PLUGIN_DIR}"') -and
        $installerSource.Contains('!ifndef CEREBRAL_BOOTSTRAP_GUARD_PLUGIN_DIR') -and
        $installerSource.Contains('!if ! /FileExists "${CEREBRAL_BOOTSTRAP_GUARD_PLUGIN_DIR}\PegasusBootstrap.dll"')) 'Production compilation must bind one declared x86 Unicode guard directory.'
    Assert-True (([regex]::Matches($installerSource, '\$EXEDIR')).Count -eq 1 -and
        $bootstrap.Contains('StrCpy $KitSourceRoot "$EXEDIR"') -and
        $installerSource.Contains('!ifdef CEREBRAL_UI_TEST') -and
        $installerSource.Contains('!error "The UI-only fixture cannot include the production bootstrap guard."')) 'Only the separately compiled UI fixture may use its own executable directory.'
    $noBooksSource = Get-Content -LiteralPath (Join-Path $projectRoot 'setup\Cerebral.NoBooks.nsi') -Raw
    Assert-True ($noBooksSource -match '(?s)^!define CEREBRAL_NO_BOOKS\s+!include "Cerebral.nsi"\s*$') 'The no-Books build must share the same bootstrap admission.'
    $builderSource = Get-Content -LiteralPath (Join-Path $projectRoot 'scripts\build.ps1') -Raw
    $workerInstallerSource = Get-Content -LiteralPath (Join-Path $projectRoot 'setup\Worker.nsi') -Raw
    $kitBuilderSource = Get-Content -LiteralPath (Join-Path $projectRoot 'scripts\build-installation-kit.ps1') -Raw
    $workerPackageTestSource = Get-Content -LiteralPath (Join-Path $projectRoot 'scripts\test-worker-packages.ps1') -Raw
    $workerWindowsRids = "@('win-x64','win-arm64')"
    Assert-True (([regex]::Matches($builderSource, [regex]::Escape($workerWindowsRids))).Count -eq 2 -and
        $kitBuilderSource.Contains("foreach (`$runtime in $workerWindowsRids)") -and
        $kitBuilderSource.Contains("Test-Path -LiteralPath (Join-Path `$workerRoot 'win-x86')") -and
        $workerPackageTestSource.Contains("Rid='win-x64'") -and
        $workerPackageTestSource.Contains("Rid='win-arm64'") -and
        $workerPackageTestSource.Contains("Test-Path -LiteralPath (Join-Path `$PackageRoot 'win-x86')") -and
        -not $workerPackageTestSource.Contains("Rid='win-x86'") -and
        $kitBuilderSource.IndexOf("Test-Path -LiteralPath (Join-Path `$workerRoot 'win-x86')", [StringComparison]::Ordinal) -lt
            $kitBuilderSource.IndexOf('Get-ChildItem -LiteralPath $workerRoot -File -Recurse', [StringComparison]::Ordinal)) 'Worker publishing, kit admission, and package checks must target only Windows x64 and ARM64 and refuse old x86 payloads.'
    $workerIa32 = [regex]::Match($workerInstallerSource,
        '(?ms)^\s*\$\{ElseIf\} \$\{IsNativeIA32\}\r?\n(?<body>.*?)^\s*\$\{Else\}\r?\n').Groups['body'].Value
    Assert-True ($workerIa32 -match '(?s)MessageBox MB_ICONSTOP .*Windows x86 is unsupported.*SetErrorLevel 1603\s+Abort' -and
        $workerInstallerSource.Contains('StrCpy $WorkerRid "win-x64"') -and
        $workerInstallerSource.Contains('StrCpy $WorkerRid "win-arm64"') -and
        -not $workerInstallerSource.Contains('StrCpy $WorkerRid "win-x86"') -and
        $workerInstallerSource.IndexOf('${ElseIf} ${IsNativeIA32}', [StringComparison]::Ordinal) -ge 0 -and
        $workerInstallerSource.IndexOf('StrCpy $WorkerSource "$KitSourceRoot\Workers\$WorkerRid"', [StringComparison]::Ordinal) -gt
            $workerInstallerSource.IndexOf('${ElseIf} ${IsNativeIA32}', [StringComparison]::Ordinal)) 'The standalone installer must refuse 32-bit Windows before selecting any Worker source.'
    $oldWorkerRoot = Join-Path $testRoot 'unsupported-worker-target'
    [IO.Directory]::CreateDirectory((Join-Path $oldWorkerRoot 'win-x86')) | Out-Null
    $refused = $false
    try {
        & (Join-Path $projectRoot 'scripts\test-worker-packages.ps1') -PackageRoot $oldWorkerRoot `
            -ExpectedVersion '0.2.23' -SkipRunnableChecks | Out-Null
    } catch { $refused = $_.Exception.Message -ceq 'Windows x86 standalone Worker payload is unsupported.' }
    Assert-True ($refused -and (Test-Path -LiteralPath (Join-Path $oldWorkerRoot 'win-x86') -PathType Container)) `
        'The package checker must refuse an old x86 target without deleting its source.'
    $tokens = $null; $parseErrors = $null
    $builderAst = [System.Management.Automation.Language.Parser]::ParseInput($builderSource, [ref]$tokens, [ref]$parseErrors)
    Assert-True ($parseErrors.Count -eq 0) 'The payload builder source did not parse.'
    $resolvers = @($builderAst.EndBlock.Statements | Where-Object {
        $_ -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $_.Name -ceq 'Resolve-IsolatedPublishRoot'
    })
    Assert-True ($resolvers.Count -eq 1) 'The isolated payload root must have one fixed validation function.'
    . ([ScriptBlock]::Create($resolvers[0].Extent.Text))
    $publishProject = Join-Path $testRoot 'isolated-publish-project'
    $publishBuild = Join-Path $publishProject 'build'
    [IO.Directory]::CreateDirectory($publishBuild) | Out-Null
    $freshRoot = Join-Path $publishBuild 'fresh-complete-payload'
    $accepted = Resolve-IsolatedPublishRoot -Candidate $freshRoot -ProjectRoot $publishProject -Configuration Release -Publish
    Assert-True ($accepted -ceq $freshRoot -and -not (Test-Path -LiteralPath $freshRoot)) 'An absent direct child must be accepted without creating output.'
    $freshDesktopRoot = Join-Path $publishBuild 'fresh-x64-applications'
    $acceptedDesktop = Resolve-IsolatedPublishRoot -Candidate $freshDesktopRoot -ProjectRoot $publishProject -Configuration Release -Publish -DesktopOnly
    Assert-True ($acceptedDesktop -ceq $freshDesktopRoot -and -not (Test-Path -LiteralPath $freshDesktopRoot)) 'An absent x64 application root must be accepted without creating output.'
    foreach ($case in @(
        @{ Name='Debug'; Key='Configuration'; Value='Debug' },
        @{ Name='missing Publish'; Key='Publish'; Value=$false },
        @{ Name='Installer'; Key='Installer'; Value=$true },
        @{ Name='SkipPublish'; Key='SkipPublish'; Value=$true },
        @{ Name='WindowsOnly'; Key='WindowsOnly'; Value=$true },
        @{ Name='SignWindows'; Key='SignWindows'; Value=$true }
    )) {
        $mode = @{Candidate=$freshRoot;ProjectRoot=$publishProject;Configuration='Release';Publish=$true}
        $mode[$case.Key] = $case.Value
        $refused = $false
        try { Resolve-IsolatedPublishRoot @mode | Out-Null } catch { $refused = $true }
        Assert-True $refused "Isolated publication accepted $($case.Name)."
    }
    $refused = $false
    try { Resolve-IsolatedPublishRoot -Candidate $freshDesktopRoot -ProjectRoot $publishProject -Configuration Release -Publish -DesktopOnly -WindowsOnly | Out-Null } catch { $refused = $true }
    Assert-True ($refused -and -not (Test-Path -LiteralPath $freshDesktopRoot)) 'The x64 application mode must refuse WindowsOnly without creating output.'
    $existingDirectory = Join-Path $publishBuild 'existing-directory'
    $existingFile = Join-Path $publishBuild 'existing-file'
    [IO.Directory]::CreateDirectory($existingDirectory) | Out-Null
    [IO.File]::WriteAllText($existingFile, 'owned fixture')
    $beforePathChecks = @(Get-ChildItem -LiteralPath $publishBuild -Force).Count
    foreach ($invalid in @(
        'relative-output', $publishBuild, (Join-Path $publishProject 'outside-build'),
        ($publishBuild + '\..\noncanonical'), (Join-Path $publishBuild '[wildcard]'),
        (Join-Path $publishBuild 'CON'), $existingDirectory, $existingFile
    )) {
        $refused = $false
        try { Resolve-IsolatedPublishRoot -Candidate $invalid -ProjectRoot $publishProject -Configuration Release -Publish | Out-Null } catch { $refused = $true }
        Assert-True $refused "Isolated publication accepted invalid root $invalid."
    }
    Assert-True (@(Get-ChildItem -LiteralPath $publishBuild -Force).Count -eq $beforePathChecks -and
        -not (Test-Path -LiteralPath $freshRoot)) 'Path validation changed the owned fixture.'
    $installerHold = $builderSource.IndexOf("throw 'The native outer bootstrap pipeline is incomplete; -Installer cannot publish an inner NSIS binary.'", [StringComparison]::Ordinal)
    $firstBuildQuery = $builderSource.IndexOf("Invoke-Checked `$DotnetExecutable @('build'", [StringComparison]::Ordinal)
    $isolatedPreflight = $builderSource.IndexOf("`$isolatedPublishSelected = `$PSBoundParameters.ContainsKey('IsolatedPublishRoot')", [StringComparison]::Ordinal)
    Assert-True ($isolatedPreflight -gt 0 -and $isolatedPreflight -lt $installerHold -and
        $builderSource.Contains('($attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0') -and
        $builderSource -match '(?m)^if \(\$isolatedPublishSelected\) \{\r?\n    # The preflight requires absence; do not adopt an existing output on creation\.') 'The isolated path must be checked before any build or output creation.'
    $coherentApplications = $builderSource.IndexOf("foreach (`$app in @('Worker','Integrator','Orchestrator'))", [StringComparison]::Ordinal)
    $standaloneBranch = $builderSource.IndexOf('if (-not $DesktopOnly) {', $coherentApplications, [StringComparison]::Ordinal)
    $applicationMerge = $builderSource.IndexOf('Merge-PublishedApplication $applicationStage $windowsStage $windowsStage', $coherentApplications, [StringComparison]::Ordinal)
    Assert-True ($coherentApplications -gt $isolatedPreflight -and $standaloneBranch -gt $coherentApplications -and
        $applicationMerge -gt $coherentApplications -and $applicationMerge -lt $standaloneBranch) `
        'The x64 application mode must retain the coherent Worker, Integrator, and Orchestrator merge before standalone publication is skipped.'
    Assert-True ($installerHold -gt 0 -and $installerHold -lt $firstBuildQuery -and
        $builderSource.Contains('[string]$MainBootstrapGuardDirectory') -and
        $builderSource.Contains('[string]$MainBootstrapGuardSha256') -and
        $builderSource.Contains('[string]$WorkerBootstrapGuardDirectory') -and
        $builderSource.Contains('[string]$WorkerBootstrapGuardSha256') -and
        $builderSource.Contains("Join-Path `$directory 'PegasusBootstrap.dll'") -and
        $builderSource.Contains('Get-FileHash -LiteralPath $guardPath -Algorithm SHA256') -and
        $builderSource.Contains('Main and Worker require distinct verifier-pinned guard builds.')) 'Distinct Main and Worker guard inputs must be pinned before any build or publication.'
    $prebuildSource = $builderSource.Substring(0, $firstBuildQuery)
    Assert-True ($prebuildSource.Contains("throw 'The native outer bootstrap pipeline is incomplete; -Installer cannot publish an inner NSIS binary.'") -and
        -not $prebuildSource.Contains('New-CerebralInnerInstallerWrapper') -and
        -not $prebuildSource.Contains('Invoke-NsisCompilation')) 'The held installer path must refuse before normal builds without compiling a private inner or publishing a direct NSIS setup.'
    $trustRead = $init.IndexOf('${GetOptions} $Args "/TRUST=" $TrustRequested', [StringComparison]::Ordinal)
    $ownerHelper = $init.IndexOf('-VerifyOwnerOnly', [StringComparison]::Ordinal)
    $absentDefault = $init.IndexOf('StrCpy $TrustRequested ""', [StringComparison]::Ordinal)
    Assert-True ($trustRead -ge 0 -and $ownerHelper -gt $trustRead -and
        $absentDefault -ge 0 -and $absentDefault -lt $trustRead) 'Trust parsing must precede the owner helper and start absent.'
    Assert-True ($init -match '(?s)\$TrustRequested != "0".*?\$TrustRequested != "1".*?SetErrorLevel 87\s+Quit') 'Invalid /TRUST values must fail closed before effects.'
    Assert-True ($init -match '(?s)\$TrustRequested == "1".*?\$Args "/PORTABLE".*?SetErrorLevel 87\s+Quit') 'Portable /TRUST=1 must fail closed before effects.'
    Assert-True ($selection -match '(?s)\$TrustRequested == ""\s+Return\s+\$\{EndIf\}.*?SectionGetFlags \$\{SecCortexTrust\}') 'Missing /TRUST must leave the visible component choice intact.'
    Assert-True ($selection -match '(?s)\$TrustRequested == "1".*?\$\{SF_SELECTED\}.*?\$\{Else\}.*?& \$1.*?SectionSetFlags \$\{SecCortexTrust\}') '/TRUST must select only for 1 and clear only for 0.'
    $savedChoice = $components.IndexOf('SetPrerequisiteInitial ${SecCortexTrust} "cortex-trust"', [StringComparison]::Ordinal)
    $explicitChoice = $components.IndexOf('Call ApplyRequestedTrustSelection', [StringComparison]::Ordinal)
    Assert-True ($savedChoice -ge 0 -and $explicitChoice -gt $savedChoice) 'Explicit trust must follow the saved visible choice.'
    Assert-True ($main -match '(?s)IfSilent trust_apply_silent trust_apply_done.*?Call ApplyRequestedTrustSelection.*?Call InstallCortexPrerequisite') 'Silent trust selection must be reapplied before Cortex preparation.'
    Assert-True ($main -match '(?s)known_install:.*?Call InstallOfflinePrerequisites.*?Call InstallCortexPrerequisite.*?Call RequireCortexPrerequisite') 'A clean install must prepare the shared Windows runtime before starting Cortex.'
    Assert-True ($installerSource -match '(?m)^Function InstallSelectedCortexBehaviorPacks\s+\$\{If\} \$Portable == 1\s+Return\s+\$\{EndIf\}') 'Portable Setup must return before it can import Cortex behavior packs.'

    Write-Output 'InstallationKitPublisher.Tests PASS (detached root shape and rollback, release signing gate, source-only bootstrap and trust argument contracts)'
}
finally {
    if (Test-Path -LiteralPath $testRoot) {
        $resolved = [IO.Path]::GetFullPath($testRoot)
        $temp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\') + '\'
        if (-not $resolved.StartsWith($temp, [StringComparison]::OrdinalIgnoreCase)) {
            throw "Refusing to remove test data outside the temp root: $resolved"
        }
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
