Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$script:Contract = 'pegasus.cerebral.maintenance-queue/1'

function Get-QueuePath([string]$Path) {
    if (-not [IO.Path]::IsPathFullyQualified($Path) -or $Path.StartsWith('\\')) { throw 'Local absolute path required.' }
    $full = [IO.Path]::GetFullPath($Path)
    if ($full -ne [IO.Path]::GetPathRoot($full)) { $full = $full.TrimEnd('\') }
    if ($full.Substring(2).Contains(':')) { throw 'Alternate data streams are not admitted.' }
    $cursor = $full
    while ($cursor) {
        if ([IO.File]::Exists($cursor) -or [IO.Directory]::Exists($cursor)) {
            if (([IO.File]::GetAttributes($cursor) -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'Reparse path refused.' }
        }
        $parent = [IO.Path]::GetDirectoryName($cursor)
        if ($parent -eq $cursor) { break }
        $cursor = $parent
    }
    $full
}

function Write-QueueJson([string]$Path, $Value) {
    $path = Get-QueuePath $Path
    $temporary = "$path.$([guid]::NewGuid().ToString('N')).tmp"
    try {
        [IO.File]::WriteAllText($temporary, ($Value | ConvertTo-Json -Depth 12), [Text.UTF8Encoding]::new($false))
        [IO.File]::Move($temporary, $path, $true)
    } finally { if ([IO.File]::Exists($temporary)) { [IO.File]::Delete($temporary) } }
}

function Read-QueueJson([string]$Path) {
    $path = Get-QueuePath $Path
    $stream = [IO.File]::Open($path,'Open','Read','Read')
    try {
        if ($stream.Length -gt 65536) { throw 'JSON exceeds 64 KiB.' }
        $reader = [IO.StreamReader]::new($stream,[Text.UTF8Encoding]::new($false,$true),$true,4096,$true)
        try { $text=$reader.ReadToEnd() } finally { $reader.Dispose() }
        $text | ConvertFrom-Json -AsHashtable
    } finally { $stream.Dispose() }
}

function Get-QueueSha([string]$Path) { (Get-FileHash -LiteralPath (Get-QueuePath $Path) -Algorithm SHA256).Hash.ToLowerInvariant() }

function Test-QueueId([string]$Id) { $Id -cmatch '^[a-f0-9]{32}$' }

function Set-QueueAcl([string]$Path, [string]$UserSid, [switch]$Writable) {
    $path = Get-QueuePath $Path
    $acl = [Security.AccessControl.DirectorySecurity]::new()
    $acl.SetAccessRuleProtection($true, $false)
    $administrators = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
    $acl.SetOwner($administrators)
    $inherit = [Security.AccessControl.InheritanceFlags]'ContainerInherit,ObjectInherit'
    foreach ($sid in @($administrators, [Security.Principal.SecurityIdentifier]::new('S-1-5-18'))) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid, 'FullControl', $inherit, 'None', 'Allow'))
    }
    $rights = if ($Writable) { 'Modify' } else { 'ReadAndExecute' }
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new([Security.Principal.SecurityIdentifier]::new($UserSid), $rights, $inherit, 'None', 'Allow'))
    Set-Acl -LiteralPath $path -AclObject $acl
}

function Initialize-Queue([string]$Root, [string]$UserSid, [string]$PowerShell, [string]$Source, [switch]$Secure) {
    $root = Get-QueuePath $Root
    if ($Secure -and $root -ine 'C:\CodexProjects\Pegasus Cerebral\MaintenanceQueue') { throw 'Protected queue is confined to the approved project MaintenanceQueue directory.' }
    if (-not $UserSid.StartsWith('S-1-5-21-')) { throw 'An explicit signed-in user SID is required.' }
    if ($Secure -and [IO.Directory]::Exists($root)) {
        $owner = (Get-Acl -LiteralPath $root).GetOwner([Security.Principal.SecurityIdentifier]).Value
        if ($owner -notin @('S-1-5-32-544','S-1-5-18')) { throw 'Existing queue root is not administrator-owned; preserve it and choose a new empty queue root.' }
    }
    [void][IO.Directory]::CreateDirectory($root)
    $lock = [IO.File]::Open((Join-Path $root 'monitor.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
    try {
        if ($Secure) { Set-QueueAcl $root $UserSid }
        foreach ($name in @('incoming','outgoing','running','archive','host')) {
            $directory = Get-QueuePath (Join-Path $root $name)
            [void][IO.Directory]::CreateDirectory($directory)
            if ($Secure) { Set-QueueAcl $directory $UserSid -Writable:($name -eq 'incoming') }
        }
        # Never-accepted submissions survive host downtime. Only accepted IDs are
        # replay fenced; incomplete uploads and old results are archived.
        $session = [guid]::NewGuid().ToString('N')
        $archive = Join-Path $root "archive\$session"
        foreach ($name in @('incoming','outgoing')) {
            foreach ($item in @(Get-ChildItem -LiteralPath (Join-Path $root $name) -Force)) {
                if ($name -eq 'incoming' -and $item.PSIsContainer -and $item.Name -cmatch '^[a-f0-9]{32}\.ready$') { continue }
                [void](Get-QueuePath $item.FullName)
                $destination = Join-Path $archive $name
                [void][IO.Directory]::CreateDirectory($destination)
                if ($item.PSIsContainer) { [IO.Directory]::Move($item.FullName, (Join-Path $destination $item.Name)) }
                else { [IO.File]::Move($item.FullName, (Join-Path $destination $item.Name)) }
            }
        }
        $hostDirectory = Join-Path $root "host\$session"
        [void][IO.Directory]::CreateDirectory($hostDirectory)
        foreach ($name in @('Queue.psm1','Invoke-Job.ps1')) {
            $sourcePath = Get-QueuePath (Join-Path $Source $name)
            [IO.File]::Copy($sourcePath, (Join-Path $hostDirectory $name), $false)
        }
        $record = [ordered]@{ contract=$script:Contract; session=$session; userSid=$UserSid; hostPid=$PID
            hostStartUtc=[Diagnostics.Process]::GetCurrentProcess().StartTime.ToUniversalTime().ToString('O')
            startedUtc=[DateTime]::UtcNow.ToString('O'); state='accepting'; root=$root; powershell=(Get-QueuePath $PowerShell) }
        Write-QueueJson (Join-Path $root 'session.json') $record
        @{ Root=$root; Session=$session; Lock=$lock; PowerShell=$record.powershell; HostDirectory=$hostDirectory; UserSid=$UserSid
            InputSettleMilliseconds=750; InputRetries=@{}; InputNotices=[Collections.Generic.List[object]]::new() }
    } catch { $lock.Dispose(); throw }
}

function Submit-QueueJob([string]$Root, [string]$Script, [string[]]$Arguments=@(), [string]$WorkingDirectory, [string[]]$Resources=@(), [string]$Id=([guid]::NewGuid().ToString('N'))) {
    $root = Get-QueuePath $Root
    if (-not [IO.Directory]::Exists((Join-Path $root 'incoming'))) { throw 'Launch the administrator monitor once to initialize this queue; later submissions can wait while it is closed.' }
    if (-not (Test-QueueId $Id)) { throw 'Job ID must be lowercase GUID N format.' }
    $sourcePath = Get-QueuePath $Script
    if ([IO.Path]::GetExtension($sourcePath) -ine '.ps1') { throw 'Only PowerShell script files are admitted.' }
    $work = Get-QueuePath $WorkingDirectory
    if (-not [IO.Directory]::Exists($work)) { throw 'Working directory does not exist.' }
    if ($Arguments.Count -gt 64 -or @($Arguments | Where-Object { $null -eq $_ -or $_.Length -gt 8192 }).Count) { throw 'Invalid argument bounds.' }
    if ($Resources.Count -gt 16 -or @($Resources | Where-Object { $_ -cnotmatch '^[a-z0-9][a-z0-9.-]{0,63}$' }).Count) { throw 'Invalid resource names.' }
    $pending = Join-Path $root "incoming\.$Id.upload"
    $ready = Join-Path $root "incoming\$Id.ready"
    if (Test-Path -LiteralPath $pending) { throw 'Submission ID already exists.' }
    [void][IO.Directory]::CreateDirectory($pending)
    # The monitor ignores uploads until the complete package is atomically renamed.
    [IO.File]::Copy($sourcePath, (Join-Path $pending 'script.ps1'), $false)
    $request = [ordered]@{ contract=$script:Contract; session='pending'; id=$Id; submittedUtc=[DateTime]::UtcNow.ToString('O')
        scriptSha256=(Get-QueueSha (Join-Path $pending 'script.ps1')); arguments=@($Arguments); workingDirectory=$work; resources=@($Resources | Sort-Object -Unique) }
    Write-QueueJson (Join-Path $pending 'request.json') $request
    [IO.Directory]::Move($pending, $ready)
    [pscustomobject]@{ id=$Id; state='queued-never-accepted'; incoming=$ready }
}

function Read-QueueRequest([string]$Directory, [string]$Session) {
    $directory = Get-QueuePath $Directory
    $items = @(Get-ChildItem -LiteralPath $directory -Force)
    if ($items.Count -lt 2 -and @($items | Where-Object { $_.PSIsContainer -or $_.Name -cnotin @('request.json','script.ps1') }).Count -eq 0) {
        $exception = [IO.IOException]::new('Input package is still incomplete.')
        $exception.Data['QueueInputPending']=$true
        throw $exception
    }
    if ($items.Count -ne 2 -or @($items | Where-Object { $_.PSIsContainer -or $_.Name -cnotin @('request.json','script.ps1') }).Count) { throw 'Package must contain exactly request.json and script.ps1.' }
    foreach ($item in $items) { [void](Get-QueuePath $item.FullName) }
    $request = Read-QueueJson (Join-Path $directory 'request.json')
    $keys = @('contract','session','id','submittedUtc','scriptSha256','arguments','workingDirectory','resources')
    if ($request.Count -ne $keys.Count -or @($keys | Where-Object { -not $request.ContainsKey($_) }).Count) { throw 'Invalid request fields.' }
    if ($request.contract -cne $script:Contract -or ($request.session -cne 'pending' -and -not (Test-QueueId $request.session)) -or -not (Test-QueueId $request.id)) { throw 'Wrong contract, job identity or origin session.' }
    if ($request.arguments -isnot [array] -or $request.arguments.Count -gt 64 -or @($request.arguments | Where-Object { $_ -isnot [string] -or $_.Length -gt 8192 }).Count) { throw 'Invalid arguments.' }
    if ($request.resources -isnot [array] -or $request.resources.Count -gt 16 -or @($request.resources | Where-Object { $_ -isnot [string] -or $_ -cnotmatch '^[a-z0-9][a-z0-9.-]{0,63}$' }).Count) { throw 'Invalid resources.' }
    if ($request.scriptSha256 -cnotmatch '^[a-f0-9]{64}$') { throw 'Invalid script digest.' }
    [void](Get-QueuePath $request.workingDirectory)
    if (-not [IO.Directory]::Exists($request.workingDirectory)) { throw 'Working directory unavailable.' }
    $request
}

function Start-QueueProcess([string]$PowerShell, [string]$Script, [string[]]$Arguments, [string]$WorkingDirectory, [switch]$Redirect) {
    $info = [Diagnostics.ProcessStartInfo]::new()
    $info.FileName = $PowerShell
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
    $info.WorkingDirectory = $WorkingDirectory
    $info.RedirectStandardOutput = $Redirect.IsPresent
    $info.RedirectStandardError = $Redirect.IsPresent
    foreach ($item in @('-NoLogo','-NoProfile','-NonInteractive','-File',$Script) + $Arguments) { $info.ArgumentList.Add($item) }
    # No environment-wide configuration or first-use certificate creation.
    $info.Environment['DOTNET_GENERATE_ASPNET_CERTIFICATE'] = 'false'
    $process = [Diagnostics.Process]::new()
    $process.StartInfo = $info
    if (-not $process.Start()) { throw 'Child process failed to start.' }
    $process
}

function Test-QueueInputPendingException($Exception) {
    while ($Exception) {
        if ($Exception.Data.Contains('QueueInputPending') -or $Exception -is [UnauthorizedAccessException] -or $Exception -is [IO.FileNotFoundException] -or $Exception -is [IO.DirectoryNotFoundException] -or ($Exception -is [IO.IOException] -and ($Exception.HResult -band 0xffff) -in @(5,32,33))) { return $true }
        $Exception=$Exception.InnerException
    }
    $false
}

function Recover-QueueClaims($HostState) {
    $root=$HostState.Root
    # Enumerate successfully rather than treating File.Exists/access failures as
    # absence. Native launch always follows running publication and a seen marker.
    $seen=@{}; $reserved=@{}
    foreach ($file in @(Get-ChildItem -LiteralPath (Join-Path $root 'archive') -File -Filter 'seen-*.json')) { $seen[$file.Name]=$true }
    foreach ($area in @('running','outgoing')) {
        foreach ($job in @(Get-ChildItem -LiteralPath (Join-Path $root $area) -Directory)) { $reserved[$job.Name]=$true }
    }
    foreach ($claim in @(Get-ChildItem -LiteralPath (Join-Path $root 'host') -Directory -Filter 'claim-*')) {
        if ($claim.Name -cnotmatch '^claim-[a-f0-9]{32}$') { throw 'Unexpected claim name requires disposition.' }
        $id=$claim.Name.Substring(6)
        if ($seen.ContainsKey("seen-$id.json") -or $reserved.ContainsKey($id)) { continue }
        [void](Get-QueuePath $claim.FullName)
        $destination=Get-QueuePath (Join-Path $root "incoming\$id.ready")
        if (Test-Path -LiteralPath $destination) { continue } # collision: preserve both
        $key="claim-$id"
        if ($HostState.InputRetries.ContainsKey($key) -and [DateTime]::UtcNow -lt $HostState.InputRetries[$key].nextUtc) { continue }
        try {
            $seal=Get-QueuePath (Join-Path $root "host\seal-$id")
            if ([IO.Directory]::Exists($seal)) { [IO.Directory]::Move($seal,(Join-Path $root "archive\recovered-seal-$([guid]::NewGuid().ToString('N'))")) }
            [IO.Directory]::Move($claim.FullName,$destination)
            $HostState.InputNotices.Add([pscustomobject]@{ id=$id; stream='status'; text='recovered never-accepted submission after interrupted intake' })
        } catch {
            if (-not (Test-QueueInputPendingException $_.Exception)) { throw }
            $HostState.InputRetries[$key]=@{ nextUtc=[DateTime]::UtcNow.AddSeconds(8); attempts=0 }
            $HostState.InputNotices.Add([pscustomobject]@{ id=$id; stream='status'; text='interrupted input claim is locked; retrying recovery after 8 seconds' })
        }
    }
}

function Receive-QueueJobs($HostState, [int]$Maximum=4) {
    $root = $HostState.Root
    Recover-QueueClaims $HostState
    Receive-QueueAcknowledgements $root
    # A receipt is published only by the independent supervisor after the payload
    # process exits. An interrupted supervisor leaves running evidence, never a retry.
    foreach ($job in @(Get-ChildItem -LiteralPath (Join-Path $root 'running') -Directory)) {
        [void](Get-QueuePath $job.FullName)
        if ([IO.File]::Exists((Join-Path $job.FullName 'receipt.json'))) {
            $receipt = Read-QueueJson (Join-Path $job.FullName 'receipt.json')
            if ($receipt.state -cnotin @('completed','failed') -or $receipt.id -cne $job.Name) { throw 'Invalid terminal receipt; preserve running evidence.' }
            [IO.Directory]::Move($job.FullName, (Join-Path $root "outgoing\$($job.Name)"))
        }
    }
    $running = @(Get-ChildItem -LiteralPath (Join-Path $root 'running') -Directory)
    $busy = @{}
    foreach ($job in $running) {
        # Unknown old jobs retain their resource locks until explicit disposition.
        if (-not (Test-Path -LiteralPath (Join-Path $job.FullName 'request.json'))) { throw 'Incomplete claimed job requires disposition; no further launch.' }
        $request = Read-QueueJson (Join-Path $job.FullName 'request.json')
        foreach ($resource in $request.resources) { $busy[$resource] = $true }
    }
    foreach ($entry in @(Get-ChildItem -LiteralPath (Join-Path $root 'incoming') -Directory -Filter '*.ready' | Sort-Object Name)) {
        if ($running.Count -ge $Maximum) { break }
        if ([IO.File]::Exists((Join-Path $root "incoming\$($HostState.Session).stop"))) { break }
        if (-not $HostState.InputRetries.ContainsKey($entry.Name)) {
            $HostState.InputRetries[$entry.Name] = @{ nextUtc=[DateTime]::UtcNow.AddMilliseconds($HostState.InputSettleMilliseconds); attempts=0 }
        }
        $retry = $HostState.InputRetries[$entry.Name]
        if ([DateTime]::UtcNow -lt $retry.nextUtc) { continue }
        $directory = Get-QueuePath $entry.FullName
        $seal=$null; $published=$false
        try {
            if ($entry.Name -cnotmatch '^[a-f0-9]{32}\.ready$') { throw 'Invalid ready package name.' }
            $claimId = $entry.Name.Substring(0,32)
            $claim = Join-Path $root "host\claim-$claimId"
            [IO.Directory]::Move($directory, $claim)
            $directory = $claim
            # This is the only decision-bearing request read. All identity, replay,
            # resource and script checks below use this immutable in-memory value.
            $request = Read-QueueRequest $claim $HostState.Session
            if ($entry.Name -cne "$($request.id).ready") { throw 'Package name mismatch.' }
            if (@($request.resources | Where-Object { $busy.ContainsKey($_) }).Count) {
                [IO.Directory]::Move($claim, $entry.FullName)
                continue
            }
            if (Test-Path -LiteralPath (Join-Path $root "archive\seen-$($request.id).json")) { throw 'Job ID was already accepted; no replay.' }
            $request.session = $HostState.Session
            $destination = Join-Path $root "running\$($request.id)"
            if (Test-Path -LiteralPath $destination) { throw 'Running job identity already exists.' }
            $seal = Join-Path $root "host\seal-$($request.id)"
            if (Test-Path -LiteralPath $seal) { throw 'Previous sealed custody requires disposition.' }
            [void][IO.Directory]::CreateDirectory($seal)
            $stream = [IO.File]::Open((Join-Path $claim 'script.ps1'), 'Open', 'Read', 'Read')
            try {
                if ($stream.Length -gt 16MB) { throw 'Script exceeds 16 MiB.' }
                $bytes = [byte[]]::new($stream.Length)
                $stream.ReadExactly($bytes)
                $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant()
                if ($digest -cne $request.scriptSha256) { throw 'Script digest changed.' }
                [IO.File]::WriteAllBytes((Join-Path $seal 'script.ps1'), $bytes)
            } finally { $stream.Dispose() }
            Write-QueueJson (Join-Path $seal 'request.json') $request
            if ([IO.File]::Exists((Join-Path $root "incoming\$($HostState.Session).stop"))) {
                [IO.Directory]::Move($claim, $entry.FullName)
                [IO.Directory]::Move($seal, (Join-Path $root "archive\stopped-seal-$([guid]::NewGuid().ToString('N'))"))
                break
            }
            [IO.Directory]::Move($seal, $destination)
            $published=$true
            # Reserve before recording launch intent or creating a process. A
            # process-creation/identity exception must not free these reservations.
            foreach ($resource in $request.resources) { $busy[$resource] = $true }
            $running = @(Get-ChildItem -LiteralPath (Join-Path $root 'running') -Directory)
            Write-QueueJson (Join-Path $root "archive\seen-$($request.id).json") @{ id=$request.id; session=$HostState.Session; acceptedUtc=[DateTime]::UtcNow.ToString('O') }
            # The accepted marker precedes process creation; uncertain launch is not replayable.
            $process = Start-QueueProcess $HostState.PowerShell (Join-Path $HostState.HostDirectory 'Invoke-Job.ps1') @('-JobDirectory',$destination,'-PowerShell',$HostState.PowerShell) $HostState.HostDirectory
            Write-QueueJson (Join-Path $destination 'supervisor.json') @{ pid=$process.Id; startUtc=$process.StartTime.ToUniversalTime().ToString('O') }
            $process.Dispose()
        } catch {
            $transient=Test-QueueInputPendingException $_.Exception
            if ($transient -and -not $published) {
                # Only pre-execution sharing locks/incomplete input are retried.
                # No accepted ID, launch intent or child is ever retried here.
                if ([IO.Directory]::Exists($directory) -and $directory -ine $entry.FullName) {
                    try { [IO.Directory]::Move($directory,$entry.FullName) }
                    catch { if (-not (Test-QueueInputPendingException $_.Exception)) { throw } }
                    # A locked parent rename can also fail. Leave that unaccepted
                    # claim for the same proven-never-accepted recovery path.
                }
                if ($seal -and [IO.Directory]::Exists($seal)) {
                    if (@(Get-ChildItem -LiteralPath $seal -Force).Count -eq 0) { [IO.Directory]::Delete($seal,$false) }
                    else { [IO.Directory]::Move($seal,(Join-Path $root "archive\deferred-seal-$([guid]::NewGuid().ToString('N'))")) }
                }
                $retry.attempts=[Math]::Min($retry.attempts+1,64)
                $delay=[Math]::Min(8000,250*[Math]::Pow(2,[Math]::Min($retry.attempts-1,5)))
                $retry.nextUtc=[DateTime]::UtcNow.AddMilliseconds($delay)
                $HostState.InputNotices.Add([pscustomobject]@{ id=$entry.Name.Substring(0,32); stream='status'; text="waiting for file access/completion; retry $($retry.attempts) after $([int]$delay) ms" })
                continue
            }
            # Preserve the exact refused/uncertain package. Never recursively delete it.
            $refusal = Join-Path $root "archive\refused-$([guid]::NewGuid().ToString('N'))"
            [void][IO.Directory]::CreateDirectory($refusal)
            if ([IO.Directory]::Exists($directory)) { [IO.Directory]::Move($directory, (Join-Path $refusal 'package')) }
            Write-QueueJson (Join-Path $refusal 'refusal.json') @{ state='refused-or-launch-uncertain'; message=$_.Exception.Message; utc=[DateTime]::UtcNow.ToString('O') }
        }
    }
}

function Invoke-QueuePayload([string]$JobDirectory, [string]$PowerShell) {
    $jobDirectory = Get-QueuePath $JobDirectory
    $request = Read-QueueJson (Join-Path $jobDirectory 'request.json')
    $scriptPath = Get-QueuePath (Join-Path $jobDirectory 'script.ps1')
    if ((Get-QueueSha $scriptPath) -cne $request.scriptSha256) { throw 'Sealed script digest mismatch.' }
    $record = [ordered]@{ contract=$script:Contract; id=$request.id; session=$request.session; scriptSha256=$request.scriptSha256
        state='launch-uncertain'; startedUtc=[DateTime]::UtcNow.ToString('O'); endedUtc=$null; pid=$null; nativeStartUtc=$null; exitCode=$null
        stdout='stdout.txt'; stderr='stderr.txt'; stdoutSha256=$null; stderrSha256=$null; supervisorError=$null }
    $stdout = $null; $stderr = $null; $process = $null
    try {
        # Disable the FileStream write buffer so small progress lines are visible
        # to the monitor before the payload exits.
        $stdout = [IO.FileStream]::new((Join-Path $jobDirectory 'stdout.txt'), 'CreateNew', 'Write', 'Read', 1, [IO.FileOptions]::Asynchronous)
        $stderr = [IO.FileStream]::new((Join-Path $jobDirectory 'stderr.txt'), 'CreateNew', 'Write', 'Read', 1, [IO.FileOptions]::Asynchronous)
        $process = Start-QueueProcess $PowerShell $scriptPath $request.arguments $request.workingDirectory -Redirect
        $record.pid = $process.Id
        $record.nativeStartUtc = $process.StartTime.ToUniversalTime().ToString('O')
        Write-QueueJson (Join-Path $jobDirectory 'process.json') @{ pid=$record.pid; startUtc=$record.nativeStartUtc }
        $outputTask = $process.StandardOutput.BaseStream.CopyToAsync($stdout)
        $errorTask = $process.StandardError.BaseStream.CopyToAsync($stderr)
        $process.WaitForExit()
        [Threading.Tasks.Task]::WaitAll([Threading.Tasks.Task[]]@($outputTask,$errorTask))
        $record.exitCode = $process.ExitCode
        $record.state = if ($process.ExitCode -eq 0) { 'completed' } else { 'failed' }
    } catch { $record.supervisorError = $_.Exception.GetType().FullName }
    finally {
        if ($stdout) { $stdout.Dispose() }; if ($stderr) { $stderr.Dispose() }; if ($process) { $process.Dispose() }
    }
    $record.endedUtc = [DateTime]::UtcNow.ToString('O')
    foreach ($name in @('stdout','stderr')) {
        if (Test-Path -LiteralPath (Join-Path $jobDirectory "$name.txt")) { $record["${name}Sha256"] = Get-QueueSha (Join-Path $jobDirectory "$name.txt") }
    }
    $name = if ($record.state -cin @('completed','failed')) { 'receipt.json' } else { 'uncertain.json' }
    Write-QueueJson (Join-Path $jobDirectory $name) $record
}

function Receive-QueueAcknowledgements([string]$Root) {
    foreach ($ackFile in @(Get-ChildItem -LiteralPath (Join-Path $Root 'incoming') -File -Filter '*.ack.json')) {
        [void](Get-QueuePath $ackFile.FullName)
        $ack = Read-QueueJson $ackFile.FullName
        if ($ack.contract -cne $script:Contract -or -not (Test-QueueId $ack.id) -or $ack.receiptSha256 -cnotmatch '^[a-f0-9]{64}$') { throw 'Invalid collection acknowledgement.' }
        $directory = Get-QueuePath (Join-Path $Root "outgoing\$($ack.id)")
        $receiptPath = Join-Path $directory 'receipt.json'
        if ((Get-QueueSha $receiptPath) -cne $ack.receiptSha256) { throw 'Collection acknowledgement digest mismatch.' }
        $receipt = Read-QueueJson $receiptPath
        if ($receipt.state -cnotin @('completed','failed') -or $receipt.id -cne $ack.id) { throw 'Only collected terminal jobs may be removed.' }
        $allowed = @('script.ps1','request.json','receipt.json','stdout.txt','stderr.txt','process.json','supervisor.json')
        $files = @(Get-ChildItem -LiteralPath $directory -Force)
        foreach ($file in $files) {
            [void](Get-QueuePath $file.FullName)
            if ($file.PSIsContainer -or $file.Name -cnotin $allowed) { throw 'Unexpected receipt entry; cleanup refused.' }
        }
        # Exact task-owned terminal directory only, after verified collection.
        foreach ($file in $files) { [IO.File]::Delete($file.FullName) }
        [IO.Directory]::Delete($directory, $false)
        [IO.File]::Delete($ackFile.FullName)
    }
}

function Get-QueueDisplayEvents($HostState) {
    foreach ($notice in @($HostState.InputNotices)) { $notice }
    $HostState.InputNotices.Clear()
    if (-not $HostState.ContainsKey('DisplayCursors')) { $HostState.DisplayCursors = @{}; $HostState.DisplayStates = @{} }
    foreach ($area in @('running','outgoing')) {
        foreach ($job in @(Get-ChildItem -LiteralPath (Join-Path $HostState.Root $area) -Directory)) {
            if (-not (Test-QueueId $job.Name)) { continue }
            [void](Get-QueuePath $job.FullName)
            if (-not $HostState.DisplayStates.ContainsKey($job.Name)) {
                $HostState.DisplayStates[$job.Name] = 'accepted'
                [pscustomobject]@{ id=$job.Name; stream='status'; text='accepted; awaiting process start confirmation' }
            }
            $processPath = Join-Path $job.FullName 'process.json'
            if ($HostState.DisplayStates[$job.Name] -eq 'accepted' -and [IO.File]::Exists($processPath)) {
                $nativeProcess = Read-QueueJson $processPath
                $HostState.DisplayStates[$job.Name] = 'running'
                [pscustomobject]@{ id=$job.Name; stream='status'; text="hidden payload started; PID $($nativeProcess.pid), native start $($nativeProcess.startUtc)" }
            }
            $caughtUp = $true
            foreach ($name in @('stdout','stderr')) {
                $path = Get-QueuePath (Join-Path $job.FullName "$name.txt")
                if (-not [IO.File]::Exists($path)) { continue }
                $key = "$($job.Name)/$name"
                if (-not $HostState.DisplayCursors.ContainsKey($key)) { $HostState.DisplayCursors[$key] = @{ offset=[long]0; decoder=[Text.UTF8Encoding]::new($false,$false).GetDecoder() } }
                $cursor = $HostState.DisplayCursors[$key]
                $inputStream = [IO.File]::Open($path,'Open','Read', [IO.FileShare]'ReadWrite,Delete')
                try {
                    if ($inputStream.Length -lt $cursor.offset) { throw 'Output was truncated unexpectedly; preserve job evidence.' }
                    $inputStream.Position = $cursor.offset
                    $bytes = [byte[]]::new(65536)
                    $count = $inputStream.Read($bytes,0,$bytes.Length)
                    if ($count) {
                        $characters = [char[]]::new(65538)
                        $length = $cursor.decoder.GetChars($bytes,0,$count,$characters,0,$false)
                        $cursor.offset += $count
                        $text = [string]::new($characters,0,$length)
                        # Display plain output; do not forward terminal control sequences.
                        $text = [regex]::Replace($text, '\x1b\[[0-?]*[ -/]*[@-~]', '')
                        $text = [regex]::Replace($text, '[\x00-\x08\x0b\x0c\x0e-\x1f\x7f]', '')
                        if ($text.Length) { [pscustomobject]@{ id=$job.Name; stream=$name; text=$text.TrimEnd("`r","`n") } }
                    }
                    if ($inputStream.Position -lt $inputStream.Length) { $caughtUp=$false }
                } finally { $inputStream.Dispose() }
            }
            $receiptPath = Join-Path $job.FullName 'receipt.json'
            if ($caughtUp -and [IO.File]::Exists($receiptPath) -and $HostState.DisplayStates[$job.Name] -cin @('accepted','running')) {
                $receipt = Read-QueueJson $receiptPath
                $HostState.DisplayStates[$job.Name] = 'terminal'
                [pscustomobject]@{ id=$job.Name; stream='status'; text="$($receipt.state); exit $($receipt.exitCode); receipt ready" }
            } elseif ([IO.File]::Exists((Join-Path $job.FullName 'uncertain.json')) -and $HostState.DisplayStates[$job.Name] -cin @('accepted','running')) {
                $HostState.DisplayStates[$job.Name] = 'uncertain'
                [pscustomobject]@{ id=$job.Name; stream='stderr'; text='Outcome uncertain; retained without replay or resource release.' }
            }
        }
    }
}

Export-ModuleMember -Function Get-QueuePath,Write-QueueJson,Read-QueueJson,Get-QueueSha,Test-QueueId,Initialize-Queue,Submit-QueueJob,Read-QueueRequest,Receive-QueueJobs,Invoke-QueuePayload,Get-QueueDisplayEvents
