$ErrorActionPreference = 'Stop'

# This synthetic path is data only. It is never opened or created.
$path = 'C:\Pegasus\' + [char]0x00E9 + '\' + [char]0x4e2d + [char]0x6587 +
    '\' + [char]::ConvertFromUtf32(0x1f680) + '.CerebralWorker'
$bytes = [Text.UnicodeEncoding]::new($false, $false, $true).GetBytes($path + "`r`n")
$output = [Console]::OpenStandardOutput()
$output.Write($bytes, 0, $bytes.Length)
$output.Flush()
