Set-StrictMode -Version Latest
Import-Module (Join-Path $PSScriptRoot '..\tools\SharedInstallerPublication\v1\Pegasus.InstallerPublication.psm1') -Force

$script:KitEntries = [ordered]@{
    'Cerebral-Setup.exe'   = 'Leaf'
    'Cerebral-Worker-Setup.exe' = 'Leaf'
    'BehaviorPacks'        = 'Container'
    'Core'                 = 'Container'
    'Models'               = 'Container'
    'Pegasus-Cortex-Setup' = 'Container'
    'Prerequisites'        = 'Container'
    'Support'              = 'Container'
    'Workers'              = 'Container'
    'README.txt'           = 'Leaf'
    'kit.ini'              = 'Leaf'
    'installation-manifest.ps1' = 'Leaf'
    'installation-manifest.p7s' = 'Leaf'
}
$script:PreDetachedKitEntries = [ordered]@{}
$script:PreManifestKitEntries = [ordered]@{}
foreach ($entry in $script:KitEntries.GetEnumerator()) {
    if ($entry.Key -cne 'installation-manifest.p7s') {
        $script:PreDetachedKitEntries[$entry.Key] = $entry.Value
    }
    if ($entry.Key -notin @('installation-manifest.ps1', 'installation-manifest.p7s')) {
        $script:PreManifestKitEntries[$entry.Key] = $entry.Value
    }
}
$script:LegacyKitEntries = [ordered]@{
    'Cerebral-Setup.exe'   = 'Leaf'
    'Features'             = 'Container'
    'Models'               = 'Container'
    'Plugins'              = 'Container'
    'Pegasus-Cortex-Setup' = 'Container'
    'Prerequisites'        = 'Container'
    'README.txt'           = 'Leaf'
    'kit.json'             = 'Leaf'
}

function Test-CerebralDirectChild {
    param(
        [Parameter(Mandatory)][string]$Parent,
        [Parameter(Mandatory)][string]$Child
    )

    $parentPath = [IO.Path]::GetFullPath($Parent).TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)
    $childPath = [IO.Path]::GetFullPath($Child)
    $relative = [IO.Path]::GetRelativePath($parentPath, $childPath)
    return -not [IO.Path]::IsPathRooted($relative) -and
        $relative -notin '.', '..' -and
        -not $relative.StartsWith('..' + [IO.Path]::DirectorySeparatorChar, [StringComparison]::Ordinal) -and
        -not $relative.Contains([IO.Path]::DirectorySeparatorChar) -and
        -not $relative.Contains([IO.Path]::AltDirectorySeparatorChar)
}

function Assert-CerebralNoReparsePoints {
    param([Parameter(Mandatory)][string]$Path)

    $root = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
    if (($root.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw "Installation-kit path is a reparse point: $Path"
    }
    $reparsePoint = Get-ChildItem -LiteralPath $Path -Force -Recurse -ErrorAction Stop |
        Where-Object { ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 } |
        Select-Object -First 1
    if ($null -ne $reparsePoint) {
        throw "Installation-kit payload contains a reparse point: $($reparsePoint.FullName)"
    }
}

function Assert-CerebralCortexRootPrograms {
    param([Parameter(Mandatory)][string[]]$Paths)
    $files = [Collections.Generic.HashSet[string]]::new($Paths, [StringComparer]::Ordinal)
    foreach ($name in 'PegasusCortex','PegasusCortex.Setup','pao','PegasusCortex.Semantics',
        'PegasusCortex.Host','PegasusCortex.ExecutionService','Pegasus.AgentOps.ProcessHost','Pegasus.AgentOps.UiHost') {
        foreach ($extension in 'exe','dll','deps.json','runtimeconfig.json') {
            if (-not $files.Contains("$name.$extension")) {
                throw "The signed Cortex product lacks $name.$extension at its root."
            }
        }
    }
    if ($Paths -match '^bin[\\/]' -or $Paths -match '^(coreclr|hostfxr|hostpolicy)\.dll$') {
        throw 'The Cortex companion includes a split program tree or a private framework.'
    }
}

function Get-CerebralCortexCompanion {
    param([Parameter(Mandatory)][string]$Path, [Parameter(Mandatory)][string]$SigningModule)

    $root = [IO.Path]::GetFullPath($Path).TrimEnd('\','/')
    if (-not (Test-Path -LiteralPath $root -PathType Container)) {
        throw "The original signed Cortex companion is missing: $root"
    }
    for ($directory = [IO.DirectoryInfo]::new($root); $null -ne $directory; $directory = $directory.Parent) {
        if ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "A Cortex companion ancestor is redirected: $($directory.FullName)"
        }
    }
    Assert-CerebralNoReparsePoints $root
    $modulePath = [IO.Path]::GetFullPath($SigningModule)
    if ($modulePath.StartsWith($root + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw 'The Cortex package cannot supply its own verification code.'
    }
    $verifier = Import-Module $modulePath -PassThru -ErrorAction Stop
    $verifySignature = $verifier.ExportedCommands['Test-PegasusDetachedManifestSignature']
    $verifyContent = $verifier.ExportedCommands['Test-PegasusPackageContent']
    if (-not $verifySignature -or -not $verifyContent) {
        throw 'The selected signing module does not expose the Cortex package verifier.'
    }

    $contractPath = Join-Path $root 'installer-contract.v7.json'
    if (-not (Test-Path -LiteralPath $contractPath -PathType Leaf) -or
        -not (Test-Path -LiteralPath (Join-Path $root 'PegasusCortexInstaller.exe') -PathType Leaf)) {
        throw 'Supply the complete signed Cortex installer with PegasusCortexInstaller.exe and installer-contract.v7.json. A core update cannot provide a clean installation.'
    }
    if ((Get-Item -LiteralPath $contractPath -ErrorAction Stop).Length -gt 64KB) {
        throw 'The Cortex companion contract is oversized.'
    }
    $contract = Get-Content -LiteralPath $contractPath -Raw | ConvertFrom-Json
    if ($contract.contract -cne 'pegasus-cortex-nsis-installer' -or $contract.version -ne 7 -or
        $contract.payloadLayout -cne 'adjacent-uncompressed-product-directory' -or $contract.payloadDirectory -cne 'product' -or
        $contract.releaseVersion -cnotmatch '^[12]\.\d{4}\.\d{2}\.\d{2}\.\d{2}\.\d{2}\.[A-D]$') {
        throw 'The Cortex companion contract is incompatible with Cerebral setup.'
    }
    $outer = & $verifySignature -PackageRoot $root -ExpectedRole product-installer -ExpectedReleaseVersion $contract.releaseVersion
    & $verifyContent -PackageRoot $root -Manifest $outer.Manifest
    if ($outer.Trust.Root.Thumbprint -cne 'C5A084A372E3FD021A91C3B8A17F4C0F14C0A8CB' -or
        $outer.Trust.Publisher.Thumbprint -cne '6AE355621D021F7189D9511488DB4A8CB6240F12' -or
        'PegasusCortexInstaller.exe' -cnotin @($outer.Manifest.files.path) -or
        'installer-contract.v7.json' -cnotin @($outer.Manifest.files.path)) {
        throw 'The Cortex companion lacks the pinned Pegasus signer or required installer entries.'
    }
    $product = Join-Path $root 'product'
    $inner = & $verifySignature -PackageRoot $product -ExpectedRole product -ExpectedReleaseVersion $contract.releaseVersion
    if ($inner.Trust.Root.Thumbprint -cne $outer.Trust.Root.Thumbprint -or
        $inner.Trust.Publisher.Thumbprint -cne $outer.Trust.Publisher.Thumbprint -or
        (Get-FileHash -LiteralPath $inner.ManifestPath).Hash -ine $contract.companionProductManifestSha256 -or
        (Get-FileHash -LiteralPath $inner.SignaturePath).Hash -ine $contract.companionProductSignatureSha256) {
        throw 'The nested Cortex payload does not match its signed installer contract.'
    }
    & $verifyContent -PackageRoot $product -Manifest $inner.Manifest
    # Existing registrations have a compatibility path in the client. A new
    # kit must ship one coherent Windows layout, even if an old kit was signed.
    Assert-CerebralCortexRootPrograms -Paths @($inner.Manifest.files.path)
    [pscustomobject]@{
        ReleaseVersion = $contract.releaseVersion
        ManifestSha256 = (Get-FileHash -LiteralPath $outer.ManifestPath).Hash
        SignatureSha256 = (Get-FileHash -LiteralPath $outer.SignaturePath).Hash
    }
}

function Assert-CerebralInstallationKitRoot {
    param(
        [Parameter(Mandatory)][string]$Path,
        [switch]$AllowLegacy,
        [switch]$PassThru
    )

    $root = [IO.Path]::GetFullPath($Path)
    if (-not (Test-Path -LiteralPath $root -PathType Container)) {
        throw "Installation-kit root does not exist: $root"
    }
    Assert-CerebralNoReparsePoints -Path $root

    $actual = @(Get-ChildItem -LiteralPath $root -Force -ErrorAction Stop)
    $actualNames = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($entry in $actual) {
        if (-not $actualNames.Add($entry.Name)) {
            throw "Installation-kit root contains duplicate case-insensitive entry names: $root"
        }
    }

    $layouts = [Collections.Generic.List[object]]::new()
    $layouts.Add([pscustomobject]@{ Name = 'Current'; Entries = $script:KitEntries })
    if ($AllowLegacy) {
        $layouts.Add([pscustomobject]@{ Name = 'PreDetached'; Entries = $script:PreDetachedKitEntries })
        $layouts.Add([pscustomobject]@{ Name = 'PreManifest'; Entries = $script:PreManifestKitEntries })
        $layouts.Add([pscustomobject]@{ Name = 'Legacy'; Entries = $script:LegacyKitEntries })
    }
    $selected = $null
    foreach ($layout in $layouts) {
        $expectedNames = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        foreach ($name in $layout.Entries.Keys) { [void]$expectedNames.Add($name) }
        # Optional old seed folders remain frozen, fully covered by the manifest.
        $optionalNames = if ($layout.Name -eq 'Legacy') { @() } else { @('Features','Plugins') }
        $requiredPresent = @($expectedNames | Where-Object { -not $actualNames.Contains($_) }).Count -eq 0
        $unknown = @($actualNames | Where-Object { -not $expectedNames.Contains($_) -and $_ -notin $optionalNames })
        if ($requiredPresent -and $unknown.Count -eq 0) {
            $selected = $layout
            break
        }
    }
    if ($null -eq $selected) {
        $allowed = @($layouts | ForEach-Object { $_.Name + '=[' + ($_.Entries.Keys -join ', ') + ']' }) -join ' or '
        throw "Installation-kit root does not match an admitted layout. Actual=[$(@($actual | ForEach-Object Name) -join ', ')] Expected $allowed. Root=$root"
    }

    foreach ($pair in $selected.Entries.GetEnumerator()) {
        $entryPath = Join-Path $root $pair.Key
        if (-not (Test-Path -LiteralPath $entryPath -PathType $pair.Value)) {
            throw "Installation-kit entry has the wrong type: $entryPath (expected $($pair.Value))."
        }
    }
    foreach ($name in @('Features','Plugins')) {
        $optionalPath = Join-Path $root $name
        if ($actualNames.Contains($name) -and -not (Test-Path -LiteralPath $optionalPath -PathType Container)) {
            throw "Optional frozen package content must be a directory: $optionalPath"
        }
    }
    if ($PassThru) { return $selected.Name }
}

function Get-CerebralAdmittedKitEntries {
    param([Parameter(Mandatory)][string]$Path,
        [Parameter(Mandatory)][ValidateSet('Current','PreDetached','PreManifest','Legacy')][string]$Layout)
    # Call only after full root admission. Snapshot optional frozen folders with
    # the same generation so publication/rollback cannot strand undeclared bytes.
    $base = if ($Layout -ceq 'Legacy') { $script:LegacyKitEntries } elseif ($Layout -ceq 'PreManifest') { $script:PreManifestKitEntries } elseif ($Layout -ceq 'PreDetached') { $script:PreDetachedKitEntries } else { $script:KitEntries }
    $entries = [ordered]@{}
    foreach ($entry in $base.GetEnumerator()) { $entries[$entry.Key] = $entry.Value }
    if ($Layout -cne 'Legacy') {
        foreach ($name in @('Features','Plugins')) {
            if (Test-Path -LiteralPath (Join-Path $Path $name) -PathType Container) { $entries[$name] = 'Container' }
        }
    }
    return $entries
}

function ConvertFrom-CerebralRobocopyNumber {
    param([string]$Text)
    if ([string]::IsNullOrWhiteSpace($Text)) { return [long]0 }
    $digits = -join ([regex]::Matches($Text, '\d') | ForEach-Object Value)
    if ([string]::IsNullOrWhiteSpace($digits)) { return [long]0 }
    return [long]::Parse($digits, [Globalization.CultureInfo]::InvariantCulture)
}

function Invoke-CerebralKitRobocopy {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$Source,
        [Parameter(Mandatory)][string]$Destination,
        [Parameter(Mandatory)][string]$Label,
        [switch]$Move
    )

    $sourcePath = [IO.Path]::GetFullPath($Source)
    $destinationPath = [IO.Path]::GetFullPath($Destination)
    if (-not (Test-Path -LiteralPath $sourcePath -PathType Container)) {
        throw "Robocopy source directory does not exist: $sourcePath"
    }
    Assert-CerebralNoReparsePoints -Path $sourcePath
    [IO.Directory]::CreateDirectory($destinationPath) | Out-Null

    $robocopy = Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::Windows)) 'System32\robocopy.exe'
    if (-not (Test-Path -LiteralPath $robocopy -PathType Leaf)) {
        throw "Windows Robocopy is unavailable at its system path: $robocopy"
    }
    $arguments = @(
        $sourcePath,
        $destinationPath,
        '/E',
        '/COPY:DAT',
        '/DCOPY:DAT',
        '/J',
        '/R:2',
        '/W:1',
        '/XJ',
        '/XJD',
        '/XJF',
        '/NP',
        '/BYTES'
    )
    if ($Move) { $arguments += '/MOVE' }

    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $robocopy
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    foreach ($argument in $arguments) { [void]$start.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::new()
    $process.StartInfo = $start
    try {
        if (-not $process.Start()) { throw "Robocopy did not start for '$Label'." }
        $standardOutput = $process.StandardOutput.ReadToEndAsync()
        $standardError = $process.StandardError.ReadToEndAsync()
        $process.WaitForExit()
        $lines = @(($standardOutput.GetAwaiter().GetResult() -split '\r?\n') +
            ($standardError.GetAwaiter().GetResult() -split '\r?\n') | Where-Object { $_.Length -gt 0 })
        $exitCode = $process.ExitCode
    }
    finally { $process.Dispose() }
    $summary = @{}
    foreach ($line in $lines) {
        if ($line -match '^\s*(Dirs|Files|Bytes)\s*:\s+(\S+)\s+(\S+)\s+(\S+)\s+(\S+)\s+(\S+)\s+(\S+)') {
            $summary[$matches[1]] = [pscustomobject]@{
                Total = ConvertFrom-CerebralRobocopyNumber $matches[2]
                Copied = ConvertFrom-CerebralRobocopyNumber $matches[3]
                Skipped = ConvertFrom-CerebralRobocopyNumber $matches[4]
                Mismatch = ConvertFrom-CerebralRobocopyNumber $matches[5]
                Failed = ConvertFrom-CerebralRobocopyNumber $matches[6]
                Extras = ConvertFrom-CerebralRobocopyNumber $matches[7]
            }
        }
    }

    $receipt = [pscustomobject]@{
        Label = $Label
        Mode = if ($Move) { 'Move' } else { 'Copy' }
        ExitCode = $exitCode
        Files = if ($summary.ContainsKey('Files')) { $summary['Files'].Copied } else { [long]0 }
        Bytes = if ($summary.ContainsKey('Bytes')) { $summary['Bytes'].Copied } else { [long]0 }
    }
    if ($exitCode -ge 8) {
        $tail = @($lines | Select-Object -Last 12) -join [Environment]::NewLine
        throw "Robocopy failed for '$Label' with exit code $exitCode.`n$tail"
    }
    return $receipt
}

function Copy-CerebralInstallationKitDirectory {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$Source,
        [Parameter(Mandatory)][string]$Destination,
        [Parameter(Mandatory)][string]$Label
    )

    return Invoke-CerebralKitRobocopy -Source $Source -Destination $Destination -Label $Label
}

function New-CerebralInstallationKitIniContent {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$ReleaseVersion,
        [Parameter(Mandatory)][string]$CreatedAt,
        [Parameter(Mandatory)][long]$PayloadBytes,
        [Parameter(Mandatory)][long]$InstallerBytes,
        [Parameter(Mandatory)][long]$WorkerInstallerBytes,
        [Parameter(Mandatory)][long]$CoreBytes,
        [Parameter(Mandatory)][string]$CortexReleaseVersion,
        [Parameter(Mandatory)][long]$CortexBytes,
        [Parameter(Mandatory)][AllowEmptyCollection()][hashtable[]]$Models,
        [Parameter(Mandatory)][AllowEmptyCollection()][hashtable[]]$BehaviorPacks,
        [Parameter(Mandatory)][AllowEmptyCollection()][hashtable[]]$Support,
        [Parameter(Mandatory)][AllowEmptyCollection()][hashtable[]]$Prerequisites,
        [switch]$RequiredOnly
    )

    # Pure schema-v2 formatter. Callers supply measured scalar metadata;
    # this function has no admission authority and never chooses kit inputs.
    function Assert-IniValue([string]$Value, [string]$Name) {
        if ($Value.Contains("`r") -or $Value.Contains("`n") -or $Value.Contains([char]0)) {
            throw "Installation-kit INI value must be single-line text: $Name"
        }
    }
    function Assert-Row([hashtable]$Row, [string[]]$Fields, [string]$Name) {
        if ($null -eq $Row -or $Row.Count -ne $Fields.Count) { throw "Installation-kit INI row has unexpected fields: $Name" }
        foreach ($field in $Fields) {
            if (-not $Row.ContainsKey($field)) { throw "Installation-kit INI row is missing $field`: $Name" }
        }
    }
    function Assert-Bytes([long]$Value, [string]$Name) {
        if ($Value -lt 0) { throw "Installation-kit INI byte count is negative: $Name" }
    }
    function Assert-RequiredIniValue([string]$Value, [string]$Name) {
        if ([string]::IsNullOrWhiteSpace($Value)) { throw "Installation-kit INI value is empty: $Name" }
        Assert-IniValue $Value $Name
    }
    function Add-ComponentMetadata([Collections.Generic.List[string]]$Lines, [string]$Id, [string]$Name,
        [string]$Version, [long]$Bytes, [string]$Description) {
        foreach ($entry in @($Id, $Name, $Version, $Description)) { Assert-IniValue $entry "component.$Id" }
        Assert-Bytes $Bytes "component.$Id"
        $Lines.Add('')
        $Lines.Add("[component.$Id]")
        $Lines.Add("name=$Name")
        $Lines.Add("version=$Version")
        $Lines.Add("bytes=$Bytes")
        $Lines.Add("sizeKib=$([Math]::Ceiling($Bytes / 1KB))")
        $Lines.Add("description=$Description")
    }

    Assert-RequiredIniValue $ReleaseVersion 'releaseVersion'
    Assert-RequiredIniValue $CreatedAt 'createdAt'
    Assert-RequiredIniValue $CortexReleaseVersion 'cortexReleaseVersion'
    Assert-Bytes $PayloadBytes 'payloadBytes'
    Assert-Bytes $InstallerBytes 'installerBytes'
    Assert-Bytes $WorkerInstallerBytes 'workerInstallerBytes'
    Assert-Bytes $CoreBytes 'coreBytes'
    Assert-Bytes $CortexBytes 'cortexBytes'
    $prerequisiteDescriptions = @{
        'dotnet-sdk'='Required shared .NET desktop runtime and SDK used to run Cerebral and build, test and package .NET projects and extensions without duplicating the framework under each application.'
        'powershell'='PowerShell 7 runtime for registered scripts and developer automation.'
        'git'='Source control, snapshots and project history.'
        'node'='Node.js long-term-support runtime and package tools.'
        'python'='Python runtime for local tools, model helpers and plugin development.'
        'sevenzip'='7-Zip archive inspection and extraction support.'
        'vc-redist'='Required Microsoft Visual C++ x64 runtime for local model inference.'
        'nsis'='NSIS compiler used to build Windows installers.'
        'vs-buildtools'='MSVC, MSBuild, CMake, Ninja, vcpkg and Windows SDK tools for native and desktop builds.'
        'wsl'='Windows Subsystem for Linux for workflows that require a Linux environment; a restart may be required.'
    }
    foreach ($row in $Models) {
        Assert-Row $row @('Name','Bytes') 'models'
        if ($row.Name -isnot [string] -or $row.Bytes -isnot [long]) { throw 'Invalid model INI metadata.' }
        Assert-IniValue $row.Name 'models.path'; Assert-Bytes $row.Bytes 'models.bytes'
    }
    foreach ($row in $BehaviorPacks) {
        Assert-Row $row @('PackId','PackRevision','Bytes','Directory','Records','Namespace','SelectedByDefault') 'behaviorPacks'
        if ($row.PackId -isnot [string] -or $row.PackRevision -isnot [string] -or $row.Bytes -isnot [long] -or
            $row.Directory -isnot [string] -or $row.Records -isnot [int] -and $row.Records -isnot [long] -or
            $row.Namespace -isnot [string] -or $row.SelectedByDefault -isnot [bool]) { throw 'Invalid behavior-pack INI metadata.' }
        foreach ($field in @('PackId','PackRevision','Directory','Namespace')) { Assert-IniValue $row[$field] "behaviorPacks.$field" }
        Assert-Bytes $row.Bytes 'behaviorPacks.bytes'
        if ($row.Records -lt 0) { throw 'Invalid behavior-pack record count.' }
    }
    foreach ($row in $Support) {
        Assert-Row $row @('Name','Bytes') 'support'
        if ($row.Name -isnot [string] -or $row.Bytes -isnot [long]) { throw 'Invalid support INI metadata.' }
        Assert-IniValue $row.Name 'support.path'; Assert-Bytes $row.Bytes 'support.bytes'
    }
    foreach ($row in $Prerequisites) {
        Assert-Row $row @('Id','Name','Version','Bytes','File','Required','Default') 'prerequisites'
        if ($row.Id -isnot [string] -or $row.Name -isnot [string] -or $row.Version -isnot [string] -or
            $row.Bytes -isnot [long] -or $row.File -isnot [string] -or $row.Required -isnot [bool] -or
            $row.Default -isnot [bool]) { throw 'Invalid prerequisite INI metadata.' }
        foreach ($field in @('Id','Name','Version','File')) { Assert-IniValue $row[$field] "prerequisites.$field" }
        Assert-Bytes $row.Bytes 'prerequisites.bytes'
        if (-not $prerequisiteDescriptions.ContainsKey($row.Id)) { throw "Unsupported prerequisite INI component: $($row.Id)" }
    }

    $ini = [Collections.Generic.List[string]]::new()
    $ini.Add('[kit]')
    $ini.Add('contract=pegasus.cerebral.installation-kit')
    $ini.Add('schemaVersion=2')
    $ini.Add("cerebralVersion=$ReleaseVersion")
    $ini.Add("createdAt=$CreatedAt")
    $ini.Add("payloadBytes=$PayloadBytes")
    $ini.Add('checksums=omitted-by-design')
    $ini.Add('')
    $ini.Add('[installer]')
    $ini.Add('path=Cerebral-Setup.exe')
    $ini.Add("bytes=$InstallerBytes")
    $ini.Add('')
    $ini.Add('[workerInstaller]')
    $ini.Add('path=Cerebral-Worker-Setup.exe')
    $ini.Add("bytes=$WorkerInstallerBytes")
    $ini.Add('desktopArchitecture=x64')
    $ini.Add('windowsRuntimes=win-x64,win-arm64')
    $ini.Add('optionalRuntimes=linux-arm64')
    $ini.Add('')
    $ini.Add('[core]')
    $ini.Add('path=Core/win-x64')
    $ini.Add("bytes=$CoreBytes")
    $ini.Add('compressed=false')
    $ini.Add('')
    $ini.Add('[cortex]')
    $ini.Add('path=Pegasus-Cortex-Setup/PegasusCortexInstaller.exe')
    $ini.Add('bundledCompanion=true')
    Add-ComponentMetadata $ini 'cerebral-core' 'Pegasus Cerebral application' $ReleaseVersion $CoreBytes 'Required Cerebral desktop, local worker, shared contracts and default configuration. Updates replace program files while preserving projects, models, conversations and settings.'
    Add-ComponentMetadata $ini 'cortex-core' 'Pegasus Cortex continuity service' $CortexReleaseVersion $CortexBytes 'Required local continuity and AgentOps service for retained project knowledge and bounded system operations.'
    Add-ComponentMetadata $ini 'cortex-trust' 'Windows trust certificate' $CortexReleaseVersion 0 'Recommended trust registration for Pegasus-signed binaries. The private Cerebral-to-Cortex pipe also authenticates the signed application identity.'
    foreach ($row in $BehaviorPacks) {
        $description = if ($row.PackId -eq 'pegasus-cerebral-guides-v1') { 'Current Cerebral contracts and operating guidance for bounded agent retrieval.' } else { 'Curated Windows operations knowledge for bounded agent retrieval.' }
        Add-ComponentMetadata $ini $row.PackId $row.PackId $row.PackRevision $row.Bytes $description
    }
    foreach ($row in $Prerequisites) {
        Add-ComponentMetadata $ini $row.Id $row.Name $row.Version $row.Bytes $prerequisiteDescriptions[$row.Id]
    }
    Add-ComponentMetadata $ini 'cortex-codex-registration' 'Register Cortex with Codex' $ReleaseVersion 0 'Registers the installed Cortex MCP and PAO tools with Codex on this computer.'
    Add-ComponentMetadata $ini 'cortex-codex-guidance' 'Add Cortex guidance to Codex' $ReleaseVersion 0 'Adds the managed Cortex guidance block to the user Codex AGENTS.md file.'
    Add-ComponentMetadata $ini 'installation-source-cache' 'Offline repair source' $ReleaseVersion $PayloadBytes 'Keeps a local copy of this installation source for repair or reinstall without the original USB drive or download.'
    $modelItems = [Collections.Generic.List[object]]::new()
    foreach ($row in $Models) { $modelItems.Add([pscustomobject]@{ Path='Models/' + $row.Name; Bytes=$row.Bytes; Extra=$null }) }
    $behaviorPackItems = [Collections.Generic.List[object]]::new()
    foreach ($row in $BehaviorPacks) {
        $behaviorPackItems.Add([pscustomobject]@{ Path='BehaviorPacks/' + $row.Directory; Bytes=$row.Bytes
            Extra="id=$($row.PackId)|revision=$($row.PackRevision)|records=$($row.Records)|namespace=$($row.Namespace)|selectedByDefault=$([bool]$row.SelectedByDefault)" })
    }
    $supportItems = [Collections.Generic.List[object]]::new()
    foreach ($row in $Support) { $supportItems.Add([pscustomobject]@{ Path='Support/' + $row.Name; Bytes=$row.Bytes; Extra=$null }) }
    $prerequisiteItems = [Collections.Generic.List[object]]::new()
    foreach ($row in $Prerequisites) {
        $prerequisiteItems.Add([pscustomobject]@{ Path='Prerequisites/' + $row.File.Replace('\','/'); Bytes=$row.Bytes
            Extra="id=$($row.Id)|version=$($row.Version)|required=$([bool]$row.Required)|selectedByDefault=$([bool]$row.Default)" })
    }
    foreach ($collection in @(
        [pscustomobject]@{ Section='models'; Items=$modelItems },
        [pscustomobject]@{ Section='behaviorPacks'; Items=$behaviorPackItems },
        [pscustomobject]@{ Section='support'; Items=$supportItems },
        [pscustomobject]@{ Section='prerequisites'; Items=$prerequisiteItems }
    )) {
        $ini.Add('')
        $ini.Add("[$($collection.Section)]")
        $ini.Add("count=$($collection.Items.Count)")
        for ($index = 0; $index -lt $collection.Items.Count; $index++) {
            $item = $collection.Items[$index]
            Assert-IniValue $item.Path "$($collection.Section)[$index].path"
            Assert-IniValue ([string]$item.Extra) "$($collection.Section)[$index].metadata"
            $ini.Add("item$index.path=$($item.Path)")
            $ini.Add("item$index.bytes=$($item.Bytes)")
            if (-not [string]::IsNullOrWhiteSpace($item.Extra)) { $ini.Add("item$index.metadata=$($item.Extra)") }
        }
    }
    $ini.Add('')
    if ($RequiredOnly) {
        if (($Prerequisites.Id -join ',') -cne 'dotnet-sdk,vc-redist' -or
            @($Prerequisites | Where-Object { !$_.Required -or !$_.Default }).Count) {
            throw 'Required-only kits must contain the selected SDK and VC runtime only.'
        }
        $ini.Add('[developerTools]')
        $ini.Add('source=links')
        $ini.Add('')
    }
    $ini.Add('[componentPackages]')
    $ini.Add('location=external-sibling')
    $ini.Add('relativePath=..\Plugins')
    $ini.Add('selection=review-required')
    return [string]::Join("`r`n", $ini.ToArray())
}

function Move-CerebralKitEntry {
    param(
        [Parameter(Mandatory)][string]$Source,
        [Parameter(Mandatory)][string]$Destination,
        [Parameter(Mandatory)][string]$Label,
        [Parameter(Mandatory)][AllowEmptyCollection()][Collections.Generic.List[object]]$Receipts
    )

    if (Test-Path -LiteralPath $Source -PathType Container) {
        $Receipts.Add((Invoke-CerebralKitRobocopy -Source $Source -Destination $Destination -Label $Label -Move))
        if (Test-Path -LiteralPath $Source) {
            $remaining = @(Get-ChildItem -LiteralPath $Source -Force -ErrorAction Stop)
            if ($remaining.Count -ne 0) {
                throw "Robocopy left entries in a moved installation-kit directory: $Source"
            }
            [IO.Directory]::Delete($Source)
        }
        return
    }
    if (-not (Test-Path -LiteralPath $Source -PathType Leaf)) {
        throw "Installation-kit entry is missing while moving '$Label': $Source"
    }
    if (Test-Path -LiteralPath $Destination) {
        throw "Installation-kit entry destination already exists while moving '$Label': $Destination"
    }
    [IO.File]::Move($Source, $Destination)
}

function Set-CerebralSwapJournal {
    param(
        [Parameter(Mandatory)][string]$Path,
        [Parameter(Mandatory)][string]$Phase,
        [string]$Detail = ''
    )

    foreach ($value in @($Phase, $Detail)) {
        if ($value.Contains("`r") -or $value.Contains("`n") -or $value.Contains([char]0)) {
            throw 'Swap journal values must be single-line text.'
        }
    }
    @(
        '[swap]'
        'schemaVersion=1'
        "phase=$Phase"
        "updatedAt=$([DateTimeOffset]::UtcNow.ToString('O'))"
        "detail=$Detail"
        "entries=$($script:KitEntries.Keys -join ',')"
    ) | Set-Content -LiteralPath $Path -Encoding utf8NoBOM
}

function Restore-CerebralContainedSwap {
    param(
        [Parameter(Mandatory)][string]$Staging,
        [Parameter(Mandatory)][string]$Destination,
        [Parameter(Mandatory)][string]$Rollback,
        [Parameter(Mandatory)][string]$Journal,
        [Parameter(Mandatory)][ValidateSet('Current','PreDetached','PreManifest','Legacy')][string]$OldLayout,
        [Parameter(Mandatory)][bool]$NewPublishStarted,
        [Parameter(Mandatory)][Collections.IDictionary]$OldEntries,
        [Parameter(Mandatory)][Collections.IDictionary]$NewEntries,
        [Parameter(Mandatory)][AllowEmptyCollection()][Collections.Generic.List[object]]$Receipts
    )

    Set-CerebralSwapJournal -Path $Journal -Phase 'rolling-back' -Detail 'Restoring the previous admitted generation.'
    if ($NewPublishStarted) {
        foreach ($name in @('kit.ini') + @($NewEntries.Keys | Where-Object { $_ -cne 'kit.ini' })) {
            $published = Join-Path $Destination $name
            if (Test-Path -LiteralPath $published) {
                Move-CerebralKitEntry -Source $published -Destination (Join-Path $Staging $name) -Label "rollback-new/$name" -Receipts $Receipts
            }
        }
    }

    $oldMarker = if ($OldLayout -ceq 'Legacy') { 'kit.json' } else { 'kit.ini' }
    foreach ($name in @($oldEntries.Keys | Where-Object { $_ -cne $oldMarker })) {
        $saved = Join-Path $Rollback $name
        if (Test-Path -LiteralPath $saved) {
            Move-CerebralKitEntry -Source $saved -Destination (Join-Path $Destination $name) -Label "restore-old/$name" -Receipts $Receipts
        }
    }
    $savedMarker = Join-Path $Rollback $oldMarker
    if (Test-Path -LiteralPath $savedMarker -PathType Leaf) {
        Move-CerebralKitEntry -Source $savedMarker -Destination (Join-Path $Destination $oldMarker) -Label "restore-old/$oldMarker" -Receipts $Receipts
    }
    Assert-CerebralInstallationKitRoot -Path $Destination -AllowLegacy
    Set-CerebralSwapJournal -Path $Journal -Phase 'rolled-back' -Detail 'The previous generation is restored; staged and journal data are retained for diagnosis.'
}

function Invoke-CerebralContainedSwap {
    param(
        [Parameter(Mandatory)][string]$Staging,
        [Parameter(Mandatory)][string]$Destination,
        [Parameter(Mandatory)][string]$Rollback,
        [Parameter(Mandatory)][AllowEmptyCollection()][Collections.Generic.List[object]]$Receipts,
        [ValidateSet('None','AfterOldMarker','AfterOldPayload','AfterNewPayload')][string]$FailAt = 'None'
    )

    $oldLayout = Assert-CerebralInstallationKitRoot -Path $Destination -AllowLegacy -PassThru
    $oldEntries = Get-CerebralAdmittedKitEntries -Path $Destination -Layout $oldLayout
    $newLayout = Assert-CerebralInstallationKitRoot -Path $Staging -PassThru
    $newEntries = Get-CerebralAdmittedKitEntries -Path $Staging -Layout $newLayout
    $oldMarker = if ($oldLayout -ceq 'Legacy') { 'kit.json' } else { 'kit.ini' }
    [IO.Directory]::CreateDirectory($Rollback) | Out-Null
    $journal = Join-Path $Rollback 'swap-journal.ini'
    $newPublishStarted = $false
    $committed = $false
    try {
        Set-CerebralSwapJournal -Path $journal -Phase 'prepared' -Detail 'The existing root rename was denied; beginning a contained swap.'

        Move-CerebralKitEntry -Source (Join-Path $Destination $oldMarker) -Destination (Join-Path $Rollback $oldMarker) -Label "save-old/$oldMarker" -Receipts $Receipts
        Set-CerebralSwapJournal -Path $journal -Phase 'old-marker-removed' -Detail 'The visible kit is non-admissible during replacement.'
        if ($FailAt -ceq 'AfterOldMarker') { throw 'Injected contained-swap failure after old marker removal.' }

        foreach ($name in @($oldEntries.Keys | Where-Object { $_ -cne $oldMarker })) {
            Move-CerebralKitEntry -Source (Join-Path $Destination $name) -Destination (Join-Path $Rollback $name) -Label "save-old/$name" -Receipts $Receipts
        }
        Set-CerebralSwapJournal -Path $journal -Phase 'old-payload-saved' -Detail 'The previous payload is contained in the rollback directory.'
        if ($FailAt -ceq 'AfterOldPayload') { throw 'Injected contained-swap failure after old payload preservation.' }

        $newPublishStarted = $true
        foreach ($name in @($newEntries.Keys | Where-Object { $_ -cne 'kit.ini' })) {
            Move-CerebralKitEntry -Source (Join-Path $Staging $name) -Destination (Join-Path $Destination $name) -Label "publish-new/$name" -Receipts $Receipts
        }
        Set-CerebralSwapJournal -Path $journal -Phase 'new-payload-published' -Detail 'The new payload is present but remains non-admissible until kit.ini is published.'
        if ($FailAt -ceq 'AfterNewPayload') { throw 'Injected contained-swap failure after new payload publication.' }

        Move-CerebralKitEntry -Source (Join-Path $Staging 'kit.ini') -Destination (Join-Path $Destination 'kit.ini') -Label 'publish-new/kit.ini' -Receipts $Receipts
        Assert-CerebralInstallationKitRoot -Path $Destination
        Set-CerebralSwapJournal -Path $journal -Phase 'committed' -Detail 'The new kit generation is admitted.'
        $committed = $true
    }
    catch {
        $failure = $_
        try {
            Restore-CerebralContainedSwap -Staging $Staging -Destination $Destination -Rollback $Rollback -Journal $journal -OldLayout $oldLayout -NewPublishStarted $newPublishStarted -OldEntries $oldEntries -NewEntries $newEntries -Receipts $Receipts
        }
        catch {
            throw "Contained installation-kit swap failed and rollback also failed. Original error: $($failure.Exception.Message) Rollback error: $($_.Exception.Message) Recovery data remains at '$Rollback' and '$Staging'."
        }
        throw "Contained installation-kit swap failed; the previous kit was restored. $($failure.Exception.Message) Recovery data remains at '$Rollback' and '$Staging'."
    }

    $cleanupPending = [Collections.Generic.List[string]]::new()
    if ($committed) {
        foreach ($path in @($Rollback, $Staging)) {
            if (Test-Path -LiteralPath $path) {
                try { Remove-Item -LiteralPath $path -Recurse -Force -ErrorAction Stop }
                catch { $cleanupPending.Add($path) }
            }
        }
    }
    return [pscustomobject]@{ Mode = 'Contained'; CleanupPending = @($cleanupPending) }
}

function Invoke-CerebralInstallationKitPublish {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$StagingRoot,
        [Parameter(Mandatory)][string]$DestinationRoot,
        [Parameter(DontShow)][ValidateSet('None','AccessDenied','Other')][string]$SimulatedRenameFailure = 'None',
        [Parameter(DontShow)][ValidateSet('None','AfterOldMarker','AfterOldPayload','AfterNewPayload')][string]$FailContainedSwapAt = 'None'
    )

    $staging = [IO.Path]::GetFullPath($StagingRoot)
    $destination = [IO.Path]::GetFullPath($DestinationRoot)
    $parent = [IO.Path]::GetDirectoryName($destination)
    if ([string]::IsNullOrWhiteSpace($parent) -or $destination -eq [IO.Path]::GetPathRoot($destination)) {
        throw 'DestinationRoot must be a named kit folder, not a drive root.'
    }
    if (-not (Test-CerebralDirectChild -Parent $parent -Child $staging)) {
        throw 'Installation-kit staging must be a direct sibling of the destination root.'
    }
    $newLayout = Assert-CerebralInstallationKitRoot -Path $staging -PassThru
    $newEntries = Get-CerebralAdmittedKitEntries -Path $staging -Layout $newLayout

    $oldEntries = $null
    if (Test-Path -LiteralPath $destination) {
        $oldLayout = Assert-CerebralInstallationKitRoot -Path $destination -AllowLegacy -PassThru
        $oldEntries = Get-CerebralAdmittedKitEntries -Path $destination -Layout $oldLayout
    }
    # These test-only injections preserve the existing contained-swap fixtures;
    # normal publication always takes the shared atomic rename boundary first.
    if ($null -ne $oldEntries -and $SimulatedRenameFailure -ceq 'Other') {
        throw [IO.IOException]::new('Injected non-access root rename failure.', 0x80131620)
    }
    $result = if ($null -ne $oldEntries -and $SimulatedRenameFailure -ceq 'AccessDenied') {
        $held = [Pegasus.SharedInstallerPublication.V1.DirectoryPublicationCustody]::Open($parent, $staging, $destination)
        try { $held.AssertOriginal($parent, $staging, $destination) }
        catch { $held.Dispose(); throw }
        [pscustomobject]@{ Mode = 'RootRenameDenied'; CleanupPending = @(); IdentityCustody=$held }
    } else {
        $parameters = @{ StagingRoot=$staging; DestinationRoot=$destination; ExpectedNewEntries=$newEntries }
        if ($null -ne $oldEntries) { $parameters.ExpectedPreviousEntries = $oldEntries }
        Invoke-PegasusStagedDirectoryPublish @parameters
    }
    if ($result.Mode -cne 'RootRenameDenied') {
        return [pscustomobject]@{ Mode=$result.Mode; Robocopy=@(); CleanupPending=@($result.CleanupPending) }
    }
    # Only Cerebral owns the legacy kit.ini/kit.json marker-order fallback.
    # Keep the native original-root leases through its entire contained swap.
    $held = $result.IdentityCustody
    try {
        $held.AssertOriginal($parent, $staging, $destination)
        Assert-CerebralInstallationKitRoot -Path $staging
        Assert-CerebralInstallationKitRoot -Path $destination -AllowLegacy
        $rollback = Join-Path $parent ('.' + [IO.Path]::GetFileName($destination) + '.previous-' + [Guid]::NewGuid().ToString('N'))
        if (-not (Test-CerebralDirectChild -Parent $parent -Child $rollback) -or (Test-Path -LiteralPath $rollback)) {
            throw 'Installation-kit rollback sibling is not available.'
        }
        $receipts = [Collections.Generic.List[object]]::new()
        $contained = Invoke-CerebralContainedSwap -Staging $staging -Destination $destination -Rollback $rollback -Receipts $receipts -FailAt $FailContainedSwapAt
        return [pscustomobject]@{ Mode=$contained.Mode; Robocopy=@($receipts); CleanupPending=@($contained.CleanupPending) }
    } finally { $held.Dispose() }
}

Export-ModuleMember -Function Copy-CerebralInstallationKitDirectory, Get-CerebralCortexCompanion, Invoke-CerebralInstallationKitPublish, New-CerebralInstallationKitIniContent
