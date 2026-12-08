#requires -Version 7.4
param(
    [Parameter(Mandatory)][ValidatePattern('^[a-f0-9]{32}$')][string]$Id,
    [Parameter(Mandatory)][string]$Destination,
    [switch]$RemoveFromQueue,
    [ValidatePattern('^[a-f0-9]{32}$')][string]$ArchiveSession,
    [string]$Root = 'C:\CodexProjects\Pegasus Cerebral\MaintenanceQueue'
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'Queue.psm1') -Force
if ($ArchiveSession -and $RemoveFromQueue) { throw 'Archived evidence is collected without automatic deletion.' }
$relative = if ($ArchiveSession) { "archive\$ArchiveSession\outgoing\$Id" } else { "outgoing\$Id" }
$source = Get-QueuePath (Join-Path $Root $relative)
$destination = Get-QueuePath $Destination
if ($destination.StartsWith(([IO.Path]::GetFullPath($Root).TrimEnd('\') + '\'), [StringComparison]::OrdinalIgnoreCase)) { throw 'Collect outside the queue.' }
if (Test-Path -LiteralPath $destination) { throw 'Collection destination must be new.' }
$receipt = Read-QueueJson (Join-Path $source 'receipt.json')
if ($receipt.id -cne $Id -or $receipt.state -cnotin @('completed','failed')) { throw 'Not a terminal receipt for this job.' }
$receiptSha = Get-QueueSha (Join-Path $source 'receipt.json')
[void][IO.Directory]::CreateDirectory($destination)
foreach ($name in @('receipt.json','stdout.txt','stderr.txt')) {
    [IO.File]::Copy((Get-QueuePath (Join-Path $source $name)), (Join-Path $destination $name), $false)
}
if ((Get-QueueSha (Join-Path $destination 'receipt.json')) -cne $receiptSha) { throw 'Collected receipt changed.' }
foreach ($name in @('stdout','stderr')) {
    if ((Get-QueueSha (Join-Path $destination "$name.txt")) -cne $receipt["${name}Sha256"]) { throw 'Collected output digest mismatch.' }
}
if ($RemoveFromQueue) {
    Write-QueueJson (Join-Path $Root "incoming\$Id.ack.json") @{ contract='pegasus.cerebral.maintenance-queue/1'; id=$Id; receiptSha256=$receiptSha }
}
[pscustomobject]@{ id=$Id; collected=$destination; receiptSha256=$receiptSha; removalRequested=$RemoveFromQueue.IsPresent }
