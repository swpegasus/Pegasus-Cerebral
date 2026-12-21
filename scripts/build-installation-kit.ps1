[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$DestinationRoot,
    [string]$DeployRoot = (Join-Path $PSScriptRoot '..\deploy'),
    [string]$PrerequisiteRoot = (Join-Path $PSScriptRoot '..\.runtime\prerequisites'),
    [switch]$ValidateOnly,
    [switch]$RequiredOnly,
    [string]$SigningModule,
    [string]$SigningTrustBundleRoot,
    [string]$PublisherThumbprint,
    [string]$SigningProvider = 'Microsoft Software Key Storage Provider',
    [string]$NativeWorkspace,
    [string]$MainVerifierSha256,
    [string]$WorkerVerifierSha256,
    [string]$CortexCompanionRoot
)

$ErrorActionPreference = 'Stop'
function Copy-CerebralComponentInbox {
    [CmdletBinding()]
    param([Parameter(Mandatory)][AllowEmptyCollection()][object[]]$Packages, [Parameter(Mandatory)][string]$Inbox)
    if ($Packages.Count -gt 64) { throw 'A component inbox batch accepts at most 64 archives.' }
    [long]$maximumFileBytes = 4GB
    [long]$maximumTotalBytes = 64GB
    [long]$totalBytes = 0
    $inboxPath = [IO.Path]::GetFullPath($Inbox)
    # The caller derives this sibling outside the signed root. It is data only.
    $chain = [Collections.Generic.Stack[string]]::new()
    $current = $inboxPath
    while ($current) { $chain.Push($current); $current = [IO.Path]::GetDirectoryName($current) }
    foreach ($path in $chain) {
        if (Test-Path -LiteralPath $path) {
            $item = Get-Item -LiteralPath $path -Force
            if (-not $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                throw "The component inbox ancestor must be a plain directory: $path"
            }
        }
    }
    [IO.Directory]::CreateDirectory($inboxPath) | Out-Null
    $created = Get-Item -LiteralPath $inboxPath -Force
    if (-not $created.PSIsContainer -or ($created.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'The component inbox is not a plain directory.' }
    foreach ($package in $Packages) {
        if ($package.Extension.ToLowerInvariant() -notin @('.cerebralplugin','.cerebralfeature')) { throw 'Unsupported component archive extension.' }
        $item = Get-Item -LiteralPath $package.FullName -Force
        if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw "Component archive must be a plain file: $($package.FullName)" }
        $input = [IO.File]::Open($package.FullName, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
        try {
            # Length comes from the actual retained stream, never FileInfo metadata.
            [long]$length = $input.Length
            if ($length -gt $maximumFileBytes) { throw 'A component archive exceeds the 4 GiB transport limit.' }
            # Check the remaining budget before addition so the aggregate cannot overflow.
            if ($length -gt $maximumTotalBytes - $totalBytes) { throw 'The component archive batch exceeds the 64 GiB transport limit.' }
            $totalBytes += $length
            $target = Join-Path $inboxPath $package.Name
            if (Test-Path -LiteralPath $target) {
                $targetItem = Get-Item -LiteralPath $target -Force
                if ($targetItem.PSIsContainer -or ($targetItem.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw "An inbox collision is not a plain archive: $target" }
                $existing = [IO.File]::Open($target, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
                try {
                    if ($existing.Length -ne $input.Length -or
                        [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($existing)) -cne
                        [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($input))) {
                        throw "The external inbox contains different bytes; preserve both and choose an explicit version/name: $target"
                    }
                } finally { $existing.Dispose() }
            } else {
                $partial = $target + '.' + [Guid]::NewGuid().ToString('N') + '.partial'
                try {
                    $output = [IO.File]::Open($partial, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
                    try { $input.CopyTo($output) } finally { $output.Dispose() }
                    [IO.File]::Move($partial, $target)
                } catch {
                    throw [IO.IOException]::new("Component transport failed; existing archives are preserved. Inspect any unfinished file at $partial", $_.Exception)
                }
            }
        } finally { $input.Dispose() }
    }
}

function Initialize-HostSqlitePackagingGate([string]$ProjectRoot) {
    if ('Cerebral.Worker.HostSqlitePackagingCohort' -as [type]) { throw 'A packaging cohort type was loaded before its fixed source admission.' }
    $sourceRows = @(
        @{ Path=(Join-Path $ProjectRoot 'src\Cerebral.Worker\HostSqliteProfileAdmission.cs'); Bytes=7997; Sha='8f51ddfb8c3d90b1522f2b3342be9b2ef5c171cd65f206e0a3fa943b56c58cbc' },
        @{ Path=(Join-Path $ProjectRoot 'src\Cerebral.Worker\HostPhysicalResourceCustody.cs'); Bytes=29664; Sha='c21236ed45a006da24e6fc9ced58a1a8f83492d8e1a7bc8942fd0c1c7f0df4b9' },
        @{ Path=(Join-Path $ProjectRoot 'src\Cerebral.Core\CanonicalLocalPathValidation.cs'); Bytes=1844; Sha='fa30535bc4779dba8e0ef4323df18e154a0695ef4f5e168c50429f00c7dbcdc1' }
    )
    $sourceStreams = [Collections.Generic.List[IO.FileStream]]::new()
    $primary = $null
    $cleanup = [Collections.Generic.List[Exception]]::new()
    try {
        foreach ($row in $sourceRows) {
            $item = Get-Item -LiteralPath $row.Path -Force -ErrorAction Stop
            if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                -not [string]::IsNullOrEmpty([string]$item.LinkType)) { throw 'A packaging admission source is not an ordinary file.' }
            $sourceInput = [IO.FileStream]::new($row.Path,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
            $sourceStreams.Add($sourceInput)
            if ($sourceInput.Length -ne $row.Bytes -or
                [Convert]::ToHexStringLower([Security.Cryptography.SHA256]::HashData($sourceInput)) -cne $row.Sha) {
                throw 'A shared packaging admission source differs from its fixed bytes.'
            }
            $sourceInput.Position = 0
        }
        $usingLines = [Collections.Generic.SortedSet[string]]::new([StringComparer]::Ordinal)
        $compilerBodies = [Collections.Generic.List[string]]::new()
        $expectedNamespaces = @('Cerebral.Worker','Cerebral.Worker','Cerebral.Core')
        $strictUtf8 = [Text.UTF8Encoding]::new($false,$true)
        foreach ($index in 0..2) {
            $sourceInput = $sourceStreams[$index]
            $sourceInput.Position = 0
            $originalBytes = [byte[]]::new([int]$sourceInput.Length)
            $sourceInput.ReadExactly($originalBytes)
            $sourceInput.Position = 0
            $sourceText = $strictUtf8.GetString($originalBytes)
            if ([Convert]::ToHexString($originalBytes) -cne [Convert]::ToHexString($strictUtf8.GetBytes($sourceText))) {
                throw 'A held packaging source failed strict UTF-8 roundtrip.'
            }
            $header = [regex]::Match($sourceText,
                '\A(?<imports>(?:using [A-Za-z][A-Za-z0-9_.]*;\n)+)\nnamespace (?<space>Cerebral.Worker|Cerebral.Core);\n\n(?<body>[\s\S]*)\z')
            if (-not $header.Success -or $header.Groups['space'].Value -cne $expectedNamespaces[$index] -or
                -not $header.Groups['body'].Value.EndsWith("`n",[StringComparison]::Ordinal)) {
                throw 'A fixed file-scoped source header differs from its checked form.'
            }
            foreach ($line in $header.Groups['imports'].Value.Split([char]10)) {
                if ($line.Length) { $null = $usingLines.Add($line) }
            }
            $compilerBodies.Add(('namespace ' + $expectedNamespaces[$index] + " {`n" + $header.Groups['body'].Value + "}`n"))
        }
        $wrapperSource = @'
namespace Cerebral.Worker {
public sealed class HostSqlitePackagingCohort : IDisposable {
    private static readonly object FailureGate = new();
    private static readonly List<IDisposable> Unresolved = new();
    private readonly List<IDisposable> acquired;
    private readonly List<HostPhysicalResourceCustody> custody;
    private readonly List<FileStream> streams;
    private readonly HostSqliteProfileAdmission.ProfileRows profile;
    private readonly byte[] manifestBytes;
    private bool disposed;
    private HostSqlitePackagingCohort(List<IDisposable> acquired, List<HostPhysicalResourceCustody> custody,
        List<FileStream> streams, HostSqliteProfileAdmission.ProfileRows profile, byte[] manifestBytes)
    { this.acquired=acquired; this.custody=custody; this.streams=streams; this.profile=profile; this.manifestBytes=manifestBytes; }
    public static HostSqlitePackagingCohort Open(string root, string targetRid) {
        if (targetRid != "win-x64" || string.IsNullOrWhiteSpace(root) ||
            !Path.IsPathFullyQualified(root) || Path.GetFullPath(root) != root)
            throw new InvalidDataException("A fixed canonical x64 Worker payload root is required.");
        var acquired=new List<IDisposable>(); var custody=new List<HostPhysicalResourceCustody>();
        var streams=new List<FileStream>();
        try {
            FileStream Hold(string path) {
                var native=HostPhysicalResourceCustody.OpenExistingFile(path);
                acquired.Add(native); custody.Add(native);
                var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
                acquired.Add(stream); streams.Add(stream);
                native.RequireHeld(); return stream;
            }
            var manifest=Hold(Path.Combine(root,HostSqliteProfileAdmission.FileName));
            if (manifest.Length is < 1 or > 16384) throw new InvalidDataException("Profile length differs.");
            var bytes=new byte[checked((int)manifest.Length)]; manifest.ReadExactly(bytes); manifest.Position=0;
            var profile=HostSqliteProfileAdmission.Parse(bytes,targetRid);
            foreach(var row in profile.Managed.Append(profile.Native)) {
                var path=Path.Combine(root,row.RelativePath.Replace('/',Path.DirectorySeparatorChar));
                var file=Hold(path); HostSqliteProfileAdmission.Verify(row,file);
            }
            var result=new HostSqlitePackagingCohort(acquired,custody,streams,profile,bytes);
            result.RequireCurrent(); return result;
        } catch(Exception primary) {
            var errors=new List<Exception>{primary};
            for(int i=acquired.Count-1;i>=0;i--) try { acquired[i].Dispose(); }
                catch(Exception error) { errors.Add(error); lock(FailureGate) Unresolved.Add(acquired[i]); }
            if(errors.Count>1) throw new AggregateException("Packaging cohort admission and release failed.",errors);
            throw;
        }
    }
    public void RequireCurrent() {
        if(disposed || streams.Count!=6 || custody.Count!=6) throw new InvalidOperationException("Packaging cohort custody is unavailable.");
        for(int i=0;i<6;i++) custody[i].RequireHeld();
        var manifest=streams[0]; manifest.Position=0;
        if(manifest.Length!=manifestBytes.Length ||
            !SHA256.HashData(manifest).SequenceEqual(SHA256.HashData(manifestBytes)))
            throw new InvalidDataException("The held SQLite profile changed.");
        manifest.Position=0;
        int index=1;
        foreach(var row in profile.Managed.Append(profile.Native))
            HostSqliteProfileAdmission.Verify(row,streams[index++]);
    }
    public void Dispose() {
        if(disposed) return;
        var errors=new List<Exception>();
        for(int i=acquired.Count-1;i>=0;i--) try { acquired[i].Dispose(); }
            catch(Exception error) { errors.Add(error); lock(FailureGate) Unresolved.Add(acquired[i]); }
        disposed=true;
        if(errors.Count>0) throw new AggregateException("Packaging cohort release failed.",errors);
    }
}
}
'@
        $imports = [Collections.Generic.List[string]]::new()
        foreach ($line in $usingLines) { $imports.Add($line) }
        $compilerText = "#nullable enable`n" + [string]::Join("`n",$imports.ToArray()) + "`n`n" +
            [string]::Join("`n",$compilerBodies.ToArray()) + "`n" + $wrapperSource
        Add-Type -TypeDefinition $compilerText -ErrorAction Stop
        foreach ($index in 0..2) {
            $sourceInput = $sourceStreams[$index];$sourceInput.Position=0
            if ($sourceInput.Length -ne $sourceRows[$index].Bytes -or
                [Convert]::ToHexStringLower([Security.Cryptography.SHA256]::HashData($sourceInput)) -cne $sourceRows[$index].Sha) {
                throw 'A shared packaging admission source changed during compilation.'
            }
        }
    } catch { $primary=$_.Exception }
    finally {
        foreach ($sourceInput in $sourceStreams) { try { $sourceInput.Dispose() } catch { $cleanup.Add($_.Exception) } }
    }
    if ($null -ne $primary -or $cleanup.Count) {
        $errors=[Collections.Generic.List[Exception]]::new()
        if ($null -ne $primary) { $errors.Add($primary) }
        foreach ($error in $cleanup) { $errors.Add($error) }
        throw [AggregateException]::new('Packaging admission compilation or cleanup failed.',$errors)
    }
}
function Assert-HostSqlitePackagingRoot([string]$Root) {
    $cohort=$null;$primary=$null;$cleanup=$null
    try {
        $cohort=[Cerebral.Worker.HostSqlitePackagingCohort]::Open($Root,'win-x64')
        $cohort.RequireCurrent()
    } catch { $primary=$_.Exception }
    finally { if ($null -ne $cohort) { try { $cohort.Dispose() } catch { $cleanup=$_.Exception } } }
    if ($null -ne $primary -or $null -ne $cleanup) {
        $errors=[Collections.Generic.List[Exception]]::new()
        if ($null -ne $primary) { $errors.Add($primary) }
        if ($null -ne $cleanup) { $errors.Add($cleanup) }
        throw [AggregateException]::new('A fixed x64 SQLite payload or its release differs.',$errors)
    }
}
function Invoke-HostSqlitePackagingCopy([string]$Source,[string]$Destination,[scriptblock]$Copy) {
    $sourceCohort=$null;$destinationCohort=$null;$primary=$null
    $cleanup=[Collections.Generic.List[Exception]]::new();$result=$null
    try {
        $sourceCohort=[Cerebral.Worker.HostSqlitePackagingCohort]::Open($Source,'win-x64')
        $sourceCohort.RequireCurrent()
        $result=& $Copy
        $destinationCohort=[Cerebral.Worker.HostSqlitePackagingCohort]::Open($Destination,'win-x64')
        $sourceCohort.RequireCurrent();$destinationCohort.RequireCurrent()
    } catch { $primary=$_.Exception }
    finally {
        if ($null -ne $destinationCohort) { try { $destinationCohort.Dispose() } catch { $cleanup.Add($_.Exception) } }
        if ($null -ne $sourceCohort) { try { $sourceCohort.Dispose() } catch { $cleanup.Add($_.Exception) } }
    }
    if ($null -ne $primary -or $cleanup.Count) {
        $errors=[Collections.Generic.List[Exception]]::new()
        if ($null -ne $primary) { $errors.Add($primary) }
        foreach ($error in $cleanup) { $errors.Add($error) }
        throw [AggregateException]::new('Fixed x64 SQLite payload copying or release failed.',$errors)
    }
    return $result
}
# Bind both final executables and their embedded resources to this synchronous
# operation. A serialized inspection cannot authorize a later signing pass.
function Assert-CerebralFinalNativeOuterPair {
    param(
        [Parameter(Mandatory)][string]$FinalWorkspace,
        [Parameter(Mandatory)][string]$MainManagedVerifier,
        [Parameter(Mandatory)][long]$MainVerifierLength,
        [Parameter(Mandatory)][string]$MainVerifierSha256,
        [Parameter(Mandatory)][string]$WorkerManagedVerifier,
        [Parameter(Mandatory)][long]$WorkerVerifierLength,
        [Parameter(Mandatory)][string]$WorkerVerifierSha256,
        [Parameter(Mandatory)][string]$ReleaseVersion,
        [Parameter(Mandatory)][string]$DeployDirectory,
        [Parameter(Mandatory)][string]$StagingDirectory,
        [Parameter(Mandatory)][scriptblock]$WithinHeldPair
    )
    if (-not ('Cerebral.NativeBootstrap.V1.NativeBootstrapInputs' -as [type]) -or
        -not ('Pegasus.SharedInstallerPublication.V1.DirectoryIdentityLease' -as [type]) -or
        $ReleaseVersion -cnotmatch '^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$') {
        throw 'The fixed native inspection types and release must be admitted by the reviewed caller.'
    }
    foreach ($value in @($MainVerifierSha256,$WorkerVerifierSha256)) {
        if ($value -cnotmatch '^[0-9a-f]{64}$') { throw 'Both exact managed verifier digests are required.' }
    }
    foreach ($path in @($FinalWorkspace,$MainManagedVerifier,$WorkerManagedVerifier,$DeployDirectory,$StagingDirectory)) {
        if (-not [IO.Path]::IsPathFullyQualified($path) -or [IO.Path]::GetFullPath($path) -cne $path) {
            throw 'Native pair inspection requires canonical absolute paths.'
        }
    }
    if ($DeployDirectory.Equals($StagingDirectory,[StringComparison]::OrdinalIgnoreCase) -or
        $FinalWorkspace.Equals($DeployDirectory,[StringComparison]::OrdinalIgnoreCase) -or
        $FinalWorkspace.Equals($StagingDirectory,[StringComparison]::OrdinalIgnoreCase)) {
        throw 'The final workspace, deploy source and stage must be distinct.'
    }
    $names = @('Cerebral-Setup.exe','Cerebral-Worker-Setup.exe')
    $leases = [Collections.Generic.List[IDisposable]]::new()
    $leasePaths = [Collections.Generic.List[string]]::new()
    $streams = [Collections.Generic.List[IO.FileStream]]::new()
    $primary = $null; $cleanup = [Collections.Generic.List[Exception]]::new()
    function Hold-NativePairChain([string]$path) {
        $stack = [Collections.Generic.Stack[string]]::new()
        for ($cursor=$path; $null -ne $cursor; $cursor=[IO.Path]::GetDirectoryName($cursor)) { $stack.Push($cursor) }
        foreach ($part in $stack) {
            $leases.Add([Pegasus.SharedInstallerPublication.V1.DirectoryIdentityLease]::Open($part,$true))
            $leasePaths.Add($part)
        }
    }
    function Hold-NativePairFile([string]$path) {
        $item = Get-Item -LiteralPath $path -Force -ErrorAction Stop
        if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'A native pair input is not an ordinary file.'
        }
        $stream = [IO.File]::Open($path,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
        $streams.Add($stream)
        $afterOpen = Get-Item -LiteralPath $path -Force -ErrorAction Stop
        if ($afterOpen.PSIsContainer -or ($afterOpen.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'A native pair input changed to a link during admission.'
        }
        if ($stream.Length -lt 1 -or $stream.Length -gt 512MB) { throw 'A native pair input exceeds its bound.' }
        return $stream
    }
    function Hold-StagedPair {
        Hold-NativePairChain $StagingDirectory
        for ($index=0;$index -lt 2;$index++) {
            $staged = Hold-NativePairFile (Join-Path $StagingDirectory $names[$index])
            if ($staged.Length -ne $deployLength[$index] -or
                (NativePairSha $staged) -cne $deploySha[$index]) {
                throw 'A staged final outer differs from the held deploy source.'
            }
        }
    }
    function NativePairSha([IO.FileStream]$stream) {
        $stream.Position=0
        return [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)).ToLowerInvariant()
    }
    try {
        Hold-NativePairChain $DeployDirectory
        Hold-NativePairChain ([IO.Path]::GetDirectoryName($StagingDirectory))
        $deploy = @(
            (Hold-NativePairFile (Join-Path $DeployDirectory $names[0])),
            (Hold-NativePairFile (Join-Path $DeployDirectory $names[1]))
        )
        $deployLength = @($deploy[0].Length,$deploy[1].Length)
        $deploySha = @((NativePairSha $deploy[0]),(NativePairSha $deploy[1]))
        [Cerebral.NativeBootstrap.V1.NativeBootstrapInputs]::WithPassiveCurrentOuterInspection(
            'Main',$FinalWorkspace,$MainManagedVerifier,$ReleaseVersion,$MainVerifierLength,$MainVerifierSha256,
            [Action[Cerebral.NativeBootstrap.V1.NativeBootstrapInputs+PassiveCurrentOuterObservation]]{
                param($main)
                $main.RequireCurrent()
                if ($main.Profile -cne 'Main' -or $main.Machine -cne 'AMD64' -or
                    $main.Length -ne $deployLength[0] -or $main.Sha256 -cne $deploySha[0]) {
                    throw 'The held Main final outer differs from the deploy source.'
                }
                [Cerebral.NativeBootstrap.V1.NativeBootstrapInputs]::WithPassiveCurrentOuterInspection(
                    'Worker',$FinalWorkspace,$WorkerManagedVerifier,$ReleaseVersion,$WorkerVerifierLength,$WorkerVerifierSha256,
                    [Action[Cerebral.NativeBootstrap.V1.NativeBootstrapInputs+PassiveCurrentOuterObservation]]{
                        param($worker)
                        $main.RequireCurrent(); $worker.RequireCurrent()
                        if ($worker.Profile -cne 'Worker' -or $worker.Machine -cne 'I386' -or
                            $worker.Length -ne $deployLength[1] -or $worker.Sha256 -cne $deploySha[1]) {
                            throw 'The held Worker final outer differs from the deploy source.'
                        }
                        # Release signing receives an existing stage. Pin its
                        # files through the callback. A copy-only caller may
                        # create a fresh stage inside the callback instead.
                        $alreadyStaged = Test-Path -LiteralPath $StagingDirectory
                        if ($alreadyStaged) { Hold-StagedPair }
                        $null = & $WithinHeldPair $main $worker
                        $main.RequireCurrent(); $worker.RequireCurrent()
                        if (-not $alreadyStaged) { Hold-StagedPair }
                        $main.RequireCurrent(); $worker.RequireCurrent()
                    })
                $main.RequireCurrent()
            })
        for ($index=0;$index -lt 2;$index++) {
            if ($deploy[$index].Length -ne $deployLength[$index] -or
                (NativePairSha $deploy[$index]) -cne $deploySha[$index]) {
                throw 'The held final outer changed after pair inspection.'
            }
        }
        for ($index=0;$index -lt $leases.Count;$index++) { $leases[$index].AssertAt($leasePaths[$index]) }
    } catch { $primary = $_.Exception }
    finally {
        foreach ($stream in $streams) { try { $stream.Dispose() } catch { $cleanup.Add($_.Exception) } }
        for ($index=$leases.Count-1;$index -ge 0;$index--) {
            try { $leases[$index].Dispose() } catch { $cleanup.Add($_.Exception) }
        }
    }
    if ($null -ne $primary -or $cleanup.Count -ne 0) {
        $failures = [Collections.Generic.List[Exception]]::new()
        if ($null -ne $primary) { $failures.Add($primary) }
        foreach ($failure in $cleanup) { $failures.Add($failure) }
        throw [AggregateException]::new('Final native pair inspection or release failed.', $failures)
    }
}

$signingInputs = @($SigningModule, $SigningTrustBundleRoot, $PublisherThumbprint)
if (-not $ValidateOnly -and @($signingInputs | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }).Count -ne 3) {
    throw 'Publishing an installation kit requires the signing module, trust bundle and publisher thumbprint together.'
}
if (-not $ValidateOnly) {
    if (-not $NativeWorkspace -or -not [IO.Path]::IsPathFullyQualified($NativeWorkspace) -or
        $MainVerifierSha256 -cnotmatch '^[0-9a-f]{64}$' -or $WorkerVerifierSha256 -cnotmatch '^[0-9a-f]{64}$' -or
        $MainVerifierSha256 -ceq $WorkerVerifierSha256) {
        throw 'The two native outer entrypoints and their embedded bootstrap resources must be qualified before a version 2 installation kit can be staged or signed.'
    }
    if (-not $CortexCompanionRoot) { throw 'A verified signed Cortex companion is required for publication.' }
    Add-Type -LiteralPath @((Join-Path $PSScriptRoot '..\tools\SharedInstallerPublication\v1\Pegasus.DirectoryIdentity.cs'),
        (Join-Path $PSScriptRoot 'Cerebral.NativeBootstrapInputs.cs'))
}
$kitModule = Join-Path $PSScriptRoot 'Cerebral.InstallationKit.psm1'
$behaviorPackModule = Join-Path $PSScriptRoot 'Cerebral.CortexBehaviorPacks.psm1'
$payloadReuseModule = Join-Path $PSScriptRoot '..\setup\Cerebral.PayloadReuse.psm1'
Import-Module $kitModule -Force
Import-Module $behaviorPackModule -Force
Import-Module $payloadReuseModule -Force
Import-Module ([IO.Path]::GetFullPath([IO.Path]::Combine($PSScriptRoot, '..', 'setup', 'Cerebral.DesktopPluginPackage.psm1'))) -Force
Import-Module (Join-Path $PSScriptRoot 'Cerebral.InstallationManifest.psm1') -Force
$DeployRoot = [IO.Path]::GetFullPath($DeployRoot)
$DestinationRoot = [IO.Path]::GetFullPath($DestinationRoot)
$destinationParent = [IO.Path]::GetDirectoryName($DestinationRoot)
$componentInbox = [IO.Path]::GetFullPath((Join-Path $destinationParent 'Plugins'))
if ($DestinationRoot.Equals($componentInbox, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'DestinationRoot must be the immutable core kit, separate from its sibling Plugins inbox.'
}
if ([string]::IsNullOrWhiteSpace($destinationParent) -or $DestinationRoot -eq [IO.Path]::GetPathRoot($DestinationRoot)) {
    throw 'DestinationRoot must be a named kit folder, not a drive root.'
}
$installer = Join-Path $DeployRoot 'Cerebral-Setup.exe'
$workerInstaller = Join-Path $DeployRoot 'Cerebral-Worker-Setup.exe'
$workerRoot = Join-Path $DeployRoot 'Workers'
$modelRoot = Join-Path $DeployRoot 'Models'
$pluginRoot = Join-Path $DeployRoot 'Plugins'
$featureRoot = Join-Path $DeployRoot 'Features'
$coreRoot = Join-Path $DeployRoot 'win-x64'
$cortexRoot = Join-Path $DeployRoot 'Pegasus-Cortex-Setup'
if ($PSBoundParameters.ContainsKey('CortexCompanionRoot')) {
    if (-not [IO.Path]::IsPathFullyQualified($CortexCompanionRoot)) {
        throw 'CortexCompanionRoot must be the absolute directory of the original signed Cortex release.'
    }
    if ([string]::IsNullOrWhiteSpace($SigningModule)) {
        throw 'Supply the reviewed Pegasus signing module to verify the original Cortex companion.'
    }
    $cortexRoot = [IO.Path]::GetFullPath($CortexCompanionRoot)
    $admittedCortex = Get-CerebralCortexCompanion -Path $cortexRoot -SigningModule $SigningModule
}
Initialize-HostSqlitePackagingGate ([IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..')))
Assert-HostSqlitePackagingRoot $coreRoot
Assert-HostSqlitePackagingRoot (Join-Path $workerRoot 'win-x64')
$behaviorPackRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\setup\BehaviorPacks'))
$PrerequisiteRoot = [IO.Path]::GetFullPath($PrerequisiteRoot)
$supportScripts = @(
    [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\setup\Install-CerebralPluginResources.ps1'))
    [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\setup\Install-CerebralFeature.ps1'))
    [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\setup\Cache-CerebralInstallationSource.ps1'))
    [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\setup\Install-CerebralCore.ps1'))
    [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\setup\Install-CerebralWorker.ps1'))
    [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\setup\Register-CerebralOwnerPipe.ps1'))
    [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\setup\Register-CerebralUserWorker.ps1'))
    [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\setup\Get-CerebralInstallerState.ps1'))
    [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\setup\Cerebral.PayloadReuse.psm1'))
    [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\setup\Cerebral.DesktopPluginPackage.psm1'))
)
if ($RequiredOnly) {
    $notices = @(& (Join-Path $PSScriptRoot 'prepare-runtime-notices.ps1') -VerifyOnly)
    if ($notices.Count -eq 0) { throw 'Missing verified runtime notices.' }
    $supportScripts += [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\LICENSE'))
    $supportScripts += [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\setup\Cerebral-Distribution.txt'))
    $supportScripts += $notices
}
if (-not (Test-Path -LiteralPath $installer -PathType Leaf)) { throw "Missing Cerebral installer: $installer" }
if (-not (Test-Path -LiteralPath $workerInstaller -PathType Leaf)) { throw "Missing standalone Worker installer: $workerInstaller" }
if (-not (Test-Path -LiteralPath (Join-Path $cortexRoot 'PegasusCortexInstaller.exe') -PathType Leaf)) {
    throw "Missing canonical Cortex prerequisite companion: $cortexRoot"
}
if (Test-Path -LiteralPath (Join-Path $workerRoot 'win-x86')) {
    throw 'Windows x86 standalone Worker payload is unsupported. Prepare a new deployment source containing only supported Worker runtimes.'
}
foreach ($runtime in @('win-x64','win-arm64')) {
    foreach ($required in @('Cerebral.Worker.exe','Cerebral.Worker.dll','Cerebral.Core.dll')) {
        $path = Join-Path $workerRoot "$runtime\$required"
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Missing $runtime standalone Worker payload: $path" }
    }
}
foreach ($required in @('linux-arm64\Worker\Cerebral.Worker','linux-arm64\install-linux.sh')) {
    $path = Join-Path $workerRoot $required
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Missing optional Linux ARM64 Worker payload: $path" }
}
foreach ($application in @(
    'Cerebral.Worker',
    'Cerebral.Integrator',
    'Cerebral.Orchestrator'
)) {
    foreach ($extension in @('.exe', '.dll')) {
        $relative = $application + $extension
        if (-not (Test-Path -LiteralPath (Join-Path $coreRoot $relative) -PathType Leaf)) {
            throw "Missing Cerebral core application payload: $relative"
        }
    }
}
$corePayloadFiles = @(Get-ChildItem -LiteralPath $coreRoot -File -Recurse | Where-Object {
    $relative = [IO.Path]::GetRelativePath($coreRoot, $_.FullName).Replace('\','/')
    $relative -notmatch '^Plugins/(Service|Desktop)/[^/]+/'
})
# Refuse stale bundled code instead of stripping it from a core payload.
foreach ($relative in @('Plugins\Service','Plugins\Desktop')) {
    if (Test-Path -LiteralPath (Join-Path $coreRoot $relative)) {
        throw "The core source contains component generations: $relative. Rebuild the core without bundled plugins."
    }
}
$models = @(Get-ChildItem -LiteralPath $modelRoot -File -Filter '*.CerebralLLM' -ErrorAction Stop | Sort-Object Name)
# Prebuilt archives are data inputs, never produced or pruned by a core build.
$plugins = @()
$features = @()
if (Test-Path -LiteralPath $pluginRoot -PathType Container) {
    $plugins = @(Get-ChildItem -LiteralPath $pluginRoot -File -Filter '*.CerebralPlugin' | Sort-Object Name)
    $features += @(Get-ChildItem -LiteralPath $pluginRoot -File -Filter '*.CerebralFeature' | Sort-Object Name)
}
# Preserve compatibility with the old separate producer output; do not move it.
if (Test-Path -LiteralPath $featureRoot -PathType Container) {
    $features += @(Get-ChildItem -LiteralPath $featureRoot -File -Filter '*.CerebralFeature' | Sort-Object Name)
}
if ($models.Count -eq 0) { throw 'The kit requires at least one .CerebralLLM package.' }
Add-Type -AssemblyName System.IO.Compression
function Assert-PublicStarter([IO.Compression.ZipArchive]$Archive) {
    # The notices describe these exact two upstream files. Verify the contents,
    # so repacking the same files with different ZIP timestamps remains possible.
    $expected = @{
        'model.gguf'     = @(6577841376L, 'dc2a39aef291f91a9116ad214058da0d86eb648743a124bd8c333787c4b9c91c')
        'projector.gguf' = @(921705024L, '853698ce7aa6c7ba732478bad280240969ddf7b0fcbf93900046f63903a83383')
    }
    $manifest = $Archive.GetEntry('manifest.json')
    if ($Archive.Entries.Count -ne 3 -or !$manifest -or $manifest.Length -gt 64KB) {
        throw 'Review the starter model inventory before publishing.'
    }
    foreach ($name in $expected.Keys) {
        $entry = $Archive.GetEntry($name)
        if (!$entry -or $entry.Length -ne $expected[$name][0]) { throw "Unexpected starter model member $name" }
        $contents = $entry.Open()
        try { $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($contents)) }
        finally { $contents.Dispose() }
        if ($digest -ine $expected[$name][1]) { throw "Starter model differs from the published checksum for $name" }
    }
}
if ($RequiredOnly -and ($models.Count -ne 1 -or $models[0].Name -cne 'Pegasus-Cerebral-Starter.CerebralLLM' -or
    @(Get-ChildItem -LiteralPath $modelRoot -Force).Count -ne 1)) { throw 'Unexpected public model inventory.' }
function Assert-ModelPackage([string]$Path) {
    $stream = [IO.File]::OpenRead($Path)
    try {
        $archive = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Read, $false)
        try {
            if ($RequiredOnly) { Assert-PublicStarter $archive }
            $manifestEntry = $archive.GetEntry('manifest.json')
            $weights = $archive.GetEntry('model.gguf')
            if ($null -eq $manifestEntry -or $null -eq $weights -or $weights.Length -le 0) { throw "Model package lacks manifest.json or model.gguf: $Path" }
            $reader = [IO.StreamReader]::new($manifestEntry.Open())
            try { $package = $reader.ReadToEnd() | ConvertFrom-Json } finally { $reader.Dispose() }
            if ($RequiredOnly) {
                $authored = Get-Content -LiteralPath (Join-Path $PSScriptRoot '..\setup\starter-model.json') -Raw | ConvertFrom-Json
                if (($package | ConvertTo-Json -Compress -Depth 16) -cne ($authored | ConvertTo-Json -Compress -Depth 16)) {
                    throw 'The public starter manifest differs from the source configuration.'
                }
            }
            if ($package.contract -cne 'pegasus.cerebral.model' -or $package.version -notin @(1, 2)) { throw "Unsupported model package contract: $Path" }
            if ($package.version -eq 2 -and ($package.model.visionProjectorPath -cne 'projector.gguf' -or $null -eq $archive.GetEntry('projector.gguf') -or $archive.GetEntry('projector.gguf').Length -le 0)) {
                throw "Version 2 model package lacks its fixed projector.gguf component: $Path"
            }
        } finally { $archive.Dispose() }
    } finally { $stream.Dispose() }
}
foreach ($model in $models) { Assert-ModelPackage $model.FullName }
# Package files are transport data only. Ordinary Configuration admits selected bytes.
# Never choose an installed generation from an inventory or an outer filename.
$componentPackages = @($plugins) + @($features)
$packageNames = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($package in $componentPackages) {
    if (($package.Attributes -band [IO.FileAttributes]::ReparsePoint) -or -not $packageNames.Add($package.Name)) {
        throw "Component package names must be ordinary and unique across inputs: $($package.Name)"
    }
}
$behaviorPacks = @(Get-CerebralBehaviorPackInventory -Root $behaviorPackRoot)
foreach ($required in $supportScripts) {
    if (-not (Test-Path -LiteralPath $required -PathType Leaf)) { throw "Installation support script is missing: $required" }
}
$prerequisiteManifest = Join-Path $PrerequisiteRoot 'manifest.json'
foreach ($file in 'Install-CerebralPrerequisites.ps1','Cerebral.PrerequisiteDiscovery.ps1') {
    $cached = Join-Path $PrerequisiteRoot $file
    $authored = Join-Path $PSScriptRoot "..\setup\$file"
    if (-not (Test-Path -LiteralPath $cached -PathType Leaf) -or
        (Get-FileHash -LiteralPath $cached).Hash -ne (Get-FileHash -LiteralPath $authored).Hash) {
        throw "Refresh the prerequisite cache before packaging. Missing or stale $file."
    }
}
$prerequisiteDownloads = Join-Path $PrerequisiteRoot 'Downloads.html'
foreach ($required in @($prerequisiteManifest, $prerequisiteDownloads)) {
    if (-not (Test-Path -LiteralPath $required -PathType Leaf)) { throw "Prerequisite cache is incomplete: $required" }
}
$prerequisiteMetadata = Get-Content -LiteralPath $prerequisiteManifest -Raw | ConvertFrom-Json
$sdkComponent = @($prerequisiteMetadata.components | Where-Object id -eq 'dotnet-sdk')
if ($sdkComponent.Count -ne 1 -or $sdkComponent[0].required -ne $true -or $sdkComponent[0].version -notmatch '^10\.0\.\d+$') {
    throw 'The cache must provide a required .NET 10 SDK and desktop runtime. Refresh the prerequisite cache.'
}
function Assert-InstallerPayload([string]$Path) {
    $stream = [IO.File]::OpenRead($Path)
    try {
        if ($stream.Length -lt 8) { throw "Prerequisite installer is truncated: $Path" }
        $magic = [byte[]]::new(8); [void]$stream.Read($magic, 0, $magic.Length)
    } finally { $stream.Dispose() }
    switch ([IO.Path]::GetExtension($Path).ToLowerInvariant()) {
        '.exe' { if ($magic[0] -ne 0x4d -or $magic[1] -ne 0x5a) { throw "Prerequisite .exe is not a Windows PE image: $Path" } }
        '.msi' {
            $ole = [byte[]](0xd0,0xcf,0x11,0xe0,0xa1,0xb1,0x1a,0xe1)
            for ($index = 0; $index -lt $ole.Length; $index++) { if ($magic[$index] -ne $ole[$index]) { throw "Prerequisite .msi is not an OLE installer image: $Path" } }
        }
        default { throw "Unsupported prerequisite installer type: $Path" }
    }
}
function Assert-CerebralVisualStudioLayout {
    param([string]$Root, [object[]]$Components)
    # Setup requests this workload with --noWeb. A valid PE bootstrapper cannot
    # supply the installer engine or compiler when the machine is offline.
    $vs = @($Components | Where-Object id -eq 'vs-buildtools')
    if ($vs.Count -ne 1 -or $vs[0].file -cne 'vs-buildtools-layout/vs_BuildTools.exe') {
        throw 'The prerequisite cache must contain one Visual Studio Build Tools offline layout.'
    }
    $layout = Join-Path $Root 'vs-buildtools-layout'
    function Require-LayoutItem([string]$Path, [bool]$Directory = $false) {
        $item = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
        if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            $item.PSIsContainer -ne $Directory -or (-not $Directory -and $item.Length -eq 0) -or
            ($item.Extension -ieq '.json' -and $item.Length -gt 64MB)) {
            throw "Invalid Visual Studio offline layout entry: $Path"
        }
    }
    Require-LayoutItem $layout $true
    foreach ($name in 'vs_BuildTools.exe','ChannelManifest.json','Catalog.json','Layout.json','vs_installer.opc') {
        Require-LayoutItem (Join-Path $layout $name)
    }

    $request = Get-Content -LiteralPath (Join-Path $layout 'Layout.json') -Raw | ConvertFrom-Json -AsHashtable
    $channel = Get-Content -LiteralPath (Join-Path $layout 'ChannelManifest.json') -Raw | ConvertFrom-Json -AsHashtable
    $catalog = Get-Content -LiteralPath (Join-Path $layout 'Catalog.json') -Raw | ConvertFrom-Json -AsHashtable
    $build = $catalog.info.buildVersion
    if ($request.productId -cne 'Microsoft.VisualStudio.Product.BuildTools' -or
        $request.installChannelUri -ine '.\ChannelManifest.json' -or $request.installCatalogUri -ine '.\Catalog.json' -or
        $request.add -cnotcontains 'Microsoft.VisualStudio.Workload.VCTools;includeRecommended' -or
        $build -isnot [string] -or $build -notmatch '^18\.\d+\.\d+\.\d+$' -or $channel.info.buildVersion -cne $build -or
        -not $channel.channelItems.Where({ $_.type -eq 'ChannelProduct' -and $_.id -eq $request.productId -and $_.version -eq $build })) {
        throw 'The offline layout must select the Visual Studio 18 Build Tools C++ workload with matching channel and catalog.'
    }

    # Follow the catalog's current toolset dependency instead of accepting a
    # leftover compiler from another layout version. Only inspect ZIP directories.
    $tool = @($catalog.packages.Where({ $_.id -eq 'Microsoft.VisualCpp.Tools.HostX64.TargetX64' -and $_.chip -eq 'x64' }))
    if ($tool.Count -ne 1) { throw 'The offline catalog must identify one native x64 C++ toolset.' }
    $base = @($tool[0].dependencies.Keys -match '^Microsoft\.VC\.\d+\.\d+\.Tools\.HostX64\.TargetX64\.base$')
    if ($base.Count -ne 1 -or $tool[0].dependencies[$base[0]] -isnot [string] -or
        $tool[0].dependencies[$base[0]] -notmatch '^\d+\.\d+\.\d+$') {
        throw 'The offline catalog lacks a versioned x64 C++ compiler dependency.'
    }
    $package = Join-Path $layout ("{0},version={1},chip=x64" -f $base[0], $tool[0].dependencies[$base[0]])
    Require-LayoutItem $package $true
    $payload = Join-Path $package 'payload.vsix'
    Require-LayoutItem $payload
    $engine = [IO.Compression.ZipFile]::OpenRead((Join-Path $layout 'vs_installer.opc'))
    try {
        $setup = $engine.GetEntry('Contents/setup.exe')
        if ($null -eq $setup -or $setup.Length -le 0) { throw 'The offline Visual Studio installer engine is missing.' }
    } finally { $engine.Dispose() }
    $tools = [IO.Compression.ZipFile]::OpenRead($payload)
    try {
        $compiler = @($tools.Entries.Where({ $_.FullName -match '^Contents/VC/Tools/MSVC/[\d.]+/bin/Hostx64/x64/cl\.exe$' -and $_.Length -gt 0 }))
        $linker = if ($compiler.Count -eq 1) { $tools.GetEntry(($compiler[0].FullName -replace '/cl\.exe$', '/link.exe')) }
        if ($null -eq $linker -or $linker.Length -le 0) {
            throw 'The offline Visual Studio workload lacks the x64 compiler and linker.'
        }
    } finally { $tools.Dispose() }
}
function Assert-CerebralRequiredPrerequisites([string]$Root) {
    $source = Get-Content -LiteralPath (Join-Path $PSScriptRoot '..\setup\prerequisites.json') -Raw | ConvertFrom-Json
    $source.components = @($source.components | Where-Object { $_.required -eq $true })
    if (($source.components.id -join ',') -cne 'dotnet-sdk,vc-redist') {
        throw 'Review the required Windows prerequisites before changing this profile.'
    }
    $actual = Get-Content -LiteralPath (Join-Path $Root 'manifest.json') -Raw | ConvertFrom-Json
    if ($actual.distribution -cne 'required-only') { throw 'Expected the required-only prerequisite manifest.' }
    $actual.PSObject.Properties.Remove('distribution')
    if (($source | ConvertTo-Json -Depth 12 -Compress) -cne ($actual | ConvertTo-Json -Depth 12 -Compress)) {
        throw 'The public prerequisite list must match the two required entries in the project.'
    }
    $names = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($name in @('manifest.json','Downloads.html','Install-CerebralPrerequisites.ps1','Cerebral.PrerequisiteDiscovery.ps1') + $source.components.file) {
        if (!$names.Add($name)) { throw 'Duplicate prerequisite name.' }
    }
    foreach ($item in Get-ChildItem -LiteralPath $Root -Force -ErrorAction Stop) {
        if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or !$names.Remove($item.Name)) {
            throw 'The required-only profile cannot carry extra files, links or developer workloads.'
        }
    }
    if ($names.Count) { throw 'Required public prerequisite files are missing.' }
    foreach ($row in $source.components) {
        $sig = Get-AuthenticodeSignature -LiteralPath (Join-Path $Root $row.file)
        if ($sig.Status -ne 'Valid' -or $sig.SignerCertificate.Subject -notmatch '(?:^|, )O=Microsoft Corporation(?:,|$)') {
            throw 'A required Microsoft installer has an invalid publisher signature.'
        }
    }
}

if ($RequiredOnly) {
    Assert-CerebralRequiredPrerequisites -Root $PrerequisiteRoot
} else {
    if ($prerequisiteMetadata.PSObject.Properties['distribution']) { throw 'Select the matching prerequisite profile explicitly.' }
    Assert-CerebralVisualStudioLayout -Root $PrerequisiteRoot -Components $prerequisiteMetadata.components
}
foreach ($item in $prerequisiteMetadata.components) {
    if ($null -eq $item.PSObject.Properties['required'] -or $item.required -isnot [bool] -or
        $null -eq $item.PSObject.Properties['default'] -or $item.default -isnot [bool]) {
        throw "Prerequisite metadata must declare Boolean required and default fields: $($item.id)"
    }
    if ($item.required -and -not $item.default) {
        throw "A required prerequisite must also be selected by default: $($item.id)"
    }
    $prerequisitePath = Join-Path $PrerequisiteRoot ([string]$item.file)
    if (-not (Test-Path -LiteralPath $prerequisitePath -PathType Leaf)) {
        throw "Prerequisite cache is missing $($item.id): $($item.file)"
    }
    Assert-InstallerPayload $prerequisitePath
}

$payload = @(
    Get-Item -LiteralPath $installer
    Get-Item -LiteralPath $workerInstaller
    $corePayloadFiles
    Get-ChildItem -LiteralPath $cortexRoot -File -Recurse
    $behaviorPacks | ForEach-Object { Get-ChildItem -LiteralPath $_.Root -File -Recurse }
    $models
    $supportScripts | ForEach-Object { Get-Item -LiteralPath $_ }
    Get-ChildItem -LiteralPath $workerRoot -File -Recurse
    Get-ChildItem -LiteralPath $PrerequisiteRoot -File -Recurse
)
$requiredBytes = [long](($payload | Measure-Object Length -Sum).Sum)
$reusablePayloads = @{}
foreach ($name in @('Models', 'Prerequisites')) {
    $source = if ($name -eq 'Models') { $modelRoot } else { $PrerequisiteRoot }
    $existing = Join-Path $DestinationRoot $name
    $reusablePayloads[$name] = (Test-CerebralPayloadInventoryEqual -Source $source -Existing $existing)
}
$reusedBytes = [long]0
if ($reusablePayloads.Models) { $reusedBytes += [long](($models | Measure-Object Length -Sum).Sum) }
if ($reusablePayloads.Prerequisites) { $reusedBytes += [long]((Get-ChildItem -LiteralPath $PrerequisiteRoot -File -Recurse | Measure-Object Length -Sum).Sum) }
$stagingBytes = $requiredBytes - $reusedBytes
$drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($DestinationRoot))
if (-not $drive.IsReady) { throw "Destination drive is not ready: $($drive.Name)" }
if ($drive.AvailableFreeSpace -lt $stagingBytes + 512MB) {
    throw "The destination needs at least $([Math]::Ceiling(($stagingBytes + 512MB) / 1GB)) GiB free for a safe staged update."
}
if ($ValidateOnly) {
    [pscustomobject]@{ Valid = $true; NativeOuterQualified = $false; SqliteCohortSourceAdmitted = $true; SourceBytes = $requiredBytes; StagingBytes = $stagingBytes; ReusedBytes = $reusedBytes; Models = $models.Count; Plugins = $plugins.Count; Features = $features.Count; ComponentPackagesInspected = $false; BehaviorPacks = $behaviorPacks.Count; Prerequisites = @($prerequisiteMetadata.components).Count }
    return
}

[IO.Directory]::CreateDirectory($destinationParent) | Out-Null
$staging = Join-Path $destinationParent ('.' + [IO.Path]::GetFileName($DestinationRoot) + '.staging-' + [Guid]::NewGuid().ToString('N'))
function Test-DirectChild([string]$Parent, [string]$Child) {
    $relative = [IO.Path]::GetRelativePath($Parent, $Child)
    return -not [IO.Path]::IsPathRooted($relative) -and $relative -notin '.', '..' -and
        -not $relative.StartsWith('..' + [IO.Path]::DirectorySeparatorChar, [StringComparison]::Ordinal)
}
if (-not (Test-DirectChild $destinationParent $staging)) {
    throw 'Kit staging paths escaped the selected destination parent.'
}

$copyReceipts = [Collections.Generic.List[object]]::new()
[IO.Directory]::CreateDirectory($staging) | Out-Null
Copy-Item -LiteralPath $installer -Destination (Join-Path $staging 'Cerebral-Setup.exe')
Copy-Item -LiteralPath $workerInstaller -Destination (Join-Path $staging 'Cerebral-Worker-Setup.exe')
[IO.Directory]::CreateDirectory((Join-Path $staging 'BehaviorPacks')) | Out-Null
foreach ($behaviorPack in $behaviorPacks) {
    $copyReceipts.Add((Copy-CerebralInstallationKitDirectory -Source $behaviorPack.Root -Destination (Join-Path $staging ('BehaviorPacks\' + $behaviorPack.Directory)) -Label ('stage/behavior-pack/' + $behaviorPack.PackId)))
}
[IO.Directory]::CreateDirectory((Join-Path $staging 'Core')) | Out-Null
$copyReceipts.Add((Invoke-HostSqlitePackagingCopy -Source $coreRoot `
    -Destination (Join-Path $staging 'Core\win-x64') -Copy {
        Copy-CerebralInstallationKitDirectory -Source $coreRoot -Destination (Join-Path $staging 'Core\win-x64') -Label 'stage/core'
    }))
if ($reusablePayloads.Models -and (New-CerebralHardLinkPayloadClone -Existing (Join-Path $DestinationRoot 'Models') -Destination (Join-Path $staging 'Models'))) {
    $copyReceipts.Add([pscustomobject]@{ Label='stage/models'; Mode='HardLinkReuse'; Files=$models.Count; Bytes=0; ReusedBytes=[long](($models | Measure-Object Length -Sum).Sum) })
} else {
    $copyReceipts.Add((Copy-CerebralInstallationKitDirectory -Source $modelRoot -Destination (Join-Path $staging 'Models') -Label 'stage/models'))
}
$copyReceipts.Add((Invoke-HostSqlitePackagingCopy -Source (Join-Path $workerRoot 'win-x64') `
    -Destination (Join-Path $staging 'Workers\win-x64') -Copy {
        Copy-CerebralInstallationKitDirectory -Source $workerRoot -Destination (Join-Path $staging 'Workers') -Label 'stage/workers'
    }))
Assert-HostSqlitePackagingRoot (Join-Path $staging 'Core\win-x64')
Assert-HostSqlitePackagingRoot (Join-Path $staging 'Workers\win-x64')
$stagedCortex = Join-Path $staging 'Pegasus-Cortex-Setup'
$copyReceipts.Add((Copy-CerebralInstallationKitDirectory -Source $cortexRoot -Destination $stagedCortex -Label 'stage/cortex'))
if ($PSBoundParameters.ContainsKey('CortexCompanionRoot')) {
    $copiedCortex = Get-CerebralCortexCompanion -Path $stagedCortex -SigningModule $SigningModule
    if ($copiedCortex.ManifestSha256 -cne $admittedCortex.ManifestSha256 -or
        $copiedCortex.SignatureSha256 -cne $admittedCortex.SignatureSha256) {
        throw 'The Cortex companion changed between selection and staging.'
    }
}
    [IO.Directory]::CreateDirectory((Join-Path $staging 'Support')) | Out-Null
    foreach ($support in $supportScripts) { Copy-Item -LiteralPath $support -Destination (Join-Path $staging 'Support') }
if ($reusablePayloads.Prerequisites -and (New-CerebralHardLinkPayloadClone -Existing (Join-Path $DestinationRoot 'Prerequisites') -Destination (Join-Path $staging 'Prerequisites'))) {
    $prerequisiteBytes = [long]((Get-ChildItem -LiteralPath $PrerequisiteRoot -File -Recurse | Measure-Object Length -Sum).Sum)
    $copyReceipts.Add([pscustomobject]@{ Label='stage/prerequisites'; Mode='HardLinkReuse'; Files=@(Get-ChildItem -LiteralPath $PrerequisiteRoot -File -Recurse).Count; Bytes=0; ReusedBytes=$prerequisiteBytes })
} else {
    $copyReceipts.Add((Copy-CerebralInstallationKitDirectory -Source $PrerequisiteRoot -Destination (Join-Path $staging 'Prerequisites') -Label 'stage/prerequisites'))
}

$installerVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($installer)
if ($installerVersion.FileDescription -cne 'Pegasus Cerebral offline installer') {
    throw 'The Cerebral installer does not have the generic core installer identity.'
}
$version = $installerVersion.FileVersion
if ([string]::IsNullOrWhiteSpace($version)) { throw 'The Cerebral installer does not contain a file version.' }
$workerVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($workerInstaller)
if ($workerVersion.FileDescription -cne 'Pegasus Cerebral Worker installer' -or $workerVersion.FileVersion -cne $version) {
    throw 'The Worker installer identity does not match the desktop release.'
}
$coreBytes = [long](($corePayloadFiles | Measure-Object Length -Sum).Sum)
$cortexManifest = Get-Content -LiteralPath (Join-Path $stagedCortex 'package-manifest.json') -Raw | ConvertFrom-Json
$cortexBytes = [long]((Get-ChildItem -LiteralPath $stagedCortex -File -Recurse | Measure-Object Length -Sum).Sum)
$modelIniRows = @($models | ForEach-Object { @{ Name=[string]$_.Name; Bytes=[long]$_.Length } })
$behaviorPackIniRows = @($behaviorPacks | ForEach-Object {
    @{ PackId=[string]$_.PackId; PackRevision=[string]$_.PackRevision; Bytes=[long]$_.Bytes
       Directory=[string]$_.Directory; Records=$_.Records; Namespace=[string]$_.Namespace
       SelectedByDefault=[bool]$_.SelectedByDefault }
})
$supportIniRows = @($supportScripts | ForEach-Object {
    @{ Name=[IO.Path]::GetFileName($_); Bytes=[long](Get-Item -LiteralPath $_).Length }
})
$prerequisiteIniRows = @($prerequisiteMetadata.components | ForEach-Object {
    $source = Join-Path $PrerequisiteRoot ([string]$_.file)
    @{ Id=[string]$_.id; Name=[string]$_.name; Version=[string]$_.version
       Bytes=[long](Get-Item -LiteralPath $source).Length; File=[string]$_.file
       Required=[bool]$_.required; Default=[bool]$_.default }
})
$iniContent = New-CerebralInstallationKitIniContent -ReleaseVersion $version -CreatedAt ([DateTimeOffset]::UtcNow.ToString('O')) `
    -PayloadBytes $requiredBytes -InstallerBytes ([long](Get-Item -LiteralPath $installer).Length) `
    -WorkerInstallerBytes ([long](Get-Item -LiteralPath $workerInstaller).Length) -CoreBytes $coreBytes `
    -CortexReleaseVersion ([string]$cortexManifest.releaseVersion) -CortexBytes $cortexBytes `
    -Models $modelIniRows -BehaviorPacks $behaviorPackIniRows -Support $supportIniRows -Prerequisites $prerequisiteIniRows -RequiredOnly:$RequiredOnly
if ($RequiredOnly) {
    Assert-CerebralRequiredPrerequisites -Root (Join-Path $staging 'Prerequisites')
}
$iniContent | Set-Content -LiteralPath (Join-Path $staging 'kit.ini') -Encoding utf8NoBOM

# External archives are never part of the signed core inventory.
Copy-CerebralComponentInbox -Packages $componentPackages -Inbox $componentInbox
if ($RequiredOnly) {
    $toolsHelp = 'Optional developer tools are separate downloads. Open Prerequisites/Downloads.html for official links.'
    $distributionNotice = 'See Support/Cerebral-Distribution.txt and the adjacent license notices. Additional developer tools are available through Prerequisites/Downloads.html.'
} else {
    $toolsHelp = 'Other developer tools are selected by default for the complete workstation profile and may be deselected.'
    $distributionNotice = 'The bundled Visual Studio Build Tools workload is subject to Microsoft license terms. Keep complete workstation media private.'
}

    $readme = @"
PEGASUS CEREBRAL INSTALLATION KIT
Version: $version

1. Keep the adjacent BehaviorPacks, Core, Models, Prerequisites, Support, Workers, and Pegasus-Cortex-Setup folders together. Run Cerebral-Setup.exe for the Windows x64 desktop and its local x64 Worker. Run Cerebral-Worker-Setup.exe on a Worker-only Windows machine; it selects the native x64 or ARM64 payload automatically. Core application files remain uncompressed; setup stages and atomically publishes them without unpacking one large executable.
2. Setup silently installs or upgrades the required Pegasus Cortex core from Pegasus-Cortex-Setup. The optional Windows trust certificate is selected by default when absent; the secure Cerebral pipe itself authenticates signed service identity without requiring that certificate. Codex registration and guidance are separate optional components.
   Open Prerequisites/Downloads.html for the release page, installation guide, and publisher references.
3. The machine-wide .NET 10 SDK with desktop runtime and Visual C++ x64 runtime stay selected. $toolsHelp
4. Choose one or more model packages on the Model packages page. The starter package includes Qwen text weights and its matching vision projector. Setup automatically fits context and GPU layers to the detected memory at model load.
5. Components are installed and updated independently. Put prepackaged .CerebralPlugin and .CerebralFeature archives in the sibling Plugins inbox, then review them in ordinary Cerebral Configuration. Setup only records that inbox; it does not activate component code or publish plugin resources.
6. Choose independent local roots for replaceable program files, writable data, and agent workspaces. Defaults are C:\Program Files\Pegasus\Cerebral, C:\ProgramData\Pegasus\Cerebral, and C:\ProgramData\Pegasus\CerebralProjects. Models, portable plugin tools, shared files, user profiles, and plugin data derive from the writable-data root by default and can be changed in Configuration later.

The BehaviorPacks folder contains only the independently selectable Cerebral guide and Windows operational-knowledge modules admitted by Cortex's behavior-pack v2 contract. The sibling Plugins folder is outside this signed core kit. It contains independently reviewed .CerebralPlugin desktop packages and .CerebralFeature native component packages; ordinary Configuration reviews selected archives before installation or update. Setup never activates or removes these components. Models, prerequisites, and browser/runtime assets remain separate so unselected components are not materialized on the computer.

Keep BehaviorPacks, Models, Prerequisites, Support, Workers, and Pegasus-Cortex-Setup beside both setup executables. Keep the independent Plugins inbox one directory above this core kit; it may be empty. The Linux ARM64 Worker and its explicit systemd deployment helper are in Workers\linux-arm64; WSL is optional and is not used to build or run the Windows desktop. Selecting the offline-source option saves one replaceable Current copy under the configured Shared root for later repair or reinstall; normal use and uninstall do not require that copy.

$distributionNotice
"@
Set-Content -LiteralPath (Join-Path $staging 'README.txt') -Value $readme -Encoding utf8NoBOM

$mainVerifier = Get-Item -LiteralPath (Join-Path $NativeWorkspace 'main\managed\managed-verifier.exe')
$workerVerifier = Get-Item -LiteralPath (Join-Path $NativeWorkspace 'worker\managed\managed-verifier.exe')
$signRequest = @{
    Root=$staging; ReleaseVersion=$version; SigningModule=$SigningModule
    SigningTrustBundleRoot=$SigningTrustBundleRoot; PublisherThumbprint=$PublisherThumbprint; Provider=$SigningProvider
}
$pairRequest = @{
    FinalWorkspace=$NativeWorkspace; DeployDirectory=$DeployRoot; StagingDirectory=$staging; ReleaseVersion=$version
    MainManagedVerifier=$mainVerifier.FullName; MainVerifierLength=$mainVerifier.Length; MainVerifierSha256=$MainVerifierSha256
    WorkerManagedVerifier=$workerVerifier.FullName; WorkerVerifierLength=$workerVerifier.Length; WorkerVerifierSha256=$WorkerVerifierSha256
}
$publication = @{}
Assert-CerebralFinalNativeOuterPair @pairRequest -WithinHeldPair {
    param($mainObservation,$workerObservation)
    $publication.Manifest = New-CerebralInstallationManifest @signRequest -MainInspection $mainObservation -WorkerInspection $workerObservation
}
$manifest = $publication.Manifest
if ($manifest.Signed -isnot [bool] -or -not $manifest.Signed -or
    $manifest.DetachedSignatureSigned -isnot [bool] -or -not $manifest.DetachedSignatureSigned) {
    throw 'Refusing to publish a kit without both signed manifest envelopes.'
}
$signaturePath = Join-Path $staging 'installation-manifest.p7s'
if ([string]::IsNullOrWhiteSpace([string]$manifest.SignaturePath) -or
    [IO.Path]::GetFullPath([string]$manifest.SignaturePath) -cne $signaturePath -or
    [string]$manifest.SignatureSha256 -cnotmatch '^[0-9a-f]{64}$') {
    throw 'Detached installation signature identity is missing or does not match the staged kit.'
}
Assert-CerebralInstallationManifestInventory -Manifest $manifest
$signatureItem = Get-Item -LiteralPath $signaturePath -Force -ErrorAction Stop
if ($signatureItem.PSIsContainer -or ($signatureItem.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
    $signatureItem.Length -le 0 -or $signatureItem.Length -gt 1MB) {
    throw 'Detached installation signature is not an ordinary bounded file.'
}
$signatureStream = [IO.File]::Open($signaturePath, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
try {
    $signatureLength = $signatureStream.Length
    $signatureSha256 = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($signatureStream)).ToLowerInvariant()
    if ($signatureStream.Length -ne $signatureLength -or $signatureLength -ne $signatureItem.Length -or
        $signatureSha256 -cne [string]$manifest.SignatureSha256) {
        throw 'Detached installation signature changed before publication.'
    }
} finally { $signatureStream.Dispose() }
Assert-HostSqlitePackagingRoot (Join-Path $staging 'Core\win-x64')
Assert-HostSqlitePackagingRoot (Join-Path $staging 'Workers\win-x64')
$publish = Invoke-CerebralInstallationKitPublish -StagingRoot $staging -DestinationRoot $DestinationRoot

$installed = Get-ChildItem -LiteralPath $DestinationRoot -File -Recurse
[pscustomobject]@{
    Destination = $DestinationRoot
    Version = $version
    ManifestSigned = $manifest.Signed
    DetachedSignatureSigned = $manifest.DetachedSignatureSigned
    Files = $installed.Count
    Bytes = [long](($installed | Measure-Object Length -Sum).Sum)
    Models = $models.Count
    Plugins = $plugins.Count
    BehaviorPacks = $behaviorPacks.Count
    WorkerRuntimes = 4
    PublishMode = $publish.Mode
    RobocopyOperations = $copyReceipts.Count + @($publish.Robocopy).Count
    RobocopyHighestExitCode = @($copyReceipts + @($publish.Robocopy) | Measure-Object ExitCode -Maximum).Maximum
    CleanupPending = @($publish.CleanupPending)
    AvailableBytesAfter = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($DestinationRoot)).AvailableFreeSpace
}
