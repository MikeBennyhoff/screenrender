# SrDeck.ps1 - turns a capture series folder into a .pptx.
#
# Same approach as SrDoc.ps1: a .pptx is a zip of OOXML parts, so this writes one rather
# than depending on PowerPoint or a library. A deck needs noticeably more scaffolding than
# a document - presentation, a slide master, a layout and a theme all have to exist and
# reference each other before a single slide is legal.
#
# One slide per step: the caption as the title, the screenshot fitted below it.

. (Join-Path $PSScriptRoot 'SrDoc.ps1')

$script:EMU_PER_IN = 914400
# 16:9. PowerPoint will letterbox a 4:3 screenshot inside this rather than distort it.
$script:SLIDE_W = 12192000
$script:SLIDE_H = 6858000

function New-SrSeriesDeck {
    <#  Writes a .pptx: a title slide, then one slide per step. Returns the path. #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$Folder,
        [string]$Out,
        [string]$Title,
        [switch]$NoTitleSlide
    )

    if (-not (Test-Path -LiteralPath $Folder)) { throw "Series folder not found: $Folder" }
    $Folder = (Resolve-Path -LiteralPath $Folder).Path
    if (-not $Title) { $Title = (Split-Path $Folder -Leaf) -replace '-', ' ' }
    if (-not $Out) { $Out = Join-Path $Folder ((Split-Path $Folder -Leaf) + '.pptx') }

    $steps = @(Get-SrSeriesSteps -Folder $Folder)
    if ($steps.Count -eq 0) { throw "No .png steps found in $Folder" }

    Add-Type -AssemblyName System.Drawing
    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem

    $accent = '15803D'

    # --- the picture frame: everything below the title bar, with a margin --------
    $margin  = [int](0.45 * $script:EMU_PER_IN)
    $titleH  = [int](0.95 * $script:EMU_PER_IN)
    $picTop  = $margin + $titleH
    $picW    = $script:SLIDE_W - 2 * $margin
    $picH    = $script:SLIDE_H - $picTop - $margin

    function New-SrTextShape {
        param([int]$Id, [string]$Name, [string]$Text, [int]$X, [int]$Y, [int]$W, [int]$H,
              [int]$SizeHundredths = 2400, [string]$Colour = '1E1E1E', [bool]$Bold = $true)
        @"
<p:sp><p:nvSpPr><p:cNvPr id="$Id" name="$Name"/><p:cNvSpPr txBox="1"/><p:nvPr/></p:nvSpPr>
<p:spPr><a:xfrm><a:off x="$X" y="$Y"/><a:ext cx="$W" cy="$H"/></a:xfrm>
<a:prstGeom prst="rect"><a:avLst/></a:prstGeom><a:noFill/></p:spPr>
<p:txBody><a:bodyPr wrap="square" lIns="0" tIns="0" rIns="0" bIns="0" anchor="ctr"><a:normAutofit/></a:bodyPr><a:lstStyle/>
<a:p><a:pPr algn="l"/><a:r><a:rPr lang="en-GB" sz="$SizeHundredths" b="$(if ($Bold) { 1 } else { 0 })" dirty="0">
<a:solidFill><a:srgbClr val="$Colour"/></a:solidFill>
<a:latin typeface="Segoe UI"/></a:rPr><a:t>$(ConvertTo-SrXmlText $Text)</a:t></a:r></a:p></p:txBody></p:sp>
"@
    }

    # --- slides -------------------------------------------------------------------
    $slides = @()      # each: @{ Xml; Rels; Media = @{name=path} }

    if (-not $NoTitleSlide) {
        $sub = "$($steps.Count) steps"
        $xml = @"
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<p:sld xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships" xmlns:p="http://schemas.openxmlformats.org/presentationml/2006/main">
<p:cSld><p:spTree><p:nvGrpSpPr><p:cNvPr id="1" name=""/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr>
<p:grpSpPr><a:xfrm><a:off x="0" y="0"/><a:ext cx="0" cy="0"/><a:chOff x="0" y="0"/><a:chExt cx="0" cy="0"/></a:xfrm></p:grpSpPr>
$(New-SrTextShape -Id 2 -Name 'Title' -Text $Title -X $margin -Y ([int]($script:SLIDE_H*0.36)) -W ($script:SLIDE_W - 2*$margin) -H ([int](1.2*$script:EMU_PER_IN)) -SizeHundredths 5400 -Colour $accent)
$(New-SrTextShape -Id 3 -Name 'Subtitle' -Text $sub -X $margin -Y ([int]($script:SLIDE_H*0.36 + 1.25*$script:EMU_PER_IN)) -W ($script:SLIDE_W - 2*$margin) -H ([int](0.6*$script:EMU_PER_IN)) -SizeHundredths 2000 -Colour '595959' -Bold $false)
</p:spTree></p:cSld><p:clrMapOvr><a:masterClrMapping/></p:clrMapOvr></p:sld>
"@
        $slides += @{ Xml = $xml; Media = @{} }
    }

    $n = 0
    foreach ($s in $steps) {
        $n++
        $img = [System.Drawing.Image]::FromFile($s.File)
        try { $iw = $img.Width; $ih = $img.Height } finally { $img.Dispose() }

        # Fit inside the frame, preserving aspect, and centre what is left over.
        $scale = [math]::Min($picW / ($iw * 9525), $picH / ($ih * 9525))
        $cx = [int]($iw * 9525 * $scale)
        $cy = [int]($ih * 9525 * $scale)
        $ox = [int]($margin + ($picW - $cx) / 2)
        $oy = [int]($picTop + ($picH - $cy) / 2)

        $heading = "Step $n"
        if ($s.Caption) { $heading += " - $($s.Caption)" }
        $imgName = "image$n.png"

        $xml = @"
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<p:sld xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships" xmlns:p="http://schemas.openxmlformats.org/presentationml/2006/main">
<p:cSld><p:spTree><p:nvGrpSpPr><p:cNvPr id="1" name=""/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr>
<p:grpSpPr><a:xfrm><a:off x="0" y="0"/><a:ext cx="0" cy="0"/><a:chOff x="0" y="0"/><a:chExt cx="0" cy="0"/></a:xfrm></p:grpSpPr>
$(New-SrTextShape -Id 2 -Name 'Title' -Text $heading -X $margin -Y $margin -W ($script:SLIDE_W - 2*$margin) -H $titleH -SizeHundredths 2800 -Colour $accent)
<p:pic><p:nvPicPr><p:cNvPr id="3" name="$imgName"/><p:cNvPicPr><a:picLocks noChangeAspect="1"/></p:cNvPicPr><p:nvPr/></p:nvPicPr>
<p:blipFill><a:blip r:embed="rId2"/><a:stretch><a:fillRect/></a:stretch></p:blipFill>
<p:spPr><a:xfrm><a:off x="$ox" y="$oy"/><a:ext cx="$cx" cy="$cy"/></a:xfrm>
<a:prstGeom prst="rect"><a:avLst/></a:prstGeom></p:spPr></p:pic>
</p:spTree></p:cSld><p:clrMapOvr><a:masterClrMapping/></p:clrMapOvr></p:sld>
"@
        $slides += @{ Xml = $xml; Media = @{ $imgName = $s.File } }
    }

    # --- fixed scaffolding ---------------------------------------------------------
    $theme = @"
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<a:theme xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main" name="ScreenRender">
<a:themeElements>
<a:clrScheme name="ScreenRender">
<a:dk1><a:sysClr val="windowText" lastClr="000000"/></a:dk1><a:lt1><a:sysClr val="window" lastClr="FFFFFF"/></a:lt1>
<a:dk2><a:srgbClr val="1E1E1E"/></a:dk2><a:lt2><a:srgbClr val="F2F2F2"/></a:lt2>
<a:accent1><a:srgbClr val="$accent"/></a:accent1><a:accent2><a:srgbClr val="8C8C8C"/></a:accent2>
<a:accent3><a:srgbClr val="FFEB3B"/></a:accent3><a:accent4><a:srgbClr val="1670C0"/></a:accent4>
<a:accent5><a:srgbClr val="B06000"/></a:accent5><a:accent6><a:srgbClr val="595959"/></a:accent6>
<a:hlink><a:srgbClr val="1670C0"/></a:hlink><a:folHlink><a:srgbClr val="954F72"/></a:folHlink>
</a:clrScheme>
<a:fontScheme name="ScreenRender">
<a:majorFont><a:latin typeface="Segoe UI"/><a:ea typeface=""/><a:cs typeface=""/></a:majorFont>
<a:minorFont><a:latin typeface="Segoe UI"/><a:ea typeface=""/><a:cs typeface=""/></a:minorFont>
</a:fontScheme>
<a:fmtScheme name="ScreenRender">
<a:fillStyleLst>
<a:solidFill><a:schemeClr val="phClr"/></a:solidFill>
<a:solidFill><a:schemeClr val="phClr"/></a:solidFill>
<a:solidFill><a:schemeClr val="phClr"/></a:solidFill>
</a:fillStyleLst>
<a:lnStyleLst>
<a:ln w="6350"><a:solidFill><a:schemeClr val="phClr"/></a:solidFill><a:prstDash val="solid"/></a:ln>
<a:ln w="12700"><a:solidFill><a:schemeClr val="phClr"/></a:solidFill><a:prstDash val="solid"/></a:ln>
<a:ln w="19050"><a:solidFill><a:schemeClr val="phClr"/></a:solidFill><a:prstDash val="solid"/></a:ln>
</a:lnStyleLst>
<a:effectStyleLst><a:effectStyle><a:effectLst/></a:effectStyle><a:effectStyle><a:effectLst/></a:effectStyle><a:effectStyle><a:effectLst/></a:effectStyle></a:effectStyleLst>
<a:bgFillStyleLst>
<a:solidFill><a:schemeClr val="phClr"/></a:solidFill>
<a:solidFill><a:schemeClr val="phClr"/></a:solidFill>
<a:solidFill><a:schemeClr val="phClr"/></a:solidFill>
</a:bgFillStyleLst>
</a:fmtScheme></a:themeElements><a:objectDefaults/><a:extraClrSchemeLst/></a:theme>
"@

    $emptyTree = @'
<p:cSld><p:spTree><p:nvGrpSpPr><p:cNvPr id="1" name=""/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr>
<p:grpSpPr><a:xfrm><a:off x="0" y="0"/><a:ext cx="0" cy="0"/><a:chOff x="0" y="0"/><a:chExt cx="0" cy="0"/></a:xfrm></p:grpSpPr>
</p:spTree></p:cSld>
'@

    $slideMaster = @"
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<p:sldMaster xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships" xmlns:p="http://schemas.openxmlformats.org/presentationml/2006/main">
$emptyTree
<p:clrMap bg1="lt1" tx1="dk1" bg2="lt2" tx2="dk2" accent1="accent1" accent2="accent2" accent3="accent3" accent4="accent4" accent5="accent5" accent6="accent6" hlink="hlink" folHlink="folHlink"/>
<p:sldLayoutIdLst><p:sldLayoutId id="2147483649" r:id="rId1"/></p:sldLayoutIdLst>
</p:sldMaster>
"@

    $slideLayout = @"
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<p:sldLayout xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships" xmlns:p="http://schemas.openxmlformats.org/presentationml/2006/main" type="blank" preserve="1">
$emptyTree
<p:clrMapOvr><a:masterClrMapping/></p:clrMapOvr></p:sldLayout>
"@

    $sldIds = ''
    for ($i = 1; $i -le $slides.Count; $i++) { $sldIds += "<p:sldId id=""$(255 + $i)"" r:id=""rIdS$i""/>" }

    $presentation = @"
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<p:presentation xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships" xmlns:p="http://schemas.openxmlformats.org/presentationml/2006/main">
<p:sldMasterIdLst><p:sldMasterId id="2147483648" r:id="rIdMaster"/></p:sldMasterIdLst>
<p:sldIdLst>$sldIds</p:sldIdLst>
<p:sldSz cx="$($script:SLIDE_W)" cy="$($script:SLIDE_H)"/>
<p:notesSz cx="$($script:SLIDE_H)" cy="$($script:SLIDE_W)"/>
</p:presentation>
"@

    $presRels = New-Object System.Text.StringBuilder
    [void]$presRels.Append('<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">')
    [void]$presRels.Append('<Relationship Id="rIdMaster" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideMaster" Target="slideMasters/slideMaster1.xml"/>')
    for ($i = 1; $i -le $slides.Count; $i++) {
        [void]$presRels.Append("<Relationship Id=""rIdS$i"" Type=""http://schemas.openxmlformats.org/officeDocument/2006/relationships/slide"" Target=""slides/slide$i.xml""/>")
    }
    [void]$presRels.Append('</Relationships>')

    $ctypes = New-Object System.Text.StringBuilder
    [void]$ctypes.Append('<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">')
    [void]$ctypes.Append('<Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>')
    [void]$ctypes.Append('<Default Extension="xml" ContentType="application/xml"/>')
    [void]$ctypes.Append('<Default Extension="png" ContentType="image/png"/>')
    [void]$ctypes.Append('<Override PartName="/ppt/presentation.xml" ContentType="application/vnd.openxmlformats-officedocument.presentationml.presentation.main+xml"/>')
    [void]$ctypes.Append('<Override PartName="/ppt/slideMasters/slideMaster1.xml" ContentType="application/vnd.openxmlformats-officedocument.presentationml.slideMaster+xml"/>')
    [void]$ctypes.Append('<Override PartName="/ppt/slideLayouts/slideLayout1.xml" ContentType="application/vnd.openxmlformats-officedocument.presentationml.slideLayout+xml"/>')
    [void]$ctypes.Append('<Override PartName="/ppt/theme/theme1.xml" ContentType="application/vnd.openxmlformats-officedocument.theme+xml"/>')
    for ($i = 1; $i -le $slides.Count; $i++) {
        [void]$ctypes.Append("<Override PartName=""/ppt/slides/slide$i.xml"" ContentType=""application/vnd.openxmlformats-officedocument.presentationml.slide+xml""/>")
    }
    [void]$ctypes.Append('</Types>')

    $rootRels = @'
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
<Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="ppt/presentation.xml"/>
</Relationships>
'@

    # --- write the package ----------------------------------------------------------
    if (Test-Path -LiteralPath $Out) { Remove-Item -LiteralPath $Out -Force }
    $zip = [System.IO.Compression.ZipFile]::Open($Out, [System.IO.Compression.ZipArchiveMode]::Create)
    $utf8 = New-Object System.Text.UTF8Encoding($false)
    try {
        $parts = [ordered]@{
            '[Content_Types].xml'                       = $ctypes.ToString()
            '_rels/.rels'                               = $rootRels
            'ppt/presentation.xml'                      = $presentation
            'ppt/_rels/presentation.xml.rels'           = $presRels.ToString()
            'ppt/theme/theme1.xml'                      = $theme
            'ppt/slideMasters/slideMaster1.xml'         = $slideMaster
            'ppt/slideMasters/_rels/slideMaster1.xml.rels' = '<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideLayout" Target="../slideLayouts/slideLayout1.xml"/><Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/theme" Target="../theme/theme1.xml"/></Relationships>'
            'ppt/slideLayouts/slideLayout1.xml'         = $slideLayout
            'ppt/slideLayouts/_rels/slideLayout1.xml.rels' = '<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideMaster" Target="../slideMasters/slideMaster1.xml"/></Relationships>'
        }
        for ($i = 1; $i -le $slides.Count; $i++) {
            $parts["ppt/slides/slide$i.xml"] = $slides[$i - 1].Xml
            $r = '<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideLayout" Target="../slideLayouts/slideLayout1.xml"/>'
            foreach ($m in $slides[$i - 1].Media.Keys) {
                $r += "<Relationship Id=""rId2"" Type=""http://schemas.openxmlformats.org/officeDocument/2006/relationships/image"" Target=""../media/$m""/>"
            }
            $parts["ppt/slides/_rels/slide$i.xml.rels"] = $r + '</Relationships>'
        }

        foreach ($part in $parts.GetEnumerator()) {
            $entry = $zip.CreateEntry($part.Key, [System.IO.Compression.CompressionLevel]::Optimal)
            $stream = $entry.Open()
            $bytes = $utf8.GetBytes([string]$part.Value)
            $stream.Write($bytes, 0, $bytes.Length)
            $stream.Dispose()
        }
        foreach ($sl in $slides) {
            foreach ($m in $sl.Media.GetEnumerator()) {
                $entry = $zip.CreateEntry("ppt/media/$($m.Key)", [System.IO.Compression.CompressionLevel]::Optimal)
                $ms = $entry.Open()
                $bytes = [System.IO.File]::ReadAllBytes($m.Value)
                $ms.Write($bytes, 0, $bytes.Length)
                $ms.Dispose()
            }
        }
    } finally { $zip.Dispose() }

    [pscustomobject]@{ Path = $Out; Slides = $slides.Count; Steps = $steps.Count; Title = $Title }
}
