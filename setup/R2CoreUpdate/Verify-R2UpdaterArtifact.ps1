[CmdletBinding()]
param([Parameter(Mandatory)][string]$InstallerPath)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$base='C:\CodexProjects\Pegasus Cerebral\build\InstalledR2Update-20261109'
$expected=Join-Path $base 'Cerebral-R2-Core-Update.exe'
if([IO.Path]::GetFullPath($InstallerPath)-cne$expected){throw 'Unexpected updater artifact target.'}
$bytes=[IO.File]::ReadAllBytes($expected)
if($bytes.Length-lt512 -or [BitConverter]::ToUInt16($bytes,0)-ne0x5a4d){throw 'Not a Windows PE.'}
$pe=[BitConverter]::ToInt32($bytes,0x3c)
if($pe-lt64 -or $pe-gt($bytes.Length-256) -or [BitConverter]::ToUInt32($bytes,$pe)-ne0x4550){throw 'Invalid PE header.'}
$machine=[BitConverter]::ToUInt16($bytes,$pe+4)
$subsystem=[BitConverter]::ToUInt16($bytes,$pe+24+68)
if($machine-ne0x14c -or $subsystem-ne2){throw 'Updater is not the pinned x86 Windows GUI stub.'}
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class R2ManifestResource {
 [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] public static extern IntPtr LoadLibraryExW(string p,IntPtr f,uint flags);
 [DllImport("kernel32.dll",SetLastError=true)] public static extern IntPtr FindResourceW(IntPtr h,IntPtr n,IntPtr t);
 [DllImport("kernel32.dll",SetLastError=true)] public static extern uint SizeofResource(IntPtr h,IntPtr r);
 [DllImport("kernel32.dll",SetLastError=true)] public static extern IntPtr LoadResource(IntPtr h,IntPtr r);
 [DllImport("kernel32.dll",SetLastError=true)] public static extern IntPtr LockResource(IntPtr r);
 [DllImport("kernel32.dll")] public static extern bool FreeLibrary(IntPtr h);
}
'@
# Map only resource data. LOAD_LIBRARY_AS_DATAFILE|AS_IMAGE_RESOURCE cannot run DllMain/entrypoint.
$handle=[R2ManifestResource]::LoadLibraryExW($expected,[IntPtr]::Zero,0x22)
if($handle-eq[IntPtr]::Zero){throw 'PE resource map failed.'}
try{
 $resource=[R2ManifestResource]::FindResourceW($handle,[IntPtr]1,[IntPtr]24)
 if($resource-eq[IntPtr]::Zero){throw 'Application manifest missing.'}
 $length=[R2ManifestResource]::SizeofResource($handle,$resource)
 if($length-lt1 -or $length-gt65536){throw 'Manifest resource bound invalid.'}
 $data=[R2ManifestResource]::LockResource([R2ManifestResource]::LoadResource($handle,$resource))
 if($data-eq[IntPtr]::Zero){throw 'Manifest resource unavailable.'}
 $buffer=[byte[]]::new($length);[Runtime.InteropServices.Marshal]::Copy($data,$buffer,0,$buffer.Length)
 $xml=[xml][Text.Encoding]::UTF8.GetString($buffer)
 $level=$xml.SelectSingleNode("//*[local-name()='requestedExecutionLevel']")
 if($null-eq$level -or $level.level-cne'requireAdministrator' -or $level.uiAccess-cne'false'){throw 'Normal administrator UAC declaration differs.'}
}finally{[void][R2ManifestResource]::FreeLibrary($handle)}
$result=[ordered]@{schema='cerebral.r2-updater-artifact-static/1';path=$expected;bytes=$bytes.Length;sha256=(Get-FileHash -LiteralPath $expected -Algorithm SHA256).Hash.ToLowerInvariant();machine='I386';subsystem='WindowsGui';requestedExecutionLevel='requireAdministrator';uiAccess=$false;installerLaunched=$false;protectedEffects=0;manifestResourceMappedAsDataOnly=$true}
$dest=Join-Path $base 'artifact-static.actual.json'
if(Test-Path -LiteralPath $dest){throw 'Static artifact receipt already exists; preserve original and select a new explicit verification record.'}
[IO.File]::WriteAllText($dest,($result|ConvertTo-Json -Depth 5),[Text.UTF8Encoding]::new($false))
$result|ConvertTo-Json -Compress