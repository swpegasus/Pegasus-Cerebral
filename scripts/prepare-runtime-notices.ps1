#requires -Version 7.4
# Prepare once on the release workstation. The kit builder uses -VerifyOnly offline.
[CmdletBinding()]
param([switch]$VerifyOnly)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$build = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../build'))
$root = Join-Path $build 'runtime-notices'
$utf8 = [Text.UTF8Encoding]::new($false, $true)

# These are the exact upstream files for the reviewed kit. The Windows and Linux
# runtime packs have the same license and notices after newline normalization.
$files = [ordered]@{
    'dotnet-MIT.txt' = @{
        Size = 1139; Sha256 = 'd7a68596ab69b06f51ca278a6545148e4269a9381c26d597c13df5d88e08cf5b'
        Source = 'pack:microsoft.netcore.app.runtime.win-x64/10.0.16/LICENSE.TXT'
    }
    'dotnet-Windows-Library.txt' = @{
        Size = 9519; Sha256 = '7f6839a61ce892b79c6549e2dc5a81fdbd240a0b260f8881216b45b7fda8b45d'
        Source = 'global:dotnet/LICENSE.txt'
    }
    'dotnet-runtime-10.0.16-notices.txt' = @{
        Size = 83209; Sha256 = '30223b42688d7bd349b4dcf0008ee14b4f2364a6a7fc504ee2e4276f873c7e20'
        Source = 'pack:microsoft.netcore.app.runtime.win-x64/10.0.16/THIRD-PARTY-NOTICES.TXT'
    }
    'aspnetcore-10.0.16-notices.txt' = @{
        Size = 56748; Sha256 = '307d014f65d8482314f1400ddeae7a0cbabb96c2207bcc77f6233cc10588e5d9'
        Source = 'pack:microsoft.aspnetcore.app.runtime.win-x64/10.0.16/THIRD-PARTY-NOTICES.TXT'
    }
    'dotnet-hosting-10.0.10-notices.txt' = @{
        Size = 78041; Sha256 = '6d15e10a101c6bfff2ab4429ed061bf76c456fc4b23ad6b03e0d0f8377148a21'
        Source = 'pack:microsoft.extensions.hosting.systemd/10.0.10/THIRD-PARTY-NOTICES.TXT'
    }
    'Microsoft.Data.Sqlite-10.0.10-license.txt' = @{
        Size = 1115; Sha256 = 'ae48df11a335dc1a615f4f938b69cba73bcf4485c4f97af49b38efb0f216353b'
        Source = 'https://raw.githubusercontent.com/dotnet/efcore/v10.0.10/LICENSE.txt'
    }
    'Apache-2.0.txt' = @{
        Size = 11358; Sha256 = 'cfc7749b96f63bd31c3c42b5c471bf756814053e847c10f3eb003417bc523d30'
        Source = 'https://www.apache.org/licenses/LICENSE-2.0.txt'
    }
    'ggml-llama-license.txt' = @{
        Size = 1078; Sha256 = '94f29bbed6a22c35b992c5c6ebf0e7c92f13b836b90f36f461c9cf2f0f1d010d'
        Source = 'https://raw.githubusercontent.com/ggml-org/llama.cpp/56b9eb280a67796379d8625729fb03d72c70789d/LICENSE'
    }
    'cpp-httplib-license.txt' = @{
        Size = 1075; Sha256 = '4b45cbe16d7b71b89ae6127e26e0d90a029198ca5e958ad8e3d0b8bbed364d8b'
        Source = 'https://raw.githubusercontent.com/ggml-org/llama.cpp/56b9eb280a67796379d8625729fb03d72c70789d/vendor/cpp-httplib/LICENSE'
    }
    'nlohmann-json-license.txt' = @{
        Size = 1076; Sha256 = '46a65cffd1ea955132d95a8dd921640714a8d6b537d2e4e482d31145ae95b603'
        Source = 'https://raw.githubusercontent.com/nlohmann/json/v3.12.0/LICENSE.MIT'
    }
    'stb-license.txt' = @{
        Size = 2510; Sha256 = 'bebfe904b14301657e4e5d655c811d51fd31b97c455b9cc2d8600d6bac6cff63'
        Source = 'https://raw.githubusercontent.com/nothings/stb/f58f558c120e9b32c217290b80bad1a0729fbb2c/LICENSE'
    }
    'miniaudio-license.txt' = @{
        Size = 2597; Sha256 = '457f1b500e0adf6bc059edddfa78a2f62012e7c3bb43476c20e0bd23b25ba0eb'
        Source = 'https://raw.githubusercontent.com/mackron/miniaudio/0.11.25/LICENSE'
    }
    'Qwen3.5-9B-GGUF-model-card.txt' = @{
        Size = 78888; Sha256 = 'e50f8066e39c38cbc2da5dd94b9a9a2712b64c4921f107a5adb4b3ca5b6bbac0'
        Source = 'https://huggingface.co/unsloth/Qwen3.5-9B-GGUF/raw/3885219b6810b007914f3a7950a8d1b469d598a5/README.md'
    }
}

$map = @'
Cerebral runtime licenses and notices
======================================

These notices cover the components included with the applicable Core and
Worker packages. Each component keeps its own license. The separate Microsoft
prerequisite installers present their own terms.

Microsoft runtimes and libraries
---------------------------------

Self-contained Workers include .NET and ASP.NET Core 10.0.16. See dotnet-MIT.txt,
dotnet-runtime-10.0.16-notices.txt and aspnetcore-10.0.16-notices.txt. Microsoft
also provides the Windows terms in dotnet-Windows-Library.txt. See section 3
for distribution requirements and restrictions.
https://github.com/dotnet/core/blob/main/license-information-windows.md

Microsoft.Extensions.Hosting.Systemd, Microsoft.Extensions.Hosting.WindowsServices
and System.ServiceProcess.ServiceController 10.0.10 share the MIT license and
the notices in dotnet-hosting-10.0.10-notices.txt.

SQLite
------

Microsoft.Data.Sqlite and Microsoft.Data.Sqlite.Core 10.0.10 are part of the
Entity Framework Core project. See Microsoft.Data.Sqlite-10.0.10-license.txt.
https://www.nuget.org/packages/Microsoft.Data.Sqlite.Core/10.0.10

SQLitePCLRaw 2.1.13 (core, bundle_e_sqlite3, provider.e_sqlite3 and lib.e_sqlite3)
Copyright 2014-2024 SourceGear, LLC. See Apache-2.0.txt.
https://www.nuget.org/packages/SQLitePCLRaw.core/2.1.13

The SQLite engine is in the public domain.
https://sqlite.org/copyright.html

Local inference
---------------

For llama.cpp, ggml and the related runtime tools see ggml-llama-license.txt.
The corresponding upstream sources include cpp-httplib, JSON for Modern C++
3.12.0, stb and miniaudio 0.11.25. See cpp-httplib-license.txt,
nlohmann-json-license.txt, stb-license.txt and miniaudio-license.txt.
https://github.com/ggml-org/llama.cpp/tree/56b9eb280a67796379d8625729fb03d72c70789d

Windows x64 packages with libomp.dll include LICENSE-LLVM-OpenMP in the runtime
folder. The model card and model license information are separate from the
runtime software.

NVIDIA CUDA on Windows x64
--------------------------

The application includes the CUDA runtime and cuBLAS (cudart64_13.dll,
cublas64_13.dll and cublasLt64_13.dll) for GPU acceleration. NVIDIA retains
its rights in these libraries. Use them only through the application.

NVIDIA permits distribution of the listed object code within an application
that adds substantial functionality. Distributors must preserve notices, use
compatible terms that protect NVIDIA's intellectual property, protect user
rights, privacy and security, enforce those terms and notify NVIDIA in writing
of known or suspected noncompliance. See the NVIDIA CUDA Toolkit 13.3 agreement
for the full requirements, including section 1.1.2 and the list in section 2.6,
Attachment A.
https://docs.nvidia.com/cuda/archive/13.3.0/eula/index.html
'@

function Get-NoticeHash([byte[]]$Bytes) {
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($Bytes)).ToLowerInvariant()
}

# Normalize only this authored document so a checkout's line endings cannot
# change the verified bytes. Preserve all upstream bytes, including BOMs.
$mapBytes = $utf8.GetBytes($map.TrimEnd().ReplaceLineEndings([char]10) + [char]10)
$files['RUNTIME-NOTICES.txt'] = @{
    Size = $mapBytes.Length; Sha256 = Get-NoticeHash $mapBytes
    Source = 'authored'
}

function Assert-Notice([string]$Name, [byte[]]$Bytes) {
    $spec = $files[$Name]
    if ($Bytes.Length -ne $spec.Size -or (Get-NoticeHash $Bytes) -cne $spec.Sha256) {
        throw "Unexpected notice length or SHA-256 for $Name."
    }
    if ($utf8.GetString($Bytes).Contains([char]0)) { throw "Invalid notice text for $Name." }
}

function Read-NoticeFile([string]$Path, [string]$Name) {
    $file = [IO.FileInfo]::new($Path)
    if (!$file.Exists -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        $file.Length -ne $files[$Name].Size) {
        throw "Expected a plain file of the approved length for $Name."
    }
    return ,([IO.File]::ReadAllBytes($Path))
}

function Read-NoticeSource([string]$Name, [Net.Http.HttpClient]$Client) {
    $source = $files[$Name].Source
    if ($source -ceq 'authored') { return ,$mapBytes }
    if ($source.StartsWith('pack:')) {
        $packages = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $HOME '.nuget/packages' }
        return Read-NoticeFile (Join-Path $packages $source.Substring(5)) $Name
    }
    if ($source.StartsWith('global:')) {
        return Read-NoticeFile (Join-Path $env:ProgramFiles $source.Substring(7)) $Name
    }

    # Only the fixed public text URLs in the roster can reach this client.
    $uri = [uri]$source
    if ($uri.Scheme -cne 'https' -or $uri.UserInfo -or
        $uri.Host -cnotin @('raw.githubusercontent.com', 'www.apache.org', 'huggingface.co')) {
        throw "Unsupported source for $Name."
    }
    $response = $Client.GetAsync($uri).GetAwaiter().GetResult()
    try {
        if ($response.StatusCode -ne 200 -or $response.Content.Headers.ContentType.MediaType -ine 'text/plain') {
            throw "Expected a public plain-text response for $Name."
        }
        return ,($response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult())
    }
    finally { $response.Dispose() }
}

function Assert-PlainDirectory([string]$Path) {
    $directory = [IO.DirectoryInfo]::new($Path)
    if (!$directory.Exists -or ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Expected an ordinary build directory for runtime notices.'
    }
}

$total = 0
foreach ($item in $files.Values) { $total += $item.Size }
if ($total -gt 4MB) { throw 'Runtime notices exceed the distribution limit.' }

if (!$VerifyOnly -and ![IO.Path]::Exists($build)) {
    [void][IO.Directory]::CreateDirectory($build)
}
Assert-PlainDirectory $build
if (!$VerifyOnly -and ![IO.Path]::Exists($root)) {
    # Validate the entire roster before creating the output directory. A failed
    # request or a different SDK must leave no partial set of downloaded files.
    $ready = @{}
    $handler = [Net.Http.HttpClientHandler]::new()
    $handler.AllowAutoRedirect = $false
    $handler.UseCookies = $false
    $handler.UseDefaultCredentials = $false
    $http = [Net.Http.HttpClient]::new($handler)
    try {
        $http.Timeout = [TimeSpan]::FromSeconds(30)
        $http.MaxResponseContentBufferSize = 256KB
        foreach ($name in $files.Keys) {
            $ready[$name] = Read-NoticeSource $name $http
            Assert-Notice $name $ready[$name]
        }
    }
    finally { $http.Dispose() }

    $null = New-Item -Path $root -ItemType Directory -ErrorAction Stop
    Assert-PlainDirectory $root
    foreach ($name in $files.Keys) {
        $stream = [IO.File]::Open((Join-Path $root $name), 'CreateNew', 'Write', 'None')
        try { $stream.Write($ready[$name], 0, $ready[$name].Length) }
        finally { $stream.Dispose() }
    }
}

# Verification never creates a directory, contacts the network or consumes
# the NuGet cache. Emit no paths until the whole directory has passed.
Assert-PlainDirectory $root
$entries = [IO.Directory]::GetFileSystemEntries($root)
if ($entries.Length -ne $files.Count) { throw 'Unexpected runtime notice count.' }
$verified = foreach ($name in $files.Keys) {
    $path = Join-Path $root $name
    if ($entries -cnotcontains $path) { throw "Missing exact runtime notice $name." }
    Assert-Notice $name (Read-NoticeFile $path $name)
    $path
}
$verified
