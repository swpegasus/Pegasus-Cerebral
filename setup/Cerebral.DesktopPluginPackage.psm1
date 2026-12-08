Set-StrictMode -Version Latest

# The installer runs in inbox Windows PowerShell. Use its BCL JSON reader, not
# a compiler, Desktop/WPF load, or a second hand-written JSON tokenizer.
Add-Type -AssemblyName System.Runtime.Serialization

function Get-CerebralPluginJsonName {
    param([System.Xml.XmlElement]$Node)
    $mapped = $Node.get_NamespaceURI() -ceq 'item' -and $Node.get_LocalName() -ceq 'item' -and $Node.HasAttribute('item', '')
    if ($Node.get_NamespaceURI().Length -ne 0 -and -not $mapped) {
        throw 'The plugin manifest contains an invalid JSON member.'
    }
    $prefix = $Node.get_Prefix()
    foreach ($attribute in $Node.get_Attributes()) {
        $plain = $attribute.NamespaceURI.Length -eq 0 -and $attribute.Prefix.Length -eq 0
        $typeAttribute = $plain -and $attribute.LocalName -ceq 'type'
        $nameAttribute = $mapped -and $plain -and $attribute.LocalName -ceq 'item'
        $mappingNamespace = $mapped -and $attribute.NamespaceURI -ceq 'http://www.w3.org/2000/xmlns/' -and
            $attribute.Value -ceq 'item' -and
            (($prefix.Length -eq 0 -and $attribute.Name -ceq 'xmlns') -or
             ($attribute.Prefix -ceq 'xmlns' -and $attribute.LocalName -ceq $prefix))
        if (-not ($typeAttribute -or $nameAttribute -or $mappingNamespace)) {
            throw 'The plugin manifest contains an unsupported JSON mapping attribute.'
        }
    }
    # The reader uses item-namespace nodes for escaped names. Its unqualified
    # item attribute is already JSON-decoded; literal "_x..." names stay literal.
    $name = if ($mapped) { $Node.GetAttribute('item', '') } else { $Node.get_LocalName() }
    if ($name -ceq '__type') {
        throw 'The plugin manifest contains an unsupported JSON mapping attribute.'
    }
    return $name
}

function Assert-CerebralPluginJsonShape {
    param([System.Xml.XmlElement]$Node, [int]$Depth)
    if ($Depth -gt 16) { throw 'The plugin manifest exceeds JSON depth 16.' }
    [void](Get-CerebralPluginJsonName $Node)
    $kind = $Node.GetAttribute('type')
    if ($kind -ceq '') { $kind = 'string' }
    if ($kind -cnotin @('object','array','string','number','boolean','null')) {
        throw 'The plugin manifest contains an unsupported JSON value kind.'
    }
    $names = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($child in $Node.get_ChildNodes()) {
        if ($child -is [System.Xml.XmlElement]) {
            if ($kind -cnotin @('object','array')) {
                throw 'The plugin manifest contains an invalid JSON member.'
            }
            $name = Get-CerebralPluginJsonName $child
            if ($kind -ceq 'object' -and -not $names.Add($name)) {
                throw 'The plugin manifest contains duplicate JSON members.'
            }
            if ($kind -ceq 'array' -and ($child.get_NamespaceURI().Length -ne 0 -or $child.get_LocalName() -cne 'item')) {
                throw 'The plugin manifest contains an invalid JSON array.'
            }
            Assert-CerebralPluginJsonShape $child ($Depth + 1)
        } elseif ($kind -cin @('object','array','null')) {
            throw 'The plugin manifest contains an invalid JSON container.'
        }
    }
}

function Get-CerebralPluginJsonMembers {
    param([System.Xml.XmlElement]$Node, [string[]]$Allowed, [string[]]$Required)
    if ($Node.GetAttribute('type') -cne 'object') { throw 'A plugin manifest object is required.' }
    $members = [Collections.Generic.Dictionary[string,System.Xml.XmlElement]]::new([StringComparer]::Ordinal)
    foreach ($child in $Node.get_ChildNodes()) {
        if ($child -isnot [System.Xml.XmlElement]) {
            throw 'The plugin manifest contains an unsupported member.'
        }
        $name = Get-CerebralPluginJsonName $child
        if ($name -cnotin $Allowed) { throw 'The plugin manifest contains an unsupported member.' }
        $members.Add($name, $child)
    }
    foreach ($name in $Required) {
        if (-not $members.ContainsKey($name)) { throw 'The plugin manifest is missing a required member.' }
    }
    return ,$members
}

function Get-CerebralPluginJsonString {
    param([System.Xml.XmlElement]$Node)
    if ($Node.GetAttribute('type') -cnotin @('','string')) {
        throw 'A plugin manifest string is required.'
    }
    return $Node.get_InnerText()
}

function Assert-CerebralPluginId {
    param([string]$Value)
    if ($Value.Length -gt 64 -or $Value -cnotmatch '^[a-z0-9](?:[a-z0-9._-]{0,62}[a-z0-9_-])?$' -or
        $Value -cmatch '^(con|prn|aux|nul|com[1-9]|lpt[1-9])(?:[.]|$)') {
        throw 'Native plugin IDs use 1-64 lowercase letters, digits, dots, underscores, or hyphens.'
    }
}

function Assert-CerebralPluginRelativePath {
    param([string]$Value)
    if ([string]::IsNullOrWhiteSpace($Value) -or $Value.Contains(':') -or [IO.Path]::IsPathRooted($Value) -or
        $Value.Split([char[]]@('/','\')).Where({ $_ -in @('', '.', '..') }, 'First')) {
        throw 'Plugin resource paths must be contained relative paths.'
    }
}

function Read-CerebralDesktopPluginPackageManifest {
    [CmdletBinding()]
    param([Parameter(Mandatory)][IO.Stream]$Stream)

    # Measure the actual decompressed stream independently of ZIP Length.
    # Consume no more than 64 KiB plus one overflow probe.
    $buffer = [byte[]]::new(65537)
    $count = 0
    while ($count -lt $buffer.Length) {
        $read = $Stream.Read($buffer, $count, $buffer.Length - $count)
        if ($read -eq 0) { break }
        $count += $read
    }
    if ($count -eq 0 -or $count -gt 65536) { throw 'The plugin manifest must be 1 byte through 64 KiB.' }
    $utf8 = [Text.UTF8Encoding]::new($false, $true)
    $json = $utf8.GetString($buffer, 0, $count)
    $quotas = [Xml.XmlDictionaryReaderQuotas]::new()
    $quotas.MaxDepth = 16
    $quotas.MaxStringContentLength = 65536
    $quotas.MaxArrayLength = 65536
    $quotas.MaxNameTableCharCount = 65536
    $reader = [Runtime.Serialization.Json.JsonReaderWriterFactory]::CreateJsonReader($buffer, 0, $count, $utf8, $quotas, $null)
    try {
        $document = [Xml.XmlDocument]::new()
        $document.XmlResolver = $null
        $document.Load($reader)
    } finally { $reader.Close() }
    $root = $document.get_DocumentElement()
    if ($null -eq $root) { throw 'The plugin manifest is empty.' }
    Assert-CerebralPluginJsonShape $root 1
    $base = @('schemaVersion','contract','kind','id','name','version','description','payload','settingsMode')
    $all = $base + @('settingsEntry','resources','requiredHostFacets')
    $members = Get-CerebralPluginJsonMembers $root $all $base
    $schemaNode = $members['schemaVersion']
    if ($schemaNode.GetAttribute('type') -cne 'number' -or $schemaNode.get_InnerText() -cnotmatch '^[123]$') {
        throw 'The plugin package schema version is unsupported.'
    }
    $schema = [int]$schemaNode.get_InnerText()
    $allowed = $base + @('settingsEntry')
    if ($schema -ge 2) { $allowed += 'resources' }
    if ($schema -eq 3) { $allowed += 'requiredHostFacets' }
    $required = $allowed | Where-Object { $_ -cne 'settingsEntry' }
    $members = Get-CerebralPluginJsonMembers $root $allowed $required
    foreach ($key in @('contract','kind','id','name','version','description','payload','settingsMode')) {
        [void](Get-CerebralPluginJsonString $members[$key])
    }
    if ($members['contract'].get_InnerText() -cne 'pegasus.cerebral.plugin' -or
        $members['kind'].get_InnerText() -cne 'desktop' -or
        $members['payload'].get_InnerText() -cne 'plugin/desktop-plugin.json') {
        throw 'Unsupported plugin package contract, kind, or payload.'
    }
    $id = $members['id'].get_InnerText()
    $name = $members['name'].get_InnerText()
    $version = $null
    Assert-CerebralPluginId $id
    if ([string]::IsNullOrWhiteSpace($name) -or $name.Length -gt 100 -or
        $members['description'].get_InnerText().Length -gt 2000 -or
        -not [Version]::TryParse($members['version'].get_InnerText(), [ref]$version)) {
        throw 'The plugin package identity or version is invalid.'
    }
    $mode = $members['settingsMode'].get_InnerText()
    if ($mode -cnotin @('none','defaults','current')) { throw 'Unsupported plugin package settings mode.' }
    if ($mode -ceq 'none') {
        if ($members.ContainsKey('settingsEntry') -and $members['settingsEntry'].GetAttribute('type') -cne 'null') {
            throw 'A plugin without settings cannot declare a settings entry.'
        }
    } elseif (-not $members.ContainsKey('settingsEntry') -or
        (Get-CerebralPluginJsonString $members['settingsEntry']) -cne 'settings.json') {
        throw 'The plugin package settings entry is invalid.'
    }
    if ($schema -ge 2) {
        $resources = $members['resources']
        if ($resources.GetAttribute('type') -cne 'array' -or $resources.get_ChildNodes().Count -gt 32) {
            throw 'Plugin resources must be an array of at most 32 declarations.'
        }
        $ids = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        foreach ($resource in $resources.get_ChildNodes()) {
            $fields = Get-CerebralPluginJsonMembers $resource @('id','kind','source','destination') @('id','kind','source','destination')
            foreach ($key in @('id','kind','source','destination')) { [void](Get-CerebralPluginJsonString $fields[$key]) }
            $resourceId = $fields['id'].get_InnerText()
            Assert-CerebralPluginId $resourceId
            if (-not $ids.Add($resourceId) -or $fields['kind'].get_InnerText() -cnotin @('tool','model','data','shared')) {
                throw 'Plugin resource IDs must be unique and use a supported resource kind.'
            }
            Assert-CerebralPluginRelativePath $fields['source'].get_InnerText()
            Assert-CerebralPluginRelativePath $fields['destination'].get_InnerText()
        }
    }
    if ($schema -eq 3) {
        $facets = $members['requiredHostFacets']
        if ($facets.GetAttribute('type') -cne 'array' -or $facets.get_ChildNodes().Count -lt 1 -or
            $facets.get_ChildNodes().Count -gt 8) {
            throw 'Plugin package schema 3 requires one to eight exact host facets.'
        }
        $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        foreach ($item in $facets.get_ChildNodes()) {
            $facet = Get-CerebralPluginJsonString $item
            # This is the supported desktop facet for this setup contract, not
            # a caller-provided capability claim about an arbitrary old host.
            if ($facet.Length -lt 1 -or $facet.Length -gt 96 -or -not $seen.Add($facet) -or
                $facet -cne 'cerebral.desktop.text-entry-submission-lifecycle/1') {
                throw 'The plugin package requires a duplicate, invalid, or unsupported host facet.'
            }
        }
    }
    # Only deserialize after decoded names, duplicates, value kinds and closed
    # members were checked. Both script consumers use this same boundary.
    return ($json | ConvertFrom-Json)
}

Export-ModuleMember -Function Read-CerebralDesktopPluginPackageManifest
