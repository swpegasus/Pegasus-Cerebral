param([string]$Root = 'C:\CodexProjects\Pegasus Cerebral\MaintenanceQueue')
Import-Module (Join-Path $PSScriptRoot 'Queue.psm1') -Force
$session = Read-QueueJson (Join-Path $Root 'session.json')
if (-not (Test-QueueId $session.session)) { throw 'Invalid session.' }
Write-QueueJson (Join-Path $Root "incoming\$($session.session).stop") @{ session=$session.session }
