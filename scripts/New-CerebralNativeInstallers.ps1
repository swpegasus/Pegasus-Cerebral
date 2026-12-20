#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Workspace,
    [Parameter(Mandatory)][string]$DeployRoot,
    [Parameter(Mandatory)][string]$NsisCompiler,
    [Parameter(Mandatory)][string]$MSBuild,
    [Parameter(Mandatory)][string]$SigningModule,
    [Parameter(Mandatory)][string]$TrustBundleRoot,
    [Parameter(Mandatory)][string]$PublisherThumbprint,
    [string]$DotnetExecutable = 'C:\Program Files\dotnet\dotnet.exe'
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
. (Join-Path $PSScriptRoot 'Cerebral.ReleaseImage.ps1')
$native = Join-Path $root 'tools\SharedInstallerNative\v1'
$version = ([xml](Get-Content -LiteralPath (Join-Path $root 'Directory.Build.props') -Raw)).Project.PropertyGroup.Version
if ($version -cnotmatch '^\d{1,5}\.\d{1,5}\.\d{1,5}$') { throw 'Invalid Cerebral release version.' }

function Assert-PlainPath([string]$Path) {
    if (-not [IO.Path]::IsPathFullyQualified($Path) -or [IO.Path]::GetFullPath($Path) -cne $Path) {
        throw 'Supply a canonical absolute build path.'
    }
    for ($part=$Path; $part; $part=[IO.Path]::GetDirectoryName($part)) {
        if ([IO.File]::GetAttributes($part) -band [IO.FileAttributes]::ReparsePoint) {
            throw 'Release input cannot be redirected.'
        }
    }
}
function Invoke-Compiler([string]$File, [string[]]$Arguments) {
    & $File @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$([IO.Path]::GetFileName($File)) failed with exit $LASTEXITCODE." }
}
function Assert-SourceBundle([string]$Folder) {
    $manifest = Get-Content -LiteralPath (Join-Path $Folder 'source-manifest.v1.json') -Raw | ConvertFrom-Json
    foreach ($entry in $manifest.files) {
        $file = Join-Path $Folder $entry.path
        Assert-PlainPath $file
        if ((Get-Item -LiteralPath $file).Length -ne $entry.bytes -or (Get-FileHash -LiteralPath $file).Hash -ine $entry.sha256) {
            throw "The shared installer source differs from its inventory: $($entry.path)"
        }
    }
}

foreach ($path in @($DeployRoot,$NsisCompiler,$MSBuild,$DotnetExecutable,$SigningModule,$TrustBundleRoot)) {
    Assert-PlainPath $path
}
$buildRoot = Join-Path $root 'build'
Assert-PlainPath $buildRoot
if ([IO.Path]::GetDirectoryName($Workspace) -cne $buildRoot -or [IO.Path]::GetFileName($Workspace) -cnotmatch '^[A-Za-z0-9._-]+$' -or
    (Test-Path -LiteralPath $Workspace)) { throw 'Use a fresh workspace directly under build.' }
$systemPlugin = Join-Path (Split-Path -Parent (Split-Path -Parent $NsisCompiler)) 'Plugins\x86-unicode\System.dll'
Assert-PlainPath $systemPlugin
if ((Get-FileHash -LiteralPath $NsisCompiler).Hash -ine '25d1aa7081db1a9de9690b59983f9652b7409a189c3444328cc1841eff693e8d' -or
    (Get-FileHash -LiteralPath $systemPlugin).Hash -ine '996645d7f16a6294babb6da83478062aed7b72318d7a51b66e90ab5d3edc51a5') {
    throw 'The pinned NSIS compiler and System plugin are required.'
}
Assert-SourceBundle $native
Assert-SourceBundle (Join-Path $root 'tools\SharedInstallerBootstrap\v1')
Import-Module (Join-Path $PSScriptRoot 'Cerebral.NativeBootstrapProfiles.psm1') -Force
Import-Module $SigningModule -Force
$trust = Read-PegasusTrustBundle -PackageRoot $TrustBundleRoot
if ($trust.Publisher.GetCertHashString('SHA256') -ine '337c1fe02f8d5a2735fa1ce5760694f4e396d6c517d28df922d1d23a67036fdf' -or
    $trust.Root.GetCertHashString('SHA256') -ine '5eeef174f585431c5651c307c8d78e5b097ed3f4755b0be488ed0fe80aec94c1' -or
    $trust.Publisher.Thumbprint -ine $PublisherThumbprint) { throw 'The signing identity differs from the installer trust pins.' }
$profiles = @(Get-CerebralNativeBootstrapProfile Main; Get-CerebralNativeBootstrapProfile Worker)
foreach ($profile in $profiles) {
    if (Test-Path -LiteralPath (Join-Path $DeployRoot $profile.OuterName)) { throw 'The output already has a public installer.' }
}
Add-Type -LiteralPath @((Join-Path $root 'tools\SharedInstallerPublication\v1\Pegasus.DirectoryIdentity.cs'),
    (Join-Path $PSScriptRoot 'Cerebral.NativeBootstrapInputs.cs'))
New-Item -ItemType Directory -Path $Workspace | Out-Null
$builds = foreach ($profile in $profiles) {
    $name = $profile.Profile
    $dir = Join-Path $Workspace $name.ToLowerInvariant()
    foreach ($leaf in @('managed','guard','outer','guard-obj','outer-obj','compiled')) {
        [IO.Directory]::CreateDirectory((Join-Path $dir $leaf)) | Out-Null
    }
    $managed = Join-Path $dir 'managed\managed-verifier.exe'
    $guard = Join-Path $dir 'guard'
    $resources = Join-Path $dir 'outer'
    $inner = Join-Path $dir 'inner-installer.exe'
    $final = Join-Path $dir $profile.OuterName
    $header = Join-Path $guard 'PegasusGuardIdentity.generated.h'
    Invoke-Compiler $DotnetExecutable @('publish',(Join-Path $root $profile.ManagedProject),'-c','Release',
        '-r',$profile.ManagedRuntimeIdentifier,'--self-contained','true','--nologo','--disable-build-servers',
        '--artifacts-path',(Join-Path $dir 'build'),'-o',(Join-Path $dir 'managed'),'-m:1','-nr:false',
        '-p:UseSharedCompilation=false','-p:DebugType=None','-p:DebugSymbols=false','-p:CerebralUnsignedDevelopmentVerifier=false','-p:EnableCompressionInSingleFile=true') | Out-Host
    $managedFile = Get-Item -LiteralPath $managed
    $sha = (Get-FileHash -LiteralPath $managed).Hash.ToLowerInvariant()
    & (Join-Path $native 'New-PegasusManagedGuardHeader.ps1') -ProductRole cerebral -ManagedVerifier $managed -OutputHeader $header | Out-Null
    $common = @('/p:Configuration=Release',"/p:BootstrapProductRole=$name",'/nodeReuse:false','/verbosity:minimal')
    Invoke-Compiler $MSBuild (@((Join-Path $native 'PegasusBootstrapGuard.vcxproj'),'/p:Platform=Win32',
        "/p:CerebralIdentitySha256=$((Get-FileHash -LiteralPath $header).Hash)","/p:BootstrapGeneratedDir=$guard",
        "/p:OutDir=$guard\","/p:IntDir=$dir\guard-obj\") + $common) | Out-Host
    $source = if ($name -ceq 'Main') { 'Cerebral.nsi' } else { 'Worker.nsi' }
    Push-Location (Join-Path $root 'setup')
    try {
        Invoke-Compiler $NsisCompiler @('/V2','/WX','/NOCONFIG',"/DPAO_OUT=$inner","/DCEREBRAL_BOOTSTRAP_GUARD_PLUGIN_DIR=$guard",$source) | Out-Host
    } finally { Pop-Location }
    $generated = & (Join-Path $native 'New-PegasusBootstrapResources.ps1') -ProductRole cerebral -ReleaseVersion $version -ManagedVerifier $managed -InnerInstaller $inner -OutputDirectory $resources
    $description = if ($name -ceq 'Main') { 'Pegasus Cerebral offline installer' } else { 'Pegasus Cerebral Worker installer' }
    $numbers = $version.Replace('.',',') + ',0'
    $versionInfo = @"

1 VERSIONINFO
FILEVERSION $numbers
PRODUCTVERSION $numbers
FILEOS 0x40004
FILETYPE 1
BEGIN
 BLOCK "StringFileInfo"
 BEGIN
  BLOCK "040904b0"
  BEGIN
   VALUE "CompanyName", "Pegasus\0"
   VALUE "FileDescription", "$description\0"
   VALUE "FileVersion", "$version\0"
   VALUE "ProductName", "Pegasus Cerebral\0"
   VALUE "ProductVersion", "$version\0"
  END
 END
 BLOCK "VarFileInfo"
 BEGIN
  VALUE "Translation", 0x409, 1200
 END
END
"@
    [IO.File]::AppendAllText($generated.ResourceScript,$versionInfo,[Text.UTF8Encoding]::new($false))
    Invoke-Compiler $MSBuild (@((Join-Path $native 'PegasusInstallerBootstrap.vcxproj'),"/p:Platform=$($profile.OuterPlatform)",
        "/p:CerebralIdentitySha256=$((Get-FileHash -LiteralPath $generated.Header).Hash)","/p:BootstrapGeneratedDir=$resources",
        "/p:OutDir=$dir\compiled\","/p:IntDir=$dir\outer-obj\") + $common) | Out-Host
    [IO.File]::Copy((Join-Path $dir 'compiled\PegasusInstallerBootstrap.exe'),$final)
    if ([Diagnostics.FileVersionInfo]::GetVersionInfo($final).FileDescription -cne $description) { throw 'Incorrect installer identity.' }
    foreach ($image in @($managed,(Join-Path $guard 'PegasusBootstrap.dll'),$inner,$final)) {
        $inputFile = [IO.File]::OpenRead($image)
        try { Assert-CerebralReleaseImage -Stream $inputFile } finally { $inputFile.Dispose() }
    }
    [pscustomobject]@{Profile=$name; Path=$final; Managed=$managed; Length=$managedFile.Length; Hash=$sha}
}

function Assert-InstallerPair {
    foreach ($build in $builds) {
        [Cerebral.NativeBootstrap.V1.NativeBootstrapInputs]::WithPassiveCurrentOuterInspection(
            $build.Profile,$Workspace,$build.Managed,$version,$build.Length,$build.Hash,
            [Action[Cerebral.NativeBootstrap.V1.NativeBootstrapInputs+PassiveCurrentOuterObservation]]{
                param($observed)
                $observed.RequireCurrent()
                if ($observed.OuterPath -cne $build.Path) { throw 'Wrong release entrypoint.' }
            })
    }
}
Assert-InstallerPair
$certificate = Get-PegasusStoreCertificate -Thumbprint $PublisherThumbprint -StoreLocation CurrentUser -Provider 'Microsoft Software Key Storage Provider' -RequirePrivateKey
foreach ($build in $builds) {
    $result = Set-AuthenticodeSignature -LiteralPath $build.Path -Certificate $certificate -HashAlgorithm SHA256
    if ($result.Status -ne 'Valid' -or $result.SignerCertificate.Thumbprint -ine $PublisherThumbprint) { throw 'Installer signature failed.' }
}
Assert-InstallerPair
foreach ($build in $builds) {
    [IO.File]::Copy($build.Path,(Join-Path $DeployRoot ([IO.Path]::GetFileName($build.Path))))
    [pscustomobject]@{Profile=$build.Profile; Version=$version; Hash=(Get-FileHash -LiteralPath $build.Path).Hash; Verifier=$build.Hash} | ConvertTo-Json -Compress
}
