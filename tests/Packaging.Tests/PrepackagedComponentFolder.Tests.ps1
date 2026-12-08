$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$kitModule = Import-Module (Join-Path $projectRoot 'scripts\Cerebral.InstallationKit.psm1') -Force -PassThru
$local = [Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)
if (-not [IO.Path]::IsPathFullyQualified($local)) { throw 'An actual owner LocalAppData root is required for this owned fixture.' }
$scratch = Join-Path $local ('Cerebral-ComponentFolder-' + [Guid]::NewGuid().ToString('N'))
$primary = $null
$checks = 0
function Check([bool]$Condition,[string]$Message) {
    if (-not $Condition) { throw $Message }
    $script:checks++
}
function Refuses([scriptblock]$Action,[string]$Message) {
    $refused = $false
    try { & $Action | Out-Null } catch { $refused = $true }
    Check $refused $Message
}
try {
    [IO.Directory]::CreateDirectory($scratch) | Out-Null
    $builderPath = Join-Path $projectRoot 'scripts\build-installation-kit.ps1'
    $errors = $null; $tokens = $null
    $ast = [Management.Automation.Language.Parser]::ParseFile($builderPath,[ref]$tokens,[ref]$errors)
    Check ($errors.Count -eq 0) 'The actual kit builder has parser errors.'
    $functions = @($ast.FindAll({ param($node)
        $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq 'Copy-CerebralComponentInbox'
    },$true))
    Check ($functions.Count -eq 1) 'The one actual component transport function was not found.'
    $copy = $functions[0].Body.GetScriptBlock()
    $delivery = Join-Path $scratch 'delivery'
    $kit = Join-Path $delivery 'Cerebral'
    $inbox = Join-Path $delivery 'Plugins'
    [IO.Directory]::CreateDirectory($kit) | Out-Null
    # Closed root-shape fixture, not a real signed kit or executable.
    foreach ($directory in @('BehaviorPacks','Core','Models','Pegasus-Cortex-Setup','Prerequisites','Support','Workers')) {
        [IO.Directory]::CreateDirectory((Join-Path $kit $directory)) | Out-Null
    }
    foreach ($file in @('Cerebral-Setup.exe','Cerebral-Worker-Setup.exe','README.txt','kit.ini','installation-manifest.ps1','installation-manifest.p7s')) {
        [IO.File]::WriteAllText((Join-Path $kit $file),'inert root-shape fixture')
    }
    Check ((& $kitModule { param($path) Assert-CerebralInstallationKitRoot -Path $path -PassThru } $kit) -ceq 'Current') 'The modern core root still requires optional package directories.'
    $coreBefore = (Get-FileHash -LiteralPath (Join-Path $kit 'installation-manifest.ps1') -Algorithm SHA256).Hash
    & $copy -Packages @() -Inbox $inbox
    Check ([IO.Directory]::Exists($inbox) -and @(Get-ChildItem -LiteralPath $inbox -Force).Count -eq 0) 'An empty optional inbox is not valid.'
    $input = Join-Path $scratch 'prebuilt'
    [IO.Directory]::CreateDirectory($input) | Out-Null
    # Byte-transport inputs only. These are deliberately not admitted plugin packages.
    $old = Join-Path $input 'thirdparty.widget-1.0.CerebralPlugin'
    $feature = Join-Path $input 'thirdparty.paired-1.0.CerebralFeature'
    [IO.File]::WriteAllText($old,'inert desktop transport bytes')
    [IO.File]::WriteAllText($feature,'inert paired transport bytes')
    $tooManyInbox = Join-Path $delivery 'too-many-packages'
    $many = @(1..65 | ForEach-Object { Get-Item -LiteralPath $old })
    $countFailure = $null
    try { & $copy -Packages $many -Inbox $tooManyInbox } catch { $countFailure = $_.Exception }
    Check ($null -ne $countFailure -and $countFailure.Message.Contains('at most 64 archives')) 'The actual count guard did not refuse a 65-file batch.'
    Check (-not (Test-Path -LiteralPath $tooManyInbox)) 'Count refusal created the inbox before rejecting the batch.'
    & $copy -Packages @((Get-Item -LiteralPath $old),(Get-Item -LiteralPath $feature)) -Inbox $inbox
    Check (@(Get-ChildItem -LiteralPath $inbox -File).Count -eq 2) 'Both existing extension kinds were not transported.'
    $oldTarget = Join-Path $inbox ([IO.Path]::GetFileName($old))
    $oldHash = (Get-FileHash -LiteralPath $oldTarget -Algorithm SHA256).Hash
    & $copy -Packages @((Get-Item -LiteralPath $old)) -Inbox $inbox
    Check ((Get-FileHash -LiteralPath $oldTarget -Algorithm SHA256).Hash -ceq $oldHash) 'Identical existing package bytes changed.'
    [IO.File]::WriteAllText($old,'different colliding bytes')
    Refuses { & $copy -Packages @((Get-Item -LiteralPath $old)) -Inbox $inbox } 'Different bytes overwrote an existing version.'
    Check ((Get-FileHash -LiteralPath $oldTarget -Algorithm SHA256).Hash -ceq $oldHash) 'Collision refusal did not preserve the original archive.'
    $new = Join-Path $input 'thirdparty.widget-2.0.CerebralPlugin'
    [IO.File]::WriteAllText($new,'inert newer transport bytes')
    & $copy -Packages @((Get-Item -LiteralPath $new)) -Inbox $inbox
    Check ((Test-Path -LiteralPath $oldTarget) -and (Test-Path -LiteralPath (Join-Path $inbox ([IO.Path]::GetFileName($new))))) 'A new version pruned the prior package.'
    Check ((Get-FileHash -LiteralPath (Join-Path $kit 'installation-manifest.ps1') -Algorithm SHA256).Hash -ceq $coreBefore -and
        -not (Test-Path -LiteralPath (Join-Path $kit 'Plugins')) -and -not (Test-Path -LiteralPath (Join-Path $kit 'Features'))) 'External package changes altered the core kit boundary.'
    # Frozen seed folders from older signed kits remain supported, not excluded.
    foreach ($directory in @('Plugins','Features')) { [IO.Directory]::CreateDirectory((Join-Path $kit $directory)) | Out-Null }
    Check ((& $kitModule { param($path) Assert-CerebralInstallationKitRoot -Path $path -PassThru } $kit) -ceq 'Current') 'Optional frozen legacy seed folders were rejected.'

    $coreTargets = [IO.File]::ReadAllText((Join-Path $projectRoot 'Directory.Build.targets'))
    Check ($coreTargets -notmatch 'ProjectReference|CopyBundled|CerebralIncludeBooks') 'Default host targets still build/copy named components.'
    $build = [IO.File]::ReadAllText((Join-Path $projectRoot 'scripts\build.ps1'))
    Check ($build -notmatch '\$IncludeBooks|\$booksProperty|package-desktop-plugins\.ps1|package-installer-features\.ps1' -and
        $build.Contains('$cerebralInstallerSource = ''Cerebral.nsi''')) 'The core builder still selects or produces a named component.'
    $nsi = [IO.File]::ReadAllText((Join-Path $projectRoot 'setup\Cerebral.nsi'))
    Check ($nsi -notmatch 'SecPlugin|ApplyPluginSelection|InstallAiDictationAssets|Call ApplyBundledPluginSelection' -and
        $nsi.Contains('"Setup" "ComponentPackageSource"') -and $nsi.Contains('"Setup" "ComponentsPendingOwnerConfiguration" "1"')) 'Setup does not preserve components and defer ordinary owner review.'
    Check ($nsi.Contains('--import-feature "%1"') -and
        $nsi.Contains('ReadRegStr $0 HKLM "Software\Classes\Pegasus.Cerebral.FeaturePackage\shell\open\command" ""')) 'The component association or exact-owned uninstall check is absent.'

    # Exercise the actual existing v1 producer with distinct native role versions.
    $source = Join-Path $scratch 'explicit-source'
    foreach ($role in @('Service','Desktop')) {
        $directory = Join-Path $source "Plugins\$role\thirdparty.paired"
        [IO.Directory]::CreateDirectory($directory) | Out-Null
        $manifest = if ($role -ceq 'Service') { 'service-plugin.json' } else { 'desktop-plugin.json' }
        $version = if ($role -ceq 'Service') { '1.0.0' } else { '1.1.0' }
        [ordered]@{ id='thirdparty.paired'; name='Inert paired fixture'; version=$version } |
            ConvertTo-Json | Set-Content -LiteralPath (Join-Path $directory $manifest) -Encoding utf8NoBOM
        [IO.File]::WriteAllText((Join-Path $directory 'inert.txt'),"not executable $role")
    }
    $produced = Join-Path $scratch 'produced'
    & (Join-Path $projectRoot 'scripts\package-installer-features.ps1') -SourceRoot $source -OutputRoot $produced | Out-Null
    $archive = Join-Path $produced 'thirdparty.paired-1.0.0.CerebralFeature'
    Check (Test-Path -LiteralPath $archive -PathType Leaf) 'The explicit paired producer did not emit a versioned v1 archive.'
    $archiveHash = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash
    Refuses { & (Join-Path $projectRoot 'scripts\package-installer-features.ps1') -SourceRoot $source -OutputRoot $produced } 'The explicit producer overwrote an existing archive.'
    Check ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ceq $archiveHash) 'Producer refusal altered the prior archive.'
    & (Join-Path $projectRoot 'scripts\package-installer-features.ps1') -SourceRoot $source -OutputRoot $produced -PackageVersion '2.0.0' | Out-Null
    Check ((Test-Path -LiteralPath (Join-Path $produced 'thirdparty.paired-2.0.0.CerebralFeature')) -and
        (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ceq $archiveHash) 'An independent outer package version did not preserve its prior archive.'
} catch {
    $primary = $_
} finally {
    # Only this exact owned child is eligible. Any uncertain boundary is retained.
    try {
        if ($null -ne $primary) {
            Write-Warning "Component folder fixture failed; preserve owned scratch for diagnosis: $scratch"
        } elseif (Test-Path -LiteralPath $scratch) {
            $resolved = [IO.Path]::GetFullPath($scratch)
            $prefix = [IO.Path]::GetFullPath($local).TrimEnd('\') + '\'
            $item = Get-Item -LiteralPath $resolved -Force
            if (-not $resolved.StartsWith($prefix,[StringComparison]::OrdinalIgnoreCase) -or
                [IO.Path]::GetFileName($resolved) -cnotmatch '^Cerebral-ComponentFolder-[0-9a-f]{32}$' -or
                -not $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                throw "Owned fixture cleanup boundary uncertain; preserve $scratch"
            }
            & $kitModule { param($path) Assert-CerebralNoReparsePoints -Path $path } $resolved
            Remove-Item -LiteralPath $resolved -Recurse -Force
        }
    } catch {
        if ($null -ne $primary) { throw [AggregateException]::new("Component folder fixture failed; preserve $scratch", [Exception[]]@($primary.Exception, $_.Exception)) }
        throw
    }
}
if ($null -ne $primary) { throw $primary }
Write-Output "PrepackagedComponentFolder.Tests PASS ($checks checks; actual owned transport/root-shape/producer mechanics; no package admission, import, plugin load or installation)"
