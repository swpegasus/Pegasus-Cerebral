$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest

# Load only the real factory definition. The production entrypoint is never executed here.
$entry=Join-Path $PSScriptRoot 'Apply-R2CoreUpdate.ps1'
$tokens=$null;$errors=$null
$ast=[Management.Automation.Language.Parser]::ParseFile($entry,[ref]$tokens,[ref]$errors)
if($errors.Count -ne 0){throw 'Production entrypoint did not parse.'}
$factory=$ast.Find({param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq 'New-WindowsAdapter'},$true)
if($null -eq $factory){throw 'Production Windows adapter factory absent.'}
. ([scriptblock]::Create($factory.Extent.Text))
$legacyFunction=$ast.Find({param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq 'Read-LegacyIds'},$true)
if($null -eq $legacyFunction){throw 'Production legacy inventory helper absent.'}
. ([scriptblock]::Create($legacyFunction.Extent.Text))
$parseFunction=$ast.Find({param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq 'Parse-OwnerBody'},$true)
if($null -eq $parseFunction){throw 'Production SDK body parser absent.'}
. ([scriptblock]::Create($parseFunction.Extent.Text))
$deltaFunction=$ast.Find({param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq 'Count-NewLegacyIds'},$true)
if($null -eq $deltaFunction){throw 'Production ordinal legacy delta helper absent.'}
. ([scriptblock]::Create($deltaFunction.Extent.Text))

$projection=Get-Content -LiteralPath (Join-Path $PSScriptRoot '..\..\build\CerebralSingleInstance-20261108\InstalledControl-01\installed-original-package-bindings.actual.json') -Raw|ConvertFrom-Json -Depth 20
$run=[pscustomobject]@{
    id=$projection.run.id;status='waiting';cancelRequested=$true
    submission=[pscustomobject]@{conversationId=$projection.run.conversationId;definitionId=$projection.run.definitionId;definitionVersion=$projection.run.definitionVersion;settingsSnapshot=[pscustomobject]@{packageBindings=$projection.packageBindings}}
    effect=[pscustomobject]@{id=$projection.effect.id;state='unknown';commandId=$projection.effect.commandId;commandVersion=$projection.effect.commandVersion;replayPolicy=$projection.effect.replayPolicy;error=$null;result=$null;providerReceiptId=$null}
}
$script:serviceState='Stopped'
$fixedInstalled='C:\Program Files\Pegasus\Cerebral'
function Read-ServiceTuple {[pscustomobject]@{pid=2002;startUtc='2026-11-09T22:00:00.0000000Z';startMode='Auto';accountSid='S-1-5-19';state=$script:serviceState;image='fixture-image'}}
function Must([bool]$ok,[string]$message){if(-not $ok){throw $message}}
function Read-Binding {[pscustomobject]@{BindingId='fixture-binding'}}
function Read-RecentSnapshot {[pscustomobject]@{snapshotRow=1;ids=@('9ecc2a3ba59946229dc79ae7f0c45c69');hasOlder=$false}}
function Get-Processes {return ,@()}
function Count-InstalledUi($rows){return 0}
function Invoke-Owner([string]$operation,$arguments=@{}) {
    if($operation -ceq 'jobs.workflow.get'){return $script:run}
    if($operation -ceq 'jobs.list'){return Parse-OwnerBody $script:legacyBody 4194304}
    if($operation -ceq 'engine.work-hold.status'){return [pscustomobject]@{contract='cerebral.owner-work-hold/1';state='none';engineEpoch=0;generation=0;revision=0}}
    if($operation -ceq 'engine.work-hold'){return [pscustomobject]@{requestId=$arguments.requestId;state='held';enginePaused=$true;work=@();holdId='fixture-hold'}}
    if($operation -ceq 'jobs.workflow.active-summaries'){return [pscustomobject]@{runs=@();nextAfterRow=$null}}
    throw 'Unexpected SDK operation in adapter scope test.'
}
$adapter=New-WindowsAdapter
$bridge=New-Module -ScriptBlock {function Invoke-AdapterCallback($callback,$context){& $callback $context};Export-ModuleMember -Function Invoke-AdapterCallback}
Import-Module $bridge -Force
$context=[pscustomobject]@{newService=[pscustomobject]@{pid=2002;startUtc='2026-11-09T22:00:00.0000000Z'};oldService=[pscustomobject]@{startMode='Auto';accountSid='S-1-5-19'}}
$published=Invoke-AdapterCallback $adapter.ReadPublished $context
if($published.bindingId -cne 'fixture-binding' -or $published.serviceStartMode -cne 'Auto' -or $published.serviceAccountSid -cne 'S-1-5-19' -or $published.scmStopped -ne $true){throw 'Factory callback lost production helper scope across module boundary.'}
$accepted=Invoke-AdapterCallback $adapter.Accept $context
if(-not ($accepted.oldHistoryReadable -and $accepted.oldUnknown -and $accepted.cancelRequested -and $accepted.incompatibleBindingObserved -and $accepted.noReplay -and $accepted.noSubmit)){throw 'Saved-run projection was not admitted by exact adapter contract.'}
$run.effect.commandVersion=2
$altered=Invoke-AdapterCallback $adapter.Accept $context
if($altered.oldUnknown){throw 'Changed old effect version passed adapter contract.'}
foreach($case in @(
    @{body='[]';count=0},
    @{body='[{"id":"legacy.task_1"}]';count=1},
    @{body='[{"id":"legacy.task_1"},{"id":"queue-ABC.2"}]';count=2}
)){
    $script:legacyBody=$case.body
    $ids=Read-LegacyIds
    if(@($ids).Count -ne $case.count){throw 'Serialized legacy inventory count differed.'}
}
$script:legacyBody='[{"id":"legacy.task_1"},{"id":"legacy.task_1"}]'
$duplicateRejected=$false
try{$null=Read-LegacyIds}catch{$duplicateRejected=$true}
if(-not $duplicateRejected){throw 'Duplicate serialized legacy job ID was admitted.'}
$script:legacyBody='[{"id":"legacy.task_1\n"}]'
$newlineRejected=$false
try{$null=Read-LegacyIds}catch{$newlineRejected=$true}
if(-not $newlineRejected){throw 'Trailing-newline legacy ID passed the product contract.'}
if((Count-NewLegacyIds @('legacy.task_1') @('LEGACY.task_1')) -ne 1){throw 'Case-distinct legacy job addition was missed.'}
if((Count-NewLegacyIds @('legacy.task_1') @('legacy.task_1')) -ne 0){throw 'Unchanged legacy job was counted as new.'}
$script:serviceState='Running'
$script:legacyBody='[{"id":"LEGACY.task_1"}]'
$context|Add-Member -NotePropertyName beforeRecentIds -NotePropertyValue @('9ecc2a3ba59946229dc79ae7f0c45c69')
$context|Add-Member -NotePropertyName beforeRecentSnapshotRow -NotePropertyValue 1
$context|Add-Member -NotePropertyName beforeLegacyIds -NotePropertyValue @('legacy.task_1')
$held=Invoke-AdapterCallback $adapter.Hold $context
if($held.newAcceptedCount -ne 1 -or $held.gapBounded -ne $false){throw 'Actual Hold callback missed case-distinct completed legacy addition.'}
$script:legacyBody='[{"id":"legacy.task_1"}]'
$unchanged=Invoke-AdapterCallback $adapter.Hold $context
if($unchanged.newAcceptedCount -ne 0 -or $unchanged.gapBounded -ne $true){throw 'Actual Hold callback misclassified unchanged legacy inventory.'}
$script:legacyBody='[{"id":"legacy.task_1","prompt":"'+('x'*1162498)+'"}]'
if(@(Read-LegacyIds).Count -ne 1){throw 'Existing-size legacy response was refused.'}
$oversizeRejected=$false
try{$null=Parse-OwnerBody (' '*4194305) 4194304}catch{$oversizeRejected=$true}
if(-not $oversizeRejected){throw 'Oversized legacy response passed the finite bound.'}
'adapterScope=passed; savedProjection=passed; alteredEffect=rejected; legacyArrays=0,1,2; opaqueIds=passed; newlineId=rejected; caseDistinctHold=held; existingSize=passed; oversized=rejected; installedEffects=0; sdkCalls=0'
