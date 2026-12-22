[CmdletBinding(DefaultParameterSetName='Registration')]
param(
    [Parameter(Mandatory,ParameterSetName='Registration')][string]$WorkerPath,
    [Parameter(Mandatory,ParameterSetName='Registration')][string]$InstallDirectory,
    [string]$ExpectedOwnerSid,
    [Parameter(Mandatory)][string]$DataDirectory,
    [Parameter(Mandatory,ParameterSetName='Data')][switch]$PrepareDefaultData,
    [Parameter(ParameterSetName='Registration')][string]$ProjectsDirectory,
    [Parameter(Mandatory,ParameterSetName='Registration')][string]$UserDataRoot,
    [Parameter(Mandatory,ParameterSetName='Registration')][string]$ReceiptPath,
    [Parameter(ParameterSetName='Registration')][switch]$PreflightOnly,
    [Parameter(ParameterSetName='Registration')][switch]$VerifyOwnerOnly
)

$ErrorActionPreference = 'Stop'

function New-ResidentServiceController {
    # A -NoProfile Windows PowerShell 5.1 session may not have loaded this
    # framework assembly yet. Constructing the controller does not start it.
    Add-Type -AssemblyName System.ServiceProcess -ErrorAction Stop
    return [System.ServiceProcess.ServiceController]::new('PegasusCerebral')
}

function Assert-ServiceInactive([ServiceProcess.ServiceController]$Service) {
    # Windows PowerShell can turn a failed property read into null. Call
    # the getter explicitly so only SCM's service-not-found code is allowed.
    try { $status = $Service.get_Status() }
    catch {
        $cause = $_.Exception.GetBaseException()
        if ($cause -is [ComponentModel.Win32Exception] -and $cause.NativeErrorCode -eq 1060) { return }
        throw
    }
    if ($status -ne [ServiceProcess.ServiceControllerStatus]::Stopped) {
        throw 'The existing Cerebral service must already be stopped. Desktop Setup will not stop or reconfigure it.'
    }
}

function Write-Receipt([bool]$Ok, [string]$Message, [hashtable]$Details = @{}) {
    $receipt = [ordered]@{
        contract = 'pegasus.cerebral.resident-worker-install/1'
        at = [DateTimeOffset]::UtcNow.ToString('O')
        ok = $Ok
        message = $Message
    }
    foreach ($entry in $Details.GetEnumerator()) { $receipt[$entry.Key] = $entry.Value }
    if ($ReceiptPath) {
        $target = [IO.Path]::GetFullPath($ReceiptPath)
        [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target)) | Out-Null
        [IO.File]::WriteAllText($target, ($receipt | ConvertTo-Json -Depth 5), [Text.UTF8Encoding]::new($false))
    }
    $receipt | ConvertTo-Json -Compress -Depth 5
}

function Write-CreateOnlyMarker([string]$Path, [hashtable]$Value) {
    $json = $Value | ConvertTo-Json -Compress -Depth 6
    $bytes = [Text.UTF8Encoding]::new($false).GetBytes($json)
    if ($bytes.Length -le 0 -or $bytes.Length -gt 8192) { throw 'Owner-pipe marker exceeds its bound.' }
    $stream = [IO.FileStream]::new($Path, [IO.FileMode]::CreateNew,
        [IO.FileAccess]::Write, [IO.FileShare]::None)
    try { $stream.Write($bytes, 0, $bytes.Length); $stream.Flush($true) }
    finally { $stream.Dispose() }
}

function Get-ReturnIdentity {
    $case = [string]$env:PEGASUS_CEREBRAL_RETURN_CASE_ID
    $rid = [string]$env:PEGASUS_CEREBRAL_RETURN_SETUP_RID
    if (($case -eq '') -ne ($rid -eq '')) { throw 'Owner-pipe return identity is incomplete.' }
    if ($case -eq '') { $case = [Guid]::NewGuid().ToString('N'); $rid = [Guid]::NewGuid().ToString('N') }
    if ($case -cnotmatch '^[a-f0-9]{32}$' -or $rid -cnotmatch '^[a-f0-9]{32}$') {
        throw 'Owner-pipe return identity is invalid.'
    }
    return @{ caseId = $case; setupRid = $rid }
}

function Assert-PlainAncestors([string]$Path) {
    for ($cursor = [IO.Path]::GetFullPath($Path); $cursor; $cursor = [IO.Path]::GetDirectoryName($cursor)) {
        if ([IO.File]::Exists($cursor) -or [IO.Directory]::Exists($cursor)) {
            if (([IO.File]::GetAttributes($cursor) -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw 'Owner-pipe path contains a reparse point.'
            }
        }
    }
}

function Assert-ResidentAccess([string]$ProfileRoot) {
    $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    $directory = [IO.DirectoryInfo]::new($ProfileRoot)
    $acl = if ($directory.PSObject.Methods.Name -contains 'GetAccessControl') {
        $directory.GetAccessControl()
    } else { [IO.FileSystemAclExtensions]::GetAccessControl($directory) }
    $owner = $acl.GetOwner([Security.Principal.SecurityIdentifier]).Value
    if ($owner -notin @($sid,'S-1-5-18','S-1-5-32-544')) { throw 'The selected resident folder has a foreign owner.' }
    $writes = [Security.AccessControl.FileSystemRights]::Write -bor [Security.AccessControl.FileSystemRights]::Delete -bor
        [Security.AccessControl.FileSystemRights]::DeleteSubdirectoriesAndFiles -bor [Security.AccessControl.FileSystemRights]::ChangePermissions -bor
        [Security.AccessControl.FileSystemRights]::TakeOwnership
    $descriptor = [Security.AccessControl.RawSecurityDescriptor]::new($acl.GetSecurityDescriptorBinaryForm(),0)
    if ($null -eq $descriptor.DiscretionaryAcl) { throw 'The desktop profile has no access boundary.' }
    foreach ($rule in $acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier])) {
        if ($rule.AccessControlType -eq [Security.AccessControl.AccessControlType]::Allow -and ($rule.FileSystemRights -band $writes) -ne 0 -and
            $rule.IdentityReference.Value -notin @($sid,'S-1-5-18','S-1-5-32-544','S-1-5-19') -and
            -not ($rule.IdentityReference.Value -eq 'S-1-3-0' -and ($rule.PropagationFlags -band [Security.AccessControl.PropagationFlags]::InheritOnly) -ne 0)) {
            throw 'The resident folder permits foreign writes. Review its permissions; Setup will not replace them.'
        }
    }
}

function New-ResidentDataSecurity {
    $private = [Security.AccessControl.DirectorySecurity]::new()
    $private.SetAccessRuleProtection($true, $false)
    foreach ($id in 'S-1-5-18','S-1-5-32-544') {
        $private.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
            [Security.Principal.SecurityIdentifier]::new($id), 'FullControl',
            'ContainerInherit, ObjectInherit', 'None', 'Allow'))
    }
    return $private
}

function Initialize-ResidentDefault([string]$Selected) {
    $common = [Environment]::GetFolderPath([Environment+SpecialFolder]::CommonApplicationData)
    if (!$common) { throw 'Windows did not identify the machine data folder.' }
    $parent = Join-Path $common 'Pegasus'
    $target = Join-Path $parent 'Cerebral'
    # Custom locations retain the existing Worker admission rules.
    if ($Selected.TrimEnd('\') -ine $target) { return }
    Assert-PlainAncestors $target
    if (![IO.Directory]::Exists($target)) {
        # Keep the shared Pegasus folder on normal Windows inheritance. Supply
        # the protected descriptor at creation, before the first setup receipt.
        [void][IO.Directory]::CreateDirectory($parent)
        Assert-PlainAncestors $target
        $private = New-ResidentDataSecurity
        $directory = [IO.DirectoryInfo]::new($target)
        if ($PSVersionTable.PSEdition -eq 'Desktop') { $directory.Create($private) }
        else { [IO.FileSystemAclExtensions]::Create($directory, $private) }
    }
    # Never repair or take ownership of a pre-existing directory. Also verify
    # the result if another creator won the race. Worker enrollment adds the owner.
    Assert-PlainAncestors $target
    Assert-ResidentAccess $target
}

function Initialize-ResidentConnection([string]$ProfileRoot) {
    Assert-PlainAncestors $ProfileRoot
    [IO.Directory]::CreateDirectory($ProfileRoot) | Out-Null
    Assert-ResidentAccess $ProfileRoot
    $path = Join-Path $ProfileRoot 'connection.json'
    Assert-PlainAncestors $path
    if ([IO.Directory]::Exists($path)) { throw 'The selected connection path is a directory.' }
    if ([IO.File]::Exists($path)) { return @{ connectionPath=$path; connectionSeeded=$false } }
    $connection = [ordered]@{
        schemaVersion=1; transport='installed-user-pipe'; url=''; accessKey=''
        localEndpoint=$null; localDataDirectory=$null; autoStartLocalServices=$true
    }
    $temporary = $path + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
    try {
        [IO.File]::WriteAllText($temporary, ($connection | ConvertTo-Json -Depth 4), [Text.UTF8Encoding]::new($false))
        # No overwrite: a concurrent existing preference remains the owner's.
        [IO.File]::Move($temporary, $path)
    } finally { if ([IO.File]::Exists($temporary)) { Remove-Item -LiteralPath $temporary } }
    return @{ connectionPath=$path; connectionSeeded=$true }
}

try {
    # The installer deliberately uses inbox Windows PowerShell 5.1, where the
    # PowerShell 7 convenience variable `$IsWindows` does not exist.
    if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) {
        throw 'Installed owner-pipe setup requires Windows.'
    }
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    if (-not ([Security.Principal.WindowsPrincipal]::new($identity)).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Installed owner-pipe setup requires the elevated Cerebral installer.'
    }
    $ownerSid = $identity.User.Value
    if (-not [string]::IsNullOrEmpty($ExpectedOwnerSid) -and $ExpectedOwnerSid -cne $ownerSid) {
        throw 'The elevated account differs from the original signed-in owner. No resident setup was admitted.'
    }
    if ([Diagnostics.Process]::GetCurrentProcess().SessionId -le 0 -or $identity.IsSystem) {
        throw 'Desktop setup requires the elevated signed-in owner, not a service account.'
    }
    if ($VerifyOwnerOnly) {
        # Native first-run passes the original ordinary owner before UAC. This
        # early check precedes prerequisites and never creates a receipt/file.
        @{ ok=$true; ownerVerified=$true; changesMachine=$false } | ConvertTo-Json -Compress
        exit 0
    }
    if ($PSCmdlet.ParameterSetName -eq 'Data') {
        Initialize-ResidentDefault $DataDirectory
        exit 0
    }
    $WorkerPath = [IO.Path]::GetFullPath($WorkerPath)
    $InstallDirectory = [IO.Path]::GetFullPath($InstallDirectory).TrimEnd('\')
    $DataDirectory = [IO.Path]::GetFullPath($DataDirectory).TrimEnd('\')
    $UserDataRoot = [IO.Path]::GetFullPath($UserDataRoot).TrimEnd('\')
    foreach ($path in @($WorkerPath, $DataDirectory, $UserDataRoot, $ReceiptPath)) {
        Assert-PlainAncestors $path
    }
    if ((-not $PreflightOnly -and -not (Test-Path -LiteralPath $WorkerPath -PathType Leaf)) -or
        [IO.Path]::GetFileName($WorkerPath) -cne 'Cerebral.Worker.exe') {
        throw 'WorkerPath must identify the installed Cerebral.Worker.exe.'
    }
    foreach ($directory in @($DataDirectory, $UserDataRoot)) {
        if ($directory -eq [IO.Path]::GetPathRoot($directory)) { throw 'Cerebral data paths must be product-specific directories.' }
        if ([IO.File]::Exists($directory) -or (-not $PreflightOnly -and -not [IO.Directory]::Exists($directory))) { throw 'Prepare the registered Cerebral data roots before resident setup.' }
    }
    if (-not $WorkerPath.Equals((Join-Path $InstallDirectory 'Cerebral.Worker.exe'), [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Resident setup requires the exact grouped Worker beneath the selected installation.'
    }

    # Desktop installation never controls SCM. A prior headless/legacy service
    # must be deliberately stopped by its owner before this separate operation.
    $service = New-ResidentServiceController
    try { Assert-ServiceInactive $service } finally { $service.Dispose() }
    $programRoot = $InstallDirectory
    foreach ($name in @('Cerebral.Orchestrator','Cerebral.Integrator','Cerebral.Worker')) {
        foreach ($candidate in [Diagnostics.Process]::GetProcessesByName($name)) {
            try {
                if ($candidate.HasExited) { continue }
                $image = $candidate.MainModule.FileName
                if ([string]::IsNullOrWhiteSpace($image)) { throw 'An existing Cerebral process identity could not be read.' }
                if ($image.StartsWith($programRoot.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
                    throw 'Close this installation of Cerebral and Configuration normally before desktop Setup. No process was stopped.'
                }
            } finally { $candidate.Dispose() }
        }
    }
    $leases = [Collections.Generic.List[IDisposable]]::new()
    try {
        foreach ($name in @('local-pipe-control.lock','service.lock')) {
            if (-not [IO.Directory]::Exists($DataDirectory)) { break }
            $path = Join-Path $DataDirectory $name
            Assert-PlainAncestors $path
            $leases.Add([IO.File]::Open($path, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None))
        }
    } finally { foreach ($lease in $leases) { $lease.Dispose() } }
    if ($PreflightOnly) {
        # The Worker creates the workspace only after checking it against all
        # private roots. Project files have a separate sharing policy.
        if ($ProjectsDirectory) { Assert-PlainAncestors $ProjectsDirectory }
        Write-Receipt $true 'Desktop replacement preflight observed no active installed Cerebral process or root owner; no SCM change.' @{ preflightOnly=$true; serviceChanged=$false; started=$false }
        exit 0
    }
    $machine = [Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::LocalMachine, [Microsoft.Win32.RegistryView]::Registry64)
    try {
        $registered = $machine.OpenSubKey('Software\Pegasus\Cerebral', $false)
        if ($null -eq $registered) { throw 'Cerebral product paths must be registered before resident enrollment.' }
        try {
            foreach ($entry in @(@('InstallDir',$programRoot), @('DataDir',$DataDirectory), @('UserDataDir',$UserDataRoot))) {
                if ($registered.GetValueKind($entry[0]) -ne [Microsoft.Win32.RegistryValueKind]::String -or
                    -not ([string]$registered.GetValue($entry[0], $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)).TrimEnd('\').Equals($entry[1].TrimEnd('\'), [StringComparison]::OrdinalIgnoreCase)) {
                    throw 'The resident helper paths differ from registered product paths.'
                }
            }
        } finally { $registered.Dispose() }
    } finally { $machine.Dispose() }

    $returnIdentity = Get-ReturnIdentity
    $receiptDirectory = [IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($ReceiptPath))
    if (-not $receiptDirectory.Equals($DataDirectory, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Owner-pipe receipt must stay in the registered Cerebral data root.'
    }
    $markerPrefix = Join-Path $receiptDirectory ('installation-owner-pipe.' +
        $returnIdentity.caseId + '.' + $returnIdentity.setupRid)
    $intentPath = $markerPrefix + '.intent.json'
    $startedPath = $markerPrefix + '.started.json'
    $latePath = $markerPrefix + '.late.json'
    $terminalPath = $markerPrefix + '.terminal.json'
    $self = [Diagnostics.Process]::GetCurrentProcess()
    try {
        $helperPid = [int]$self.Id
        $helperStartTicks = [string]$self.StartTime.ToUniversalTime().Ticks
    } finally { $self.Dispose() }
    Write-CreateOnlyMarker $intentPath @{
        schema = 'pegasus.cerebral.owner-pipe-child-intent/2'
        caseId = $returnIdentity.caseId; setupRid = $returnIdentity.setupRid
        helperPid = $helperPid; helperStartUtcTicks = $helperStartTicks
        state = 'CHILD_START_IMMINENT'; createdUtc = [DateTimeOffset]::UtcNow.ToString('O')
    }

    $start = [Diagnostics.ProcessStartInfo]::new($WorkerPath)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    # ProcessStartInfo.ArgumentList is a modern .NET API and is null under the
    # .NET Framework used by inbox Windows PowerShell 5.1. These admitted values
    # contain no quotes and the normalized data path has no trailing separator,
    # so an explicitly quoted argument string is unambiguous and shell-free.
    $processArguments = @('manage','register-user-worker','--owner-sid',$ownerSid,'--confirmed-owner-sid',$ownerSid,'--data',$DataDirectory)
    foreach ($argument in $processArguments) {
        if ([string]::IsNullOrEmpty([string]$argument) -or ([string]$argument).Contains('"')) {
            throw 'Owner-pipe registration received an invalid process argument.'
        }
    }
    $start.Arguments = ($processArguments | ForEach-Object { '"' + [string]$_ + '"' }) -join ' '
    $process = [Diagnostics.Process]::Start($start)
    if ($null -eq $process) { throw 'Installed owner-pipe registration child did not start.' }
    # Every post-Start exception retains the original child handle until exit.
    # An unrecorded start remains an intent-only case for external recovery.
    try {
    # Start both redirected-pipe drains before any PID/start-time capture. If
    # identity capture fails, waiting on the original handle cannot deadlock
    # behind a full stdout or stderr pipe.
    $stdout = $process.StandardOutput.ReadToEndAsync()
    $stderr = $process.StandardError.ReadToEndAsync()
    try { $childPid = [int]$process.Id }
    catch {
        # Retain the child handle even if immediate identity capture fails.
        while ($true) {
            $exited = try { $process.WaitForExit(2000) } catch { Start-Sleep -Seconds 2; $false }
            if ($exited) { break }
        }
        throw
    }
    $childStartTicks = try { [string]$process.StartTime.ToUniversalTime().Ticks } catch { $null }
    $markerFailureType = if ($null -eq $childStartTicks) { 'CHILD_START_TICKS_UNAVAILABLE' } else { $null }
    try {
        Write-CreateOnlyMarker $startedPath @{
            schema = 'pegasus.cerebral.owner-pipe-child-started/2'
            caseId = $returnIdentity.caseId; setupRid = $returnIdentity.setupRid
            processId = $childPid; startUtcTicks = $childStartTicks
            state = 'CHILD_STARTED'; createdUtc = [DateTimeOffset]::UtcNow.ToString('O')
        }
    } catch { $markerFailureType = $_.Exception.GetType().FullName }
    $childTerminalRecorded = $false
    try {
        $clock = [Diagnostics.Stopwatch]::StartNew()
        $late = $false
        # The parent keeps the original child handle and does not release the
        # installer while registration may still be applying ACL, SCM or binding writes.
        while ($true) {
            $exited = try { $process.WaitForExit(2000) } catch { Start-Sleep -Seconds 2; $false }
            if ($exited) { break }
            if (-not $late -and $clock.ElapsedMilliseconds -ge 120000) {
                $late = $true
                try {
                    Write-CreateOnlyMarker $latePath @{
                        schema = 'pegasus.cerebral.owner-pipe-child-late/2'
                        caseId = $returnIdentity.caseId; setupRid = $returnIdentity.setupRid
                        processId = $childPid; startUtcTicks = $childStartTicks
                        state = 'CHILD_STILL_OBSERVED'; recordedUtc = [DateTimeOffset]::UtcNow.ToString('O')
                    }
                } catch { if ($null -eq $markerFailureType) { $markerFailureType = $_.Exception.GetType().FullName } }
            }
        }
        $clock.Stop()
        $childExit = [int]$process.ExitCode
        try {
            Write-CreateOnlyMarker $terminalPath @{
                schema = 'pegasus.cerebral.owner-pipe-child-terminal/2'
                caseId = $returnIdentity.caseId; setupRid = $returnIdentity.setupRid
                processId = $childPid; startUtcTicks = $childStartTicks
                exitCode = $childExit; late = $late; markerFailureType = $markerFailureType
                state = 'CHILD_TERMINAL'; recordedUtc = [DateTimeOffset]::UtcNow.ToString('O')
            }
            $childTerminalRecorded = $true
        } catch { if ($null -eq $markerFailureType) { $markerFailureType = $_.Exception.GetType().FullName } }
        if ($null -ne $markerFailureType) {
            throw 'Owner-pipe child finished, but a durable marker could not be recorded.'
        }
        if ($childExit -ne 0) {
            throw ('Installed owner-pipe registration failed: ' + $stderr.GetAwaiter().GetResult().Trim())
        }
        # Only the fixed resident command is admitted; it never configures SCM.
        # Treat only the final JSON object as the typed registration result.
        $stdoutText = $stdout.GetAwaiter().GetResult()
        if ([Text.Encoding]::UTF8.GetByteCount($stdoutText) -gt 16384) { throw 'Resident registration response exceeded its bound.' }
        $jsonStart = $stdoutText.LastIndexOf("`n{", [StringComparison]::Ordinal)
        $registrationJson = if ($jsonStart -ge 0) {
            $stdoutText.Substring($jsonStart + 1)
        }
        elseif ($stdoutText.TrimStart().StartsWith('{', [StringComparison]::Ordinal)) {
            $stdoutText.TrimStart()
        }
        else { $null }
        if ([string]::IsNullOrWhiteSpace($registrationJson)) {
            throw 'Installed owner-pipe registration did not return a structured result.'
        }
        $registration = $registrationJson | ConvertFrom-Json
        if (-not $registration.registered -or $registration.ownerSid -cne $ownerSid -or $registration.started -or
            $registration.serviceChanged -ne $false -or $registration.transport -cne 'installed-user-pipe' -or
            -not ([string]$registration.worker).Equals($WorkerPath, [StringComparison]::OrdinalIgnoreCase) -or
            -not ([string]$registration.data).Equals($DataDirectory, [StringComparison]::OrdinalIgnoreCase) -or
            ([string]$registration.bindingId) -cnotmatch '^[a-f0-9]{32}$') {
            throw 'Installed owner-pipe registration returned an unexpected result.'
        }
    }
    finally {
        if (-not $childTerminalRecorded) {
            # Even a stdout, JSON or marker exception cannot release the original
            # child handle while the business operation may still be applying changes.
            while ($true) {
                $exited = try { $process.WaitForExit(2000) } catch { Start-Sleep -Seconds 2; $false }
                if ($exited) { break }
            }
            if ($null -eq $childStartTicks) {
                $childStartTicks = try { [string]$process.StartTime.ToUniversalTime().Ticks } catch { $null }
            }
            try {
                Write-CreateOnlyMarker $terminalPath @{
                    schema = 'pegasus.cerebral.owner-pipe-child-terminal/2'
                    caseId = $returnIdentity.caseId; setupRid = $returnIdentity.setupRid
                    processId = $childPid; startUtcTicks = $childStartTicks
                    exitCode = [int]$process.ExitCode; late = $late
                    markerFailureType = $markerFailureType
                    state = 'CHILD_TERMINAL_AFTER_CAPTURE_FAILURE'
                    recordedUtc = [DateTimeOffset]::UtcNow.ToString('O')
                }
            } catch { }
        }
    }
    }
    finally {
        if ($null -ne $process) {
            while ($true) {
                $exited = try { $process.WaitForExit(2000) } catch { Start-Sleep -Seconds 2; $false }
                if ($exited) { break }
            }
            $process.Dispose()
            $process=$null
        }
    }

    $rawFolder = [Environment]::UserDomainName + '.' + [Environment]::UserName
    $invalid = [IO.Path]::GetInvalidFileNameChars()
    $safeFolder = -join $rawFolder.ToCharArray().ForEach({ if ($invalid -contains $_ -or [char]::IsControl($_)) { '_' } else { $_ } })
    $safeFolder = $safeFolder.Trim()
    if ([string]::IsNullOrWhiteSpace($safeFolder)) { $safeFolder = 'current-user' }
    $profileRoot = Join-Path $UserDataRoot $safeFolder
    $connection = Initialize-ResidentConnection $profileRoot
    Write-Receipt $true 'The protected resident enrollment is registered; an existing connection is retained, or an absent connection was seeded.' @{
        ownerSid = $ownerSid
        bindingId = $registration.bindingId
        transport = 'installed-user-pipe'
        serviceChanged = $false
        started = $false
        connectionPath = $connection.connectionPath
        connectionSeeded = $connection.connectionSeeded
        returnCaseId = $returnIdentity.caseId
        returnSetupRid = $returnIdentity.setupRid
        childPid = $childPid
        childStartUtcTicks = $childStartTicks
        childTerminalPath = $terminalPath
        childLate = $late
    }
}
catch {
    if ($VerifyOwnerOnly) {
        @{ ok=$false; ownerVerified=$false; changesMachine=$false; errorType=$_.Exception.GetType().FullName } | ConvertTo-Json -Compress
        exit 1
    }
    if ($PSCmdlet.ParameterSetName -eq 'Data') {
        [Console]::Error.WriteLine('Check access to the default Cerebral data directory. No existing permissions were changed.')
        exit 1
    }
    Write-Receipt $false $_.Exception.Message @{
        errorType = $_.Exception.GetType().FullName
        line = $_.InvocationInfo.ScriptLineNumber
        diagnostic = $_.ScriptStackTrace
    }
    exit 1
}
