# This supervisor is copied into protected session custody before launch.
param([Parameter(Mandatory)][string]$JobDirectory, [Parameter(Mandatory)][string]$PowerShell)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'Queue.psm1') -Force
Invoke-QueuePayload -JobDirectory $JobDirectory -PowerShell $PowerShell
