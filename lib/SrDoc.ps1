# SrDoc.ps1 - turns a capture series folder into a .docx.
#
# A .docx is a zip of XML parts, so this writes one directly rather than pulling in a
# library. Formatting is applied per-run instead of via styles.xml: fewer parts, and
# nothing to go wrong when Word repairs a file it dislikes.
#
# Reads the same folder the training profile writes: NN_slug.png plus steps.md, using
# each shot's .srx.json sidecar caption where present.

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

function ConvertTo-SrXmlText {
    param([string]$Text)
    if ($null -eq $Text) { return '' }
    [System.Security.SecurityElement]::Escape($Text) -replace "`r`n", "`n"
}

function Get-SrSeriesSteps {
    <#  The steps of a series, in numeric order, with their captions.
        Caption comes from the sidecar; steps.md is a human-editable view, not the
        source of truth, so it is deliberately not parsed back. #>
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$Folder)

    # Only NN_name.png files are steps. Anything else in the folder (an unredacted original, notes) is left out.
    Get-ChildItem -LiteralPath $Folder -Filter '*.png' -File |
        Where-Object Name -match '^\d+_' |
        ForEach-Object {
            $m = [regex]::Match($_.Name, '^(\d+)_')
            [pscustomobject]@{
                File    = $_.FullName
                Name    = $_.Name
                Order   = if ($m.Success) { [int]$m.Groups[1].Value } else { [int]::MaxValue }
                Caption = $(
                    $side = "$($_.FullName).srx.json"
                    if (Test-Path -LiteralPath $side) {
                        try { (Get-Content -LiteralPath $side -Raw | ConvertFrom-Json).caption } catch { $null }
                    })
            }
        } | Sort-Object Order, Name
}

function Invoke-SrRenumber {
    <#  Closes gaps in a series after a step has been deleted: renames NN_slug.png (and its
        sidecar) to a contiguous 01..N, and rewrites steps.md to match.

        Previews by default. steps.md is hand-edited prose, so rewriting it is destructive
        in a way renaming files is not - the captions are carried across by step order. #>
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$Folder, [switch]$Apply)

    if (-not (Test-Path -LiteralPath $Folder)) { throw "Series folder not found: $Folder" }
    $Folder = (Resolve-Path -LiteralPath $Folder).Path
    $steps = @(Get-SrSeriesSteps -Folder $Folder)
    if ($steps.Count -eq 0) { throw "No .png steps found in $Folder" }

    $plan = @()
    $i = 0
    foreach ($s in $steps) {
        $i++
        $slug = $s.Name -replace '^\d+_', ''
        $new = '{0:d2}_{1}' -f $i, $slug
        $plan += [pscustomobject]@{ From = $s.Name; To = $new; Step = $i
                                    Caption = $s.Caption; Changed = ($new -ne $s.Name) }
    }

    if (-not $Apply) { return $plan }

    # Two passes via temporary names: 03 -> 02 while 02 still exists would collide.
    foreach ($p in $plan | Where-Object Changed) {
        foreach ($ext in '', '.srx.json') {
            $src = Join-Path $Folder ($p.From + $ext)
            if (Test-Path -LiteralPath $src) { Rename-Item -LiteralPath $src -NewName ("~$($p.To)$ext") -Force }
        }
    }
    foreach ($p in $plan | Where-Object Changed) {
        foreach ($ext in '', '.srx.json') {
            $tmp = Join-Path $Folder ("~$($p.To)$ext")
            if (Test-Path -LiteralPath $tmp) { Rename-Item -LiteralPath $tmp -NewName ($p.To + $ext) -Force }
        }
    }

    # Rebuild steps.md from the renumbered files.
    $md = Join-Path $Folder 'steps.md'
    $title = (Split-Path $Folder -Leaf) -replace '-', ' '
    if (Test-Path -LiteralPath $md) {
        $first = (Get-Content -LiteralPath $md -TotalCount 1)
        if ($first -match '^#\s+(.+)$') { $title = $Matches[1] }
    }
    $sb = New-Object System.Text.StringBuilder
    [void]$sb.AppendLine("# $title").AppendLine()
    foreach ($p in $plan) {
        $cap = if ($p.Caption) { $p.Caption } else { '_(caption)_' }
        [void]$sb.AppendLine("## Step $($p.Step) - $cap").AppendLine()
        [void]$sb.AppendLine("![Step $($p.Step)]($($p.To))").AppendLine()
    }
    if (Test-Path -LiteralPath $md) { Copy-Item -LiteralPath $md -Destination "$md.bak" -Force }   # it may hold hand-written notes
    Set-Content -LiteralPath $md -Value $sb.ToString().TrimEnd() -Encoding utf8
    $plan
}

function New-SrSeriesDoc {
    <#  Writes a .docx containing every step of a series: heading, caption, image.
        Returns the path written. #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$Folder,
        [string]$Out,
        [string]$Title,
        [int]$MaxWidthPx = 620,         # ~6.5in of usable page at 96dpi
        [switch]$NoToc
    )

    if (-not (Test-Path -LiteralPath $Folder)) { throw "Series folder not found: $Folder" }
    $Folder = (Resolve-Path -LiteralPath $Folder).Path
    if (-not $Title) { $Title = (Split-Path $Folder -Leaf) -replace '-', ' ' }
    if (-not $Out) { $Out = Join-Path $Folder ((Split-Path $Folder -Leaf) + '.docx') }

    $steps = @(Get-SrSeriesSteps -Folder $Folder)
    if ($steps.Count -eq 0) { throw "No .png steps found in $Folder" }

    Add-Type -AssemblyName System.Drawing
    $EMU = 9525                          # EMUs per pixel at 96dpi

    $body = New-Object System.Text.StringBuilder
    $rels = New-Object System.Text.StringBuilder
    $overrides = New-Object System.Text.StringBuilder
    $media = @{}

    # Title, using a real style rather than bold-and-big: the Navigation pane and any
    # table of contents key off the style's outline level, not off the font size.
    [void]$body.Append('<w:p><w:pPr><w:pStyle w:val="Title"/></w:pPr><w:r><w:t xml:space="preserve">')
    [void]$body.Append((ConvertTo-SrXmlText $Title))
    [void]$body.Append('</w:t></w:r></w:p>')

    if (-not $NoToc) {
        [void]$body.Append('<w:p><w:pPr><w:pStyle w:val="ContentsHeading"/></w:pPr><w:r><w:t>Contents</w:t></w:r></w:p>')
        # w:dirty plus <w:updateFields/> in settings.xml makes Word populate this on open
        # instead of leaving an empty placeholder.
        [void]$body.Append(
            '<w:p><w:r><w:fldChar w:fldCharType="begin" w:dirty="true"/></w:r>' +
            '<w:r><w:instrText xml:space="preserve"> TOC \o "1-2" \h \z \u </w:instrText></w:r>' +
            '<w:r><w:fldChar w:fldCharType="separate"/></w:r>' +
            '<w:r><w:t>Right-click here and choose Update Field to build the contents.</w:t></w:r>' +
            '<w:r><w:fldChar w:fldCharType="end"/></w:r></w:p>')
        [void]$body.Append('<w:p><w:r><w:br w:type="page"/></w:r></w:p>')
    }

    $n = 0
    foreach ($s in $steps) {
        $n++
        $rid = "rId$(100 + $n)"
        $imgName = "image$n.png"
        $media[$imgName] = $s.File
        [void]$rels.Append("<Relationship Id=""$rid"" Type=""http://schemas.openxmlformats.org/officeDocument/2006/relationships/image"" Target=""media/$imgName""/>")
        [void]$overrides.Append('<Default Extension="png" ContentType="image/png"/>')

        $img = [System.Drawing.Image]::FromFile($s.File)
        try { $w = $img.Width; $h = $img.Height } finally { $img.Dispose() }
        if ($w -gt $MaxWidthPx) { $h = [int][math]::Round($h * ($MaxWidthPx / $w)); $w = $MaxWidthPx }
        $cx = $w * $EMU; $cy = $h * $EMU

        $heading = "Step $n"
        if ($s.Caption) { $heading += " - $($s.Caption)" }
        [void]$body.Append('<w:p><w:pPr><w:pStyle w:val="Heading1"/></w:pPr><w:r><w:t xml:space="preserve">')
        [void]$body.Append((ConvertTo-SrXmlText $heading))
        [void]$body.Append('</w:t></w:r></w:p>')

        [void]$body.Append(@"
<w:p><w:r><w:drawing><wp:inline distT="0" distB="0" distL="0" distR="0">
<wp:extent cx="$cx" cy="$cy"/><wp:effectExtent l="0" t="0" r="0" b="0"/>
<wp:docPr id="$n" name="Step $n"/><wp:cNvGraphicFramePr/>
<a:graphic xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main">
<a:graphicData uri="http://schemas.openxmlformats.org/drawingml/2006/picture">
<pic:pic xmlns:pic="http://schemas.openxmlformats.org/drawingml/2006/picture">
<pic:nvPicPr><pic:cNvPr id="$n" name="$imgName"/><pic:cNvPicPr/></pic:nvPicPr>
<pic:blipFill><a:blip r:embed="$rid"/><a:stretch><a:fillRect/></a:stretch></pic:blipFill>
<pic:spPr><a:xfrm><a:off x="0" y="0"/><a:ext cx="$cx" cy="$cy"/></a:xfrm>
<a:prstGeom prst="rect"><a:avLst/></a:prstGeom></pic:spPr>
</pic:pic></a:graphicData></a:graphic></wp:inline></w:drawing></w:r></w:p>
"@)
    }

    $document = @"
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"
 xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"
 xmlns:wp="http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing"
 xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main"
 xmlns:pic="http://schemas.openxmlformats.org/drawingml/2006/picture">
<w:body>$($body.ToString())<w:sectPr><w:pgSz w:w="12240" w:h="15840"/>
<w:pgMar w:top="1080" w:right="1080" w:bottom="1080" w:left="1080" w:header="720" w:footer="720" w:gutter="0"/>
</w:sectPr></w:body></w:document>
"@

    # outlineLvl is the bit that matters: it is what puts a heading in the Navigation
    # pane and lets a TOC field find it. Bold-and-large text alone does neither.
    $stylesXml = @"
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<w:styles xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">
<w:docDefaults><w:rPrDefault><w:rPr>
<w:rFonts w:ascii="Segoe UI" w:hAnsi="Segoe UI" w:cs="Segoe UI"/><w:sz w:val="22"/>
</w:rPr></w:rPrDefault></w:docDefaults>
<w:style w:type="paragraph" w:default="1" w:styleId="Normal">
<w:name w:val="Normal"/><w:qFormat/>
<w:pPr><w:spacing w:after="120"/></w:pPr>
</w:style>
<w:style w:type="paragraph" w:styleId="Title">
<w:name w:val="Title"/><w:basedOn w:val="Normal"/><w:qFormat/>
<w:pPr><w:spacing w:after="360"/></w:pPr>
<w:rPr><w:b/><w:sz w:val="52"/><w:color w:val="15803D"/></w:rPr>
</w:style>
<w:style w:type="paragraph" w:styleId="Heading1">
<w:name w:val="heading 1"/><w:basedOn w:val="Normal"/><w:next w:val="Normal"/><w:qFormat/>
<w:pPr><w:keepNext/><w:outlineLvl w:val="0"/><w:spacing w:before="360" w:after="120"/></w:pPr>
<w:rPr><w:b/><w:sz w:val="30"/><w:color w:val="15803D"/></w:rPr>
</w:style>
<w:style w:type="paragraph" w:styleId="Heading2">
<w:name w:val="heading 2"/><w:basedOn w:val="Normal"/><w:next w:val="Normal"/><w:qFormat/>
<w:pPr><w:keepNext/><w:outlineLvl w:val="1"/><w:spacing w:before="240" w:after="80"/></w:pPr>
<w:rPr><w:b/><w:sz w:val="26"/></w:rPr>
</w:style>
<w:style w:type="paragraph" w:styleId="ContentsHeading">
<w:name w:val="Contents Heading"/><w:basedOn w:val="Normal"/><w:next w:val="Normal"/>
<w:pPr><w:keepNext/><w:spacing w:before="240" w:after="120"/></w:pPr>
<w:rPr><w:b/><w:sz w:val="30"/><w:color w:val="15803D"/></w:rPr>
</w:style>
<w:style w:type="paragraph" w:styleId="Caption"><w:name w:val="caption"/><w:basedOn w:val="Normal"/>
<w:rPr><w:i/><w:sz w:val="18"/><w:color w:val="595959"/></w:rPr></w:style>
</w:styles>
"@

    # Without updateFields the TOC opens as the placeholder text and looks broken.
    $settingsXml = @"
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<w:settings xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">
<w:updateFields w:val="true"/>
</w:settings>
"@

    $contentTypes = @"
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
<Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
<Default Extension="xml" ContentType="application/xml"/>
<Default Extension="png" ContentType="image/png"/>
<Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/>
<Override PartName="/word/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.styles+xml"/>
<Override PartName="/word/settings.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.settings+xml"/>
</Types>
"@

    $rootRels = @"
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
<Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/>
</Relationships>
"@

    $docRels = @"
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rIdStyles" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/><Relationship Id="rIdSettings" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/settings" Target="settings.xml"/>$($rels.ToString())</Relationships>
"@

    if (Test-Path -LiteralPath $Out) { Remove-Item -LiteralPath $Out -Force }
    $zip = [System.IO.Compression.ZipFile]::Open($Out, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        # Ordered so the XML parts land before the media, as Word expects.
        $parts = [ordered]@{
            '[Content_Types].xml'          = $contentTypes
            '_rels/.rels'                  = $rootRels
            'word/document.xml'            = $document
            'word/styles.xml'              = $stylesXml
            'word/settings.xml'            = $settingsXml
            'word/_rels/document.xml.rels' = $docRels
        }
        $utf8 = New-Object System.Text.UTF8Encoding($false)
        foreach ($part in $parts.GetEnumerator()) {
            $entry = $zip.CreateEntry($part.Key, [System.IO.Compression.CompressionLevel]::Optimal)
            $stream = $entry.Open()
            $bytes = $utf8.GetBytes([string]$part.Value)
            $stream.Write($bytes, 0, $bytes.Length)
            $stream.Dispose()
        }
        foreach ($kv in $media.GetEnumerator()) {
            $entry = $zip.CreateEntry("word/media/$($kv.Key)", [System.IO.Compression.CompressionLevel]::Optimal)
            # NOT $out: that is this function's [string]$Out parameter, and assigning a
            # Stream to it silently coerces the stream to a string.
            $mediaStream = $entry.Open()
            $bytes = [System.IO.File]::ReadAllBytes($kv.Value)
            $mediaStream.Write($bytes, 0, $bytes.Length)
            $mediaStream.Dispose()
        }
    } finally { $zip.Dispose() }

    [pscustomobject]@{ Path = $Out; Steps = $steps.Count; Title = $Title }
}
