[CmdletBinding()]
param([string]$PreparedRoot)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$project = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$prepare = Join-Path $project 'scripts\prepare-prerequisite-cache.ps1'
$source = Get-Content -LiteralPath (Join-Path $project 'setup\prerequisites.json') -Raw | ConvertFrom-Json
$required = @($source.components | Where-Object required -eq $true)
$checks = 0
function Assert-True([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }
    $script:checks++
}
function Assert-CacheRefusal([string]$Root, [string]$Reason) {
    $errorText = ''
    try { & $prepare -RequiredOnly -DestinationRoot $Root | Out-Null }
    catch { $errorText = $_.Exception.Message }
    Assert-True ($errorText -like "$Reason*") "Required-only cache should refuse $Reason. Received $errorText"
}
# Refusal fixtures must never download or execute a prerequisite.
function Invoke-WebRequest { throw 'Unexpected web request in cache tests.' }

$testRoot = [IO.Directory]::CreateTempSubdirectory('Cerebral-Required-').FullName
try {
    $full = & $prepare -LinksOnly -DestinationRoot (Join-Path $testRoot 'full')
    $fullHtml = [IO.File]::ReadAllText($full.links)
    Assert-True ($full.components -eq 10 -and $fullHtml.Contains('The Windows kit includes the versions below.')) 'Full kit reference page changed.'
    $cache = Join-Path $testRoot 'public'
    $page = & $prepare -LinksOnly -RequiredOnly -DestinationRoot $cache
    $html = [IO.File]::ReadAllText($page.links)
    Assert-True ($page.components -eq 10 -and @(Get-ChildItem -LiteralPath $cache -Force).Count -eq 1) 'Links-only must write just one page.'
    Assert-True ([regex]::Matches($html, '<td>Bundled</td>').Count -eq 2 -and
        [regex]::Matches($html, '<td>Optional download</td>').Count -eq 8 -and
        -not $html.Contains('The Windows kit includes the versions below.')) 'Incorrect public kit availability.'
    foreach ($entry in $source.components) {
        $availability = if ($entry.required) { 'Bundled' } else { 'Optional download' }
        $row = @($html.Split("`n") | Where-Object { $_.Contains('>' + [Net.WebUtility]::HtmlEncode($entry.name) + '</th>') })
        Assert-True ($row.Count -eq 1 -and $row[0].Contains("<td>$availability</td>") -and
            $row[0].Contains([Net.WebUtility]::HtmlEncode(([uri]$entry.source).AbsoluteUri)) -and
            $row[0].Contains([Net.WebUtility]::HtmlEncode(([uri]$entry.download).AbsoluteUri))) "Missing or mislabeled $($entry.id) links."
    }

    [IO.File]::WriteAllText($page.links, 'stale page')
    Assert-CacheRefusal $cache 'Stale required-only cache entry'
    Assert-True ([IO.File]::ReadAllText($page.links) -ceq 'stale page') 'Stale page was overwritten.'
    [IO.File]::WriteAllText($page.links, $html)
    $extra = Join-Path $cache 'other.exe'
    [IO.File]::WriteAllText($extra, 'inert')
    Assert-CacheRefusal $cache 'Unexpected or linked'
    [IO.File]::Delete($extra)
    [void][IO.Directory]::CreateDirectory((Join-Path $cache 'extra'))
    Assert-CacheRefusal $cache 'Unexpected or linked'
    if ($IsWindows) {
        $junction = Join-Path $testRoot 'link'
        [void](New-Item -ItemType Junction -Path $junction -Target $cache)
        try { Assert-CacheRefusal (Join-Path $junction 'child') 'Required-only cache paths cannot traverse' }
        finally { [IO.Directory]::Delete($junction) }
        Assert-True (-not [IO.Directory]::Exists((Join-Path $cache 'child'))) 'The cache followed a directory link.'
    }
    $partial = [IO.Directory]::CreateDirectory((Join-Path $testRoot 'partial')).FullName
    [IO.File]::WriteAllText((Join-Path $partial $required[0].file), 'invalid magic')
    Assert-CacheRefusal $partial 'Incomplete required-only cache'
    [IO.File]::WriteAllText((Join-Path $partial $required[1].file), 'MZ-inert')
    Assert-CacheRefusal $partial 'Downloaded .exe is not'
    [IO.File]::WriteAllText((Join-Path $partial $required[0].file), 'MZ-inert')
    Assert-CacheRefusal $partial 'A valid Microsoft Authenticode signature'
    Assert-True (@(Get-ChildItem -LiteralPath $partial -Force).Count -eq 2) 'Rejected payloads changed the directory.'

    # Optional read-only checks against the output of actual signed-payload preparation.
    if ($PreparedRoot) {
        $actual = Get-Content -LiteralPath (Join-Path $PreparedRoot 'manifest.json') -Raw | ConvertFrom-Json
        $names = @('manifest.json','Downloads.html','Install-CerebralPrerequisites.ps1','Cerebral.PrerequisiteDiscovery.ps1') + $required.file
        $files = @(Get-ChildItem -LiteralPath $PreparedRoot -Force)
        Assert-True ($files.Count -eq 6 -and -not @($files | Where-Object { $_.PSIsContainer -or $_.LinkType -or $_.Name -cnotin $names }).Count) 'Expected six ordinary cache files.'
        Assert-True ($actual.distribution -ceq 'required-only' -and $actual.architecture -ceq 'win-x64' -and
            $actual.contract -ceq $source.contract -and $actual.schemaVersion -eq $source.schemaVersion -and
            (ConvertTo-Json $actual.components -Depth 10) -ceq (ConvertTo-Json $required -Depth 10)) 'Unexpected public manifest.'
        Assert-True ([IO.File]::ReadAllText((Join-Path $PreparedRoot 'Downloads.html')) -ceq $html) 'Unexpected public reference page.'
        foreach ($file in $names[2..3]) {
            Assert-True ((Get-FileHash -LiteralPath (Join-Path $PreparedRoot $file)).Hash -ceq
                (Get-FileHash -LiteralPath (Join-Path $project "setup\$file")).Hash) "Stale $file"
        }
    }
    Write-Output "PASS $checks required-only prerequisite checks"
} finally {
    $resolved = [IO.Path]::GetFullPath($testRoot)
    if ([IO.Path]::GetDirectoryName($resolved) -ne [IO.Path]::GetTempPath().TrimEnd('\','/') -or
        [IO.Path]::GetFileName($resolved) -notlike 'Cerebral-Required-*') { throw 'Unexpected fixture root.' }
    [IO.Directory]::Delete($resolved, $true)
}
