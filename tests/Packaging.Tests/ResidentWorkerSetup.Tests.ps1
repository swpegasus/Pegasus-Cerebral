$ErrorActionPreference = 'Stop'
$source = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\setup\Register-CerebralUserWorker.ps1'))
$tokens = $null; $errors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile($source, [ref]$tokens, [ref]$errors)
if ($errors.Count) { throw 'Resident setup source has parser errors.' }
# Exercise the production factory before any service cmdlet can preload the
# framework assembly. Reading ServiceName on this controller needs no SCM call.
$factory = @($ast.FindAll({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq 'New-ResidentServiceController' }, $true))
if ($factory.Count -ne 1) { throw 'Resident service controller factory is missing or ambiguous.' }
. ([ScriptBlock]::Create($factory[0].Extent.Text))
$service = New-ResidentServiceController
try {
    if ($service -isnot [System.ServiceProcess.ServiceController] -or $service.ServiceName -cne 'PegasusCerebral') {
        throw 'The desktop preflight did not select the expected legacy service.'
    }
} finally { $service.Dispose() }
# Admit only the selected production functions. Do not dot-source the installer:
# that would execute identity, registry, SCM-query and Worker dispatch code.
foreach ($name in @('Assert-PlainAncestors','Assert-ResidentAccess','New-ResidentDataSecurity','Initialize-ResidentConnection')) {
    $functions = @($ast.FindAll({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq $name }, $true))
    if ($functions.Count -ne 1) { throw 'The selected production seed function is ambiguous.' }
    . ([ScriptBlock]::Create($functions[0].Extent.Text))
}
$scratch = Join-Path ([IO.Path]::GetTempPath()) ('cerebral-resident-seed-' + [Guid]::NewGuid().ToString('N'))
try {
    # Temporary directories can inherit machine-specific writers. Verify the
    # production descriptor before adding the test owner for ordinary access.
    $private = New-ResidentDataSecurity
    $rules = @($private.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier]))
    if (!$private.AreAccessRulesProtected -or $rules.Count -ne 2 -or
        @($rules | Where-Object { $_.IdentityReference.Value -eq 'S-1-5-18' }).Count -ne 1 -or
        @($rules | Where-Object { $_.IdentityReference.Value -eq 'S-1-5-32-544' }).Count -ne 1) {
        throw 'New data folders must start with only administrator and system rules.'
    }
    foreach ($rule in $rules) {
        if ($rule.FileSystemRights -ne 'FullControl' -or $rule.AccessControlType -ne 'Allow' -or
            $rule.InheritanceFlags -ne 'ContainerInherit, ObjectInherit' -or $rule.PropagationFlags -ne 'None') {
            throw 'The new data rule did not cover files and subfolders.'
        }
    }
    $private.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
        [Security.Principal.WindowsIdentity]::GetCurrent().User, 'FullControl',
        'ContainerInherit, ObjectInherit', 'None', 'Allow'))
    $dir = [IO.DirectoryInfo]::new($scratch)
    if ($PSVersionTable.PSEdition -eq 'Desktop') { $dir.Create($private) }
    else { [IO.FileSystemAclExtensions]::Create($dir,$private) }
    $foreign = Join-Path $scratch 'foreign'
    $private.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
        [Security.Principal.SecurityIdentifier]::new('S-1-5-32-545'), 'Write', 'Allow'))
    $other = [IO.DirectoryInfo]::new($foreign)
    if ($PSVersionTable.PSEdition -eq 'Desktop') { $other.Create($private) }
    else { [IO.FileSystemAclExtensions]::Create($other,$private) }
    $before = (Get-Acl -LiteralPath $foreign).Sddl
    $rejected = $false
    try { Initialize-ResidentConnection $foreign | Out-Null } catch { $rejected = $_.Exception.Message -like '*foreign writes*' }
    if (!$rejected -or $before -cne (Get-Acl -LiteralPath $foreign).Sddl -or [IO.File]::Exists((Join-Path $foreign 'connection.json'))) {
        throw 'Foreign write access was accepted or the existing profile changed.'
    }
    $profile = Join-Path $scratch 'owner'
    $seed = Initialize-ResidentConnection $profile
    $bytes = [IO.File]::ReadAllBytes($seed.connectionPath)
    $value = [Text.Encoding]::UTF8.GetString($bytes) | ConvertFrom-Json
    if (-not $seed.connectionSeeded -or $value.transport -cne 'installed-user-pipe' -or $value.accessKey -cne '' -or -not $value.autoStartLocalServices) {
        throw 'Absent connection was not seeded as ordinary resident transport without credentials.'
    }
    $original = [Text.UTF8Encoding]::new($false).GetBytes('{"schemaVersion":1,"transport":"http","url":"http://fixture.invalid/","accessKey":"synthetic fixture only"}')
    [IO.File]::WriteAllBytes($seed.connectionPath, $original)
    $retained = Initialize-ResidentConnection $profile
    if ($retained.connectionSeeded -or [Convert]::ToBase64String([IO.File]::ReadAllBytes($seed.connectionPath)) -cne [Convert]::ToBase64String($original)) {
        throw 'Existing owner preference was overwritten.'
    }
    $badProfile = Join-Path $scratch 'bad'
    [IO.Directory]::CreateDirectory((Join-Path $badProfile 'connection.json')) | Out-Null
    $rejected = $false
    try { Initialize-ResidentConnection $badProfile | Out-Null } catch { $rejected = $true }
    if (-not $rejected) { throw 'A directory was admitted as a connection file.' }
    if (@([IO.Directory]::GetFiles($profile, '*.tmp')).Count -ne 0) { throw 'Connection seed staging leaked.' }
    Write-Output 'PASS resident data permissions and connection seed/preservation (private scratch only).'
} finally {
    if ([IO.Directory]::Exists($scratch)) { Remove-Item -LiteralPath $scratch -Recurse -Force }
}
