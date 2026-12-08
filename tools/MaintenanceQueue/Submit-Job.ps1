#requires -Version 7.4
param(
    [Parameter(Mandatory)][string]$Script,
    [string[]]$ArgumentList = @(),
    [string]$WorkingDirectory = 'C:\CodexProjects\Pegasus Cerebral',
    [string[]]$Resources = @(),
    [string]$Root = 'C:\CodexProjects\Pegasus Cerebral\MaintenanceQueue'
)
Import-Module (Join-Path $PSScriptRoot 'Queue.psm1') -Force
Submit-QueueJob -Root $Root -Script $Script -Arguments $ArgumentList -WorkingDirectory $WorkingDirectory -Resources $Resources | ConvertTo-Json
