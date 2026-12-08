$ErrorActionPreference='Stop'
$names=@(
    'Apply-ProgrammingPairUpdate.ps1',
    'ProgrammingPairUpdate.Core.psm1',
    'ProgrammingPairUpdate.Windows.psm1',
    'Cerebral-Programming-Pair-Update.nsi',
    'Test-ProgrammingPairTransition.Fixture.ps1',
    'Publish-ProgrammingPair.Fixture.ps1',
    'Test-ModuleComposition.Fixture.ps1',
    'Test-PriorStageReader.Fixture.ps1'
)
$checked=0
foreach($name in $names){
    if($name -like '*.nsi'){continue}
    $path=Join-Path $PSScriptRoot $name
    $tokens=$null;$errors=$null
    [Management.Automation.Language.Parser]::ParseFile($path,[ref]$tokens,[ref]$errors)|Out-Null
    if(@($errors).Count -ne 0){throw ('PowerShell parse failed: '+$name)}
    $checked++
}
'powershellScripts='+$checked+'; parseErrors=0; nsisSyntax=not-run'
