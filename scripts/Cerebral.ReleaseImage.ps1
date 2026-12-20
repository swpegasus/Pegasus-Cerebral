# Check the PE debug directory before signing. Removing a sidecar PDB alone
# leaves the compiler's absolute intermediate directory in the shipped image.
function Assert-CerebralReleaseImage {
    param([Parameter(Mandatory)][IO.FileStream]$Stream)

    $position = $Stream.Position
    $reader = $null
    try {
        $Stream.Position = 0
        $reader = [Reflection.PortableExecutable.PEReader]::new($Stream, [Reflection.PortableExecutable.PEStreamOptions]::LeaveOpen)
        foreach ($entry in $reader.ReadDebugDirectory()) {
            if ($entry.Type -eq [Reflection.PortableExecutable.DebugDirectoryEntryType]::EmbeddedPortablePdb) {
                throw 'The public image contains embedded build symbols.'
            }
            if ($entry.Type -eq [Reflection.PortableExecutable.DebugDirectoryEntryType]::CodeView) {
                $path = $reader.ReadCodeViewDebugDirectoryData($entry).Path
                # Microsoft ships these two non-personal CI paths inside the
                # precompiled .NET host stubs, even with DebugType=None.
                if ($path -cmatch '^C:\\a\\_work\\1\\s\\src\\runtime\\artifacts\\obj\\(win-(x64|arm64)\.Release\\corehost\\apphost\\standalone\\apphost|coreclr\\windows\.(x64|x86)\.Release\\Corehost\.Static\\singlefilehost)\.pdb$') {
                    continue
                }
                if ($path -match '[:/\\]') { throw 'The public image contains a local build directory in its CodeView record.' }
            }
        }
    } finally {
        if ($reader) { $reader.Dispose() }
        $Stream.Position = $position
    }
}
