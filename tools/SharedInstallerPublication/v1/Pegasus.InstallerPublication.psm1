Set-StrictMode -Version Latest
if (-not ('Pegasus.SharedInstallerPublication.V1.DirectoryPublicationCustody' -as [type])) {
    Add-Type -Path (Join-Path $PSScriptRoot 'Pegasus.DirectoryIdentity.cs') -ErrorAction Stop
}

function Test-PegasusDirectSibling {
    param([string]$Parent, [string]$Candidate)
    $parentPath = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($Parent))
    $candidatePath = [IO.Path]::GetFullPath($Candidate)
    $relative = [IO.Path]::GetRelativePath($parentPath, $candidatePath)
    return -not [IO.Path]::IsPathRooted($relative) -and $relative -notin '.', '..' -and
        -not $relative.StartsWith('..' + [IO.Path]::DirectorySeparatorChar, [StringComparison]::Ordinal) -and
        -not $relative.Contains([IO.Path]::DirectorySeparatorChar) -and
        -not $relative.Contains([IO.Path]::AltDirectorySeparatorChar)
}

function Assert-PegasusClosedRootShape {
    param([string]$Root, [System.Collections.IDictionary]$Entries)
    $item = Get-Item -LiteralPath $Root -Force -ErrorAction Stop
    if (-not $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Published root is not an ordinary directory: $Root"
    }
    if ($null -eq $Entries -or $Entries.Count -eq 0) { throw 'A closed root entry plan is required.' }
    $expected = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($name in $Entries.Keys) {
        if ($name -isnot [string] -or [string]::IsNullOrWhiteSpace($name) -or $name -in '.', '..' -or
            [IO.Path]::GetFileName($name) -cne $name -or $name.Contains(':') -or
            $name.Contains('/') -or $name.Contains('\') -or $name -match '[\x00-\x1f]' -or
            $expected.ContainsKey($name) -or
            $Entries[$name] -cnotin @('Leaf','Container')) {
            throw 'The closed root entry plan contains an invalid name, duplicate, or type.'
        }
        $expected.Add($name, [string]$Entries[$name])
    }
    $actual = @(Get-ChildItem -LiteralPath $Root -Force -ErrorAction Stop)
    $names = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($entry in $actual) {
        if (-not $names.Add($entry.Name) -or -not $expected.ContainsKey($entry.Name) -or
            ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            -not (Test-Path -LiteralPath $entry.FullName -PathType $expected[$entry.Name])) {
            throw "Published root differs from its closed entry plan: $Root"
        }
    }
    if ($names.Count -ne $expected.Count) { throw "Published root differs from its closed entry plan: $Root" }
    $reparse = Get-ChildItem -LiteralPath $Root -Force -Recurse -ErrorAction Stop |
        Where-Object { ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 } | Select-Object -First 1
    if ($null -ne $reparse) { throw "Published root contains a reparse point: $($reparse.FullName)" }
}

function Test-PegasusRenameDenied {
    param([Exception]$Exception)
    for ($current = $Exception; $null -ne $current; $current = $current.InnerException) {
        if ($current -is [UnauthorizedAccessException]) { return $true }
        if ($current -is [IO.IOException] -and ($current.HResult -band 0xffff) -in @(5,32,33)) { return $true }
    }
    return $false
}

function Invoke-PegasusStagedDirectoryPublish {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$StagingRoot,
        [Parameter(Mandatory)][string]$DestinationRoot,
        [Parameter(Mandatory)][System.Collections.IDictionary]$ExpectedNewEntries,
        [System.Collections.IDictionary]$ExpectedPreviousEntries,
        [Pegasus.SharedInstallerPublication.V1.DirectoryPublicationCustody]$PreacquiredIdentityCustody
    )

    $staging = [IO.Path]::GetFullPath($StagingRoot)
    $destination = [IO.Path]::GetFullPath($DestinationRoot)
    $parent = [IO.Path]::GetDirectoryName($destination)
    if ([string]::IsNullOrWhiteSpace($parent) -or $destination -eq [IO.Path]::GetPathRoot($destination) -or
        -not (Test-PegasusDirectSibling -Parent $parent -Candidate $staging)) {
        throw 'Publication requires an admitted stage that is a direct sibling of a named destination.'
    }
    Assert-PegasusClosedRootShape -Root $staging -Entries $ExpectedNewEntries
    $oldExists = Test-Path -LiteralPath $destination
    if ($oldExists) {
        if ($null -eq $ExpectedPreviousEntries) { throw 'Replacing a root requires its closed previous entry plan.' }
        Assert-PegasusClosedRootShape -Root $destination -Entries $ExpectedPreviousEntries
    } elseif ($null -ne $ExpectedPreviousEntries) {
        throw 'A previous entry plan was supplied for a missing destination.'
    }

    # Unsupported native identity must fail before the first directory move.
    $ownsCustody = $null -eq $PreacquiredIdentityCustody
    $custody = if (-not $ownsCustody) { $PreacquiredIdentityCustody }
        elseif ($oldExists) { [Pegasus.SharedInstallerPublication.V1.DirectoryPublicationCustody]::Open($parent, $staging, $destination) }
        else { [Pegasus.SharedInstallerPublication.V1.DirectoryPublicationCustody]::Open($parent, $staging) }
    $transferred = $false
    try {
        if ($oldExists) { $custody.AssertOriginal($parent, $staging, $destination) }
        else { $custody.AssertOriginal($parent, $staging) }
        if (-not $oldExists) {
            [IO.Directory]::Move($staging, $destination)
            # A post-move mismatch is Unknown; leave the published root intact.
            try {
                $custody.AssertNamespace()
                $custody.Stage.AssertAt($destination)
                Assert-PegasusClosedRootShape -Root $destination -Entries $ExpectedNewEntries
            } catch { throw "Atomic create requires review of the retained destination; post-move identity or shape is unknown. $($_.Exception.Message)" }
            return [pscustomobject]@{ Mode='AtomicCreate'; CleanupPending=@() }
        }

        $rollback = Join-Path $parent ('.' + [IO.Path]::GetFileName($destination) + '.previous-' + [Guid]::NewGuid().ToString('N'))
        if (-not (Test-PegasusDirectSibling -Parent $parent -Candidate $rollback) -or
            (Test-Path -LiteralPath $rollback)) { throw 'The rollback sibling is not available.' }
        $custody.AssertOriginal($parent, $staging, $destination)
        try { [IO.Directory]::Move($destination, $rollback) }
        catch {
            # The caller may use a contained fallback only while the same held
            # directory objects still occupy the original coordinates.
            if ((Test-PegasusRenameDenied -Exception $_.Exception) -and
                -not (Test-Path -LiteralPath $rollback)) {
                try {
                    $custody.AssertOriginal($parent, $staging, $destination)
                    Assert-PegasusClosedRootShape -Root $staging -Entries $ExpectedNewEntries
                    Assert-PegasusClosedRootShape -Root $destination -Entries $ExpectedPreviousEntries
                } catch {
                    throw "Root rename was denied, but original directory identity is uncertain. Retain all roots. $($_.Exception.Message)"
                }
                $transferred = $true
                return [pscustomobject]@{ Mode='RootRenameDenied'; CleanupPending=@(); IdentityCustody=$custody }
            }
            throw "Root rename has an uncertain outcome; retain stage, destination and rollback paths. $($_.Exception.Message)"
        }

        try {
            $custody.AssertNamespace()
            $custody.Stage.AssertAt($staging)
            $custody.Previous.AssertAt($rollback)
            if (Test-Path -LiteralPath $destination) { throw 'A new object appeared at the publication destination.' }
            [IO.Directory]::Move($staging, $destination)
            $custody.AssertNamespace()
            $custody.Stage.AssertAt($destination)
            $custody.Previous.AssertAt($rollback)
            Assert-PegasusClosedRootShape -Root $destination -Entries $ExpectedNewEntries
        }
        catch {
            $failure = $_
            if (-not (Test-Path -LiteralPath $destination) -and (Test-Path -LiteralPath $rollback -PathType Container)) {
                try {
                    $custody.AssertNamespace()
                    $custody.Previous.AssertAt($rollback)
                    Assert-PegasusClosedRootShape -Root $rollback -Entries $ExpectedPreviousEntries
                    [IO.Directory]::Move($rollback, $destination)
                    $custody.Previous.AssertAt($destination)
                    Assert-PegasusClosedRootShape -Root $destination -Entries $ExpectedPreviousEntries
                } catch {
                    throw "New-root publication and old-root restoration are uncertain. Preserve stage, destination and rollback. Original: $($failure.Exception.Message) Restore: $($_.Exception.Message)"
                }
                throw "New-root publication failed; the previous root was restored. $($failure.Exception.Message)"
            }
            throw "New-root publication is uncertain. Preserve destination and rollback; the previous root was not discarded. $($failure.Exception.Message)"
        }

        try {
            $custody.AssertNamespace()
            $custody.Stage.AssertAt($destination)
            $custody.Previous.AssertAt($rollback)
            Assert-PegasusClosedRootShape -Root $rollback -Entries $ExpectedPreviousEntries
        } catch {
            throw "The previous rollback object changed; retain it and treat publication as Unknown. $($_.Exception.Message)"
        }
        $cleanupPending = @()
        try { Remove-Item -LiteralPath $rollback -Recurse -Force -ErrorAction Stop }
        catch { $cleanupPending = @($rollback) }
        return [pscustomobject]@{ Mode='AtomicReplace'; CleanupPending=$cleanupPending }
    }
    finally { if ($ownsCustody -and -not $transferred) { $custody.Dispose() } }
}

Export-ModuleMember -Function Invoke-PegasusStagedDirectoryPublish
