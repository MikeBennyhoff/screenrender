<#
.SYNOPSIS
    ScreenRender - screen capture with arrows, callouts and redaction. Headless CLI.

.DESCRIPTION
    Commands:
      capture    Grab the screen / a monitor / a window / a region, annotate, save.
      annotate   Apply annotations to an existing image file.
      windows    List visible top-level windows (title + bounds) to target with -Window.
      profiles   Show the configured output profiles.

    Annotation coordinates are IMAGE coordinates - relative to the captured image's
    top-left, after -Crop. Use `windows` and a full-screen capture to find them.

.EXAMPLE
    .\ScreenRender.ps1 capture -Window "Fabric*" -Slug workspace-list

.EXAMPLE
    .\ScreenRender.ps1 capture -Monitor 1 -Profile email `
        -Arrow "820,410,640,360" -Badge "1,830,415" -Redact "120,700,340,20"

.EXAMPLE
    .\ScreenRender.ps1 annotate .\shot.png -Redact "10,10,200,18,solid" -Out clean.png
#>
[CmdletBinding()]
param(
    [Parameter(Position = 0)]
    [ValidateSet('capture', 'scroll', 'annotate', 'edit', 'scan', 'ocr', 'doc', 'deck', 'script', 'video',
                 'resize', 'skill',
                 'renumber', 'windows', 'profiles', 'help')]
    [string]$Command = 'help',

    # capture: input file for `annotate`, or a title pattern for `windows`
    [Parameter(Position = 1)][string]$Target,

    # --- capture source (pick one; defaults to -Full) ---
    [switch]$Full,
    [int]$Monitor,
    [string]$Window,
    [string[]]$Region,
    [int]$Delay = 0,
    [switch]$NoActivate,

    # --- annotations (repeatable) ---
    [string[]]$Arrow,      # "x1,y1,x2,y2[,#hex]"
    [string[]]$Box,        # "x,y,w,h[,#hex]"
    [string[]]$Highlight,  # "x,y,w,h[,#hex]"
    [string[]]$Badge,      # "n,x,y"
    [string[]]$Text,       # "x,y,some text"
    [string[]]$Redact,     # "x,y,w,h[,solid|pixelate|blur]"
    [string[]]$Crop,       # x,y,w,h
    [string]$Spec,         # JSON file: an array of annotation objects

    # --- output ---
    [string]$Out,
    [string]$Slug,
    [string]$ProfileName = 'default',
    [string]$Series,
    [string]$Caption,
    [int]$MaxWidth = -1,
    [ValidateSet('none', 'top', 'bottom')][string]$Band,
    [int]$Border = -1,                 # 0 disables; -1 means "leave the profile alone"
    [string]$BorderColor,
    [switch]$Clip,
    [switch]$Apply,
    [int]$Pad = 3,

    # --- resize / wait ---
    [string[]]$Size,        # resize: w,h of the VISIBLE frame
    [string[]]$Position,    # resize: x,y
    [switch]$NoRaise,       # resize: leave it behind whatever is in front
    [string]$WaitFor,       # capture: poll with OCR until this regex appears
    [int]$WaitTimeout = 30000,

    # --- scroll ---
    [int]$Notches = 3,
    [int]$MaxShots = 30,
    [ValidateSet('Auto','Message','Pointer')][string]$ScrollBy = 'Auto',

    # --- video ---
    [double]$Fade = 0.7,  # crossfade seconds between slides (0 = hard cuts)

    # --- ocr ---
    [string]$Find,       # regex: report only matching words, with their boxes
    [string]$Expect,     # regex: assert the text is present; exit 1 if not
    [switch]$Json,

    [switch]$Quiet
)

$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'lib\SrCore.psm1') -Force

function Split-SrArg {
    param([string]$Value, [int]$Min, [string]$Flag, [int]$Max)
    $parts = $Value -split ','
    if ($parts.Count -lt $Min) { throw "-$Flag '$Value' needs at least $Min comma-separated values." }
    # Extra values would be dropped without a word - for a redaction that means something stays visible.
    if ($parts.Count -gt $Max) { throw "-$Flag '$Value' has too many values. Nothing was saved. For several items use -Spec, or call ScreenRender.ps1 from PowerShell." }
    $parts
}

# -Region, -Crop, -Size and -Position arrive as one string through sr.cmd and as an array from PowerShell.
function ConvertTo-SrInts([string[]]$Value, [int]$Count, [string]$Flag) {
    if (-not $Value) { return $null }
    $n = @($Value | ForEach-Object { $_ -split ',' } | ForEach-Object { [int]$_.Trim() })
    if ($n.Count -ne $Count) { throw "-$Flag needs $Count comma-separated numbers." }
    , [int[]]$n
}

function Get-SrAnnotationList {
    <#  Turns the flat CLI strings into the same annotation objects a -Spec file holds,
        so both paths feed one renderer. #>
    $list = [System.Collections.Generic.List[object]]::new()

    if ($Spec) {
        if (-not (Test-Path -LiteralPath $Spec)) { throw "Spec file not found: $Spec" }
        $parsed = Get-Content -LiteralPath $Spec -Raw | ConvertFrom-Json
        if ($parsed -isnot [System.Array]) { $parsed = @($parsed) }
        foreach ($a in $parsed) { $list.Add($a) }
    }

    foreach ($v in $Redact) {
        $p = Split-SrArg $v 4 'Redact' 6
        if ($p.Count -ge 6 -and $p[5] -notmatch '^\s*\d*\s*$') { throw "-Redact '$v' is not x,y,w,h[,mode[,block]]. Nothing was saved." }
        $o = [ordered]@{ type = 'redact'; rect = @([int]$p[0], [int]$p[1], [int]$p[2], [int]$p[3]) }
        if ($p.Count -ge 5 -and $p[4]) { $o.mode = $p[4].Trim() }
        if ($p.Count -ge 6 -and $p[5]) { $o.block = [int]$p[5] }
        $list.Add([pscustomobject]$o)
    }
    foreach ($v in $Highlight) {
        $p = Split-SrArg $v 4 'Highlight' 5
        $o = [ordered]@{ type = 'highlight'; rect = @([int]$p[0], [int]$p[1], [int]$p[2], [int]$p[3]) }
        if ($p.Count -ge 5 -and $p[4]) { $o.color = $p[4].Trim() }
        $list.Add([pscustomobject]$o)
    }
    foreach ($v in $Box) {
        $p = Split-SrArg $v 4 'Box' 5
        $o = [ordered]@{ type = 'box'; rect = @([int]$p[0], [int]$p[1], [int]$p[2], [int]$p[3]) }
        if ($p.Count -ge 5 -and $p[4]) { $o.color = $p[4].Trim() }
        $list.Add([pscustomobject]$o)
    }
    foreach ($v in $Arrow) {
        $p = Split-SrArg $v 4 'Arrow' 5
        $o = [ordered]@{ type = 'arrow'; from = @([int]$p[0], [int]$p[1]); to = @([int]$p[2], [int]$p[3]) }
        if ($p.Count -ge 5 -and $p[4]) { $o.color = $p[4].Trim() }
        $list.Add([pscustomobject]$o)
    }
    foreach ($v in $Badge) {
        $p = Split-SrArg $v 3 'Badge' 3
        $list.Add([pscustomobject]@{ type = 'badge'; n = [int]$p[0]; at = @([int]$p[1], [int]$p[2]) })
    }
    foreach ($v in $Text) {
        # Only the first two commas are separators; the rest belongs to the caption.
        $p = $v -split ',', 3
        if ($p.Count -lt 3) { throw "-Text '$v' must be 'x,y,the text'." }
        $list.Add([pscustomobject]@{ type = 'text'; at = @([int]$p[0], [int]$p[1]); text = $p[2] })
    }

    , $list.ToArray()
}

function Resolve-SrExplicitPath {
    # Returns $null when no -Out was given, which tells the exporter to name the file
    # itself from the profile, series and slug.
    if (-not $Out) { return $null }
    $p = if ([System.IO.Path]::IsPathRooted($Out)) { $Out } else { Join-Path (Get-Location).Path $Out }
    if (-not [System.IO.Path]::GetExtension($p)) { $p += '.png' }
    $p
}

function Write-SrResult {
    param($Result, $Cfg)
    if ($Quiet) { Write-Output $Result.Path; return }
    Write-Host "Saved: $($Result.Path)" -ForegroundColor Green
    $bits = @("$($Result.Width) x $($Result.Height)", "profile=$($Cfg.ProfileName)")
    if ($Cfg.Clipboard) { $bits += "clipboard=$(if ($Result.Clipboard) { 'yes' } else { 'FAILED' })" }
    Write-Host ("  " + ($bits -join '  ')) -ForegroundColor DarkGray
    if ($Result.StepsPath) { Write-Host "  steps: $($Result.StepsPath)" -ForegroundColor DarkGray }
    Write-Output $Result.Path
}

# ---------------------------------------------------------------------------

$regionValues = ConvertTo-SrInts $Region 4 'Region'; $cropValues = ConvertTo-SrInts $Crop 4 'Crop'
$sizeValues = ConvertTo-SrInts $Size 2 'Size'; $positionValues = ConvertTo-SrInts $Position 2 'Position'
if ($Command -in 'capture', 'scroll' -and $Target) { throw "$Command does not take '$Target'. Quote each value, or use -Spec for several annotations. Nothing was saved." }
if ($Command -eq 'scan' -and ($Redact -or $Spec -or $Crop -or $Box -or $Arrow -or $Badge -or $Text -or $Highlight)) { throw 'scan does not take annotations or -Crop. Run scan first, then annotate the result. Nothing was saved.' }
if ($Out -and -not [System.IO.Path]::IsPathRooted($Out)) { $Out = Join-Path (Get-Location).ProviderPath $Out }

$config = Get-SrConfig

switch ($Command) {

    'windows' {
        $pattern = if ($Target) { $Target } elseif ($Window) { $Window } else { $null }
        Get-SrWindow -Pattern $pattern |
            Format-Table @{ n = 'Title'; e = { if ($_.Title.Length -gt 62) { $_.Title.Substring(0, 59) + '...' } else { $_.Title } } },
                         @{ n = 'X';   e = { if ($_.Minimized) { '-' } else { $_.X } };      a = 'right' },
                         @{ n = 'Y';   e = { if ($_.Minimized) { '-' } else { $_.Y } };      a = 'right' },
                         @{ n = 'W';   e = { if ($_.Minimized) { '-' } else { $_.Width } };  a = 'right' },
                         @{ n = 'H';   e = { if ($_.Minimized) { '-' } else { $_.Height } }; a = 'right' },
                         @{ n = 'State'; e = { if ($_.Minimized) { 'min' } else { '' } } } -AutoSize
    }

    'profiles' {
        Write-Host "Output root: $($config.OutputDir)" -ForegroundColor Cyan
        foreach ($p in $config.Profiles.PSObject.Properties.Name) {
            $r = Resolve-SrProfile -Config $config -Name $p
            $flags = @()
            if ($r.MaxWidth -gt 0) { $flags += "maxwidth=$($r.MaxWidth)" }
            if ($r.Shadow)         { $flags += 'shadow' }
            if ($r.Clipboard)      { $flags += 'clipboard' }
            if ($r.StepsFile)      { $flags += 'steps.md' }
            if ($r.BandPosition -and $r.BandPosition -ne 'none') { $flags += "band=$($r.BandPosition)" }
            '{0,-10} {1,-28} {2}' -f $p, $r.OutputDir, ($flags -join ' ')
        }
    }

    'renumber' {
        . (Join-Path $PSScriptRoot 'lib\SrDoc.ps1')
        if (-not $Target) { throw "renumber needs a series name or folder" }
        $folder = $Target
        if (-not (Test-Path -LiteralPath $folder)) {
            $tcfg = Resolve-SrProfile -Config $config -Name $(if ($ProfileName -ne 'default') { $ProfileName } else { 'training' })
            $folder = Join-Path $tcfg.OutputDir (Get-SrSlug $Target)
        }
        if (-not (Test-Path -LiteralPath $folder)) { throw "Series not found: $Target (looked in $folder)" }

        $plan = @(Invoke-SrRenumber -Folder $folder -Apply:$Apply)
        $moved = @($plan | Where-Object Changed)
        if ($moved.Count -eq 0) { Write-Host "Already contiguous - nothing to renumber." -ForegroundColor Green; return }
        foreach ($m in $plan) {
            $mark = if ($m.Changed) { '->' } else { '  ' }
            Write-Host ('  {0,-28} {1} {2}' -f $m.From, $mark, $(if ($m.Changed) { $m.To } else { '' }))
        }
        if ($Apply) { Write-Host "Renumbered $($moved.Count) file(s) and rewrote steps.md." -ForegroundColor Green }
        else { Write-Host "
Preview only. Re-run with -Apply to rename and rewrite steps.md." -ForegroundColor DarkGray }
    }

    { $_ -in 'script', 'video' } {
        . (Join-Path $PSScriptRoot 'lib\SrVideo.ps1')
        if (-not $Target) { throw "$Command needs a series name or folder" }
        $folder = $Target
        if (-not (Test-Path -LiteralPath $folder)) {
            $tcfg = Resolve-SrProfile -Config $config -Name $(if ($ProfileName -ne 'default') { $ProfileName } else { 'training' })
            $folder = Join-Path $tcfg.OutputDir (Get-SrSlug $Target)
        }
        if (-not (Test-Path -LiteralPath $folder)) { throw "Series not found: $Target (looked in $folder)" }

        if ($Command -eq 'script') {
            $r = New-SrSeriesScript -Folder $folder -Out $Out
            if ($Quiet) { Write-Output $r.Path; return }
            Write-Host "Wrote: $($r.Path)" -ForegroundColor Green
            Write-Host "  $($r.Lines) line(s), seeded from the step captions. Edit the text, then render" -ForegroundColor DarkGray
            Write-Host "  with your text-to-speech tool so each clip lands beside its image, and run: sr video ""$Target""" -ForegroundColor DarkGray
            Write-Output $r.Path
            return
        }

        $secs = if ($Delay -gt 0) { [double]$Delay / 1000.0 } else { 4.0 }
        $r = New-SrSeriesVideo -Folder $folder -Out $Out -Seconds $secs -Fade $Fade
        if ($Quiet) { Write-Output $r.Path; return }
        Write-Host "Wrote: $($r.Path)" -ForegroundColor Green
        Write-Host ("  {0} slide(s), {1} narrated, {2}s total{3}" -f `
            $r.Steps, $r.Narrated, $r.Duration, $(if ($r.HasAudio) { '' } else { '  (silent - no narration clips found)' })) -ForegroundColor DarkGray
        if ($r.Checks) {
            $blank = @($r.Checks | Where-Object { -not $_.NotBlank })
            $r.Checks | Format-Table Step, At, Seconds, Luminance, NotBlank, Narrated -AutoSize
            if ($blank.Count -gt 0) {
                Write-Host "WARNING: $($blank.Count) slide(s) rendered blank - check the source images." -ForegroundColor Red
            } else {
                Write-Host "  every slide verified non-blank." -ForegroundColor DarkGray
            }
        }
        Write-Host "  Watch it before sending it out - pacing and narration quality are not machine-checkable." -ForegroundColor Yellow
        Write-Output $r.Path
    }

    'deck' {
        . (Join-Path $PSScriptRoot 'lib\SrDeck.ps1')
        if (-not $Target) { throw "deck needs a series name or folder" }
        $folder = $Target
        if (-not (Test-Path -LiteralPath $folder)) {
            $tcfg = Resolve-SrProfile -Config $config -Name $(if ($ProfileName -ne 'default') { $ProfileName } else { 'training' })
            $folder = Join-Path $tcfg.OutputDir (Get-SrSlug $Target)
        }
        if (-not (Test-Path -LiteralPath $folder)) { throw "Series not found: $Target (looked in $folder)" }
        $r = New-SrSeriesDeck -Folder $folder -Out $Out -Title $Caption
        if ($Quiet) { Write-Output $r.Path; return }
        Write-Host "Wrote: $($r.Path)" -ForegroundColor Green
        Write-Host "  $($r.Slides) slide(s) from $($r.Steps) step(s), titled '$($r.Title)'" -ForegroundColor DarkGray
        Write-Output $r.Path
    }

    'doc' {
        . (Join-Path $PSScriptRoot 'lib\SrDoc.ps1')
        if (-not $Target) { throw "doc needs a series name or folder: ScreenRender.ps1 doc ""Fabric Lakehouse Setup""" }

        # Accept either a path or a series name resolved under the training profile.
        $folder = $Target
        if (-not (Test-Path -LiteralPath $folder)) {
            $tcfg = Resolve-SrProfile -Config $config -Name $(if ($ProfileName -ne 'default') { $ProfileName } else { 'training' })
            $folder = Join-Path $tcfg.OutputDir (Get-SrSlug $Target)
        }
        if (-not (Test-Path -LiteralPath $folder)) { throw "Series not found: $Target (looked in $folder)" }

        $res = New-SrSeriesDoc -Folder $folder -Out $Out -Title $Caption
        if ($Quiet) { Write-Output $res.Path; return }
        Write-Host "Wrote: $($res.Path)" -ForegroundColor Green
        Write-Host "  $($res.Steps) step(s), titled '$($res.Title)'" -ForegroundColor DarkGray
        Write-Output $res.Path
    }

    'ocr' {
        <#  Reads the text out of an image, or straight off a live window/region.

            This is the perception primitive: it turns "I think that dialog is open" into
            a check, and gives NATIVE-resolution boxes for locating an element exactly -
            better than eyeballing a capture, which arrives downscaled. #>

        $temp = $null
        try {
            if ($Target) {
                if (-not (Test-Path -LiteralPath $Target)) { throw "Image not found: $Target" }
                $src = (Resolve-Path -LiteralPath $Target).Path
            } else {
                # No file given: grab the live screen/window/region first.
                $capArgs = @{ DelayMs = $Delay }
                if ($NoActivate)        { $capArgs.NoActivate = $true }
                if     ($Window)        { $capArgs.Window = $Window }
                elseif ($regionValues)        { $capArgs.Region = $regionValues }
                elseif ($Monitor -gt 0) { $capArgs.Monitor = $Monitor }
                else                    { $capArgs.Full = $true }

                $cap = Invoke-SrCapture @capArgs
                $temp = Join-Path ([System.IO.Path]::GetTempPath()) ("sr-ocr-$([guid]::NewGuid().ToString('N')).png")
                try { $cap.Bitmap.Save($temp, [System.Drawing.Imaging.ImageFormat]::Png) } finally { $cap.Bitmap.Dispose() }
                $src = $temp
            }

            [ScreenRender.OcrWord[]]$words = Invoke-SrOcr -Path $src

            if ($Expect) {
                $all = ($words | ForEach-Object { $_.text }) -join ' '
                $hit = $all -match $Expect
                if (-not $Quiet) {
                    if ($hit) { Write-Host "FOUND: /$Expect/" -ForegroundColor Green }
                    else      { Write-Host "NOT FOUND: /$Expect/  ($($words.Count) words read)" -ForegroundColor Yellow }
                }
                if (-not $hit) { exit 1 }
                return
            }

            if ($Find) {
                $hits = @($words | Where-Object { $_.text -match $Find })
                if ($hits.Count -eq 0) { if (-not $Quiet) { Write-Host "No words match /$Find/" -ForegroundColor Yellow }; exit 1 }
                if ($Json) { $hits | Select-Object text, x, y, w, h | ConvertTo-Json -Depth 3 }
                else { $hits | ForEach-Object { "{0,-28} {1},{2}  {3}x{4}" -f $_.text, $_.x, $_.y, $_.w, $_.h } }
                return
            }

            if ($Json) { $words | Select-Object text, x, y, w, h, line | ConvertTo-Json -Depth 3; return }

            # Default: the text, one line at a time, in reading order.
            $seen = $null
            foreach ($wd in $words) {
                if ($wd.line -and $wd.line -ne $seen) { $wd.line; $seen = $wd.line }
            }
        } finally {
            if ($temp -and (Test-Path -LiteralPath $temp)) { Remove-Item -LiteralPath $temp -Force -EA SilentlyContinue }
        }
    }

    'scroll' {
        $cfg = Resolve-SrProfile -Config $config -Name $ProfileName
        if ($MaxWidth -ge 0) { $cfg.MaxWidth = $MaxWidth }
        if ($Clip)           { $cfg.Clipboard = $true }
        if ($Band)           { $cfg.BandPosition = $Band }
        if ($Border -ge 0)   { $cfg.BorderWidth = $Border }
        if ($Series)         { $cfg.Series  = $Series }
        if ($Caption)        { $cfg.Caption = $Caption }

        $args = @{ Notches = $Notches; MaxShots = $MaxShots; ScrollBy = $ScrollBy }
        if ($Delay -gt 0) { $args.SettleMs = $Delay }
        if     ($Window) { $args.Window = $Window }
        elseif ($regionValues) { $args.Region = $regionValues }
        else { throw "scroll needs -Window or -Region" }

        $res = Invoke-SrScrollCapture @args -Verbose:$VerbosePreference
        if (-not $res.Bitmap) { throw "Nothing captured." }
        $bmp = $res.Bitmap
        try {
            if ($cropValues) { $cropped = Invoke-SrCrop -Bitmap $bmp -Rect $cropValues; $bmp.Dispose(); $bmp = $cropped }
            $ann = Get-SrAnnotationList
            # NOT $out - that is this script's [string]$Out parameter, and assigning a
            # SaveResult to it silently coerces the object to a string.
            $saved = Export-SrImage -Bitmap $bmp -Config $cfg -Annotations $ann `
                                  -Path (Resolve-SrExplicitPath) `
                                  -Slug $(if ($Slug) { $Slug } else { 'scroll' }) `
                                  -Source $res.Source `
                                  -Extra @{ scrollShots = $res.Shots; scrollMethod = $res.Method }
            if (-not $Quiet) {
                Write-Host "Stitched $($res.Shots) capture(s) by $($res.Method.ToLower()) scrolling." -ForegroundColor Green
                if ($res.ChromeTop -gt 0 -or $res.ChromeBottom -gt 0) {
                    Write-Host "  static chrome kept once: $($res.ChromeTop)px top, $($res.ChromeBottom)px bottom" -ForegroundColor DarkGray
                }
                $res.Steps | Where-Object { $_.Index -gt 0 } |
                    Format-Table @{n='shot';e={$_.Index}}, @{n='overlap';e={$_.Overlap}},
                                 @{n='new rows';e={$_.Added}},
                                 @{n='match';e={'{0:P0}' -f $_.Confidence}} -AutoSize
                $weak = @($res.Steps | Where-Object { $_.Index -gt 0 -and $_.Overlap -eq 0 })
                if ($weak.Count -gt 0) { Write-Host "WARNING: $($weak.Count) seam(s) had no detectable overlap - content may be missing there." -ForegroundColor Red }
            }
            Write-SrResult -Result $saved -Cfg $cfg
        } finally { $bmp.Dispose() }
    }

    'skill' {
        <#  The agent skill lives in this folder so it is versioned with the CLI it
            documents. Installing writes a copy to the user-level Claude skills folder with
            this folder's path filled in; this command reports when the two differ. #>
        $src = Join-Path $PSScriptRoot 'skill\SKILL.md'
        $dstDir = Join-Path $env:USERPROFILE '.claude\skills\screen-capture'
        $dst = Join-Path $dstDir 'SKILL.md'
        if (-not (Test-Path -LiteralPath $src)) { throw "Missing $src" }

        $text = (Get-Content -LiteralPath $src -Raw).Replace('{SR}', $PSScriptRoot)
        $installed = if (Test-Path -LiteralPath $dst) { Get-Content -LiteralPath $dst -Raw } else { $null }

        if (-not $Apply) {
            Write-Host "repo    : $src" -ForegroundColor DarkGray
            Write-Host "deployed: $dst" -ForegroundColor DarkGray
            if (-not $installed)        { Write-Host "NOT INSTALLED - run: sr skill -Apply" -ForegroundColor Yellow }
            elseif ($installed -ceq $text) { Write-Host "in sync" -ForegroundColor Green }
            else                        { Write-Host "DRIFTED - the deployed copy differs from the repo. sr skill -Apply overwrites it." -ForegroundColor Yellow }
            return
        }

        New-Item -ItemType Directory -Force -Path $dstDir | Out-Null
        Set-Content -LiteralPath $dst -Value $text -NoNewline -Encoding utf8
        Write-Host "Installed: $dst" -ForegroundColor Green
        Write-Host "  from $src" -ForegroundColor DarkGray
    }

    'resize' {
        $pattern = if ($Target) { $Target } elseif ($Window) { $Window } else { $null }
        if (-not $pattern) { throw "resize needs a window title pattern: ScreenRender.ps1 resize ""Fabric*"" -Size 1280,800" }
        if (-not $sizeValues -and -not $positionValues) { throw "give -Size w,h and/or -Position x,y" }
        $r = Set-SrWindowSize -Window $pattern -Size $sizeValues -Position $positionValues -NoRaise:$NoRaise
        if ($Quiet) { return }
        Write-Host "$($r.Title)" -ForegroundColor Green
        Write-Host "  now $($r.Width) x $($r.Height) at $($r.X),$($r.Y)" -ForegroundColor DarkGray
        if ($sizeValues -and ($r.Width -ne $sizeValues[0] -or $r.Height -ne $sizeValues[1])) {
            Write-Host "  note: the app refused the exact size (minimum size, or it snaps to a grid)." -ForegroundColor Yellow
        }
    }

    'scan' {
        if (-not $Target) { throw "scan needs an image: ScreenRender.ps1 scan <file.png> [-Apply]" }
        if (-not (Test-Path -LiteralPath $Target)) { throw "Image not found: $Target" }
        $src = (Resolve-Path -LiteralPath $Target).Path

        [ScreenRender.Finding[]]$findings = Find-SrSecrets -Path $src
        if (-not $findings -or $findings.Count -eq 0) {
            Write-Host "No likely secrets found in $src" -ForegroundColor Green
            Write-Host "  OCR only sees text it can resolve - this is a second pair of eyes, not a guarantee." -ForegroundColor DarkGray
            return
        }

        Write-Host "$($findings.Count) likely secret(s) in $src" -ForegroundColor Yellow
        foreach ($f in $findings) {
            $c = if ($f.Confidence -eq 'high') { 'Red' } else { 'DarkYellow' }
            Write-Host ("  [{0,-6}] {1,-18} {2},{3} {4}x{5}  {6}" -f
                $f.Confidence, $f.Kind, $f.X, $f.Y, $f.W, $f.H,
                ($f.Text.Substring(0, [math]::Min(2, $f.Text.Length)) + '***')) -ForegroundColor $c   # never print the secret itself
        }

        $redactions = [ScreenRender.Secrets]::ToRedactions($findings, $Pad)
        if (-not $Apply) {
            Write-Host "`nRe-run with -Apply to redact them (solid, unrecoverable), or copy this into a -Spec file:" -ForegroundColor DarkGray
            [ScreenRender.Renderer]::ToJson($redactions)
            return
        }

        $cfg = Resolve-SrProfile -Config $config -Name $ProfileName
        $img = [System.Drawing.Image]::FromFile($src)
        $bmp = New-Object System.Drawing.Bitmap($img.Width, $img.Height,
            [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        try { $g.DrawImage($img, 0, 0, $img.Width, $img.Height) } finally { $g.Dispose(); $img.Dispose() }
        try {
            $path = Resolve-SrExplicitPath
            if (-not $path) { $path = $src }   # in place
            $res = Export-SrImage -Bitmap $bmp -Config $cfg -Annotations $redactions `
                                  -Path $path -Source "scan:$src"
            Write-Host ""
            Write-Host "Redacted $($redactions.Count) region(s)." -ForegroundColor Green
            Write-SrResult -Result $res -Cfg $cfg
        } finally { $bmp.Dispose() }
    }

    'edit' {
        # The editor needs a message loop in an STA apartment; this CLI runs MTA.
        $ui = Join-Path $PSScriptRoot 'ScreenRenderUI.ps1'
        $argv = @('-sta', '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $ui, '-Profile', $ProfileName)
        if ($Target) { $argv += @('-Edit', (Resolve-Path -LiteralPath $Target).Path) } else { $argv += '-Region' }
        if ($Series)  { $argv += @('-Series', $Series) }
        if ($Caption) { $argv += @('-Caption', $Caption) }
        & pwsh @argv
    }

    'capture' {
        $cfg = Resolve-SrProfile -Config $config -Name $ProfileName
        if ($MaxWidth -ge 0) { $cfg.MaxWidth = $MaxWidth }
        if ($Clip)           { $cfg.Clipboard = $true }
        if ($Band)           { $cfg.BandPosition = $Band }
        if ($Border -ge 0)   { $cfg.BorderWidth = $Border }
        if ($BorderColor)    { $cfg.BorderColor = $BorderColor }
        if ($Series)         { $cfg.Series  = $Series }
        if ($Caption)        { $cfg.Caption = $Caption }

        $capArgs = @{ DelayMs = $Delay }
        if ($NoActivate) { $capArgs.NoActivate = $true }
        if     ($Window)          { $capArgs.Window = $Window }
        elseif ($regionValues)          { $capArgs.Region = $regionValues }
        elseif ($Monitor -gt 0)   { $capArgs.Monitor = $Monitor }
        else                      { $capArgs.Full = $true }

        if ($WaitFor) {
            $waitArgs = @{ Pattern = $WaitFor; TimeoutMs = $WaitTimeout }
            if     ($Window) { $waitArgs.Window = $Window }
            elseif ($regionValues) { $waitArgs.Region = $regionValues }
            $wr = Wait-SrForText @waitArgs
            if (-not $wr.Found) {
                throw "Timed out after $([int]($WaitTimeout/1000))s waiting for /$WaitFor/ ($($wr.Attempts) checks). Nothing captured."
            }
            if (-not $Quiet) {
                Write-Host "Found /$WaitFor/ after $($wr.Attempts) check(s)." -ForegroundColor DarkGray
            }
        }

        $cap = Invoke-SrCapture @capArgs
        $bmp = $cap.Bitmap
        try {
            if ($cropValues) {
                $cropped = Invoke-SrCrop -Bitmap $bmp -Rect $cropValues
                $bmp.Dispose(); $bmp = $cropped
            }
            $ann = Get-SrAnnotationList

            $defaultSlug = if ($cap.Source -like 'window:*') { $cap.Source.Substring(7) } else { $cap.Source -replace ':', '-' }
            $extra = @{ origin = @($cap.Origin.X, $cap.Origin.Y) }
            if ($cropValues) { $extra.crop = $cropValues }

            $res = Export-SrImage -Bitmap $bmp -Config $cfg -Annotations $ann `
                                  -Path (Resolve-SrExplicitPath) `
                                  -Slug $(if ($Slug) { $Slug } else { $defaultSlug }) `
                                  -Source $cap.Source -Extra $extra
            Write-SrResult -Result $res -Cfg $cfg
        } finally { $bmp.Dispose() }
    }

    'annotate' {
        if (-not $Target) { throw "annotate needs an input image: ScreenRender.ps1 annotate <file.png> ..." }
        if (-not (Test-Path -LiteralPath $Target)) { throw "Input image not found: $Target" }

        $cfg = Resolve-SrProfile -Config $config -Name $ProfileName
        if ($MaxWidth -ge 0) { $cfg.MaxWidth = $MaxWidth }
        if ($Clip)           { $cfg.Clipboard = $true }
        if ($Band)           { $cfg.BandPosition = $Band }
        if ($Border -ge 0)   { $cfg.BorderWidth = $Border }
        if ($BorderColor)    { $cfg.BorderColor = $BorderColor }
        if ($Series)         { $cfg.Series  = $Series }
        if ($Caption)        { $cfg.Caption = $Caption }

        $src = [System.Drawing.Image]::FromFile((Resolve-Path -LiteralPath $Target).Path)
        $bmp = New-Object System.Drawing.Bitmap($src.Width, $src.Height,
            [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        try { $g.DrawImage($src, 0, 0, $src.Width, $src.Height) } finally { $g.Dispose(); $src.Dispose() }

        try {
            if ($cropValues) {
                $cropped = Invoke-SrCrop -Bitmap $bmp -Rect $cropValues
                $bmp.Dispose(); $bmp = $cropped
            }
            $ann = Get-SrAnnotationList
            # No -Out means edit in place.
            $path = Resolve-SrExplicitPath
            if (-not $path) { $path = (Resolve-Path -LiteralPath $Target).Path }

            $res = Export-SrImage -Bitmap $bmp -Config $cfg -Annotations $ann `
                                  -Path $path -Source "file:$Target"
            Write-SrResult -Result $res -Cfg $cfg
        } finally { $bmp.Dispose() }
    }

    default { Get-Help $PSCommandPath -Detailed }
}
