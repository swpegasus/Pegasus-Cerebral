Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'Cerebral.ReleaseImage.ps1')

function Assert-CerebralInstallationCms {
    param([byte[]]$Content, [byte[]]$Signature, $RootCertificate, $Publisher)

    if ($Signature.Length -lt 1 -or $Signature.Length -gt 1MB) { throw 'Bootstrap signature must be 1 byte through 1 MiB.' }
    $cms = [Security.Cryptography.Pkcs.SignedCms]::new([Security.Cryptography.Pkcs.ContentInfo]::new($Content), $true)
    $cms.Decode($Signature)
    if (-not $cms.Detached -or $cms.SignerInfos.Count -ne 1 -or $cms.Certificates.Count -ne 2) { throw 'Bootstrap signature requires one detached signer and exactly two certificates.' }
    $signer = $cms.SignerInfos[0]
    if ($signer.CounterSignerInfos.Count -ne 0 -or $signer.DigestAlgorithm.Value -cne '2.16.840.1.101.3.4.2.1' -or
        $signer.SignatureAlgorithm.Value -notin @('1.2.840.113549.1.1.1', '1.2.840.113549.1.1.11') -or $null -eq $signer.Certificate -or
        [Convert]::ToBase64String($signer.Certificate.RawData) -cne [Convert]::ToBase64String($Publisher.RawData)) { throw 'Bootstrap signature is not the selected SHA256-RSA publisher.' }
    $expected = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    [void]$expected.Add([Convert]::ToBase64String($RootCertificate.RawData))
    [void]$expected.Add([Convert]::ToBase64String($Publisher.RawData))
    if ($expected.Count -ne 2) { throw 'Bootstrap root and publisher must be different certificates.' }
    foreach ($certificate in $cms.Certificates) {
        if (-not $expected.Remove([Convert]::ToBase64String($certificate.RawData))) { throw 'Bootstrap signature contains an unexpected certificate.' }
    }
    if ($expected.Count -ne 0) { throw 'Bootstrap signature is missing a selected certificate.' }
    # Read-PegasusTrustBundle admits the selected chain. This check proves the
    # detached signature over these exact bytes without changing Windows trust.
    $cms.CheckSignature($true)
}

function New-CerebralInstallationManifest {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$Root,
        [Parameter(Mandatory)][string]$ReleaseVersion,
        [string]$SigningModule,
        [string]$SigningTrustBundleRoot,
        [string]$PublisherThumbprint,
        [string]$Provider = 'Microsoft Software Key Storage Provider',
        [object]$MainInspection,
        [object]$WorkerInspection
    )
    $ErrorActionPreference = 'Stop'
    if ([string]::IsNullOrWhiteSpace($ReleaseVersion) -or $ReleaseVersion.Length -gt 256) { throw 'Invalid release version.' }
    $sign = @($SigningModule, $SigningTrustBundleRoot, $PublisherThumbprint | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }).Count
    if ($sign -ne 0 -and $sign -ne 3) { throw 'Signing module, trust bundle and publisher thumbprint must be supplied together.' }
    # Never authorize an executable from a saved object or a filename alone.
    if ($sign -eq 3) {
        if (-not ('Cerebral.NativeBootstrap.V1.NativeBootstrapInputs+PassiveCurrentOuterObservation' -as [type]) -or
            $MainInspection -isnot [Cerebral.NativeBootstrap.V1.NativeBootstrapInputs+PassiveCurrentOuterObservation] -or
            $WorkerInspection -isnot [Cerebral.NativeBootstrap.V1.NativeBootstrapInputs+PassiveCurrentOuterObservation]) {
            throw 'Signed version 2 manifests require live native Main and Worker inspections.'
        }
        $MainInspection.RequireCurrent()
        $WorkerInspection.RequireCurrent()
        if ($MainInspection.Profile -cne 'Main' -or $MainInspection.Machine -cne 'AMD64' -or
            $WorkerInspection.Profile -cne 'Worker' -or $WorkerInspection.Machine -cne 'I386' -or
            $MainInspection.ReleaseVersion -cne $ReleaseVersion -or $WorkerInspection.ReleaseVersion -cne $ReleaseVersion -or
            $MainInspection.ManagedVerifierSha256 -ceq $WorkerInspection.ManagedVerifierSha256) {
            throw 'The inspected native profiles or release do not match.'
        }
    }
    $rootPath = [IO.Path]::GetFullPath($Root).TrimEnd('\','/')
    $rootItem = Get-Item -LiteralPath $rootPath -Force -ErrorAction Stop
    if (-not $rootItem.PSIsContainer -or ($rootItem.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Kit root must be an ordinary directory.' }
    foreach ($stream in @(Get-Item -LiteralPath $rootPath -Stream * -ErrorAction Stop)) {
        if ($stream.Stream -ne ':$DATA') { throw 'Kit directories must not contain alternate data streams.' }
    }
    $envelope = Join-Path $rootPath 'installation-manifest.ps1'
    $signaturePath = Join-Path $rootPath 'installation-manifest.p7s'
    if ((Test-Path -LiteralPath $envelope) -or (Test-Path -LiteralPath $signaturePath)) { throw 'Installation manifest or bootstrap signature already exists.' }
    $items = [Collections.Generic.List[object]]::new()
    $names = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($entry in Get-ChildItem -LiteralPath $rootPath -Force -Recurse -ErrorAction Stop) {
        if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Kit contains a link or reparse point.' }
        $relative = [IO.Path]::GetRelativePath($rootPath, $entry.FullName).Replace('\','/')
        if ([IO.Path]::IsPathRooted($relative) -or $relative.Contains(':') -or @($relative.Split('/') | Where-Object { $_ -in @('', '.', '..') }).Count) { throw 'Invalid kit path.' }
        if (-not $names.Add($relative)) { throw 'Case-colliding kit paths.' }
        foreach ($stream in @(Get-Item -LiteralPath $entry.FullName -Stream * -ErrorAction Stop)) {
            if ($stream.Stream -ne ':$DATA') { throw 'Kit entries must not contain alternate data streams.' }
        }
        if ($entry.PSIsContainer) { continue }
        if ($relative -iin @('installation-manifest.ps1', 'installation-manifest.p7s')) { throw 'Reserved manifest path exists.' }
        if ($items.Count -ge 20000) { throw 'Kit exceeds the manifest file limit.' }
        $file = [IO.File]::Open($entry.FullName, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
        try {
            if ($sign -eq 3) {
                if ($entry.Extension -in '.pfx','.p12','.key' -or $entry.Name -match '^(Cerebral|Pegasus).+\.pdb$') {
                    throw 'The signed kit cannot contain private key files or product debug symbols.'
                }
                if ($entry.Name -match '^(Cerebral[.-]|PegasusCortex|Pegasus\.AgentOps).*\.(exe|dll)$' -or $entry.Name -ieq 'pao.exe') {
                    Assert-CerebralReleaseImage -Stream $file
                }
            }
            $length = $file.Length
            $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($file)).ToLowerInvariant()
            if ($file.Length -ne $length) { throw 'Kit file changed during hashing.' }
        } finally { $file.Dispose() }
        $items.Add([pscustomobject][ordered]@{ path=$relative; bytes=[long]$length; sha256=$hash })
    }
    $ordered = [object[]]$items.ToArray()
    [Array]::Sort($ordered, [Comparison[object]]{ param($a,$b) [StringComparer]::Ordinal.Compare($a.path,$b.path) })
    # The signed v2 payload grants only these two named native entrypoints. A
    # file row alone proves bytes; it does not authorize launching that file.
    $entrypoints = @(
        [ordered]@{ role='main'; path='Cerebral-Setup.exe' }
        [ordered]@{ role='standalone-worker'; path='Cerebral-Worker-Setup.exe' }
    )
    foreach ($entrypoint in $entrypoints) {
        if (@($ordered | Where-Object { $_.path -ceq $entrypoint.path }).Count -ne 1) {
            throw "The named installation entrypoint is missing from the inventory: $($entrypoint.path)"
        }
    }
    if ($sign -eq 3) {
        foreach ($inspection in @($MainInspection,$WorkerInspection)) {
            $inspection.RequireCurrent()
            $name = [IO.Path]::GetFileName($inspection.OuterPath)
            $row = $ordered | Where-Object path -CEQ $name
            if ($row.bytes -ne $inspection.Length -or $row.sha256 -cne $inspection.Sha256) {
                throw 'The installation inventory differs from the inspected native outer.'
            }
            $signature = Get-AuthenticodeSignature -LiteralPath $inspection.OuterPath
            if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Thumbprint -ine $PublisherThumbprint -or
                $signature.SignerCertificate.GetCertHashString('SHA256') -ine '337c1fe02f8d5a2735fa1ce5760694f4e396d6c517d28df922d1d23a67036fdf') {
                throw 'Both inspected installers must be signed by the pinned Cerebral publisher.'
            }
        }
    }
    $document = [ordered]@{ contract='pegasus.cerebral.installation-kit'; version=2; releaseVersion=$ReleaseVersion; files=@($ordered); entrypoints=$entrypoints }
    $json = $document | ConvertTo-Json -Depth 5 -Compress
    $bytes = [Text.UTF8Encoding]::new($false).GetBytes($json)
    if ($bytes.Length -gt 8MB) { throw 'Installation manifest exceeds 8 MiB.' }
    $line = '# CEREBRAL_INSTALLATION_MANIFEST_V1:' + [Convert]::ToBase64String($bytes)
    $signatureOutput = $null
    $cmsBytes = $null
    try {
        $output = [IO.File]::Open($envelope, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
        try {
            # Reserve BOTH create-only artifacts before either signing call.
            # A failed attempt keeps its partials for review, never overwrites or replays them.
            if ($sign -eq 3) { $signatureOutput = [IO.File]::Open($signaturePath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None) }
            $data = [Text.UTF8Encoding]::new($false).GetBytes($line + "`n"); $output.Write($data, 0, $data.Length)
        } finally { $output.Dispose() }
        if ($sign -eq 3) {
            Add-Type -AssemblyName System.Security.Cryptography.Pkcs
            Import-Module ([IO.Path]::GetFullPath($SigningModule)) -Force
            $trust = Read-PegasusTrustBundle -PackageRoot ([IO.Path]::GetFullPath($SigningTrustBundleRoot))
            if ($trust.Root.GetCertHashString('SHA256') -ine '5eeef174f585431c5651c307c8d78e5b097ed3f4755b0be488ed0fe80aec94c1') {
                throw 'The signing root does not match the bootstrap trust pin.'
            }
            $publisher = Get-PegasusStoreCertificate -Thumbprint $PublisherThumbprint -StoreLocation CurrentUser -Provider $Provider -RequirePrivateKey
            if ((ConvertTo-PegasusThumbprint $publisher.Thumbprint) -cne (ConvertTo-PegasusThumbprint $trust.Publisher.Thumbprint) -or
                [Convert]::ToBase64String($publisher.RawData) -cne [Convert]::ToBase64String($trust.Publisher.RawData)) { throw 'Publisher does not match the trust bundle.' }
            $rsa = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($publisher)
            try { if ($null -eq $rsa) { throw 'Bootstrap signing requires the selected RSA private key.' } } finally { if ($null -ne $rsa) { $rsa.Dispose() } }
            $signature = Set-AuthenticodeSignature -LiteralPath $envelope -Certificate $publisher -HashAlgorithm SHA256 -ErrorAction Stop
            if ($signature.Status -ne [Management.Automation.SignatureStatus]::Valid -or $null -eq $signature.SignerCertificate -or (ConvertTo-PegasusThumbprint $signature.SignerCertificate.Thumbprint) -cne (ConvertTo-PegasusThumbprint $publisher.Thumbprint)) { throw 'Manifest signing failed.' }
            $reader = [IO.StreamReader]::new($envelope, [Text.UTF8Encoding]::new($false, $true), $false)
            try {
                if ($reader.BaseStream.Length -gt 16MB) { throw 'Signed installation envelope exceeds 16 MiB.' }
                $firstLine = $reader.ReadLine()
            } finally { $reader.Dispose() }
            if ($firstLine -cne $line) { throw 'Signing changed the manifest data line.' }
            $prefix = [Text.Encoding]::ASCII.GetBytes('# CEREBRAL_INSTALLATION_MANIFEST_V1:')
            $signedBytes = [IO.File]::ReadAllBytes($envelope)
            for ($i = 0; $i -lt $prefix.Length; $i++) { if ($signedBytes[$i] -ne $prefix[$i]) { throw 'Signing changed the manifest byte prefix.' } }

            # This is the SAME decoded UTF8 JSON buffer used in the first line:
            # no newline, normalization or JSON reserialization enters the CMS content.
            $cms = [Security.Cryptography.Pkcs.SignedCms]::new([Security.Cryptography.Pkcs.ContentInfo]::new($bytes), $true)
            $cmsSigner = [Security.Cryptography.Pkcs.CmsSigner]::new([Security.Cryptography.Pkcs.SubjectIdentifierType]::IssuerAndSerialNumber, $publisher)
            $cmsSigner.DigestAlgorithm = [Security.Cryptography.Oid]::new('2.16.840.1.101.3.4.2.1')
            $cmsSigner.SignaturePadding = [Security.Cryptography.RSASignaturePadding]::Pkcs1
            $cmsSigner.IncludeOption = [Security.Cryptography.X509Certificates.X509IncludeOption]::EndCertOnly
            [void]$cmsSigner.Certificates.Add($trust.Root)
            $MainInspection.RequireCurrent()
            $WorkerInspection.RequireCurrent()
            $cms.ComputeSignature($cmsSigner, $true)
            $cmsBytes = $cms.Encode()
            Assert-CerebralInstallationCms -Content $bytes -Signature $cmsBytes -RootCertificate $trust.Root -Publisher $publisher
            $signatureOutput.Write($cmsBytes, 0, $cmsBytes.Length); $signatureOutput.Flush($true)
        }
    } finally { if ($null -ne $signatureOutput) { $signatureOutput.Dispose() } }
    $envelopeBytes = [IO.File]::ReadAllBytes($envelope)
    if ($envelopeBytes.Length -gt 16MB) { throw 'Signed installation envelope exceeds 16 MiB.' }
    return [pscustomobject]@{
        Path=$envelope; Files=$items.Count; Signed=($sign -eq 3)
        Inventory=@($ordered); EnvelopeSha256=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($envelopeBytes)).ToLowerInvariant()
        SignaturePath=$(if ($sign -eq 3) { $signaturePath } else { $null })
        SignatureSha256=$(if ($sign -eq 3) { [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($cmsBytes)).ToLowerInvariant() } else { $null })
        DetachedSignatureSigned=($sign -eq 3)
    }
}

function Assert-CerebralInstallationManifestInventory {
    [CmdletBinding()]
    param([Parameter(Mandatory)][psobject]$Manifest)

    $ErrorActionPreference = 'Stop'
    $envelope = [IO.Path]::GetFullPath([string]$Manifest.Path)
    if ([IO.Path]::GetFileName($envelope) -cne 'installation-manifest.ps1') { throw 'Unexpected installation manifest path.' }
    $rootPath = [IO.Path]::GetDirectoryName($envelope)
    $signaturePath = Join-Path $rootPath 'installation-manifest.p7s'
    $rootItem = Get-Item -LiteralPath $rootPath -Force -ErrorAction Stop
    if (-not $rootItem.PSIsContainer -or ($rootItem.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Kit root changed before publication.' }
    $expected = @($Manifest.Inventory)
    if ($expected.Count -ne [int]$Manifest.Files) { throw 'Manifest inventory count changed.' }
    $expectedByPath = [Collections.Generic.Dictionary[string, object]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($row in $expected) {
        if (-not $expectedByPath.TryAdd([string]$row.path, $row)) { throw 'Manifest inventory contains repeated paths.' }
    }
    $checkEnvelope = {
        $bytes = [IO.File]::ReadAllBytes($envelope)
        if ($bytes.Length -gt 16MB -or [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant() -cne $Manifest.EnvelopeSha256) {
            throw 'Signed installation manifest changed before publication.'
        }
        if ($Manifest.Signed) {
            if ([string]$Manifest.SignaturePath -cne $signaturePath -or $Manifest.DetachedSignatureSigned -isnot [bool] -or -not $Manifest.DetachedSignatureSigned) { throw 'Bootstrap signature qualification is missing.' }
            $file = [IO.File]::Open($signaturePath, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
            try {
                if ($file.Length -lt 1 -or $file.Length -gt 1MB -or [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($file)).ToLowerInvariant() -cne $Manifest.SignatureSha256) {
                    throw 'Bootstrap signature changed before publication.'
                }
            } finally { $file.Dispose() }
        } elseif ($Manifest.DetachedSignatureSigned -isnot [bool] -or $Manifest.DetachedSignatureSigned -or $null -ne $Manifest.SignaturePath -or $null -ne $Manifest.SignatureSha256 -or (Test-Path -LiteralPath $signaturePath)) {
            throw 'Unsigned synthetic manifest cannot claim bootstrap qualification.'
        }
    }
    & $checkEnvelope
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($stream in @(Get-Item -LiteralPath $rootPath -Stream * -ErrorAction Stop)) {
        if ($stream.Stream -ne ':$DATA') { throw 'Kit directory acquired an alternate data stream.' }
    }
    foreach ($entry in Get-ChildItem -LiteralPath $rootPath -Force -Recurse -ErrorAction Stop) {
        if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Kit acquired a link or reparse point.' }
        $relative = [IO.Path]::GetRelativePath($rootPath, $entry.FullName).Replace('\','/')
        if (-not $seen.Add($relative)) { throw 'Kit acquired a case-colliding path.' }
        foreach ($stream in @(Get-Item -LiteralPath $entry.FullName -Stream * -ErrorAction Stop)) {
            if ($stream.Stream -ne ':$DATA') { throw 'Kit entry acquired an alternate data stream.' }
        }
        if ($entry.PSIsContainer -or $relative -ceq 'installation-manifest.ps1' -or $relative -ceq 'installation-manifest.p7s') { continue }
        $row = $null
        if (-not $expectedByPath.TryGetValue($relative, [ref]$row)) { throw "Kit acquired an undeclared file: $relative" }
        $file = [IO.File]::Open($entry.FullName, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
        try {
            $length = $file.Length
            $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($file)).ToLowerInvariant()
            if ($file.Length -ne $length -or $length -ne [long]$row.bytes -or $hash -cne [string]$row.sha256) {
                throw "Kit payload changed before publication: $relative"
            }
        } finally { $file.Dispose() }
        [void]$expectedByPath.Remove($relative)
    }
    if ($expectedByPath.Count -ne 0) { throw 'Kit lost a declared file before publication.' }
    & $checkEnvelope
}

Export-ModuleMember -Function New-CerebralInstallationManifest, Assert-CerebralInstallationManifestInventory
