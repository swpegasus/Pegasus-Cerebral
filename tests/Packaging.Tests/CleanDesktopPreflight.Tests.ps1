$ErrorActionPreference = 'Stop'
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$scratch = Join-Path ([IO.Path]::GetTempPath()) ('cerebral-preflight-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $scratch | Out-Null
$extensions = $env:PATHEXT
$programPath = $env:ProgramFiles
$manifest = Join-Path $scratch 'manifest.json'
$probe = Join-Path $scratch 'fixture.txt'
$receipt = Join-Path $scratch 'receipt.json'
try {
    $env:PATHEXT = $null
    $env:ProgramFiles = $null
    $choices = Join-Path $scratch 'choices.ini'
    $states = Join-Path $scratch 'states.ini'
    @('[prerequisites]', 'count=4',
        'item0.metadata=id=git|version=2|required=False|selectedByDefault=False',
        'item1.metadata=id=python|version=3|required=False|selectedByDefault=True',
        'item2.metadata=id=dotnet-sdk|version=10|required=True|selectedByDefault=False',
        'item3.metadata=id=cortex-trust|version=1|required=False|selectedByDefault=False',
        '[component.dotnet-sdk]', 'version=10.0.100') |
        Set-Content -LiteralPath $choices -Encoding Ascii
    & (Join-Path $projectRoot 'setup\Get-CerebralInstallerState.ps1') -KitPath $choices -InstallDirectory $scratch -OutputPath $states
    $defaults = @(Get-Content -LiteralPath $states | Where-Object { $_ -match 'selectedByDefault' })
    if ($defaults.Count -ne 1 -or $defaults[0] -cne 'git.selectedByDefault=0') {
        throw 'The installer must respect only explicit opt-outs for optional developer tools.'
    }
    $setup = Get-Content -LiteralPath (Join-Path $projectRoot 'setup\Cerebral.nsi') -Raw
    if (-not $setup.Contains('StrCpy $PreflightWorkerPath "$KitSourceRoot\Workers\win-x64\Cerebral.Worker.exe"') -or
        -not $setup.Contains('"$PreflightWorkerPath" manage cortex-prerequisite') -or
        -not $setup.Contains('"$PreflightWorkerPath" manage project-path') -or
        $setup -match '"\$CoreWorkerPath" manage (cortex-prerequisite|project-path)' -or
        -not $setup.Contains('-WorkerPath "$INSTDIR\Cerebral.Worker.exe"')) {
        throw 'Clean setup requires the self-contained checks and the installed desktop enrollment target.'
    }
    # Link-only media must clear old optional choices and skip them on silent installs.
    $links = $setup.IndexOf('ReadINIStr $DeveloperToolsSource "$KitSourceRoot\kit.ini" "developerTools" "source"')
    $optional = $setup.IndexOf('${If} $DeveloperToolsSource == "links"', $links)
    $fallback = $setup.IndexOf('${Else}', $optional)
    $queue = [regex]::Match($setup, '(?ms)^Function InstallOfflinePrerequisites.*?^FunctionEnd').Value
    $save = [regex]::Match($setup, '(?ms)^Function SavePrerequisiteSelections.*?^FunctionEnd').Value
    $guard = '${If} $DeveloperToolsSource != "links"'
    if ($links -lt 0 -or $optional -le $links -or $fallback -le $optional -or
        $setup.IndexOf('SetPrerequisiteInitial ${SecPrereqWsl}') -ge $links -or
        !$queue.Contains($guard) -or !$save.Contains($guard)) { throw 'Missing links-only media guards.' }
    $hidden = $setup.Substring($optional, $fallback - $optional)
    foreach ($name in 'PowerShell','Git','Node','Python','SevenZip','Nsis','VsBuildTools','Wsl') {
        $section = '${SecPrereq' + $name + '}'
        if (!$hidden.Contains("SetDownloadOnly $section")) { throw "Optional control still active on links-only media. $name" }
        foreach ($fn in $queue,$save) {
            $guardPosition = $fn.IndexOf($guard)
            $position = $fn.IndexOf($section)
            if ($position -le $guardPosition -or $position -gt $fn.IndexOf('${EndIf}', $guardPosition)) {
                throw "Missing optional package guard for $name"
            }
        }
    }
    $configure = $setup.IndexOf('manage set-project-path --resident-owner confirmed')
    $register = $setup.IndexOf('WriteRegStr HKLM "Software\Pegasus\Cerebral" "ProjectsDir" "$ProjectsDir"')
    $readback = $setup.IndexOf('Call ResolveProjectPath', $configure)
    if (-not $setup.Contains('StrCpy $ProjectsDir "$APPDATA\Pegasus\CerebralProjects"') -or
        $configure -lt 0 -or $register -lt $configure -or $readback -lt $register) {
        throw 'The confirmed project selection must be registered before Setup asks Windows to read it back.'
    }
    # Exercise the real SDK probe on a .NET 10 build machine. A failed
    # detection can only try to execute an inert text file.
    if (-not (Select-String -LiteralPath $states -Pattern '^dotnet-sdk.installedVersion=10\.' -Quiet)) {
        throw 'Expected a machine-wide .NET 10 SDK on the packaging host.'
    }
    'fixture' | Set-Content -LiteralPath $probe -Encoding Ascii
    '{"contract":"pegasus.cerebral.prerequisites","schemaVersion":1,"architecture":"win-x64","components":[{"id":"dotnet-sdk","file":"fixture.txt","version":"10.0.100"}]}' |
        Set-Content -LiteralPath $manifest -Encoding Ascii
    $result = & (Join-Path $projectRoot 'setup\Install-CerebralPrerequisites.ps1') -PackageRoot $scratch -Components dotnet-sdk -ReceiptPath $receipt | ConvertFrom-Json
    if (-not $result.ok -or $result.components[0].alreadyPresent -ne $true -or $result.components[0].ready -ne $true) {
        throw 'SDK detection failed under the protected installer environment.'
    }
    # The GUI and silent setup must agree. A saved choice from an older
    # self-contained kit cannot skip the machine runtime on the next install.
    if ($setup -notmatch 'SecPrereqDotnet\s+SectionIn RO' -or
        $setup.Contains('SetPrerequisiteInitial ${SecPrereqDotnet}') -or
        $setup.IndexOf('Call InstallOfflinePrerequisites') -lt 0 -or
        $setup.IndexOf('Call InstallOfflinePrerequisites') -ge $setup.IndexOf('Call InstallCortexPrerequisite')) {
        throw 'The machine runtime must be required before Cortex startup.'
    }
    & {
        . (Join-Path $projectRoot 'setup\Cerebral.PrerequisiteDiscovery.ps1')
        $registered = Get-CerebralMachineValue 'SOFTWARE\dotnet\Setup\InstalledVersions\x64' 'InstallLocation' 'Registry32'
        if (-not $registered) { $registered = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'dotnet' }
        $system = [Environment]::SystemDirectory
        $customRoot = $scratch
        function Get-CerebralMachineValue([string]$Subkey,[string]$Name,[string]$View) {
            if ($Name -eq 'Path') {
                return 'relative;.;\\invalid\share;C:\..\invalid;%USERPROFILE%;%SystemRoot%\System32;"' + $scratch + '"'
            }
            if ($Subkey -ceq 'SOFTWARE\dotnet\Setup\InstalledVersions\x64' -and $Name -eq 'InstallLocation' -and $View -eq 'Registry32') {
                return $customRoot
            }
        }
        $dirs = @(Get-CerebralMachineSearchDirectories)
        if ($dirs.Count -ne 2 -or $dirs[0] -ine $system -or $dirs[1] -ine $scratch) {
            throw 'The system search path accepted a relative, remote or personal entry, or skipped a valid local path.'
        }
        if ((Get-CerebralPrerequisite 'dotnet-sdk').Present) {
            throw 'An incomplete registered .NET root was masked by another SDK.'
        }
        $customRoot = $registered
        if ((Get-CerebralPrerequisite 'dotnet-sdk').Version -notmatch '^10\.') {
            throw 'The x64 machine registration was not used.'
        }
    }
    # Exercise the same read-only SCM check without running enrollment.
    $tokens = $null
    $errors = $null
    $prepare = $setup.IndexOf('-PrepareDefaultData -ExpectedOwnerSid "$SetupOwnerSid" -DataDirectory "$StateDir"')
    $firstReceipt = $setup.IndexOf('WriteINIStr "$StateDir\installation-stage.ini" "Setup" "Stage" "starting"')
    $projects = $setup.IndexOf('-PreflightOnly -ProjectsDirectory "$ProjectsDir"')
    if ($prepare -lt 0 -or $firstReceipt -le $prepare -or $projects -le $firstReceipt) {
        throw 'Resident data protection must precede the first receipt and include the resolved project location.'
    }
    $helper = Join-Path $projectRoot 'setup\Register-CerebralUserWorker.ps1'
    $ast = [Management.Automation.Language.Parser]::ParseFile($helper, [ref]$tokens, [ref]$errors)
    $check = @($ast.EndBlock.Statements | Where-Object {
        $_ -is [Management.Automation.Language.FunctionDefinitionAst] -and $_.Name -eq 'Assert-ServiceInactive'
    })
    if ($errors -or $check.Count -ne 1) { throw 'Missing service preflight.' }
    . ([scriptblock]::Create($check[0].Extent.Text))
    $absent = [ServiceProcess.ServiceController]::new('CerebralTest-' + [guid]::NewGuid().ToString('N'))
    try { Assert-ServiceInactive $absent } finally { $absent.Dispose() }
    $active = [ServiceProcess.ServiceController]::new('EventLog')
    try {
        $refused = $false
        try { Assert-ServiceInactive $active }
        catch { if ($_.Exception.Message -notlike 'The existing Cerebral service*') { throw }; $refused = $true }
        if (-not $refused) { throw 'A running service passed desktop preflight.' }
    } finally { $active.Dispose() }
    Write-Output 'CleanDesktopPreflight.Tests PASS'
} finally {
    $env:ProgramFiles = $programPath
    $env:PATHEXT = $extensions
    foreach ($file in @($choices,$states,$receipt,$probe,$manifest)) {
        if ([IO.File]::Exists($file)) { [IO.File]::Delete($file) }
    }
    [IO.Directory]::Delete($scratch)
}
