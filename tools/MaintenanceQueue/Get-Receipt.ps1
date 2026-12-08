#requires -Version 7.4
param(
    [Parameter(Mandatory)][ValidatePattern('^[a-f0-9]{32}$')][string]$Id,
    [ValidatePattern('^[a-f0-9]{32}$')][string]$ArchiveSession,
    [string]$Root = 'C:\CodexProjects\Pegasus Cerebral\MaintenanceQueue'
)
Import-Module (Join-Path $PSScriptRoot 'Queue.psm1') -Force
$relative = if ($ArchiveSession) { "archive\$ArchiveSession\outgoing\$Id" } else { "outgoing\$Id" }
$directory = Get-QueuePath (Join-Path $Root $relative)
$receipt = Read-QueueJson (Join-Path $directory 'receipt.json')
if ($receipt.id -cne $Id) { throw 'Receipt ID mismatch.' }
foreach ($stream in @('stdout','stderr')) {
    if ($receipt["${stream}Sha256"] -and (Get-QueueSha (Join-Path $directory "$stream.txt")) -cne $receipt["${stream}Sha256"]) { throw 'Output digest mismatch.' }
}
$receipt | ConvertTo-Json -Depth 8
