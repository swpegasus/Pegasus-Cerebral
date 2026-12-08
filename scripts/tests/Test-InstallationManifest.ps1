$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot '..\Cerebral.InstallationManifest.psm1') -Force
$root = Join-Path ([IO.Path]::GetTempPath()) ('cerebral-manifest-fixture-' + [Guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory((Join-Path $root 'Support')) | Out-Null
try {
    [IO.File]::WriteAllText((Join-Path $root 'Support\example.txt'), 'fixture')
    [IO.File]::WriteAllText((Join-Path $root 'README.txt'), 'readme')
    [IO.File]::WriteAllText((Join-Path $root 'Cerebral-Setup.exe'), 'inert main entrypoint fixture')
    [IO.File]::WriteAllText((Join-Path $root 'Cerebral-Worker-Setup.exe'), 'inert Worker entrypoint fixture')
    $result = New-CerebralInstallationManifest -Root $root -ReleaseVersion 'test'
    if ($result.Files -ne 4 -or $result.Signed -or $result.DetachedSignatureSigned -isnot [bool] -or $result.DetachedSignatureSigned -or
        $null -ne $result.SignaturePath -or $null -ne $result.SignatureSha256) { throw 'Incorrect unsigned result.' }
    Assert-CerebralInstallationManifestInventory -Manifest $result
    $unexpectedSignature = Join-Path $root 'installation-manifest.p7s'
    [IO.File]::WriteAllBytes($unexpectedSignature, [byte[]]@(1))
    $refused = $false
    try { Assert-CerebralInstallationManifestInventory -Manifest $result } catch { $refused = $true }
    if (-not $refused) { throw 'Unsigned synthetic result claimed a bootstrap sidecar.' }
    [IO.File]::Delete($unexpectedSignature)
    Assert-CerebralInstallationManifestInventory -Manifest $result
    $line = [IO.File]::ReadAllLines($result.Path)[0]
    $prefix = '# CEREBRAL_INSTALLATION_MANIFEST_V1:'
    if (-not $line.StartsWith($prefix, [StringComparison]::Ordinal)) { throw 'Incorrect envelope.' }
    $json = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($line.Substring($prefix.Length))) | ConvertFrom-Json
    if (($json.PSObject.Properties.Name -join ',') -cne 'contract,version,releaseVersion,files,entrypoints' -or
        $json.contract -cne 'pegasus.cerebral.installation-kit' -or $json.version -ne 2 -or $json.releaseVersion -cne 'test' -or
        @($json.files).Count -ne 4 -or @($json.entrypoints).Count -ne 2 -or
        ($json.entrypoints[0].PSObject.Properties.Name -join ',') -cne 'role,path' -or
        ($json.entrypoints[1].PSObject.Properties.Name -join ',') -cne 'role,path' -or
        $json.entrypoints[0].role -cne 'main' -or $json.entrypoints[0].path -cne 'Cerebral-Setup.exe' -or
        $json.entrypoints[1].role -cne 'standalone-worker' -or $json.entrypoints[1].path -cne 'Cerebral-Worker-Setup.exe') { throw 'Incorrect v2 manifest contents.' }
    foreach ($entrypoint in $json.entrypoints) {
        if (@($json.files | Where-Object { $_.path -ceq $entrypoint.path }).Count -ne 1) { throw 'An entrypoint lacks one exact inventory row.' }
    }
    $supportRow = @($json.files | Where-Object { $_.path -ceq 'Support/example.txt' })
    if ($supportRow.Count -ne 1) { throw 'The support fixture lacks one inventory row.' }
    $hash = (Get-FileHash -LiteralPath (Join-Path $root 'Support\example.txt') -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($supportRow[0].sha256 -cne $hash -or $supportRow[0].bytes -ne 7) { throw 'Incorrect file identity.' }
    [IO.File]::WriteAllText((Join-Path $root 'Support\example.txt'), 'changed')
    $refused = $false
    try { Assert-CerebralInstallationManifestInventory -Manifest $result } catch { $refused = $true }
    if (-not $refused) { throw 'Changed staged payload was admitted before publication.' }
    if ((Get-FileHash -LiteralPath (Join-Path $root 'Support\example.txt') -Algorithm SHA256).Hash.ToLowerInvariant() -ceq $supportRow[0].sha256) { throw 'Tampering was not detectable.' }
    $refused = $false
    try { New-CerebralInstallationManifest -Root $root -ReleaseVersion 'test' | Out-Null } catch { $refused = $true }
    if (-not $refused) { throw 'Existing envelope was overwritten.' }
    $adsRoot = Join-Path $root 'ads-fixture'
    [IO.Directory]::CreateDirectory($adsRoot) | Out-Null
    $adsFile = Join-Path $adsRoot 'file.txt'
    [IO.File]::WriteAllText($adsFile, 'sample')
    Set-Content -LiteralPath $adsFile -Stream 'fixture' -Value 'alternate'
    $refused = $false
    try { New-CerebralInstallationManifest -Root $adsRoot -ReleaseVersion 'test' | Out-Null } catch { $refused = $true }
    if (-not $refused) { throw 'Alternate data stream was admitted.' }
    $partialRoot = Join-Path $root 'partial-sign-fixture'
    [IO.Directory]::CreateDirectory($partialRoot) | Out-Null
    $refused = $false
    try { New-CerebralInstallationManifest -Root $partialRoot -ReleaseVersion 'test' -SigningModule 'partial' | Out-Null } catch { $refused = $true }
    if (-not $refused -or (Test-Path -LiteralPath (Join-Path $partialRoot 'installation-manifest.ps1'))) { throw 'Partial signing configuration was admitted.' }
    $missingEntryRoot = Join-Path $root 'missing-entry-fixture'
    [IO.Directory]::CreateDirectory($missingEntryRoot) | Out-Null
    [IO.File]::WriteAllText((Join-Path $missingEntryRoot 'Cerebral-Setup.exe'), 'only one inert entrypoint')
    $refused = $false
    try { New-CerebralInstallationManifest -Root $missingEntryRoot -ReleaseVersion 'test' | Out-Null } catch { $refused = $true }
    if (-not $refused -or [IO.File]::Exists((Join-Path $missingEntryRoot 'installation-manifest.ps1'))) { throw 'A missing Worker entrypoint was admitted.' }

    # Version 2 signing is held before opening the staged root or signer.
    # Inert entrypoint names test the producer gate, not native outer admission.
    $signedRoot = Join-Path $root 'signed-fixture'
    [IO.Directory]::CreateDirectory($signedRoot) | Out-Null
    [IO.File]::WriteAllText((Join-Path $signedRoot 'Cerebral-Setup.exe'), 'inert main entrypoint fixture')
    [IO.File]::WriteAllText((Join-Path $signedRoot 'Cerebral-Worker-Setup.exe'), 'inert Worker entrypoint fixture')
    $refused = $false
    try {
        New-CerebralInstallationManifest -Root $signedRoot -ReleaseVersion 'fixture' `
            -SigningModule (Join-Path $root 'never-loaded.psm1') -SigningTrustBundleRoot $root `
            -PublisherThumbprint '00112233' | Out-Null
    } catch {
        if ($_.Exception.Message -cne 'Signed version 2 manifests require qualified native outer entrypoints; the inspector is not available.') { throw }
        $refused = $true
    }
    if (-not $refused -or [IO.File]::Exists((Join-Path $signedRoot 'installation-manifest.ps1')) -or
        [IO.File]::Exists((Join-Path $signedRoot 'installation-manifest.p7s'))) {
        throw 'The unqualified signed-v2 route created an envelope or sidecar.'
    }
    Write-Output 'PASS unsigned v2 ordered entrypoints/inventory, tamper and create-only checks; signed v2 refuses before signer or output effects (prior in-memory CMS positive route is unavailable at current source)'
} finally {
    if (-not $root.StartsWith([IO.Path]::GetTempPath(), [StringComparison]::OrdinalIgnoreCase) -or -not (Split-Path -Leaf $root).StartsWith('cerebral-manifest-fixture-')) { throw 'Unexpected fixture path.' }
    Remove-Item -LiteralPath $root -Recurse -Force
}
