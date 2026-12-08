$ErrorActionPreference = 'Stop'
$source = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\setup\Register-CerebralUserWorker.ps1'))
$tokens = $null; $errors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile($source, [ref]$tokens, [ref]$errors)
if ($errors.Count) { throw 'Resident setup source has parser errors.' }
# Admit only these two production functions. Do not dot-source the installer:
# that would execute identity, registry, SCM-query and Worker dispatch code.
foreach ($name in @('Assert-PlainAncestors','Initialize-ResidentConnection')) {
    $functions = @($ast.FindAll({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq $name }, $true))
    if ($functions.Count -ne 1) { throw 'The selected production seed function is ambiguous.' }
    . ([ScriptBlock]::Create($functions[0].Extent.Text))
}
$scratch = Join-Path ([IO.Path]::GetTempPath()) ('cerebral-resident-seed-' + [Guid]::NewGuid().ToString('N'))
try {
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
    Write-Output 'PASS resident connection seed/preservation (owned scratch functions only; no installed, registry, service, ACL, UAC or Worker action).'
} finally {
    if ([IO.Directory]::Exists($scratch)) { Remove-Item -LiteralPath $scratch -Recurse -Force }
}
