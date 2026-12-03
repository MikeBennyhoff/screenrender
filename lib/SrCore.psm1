# Import with -ArgumentList $true to also compile the interactive UI (SrUi.cs). The C#
# side compiles in a single pass, so this has to be decided at import time.
param([bool]$IncludeUi = $false)

# SrCore.psm1 - PowerShell surface over the C# core in SrRender.cs / SrNative.cs.
#
# All drawing, redaction, resizing, shadowing, naming, sidecar and steps.md writing lives
# in the C# Renderer/Exporter, so the CLI and the interactive editor cannot drift apart.
# What stays here is config handling, screen capture and argument shaping.
#
# Coordinate spaces:
#   * -Region and window bounds are VIRTUAL SCREEN coordinates (negative on a left-hand
#     monitor).
#   * Annotation coordinates are IMAGE coordinates, relative to the captured bitmap's
#     top-left, AFTER any crop.

Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.Windows.Forms
. (Join-Path $PSScriptRoot 'SrBuild.ps1')

$script:ModuleRoot = Split-Path $PSScriptRoot -Parent

function Initialize-SrCore { param([switch]$IncludeUi)
    Initialize-SrAssembly -IncludeUi:$IncludeUi
    [ScreenRender.Native]::MakeDpiAware()
    # state.json holds last-used markup choices, kept apart from the hand-edited config.
    [ScreenRender.App]::StateDir = $script:ModuleRoot
}
Initialize-SrCore -IncludeUi:$IncludeUi

#region config -----------------------------------------------------------------

function Resolve-SrDir {
    <# {Pictures} is the user's Pictures folder (wherever Windows keeps it); %NAME% variables work too. #>
    param([string]$Path)
    if (-not $Path) { $Path = '{Pictures}\ScreenRender' }
    [Environment]::ExpandEnvironmentVariables($Path.Replace('{Pictures}', [Environment]::GetFolderPath('MyPictures')))
}

function Get-SrConfig {
    <#  Loads config.json from the tool root, merged over built-in defaults so a partial
        or missing config file still works. #>
    [CmdletBinding()]
    param([string]$Path)

    $defaults = [ordered]@{
        OutputDir      = '{Pictures}\ScreenRender'
        FileNameFormat = 'yyyyMMdd-HHmmss'
        FontFamily     = 'Segoe UI'
        ArrowColor     = '#15803D'
        ArrowWidth     = 5
        ArrowOutline   = $false
        BoxColor       = '#15803D'
        BoxWidth       = 3
        HighlightColor = '#FFEB3B'
        HighlightAlpha = 0.35
        HighlightAdaptive = $true
        BadgeColor     = '#15803D'
        BadgeRadius    = 16
        TextColor      = '#FFFFFF'
        TextSize       = 14
        TextBackground = '#15803D'
        RedactMode     = 'solid'
        RedactBlock    = 16
        RedactColor    = '#111111'
        BandPosition   = 'none'
        BandBackground = '#1E1E1E'
        BandColor      = '#FFFFFF'
        BandTextSize   = 18
        BandBold       = $true
        BandPadding    = 12
        BandAlign      = 'left'
        BandShowStep   = $true
        BorderWidth    = 1
        BorderColor    = '#8C8C8C'
        BorderRadius   = 0
        # Comma-separated preference lists; the first key not already owned by another
        # app wins. PrintScreen is usually taken by whatever capture tool is installed.
        HotkeyRegion   = 'PrintScreen, F9'
        HotkeyWindow   = 'Shift+PrintScreen, Shift+F9'
        HotkeyFull     = 'Ctrl+PrintScreen, Ctrl+F9'
        HotkeyRepeat   = 'Alt+PrintScreen, Alt+F9'
        # Clipboard on by default: a capture you cannot immediately paste into Word or
        # Outlook is only half useful.
        Profiles       = [ordered]@{
            default  = [ordered]@{ Clipboard = $true }
            email    = [ordered]@{ MaxWidth = 1200; Shadow = $true; Corner = 6; Clipboard = $true }
            training = [ordered]@{ MaxWidth = 0; Shadow = $false; StepsFile = $true
                                   OutputDir = '{Pictures}\ScreenRender\Training'; BandPosition = 'none'
                                   Clipboard = $true }
        }
    }

    if (-not $Path) { $Path = Join-Path $script:ModuleRoot 'config.json' }
    if (Test-Path -LiteralPath $Path) {
        $json = Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json
        foreach ($p in $json.PSObject.Properties) {
            if ($p.Name -eq 'Profiles') {
                foreach ($pr in $p.Value.PSObject.Properties) { $defaults.Profiles[$pr.Name] = $pr.Value }
            } else { $defaults[$p.Name] = $p.Value }
        }
    }

    # Profiles must be an object, not a dictionary: callers reach them by property name.
    $profs = [ordered]@{}
    foreach ($k in @($defaults.Profiles.Keys)) {
        $v = $defaults.Profiles[$k]
        $profs[$k] = if ($v -is [System.Collections.IDictionary]) { [pscustomobject]$v } else { $v }
    }
    $defaults.Profiles = [pscustomobject]$profs

    $defaults.OutputDir = Resolve-SrDir $defaults.OutputDir

    [pscustomobject]$defaults
}

function Resolve-SrProfile {
    <#  Returns the config with the named profile's overrides folded in, so callers only
        ever read flat properties. #>
    param([Parameter(Mandatory)]$Config, [string]$Name = 'default')

    $merged = [ordered]@{}
    foreach ($p in $Config.PSObject.Properties) { if ($p.Name -ne 'Profiles') { $merged[$p.Name] = $p.Value } }
    $merged['ProfileName'] = $Name
    foreach ($k in 'MaxWidth', 'Shadow', 'Corner', 'Clipboard', 'StepsFile', 'Series', 'Caption') {
        if (-not $merged.Contains($k)) { $merged[$k] = $null }
    }

    $prof = $Config.Profiles.$Name
    if ($null -eq $prof) { throw "Unknown profile '$Name'. Known: $(($Config.Profiles.PSObject.Properties.Name) -join ', ')" }
    foreach ($p in $prof.PSObject.Properties) { $merged[$p.Name] = $p.Value }
    $merged['OutputDir'] = Resolve-SrDir $merged['OutputDir']
    [pscustomobject]$merged
}

function New-SrStyle {
    <# Config -> the C# Style the renderer reads. #>
    param([Parameter(Mandatory)]$Config)
    $s = [ScreenRender.Style]::Defaults()
    foreach ($name in 'FontFamily','ArrowColor','ArrowWidth','ArrowOutline','BoxColor','BoxWidth',
                      'HighlightColor','HighlightAlpha','HighlightAdaptive','BadgeColor','BadgeRadius','TextColor',
                      'TextSize','TextBackground','RedactMode','RedactBlock','RedactColor',
                      'BandPosition','BandBackground','BandColor','BandTextSize','BandBold',
                      'BandPadding','BandAlign','BandShowStep',
                      'BorderWidth','BorderColor','BorderRadius') {
        $v = $Config.PSObject.Properties[$name]
        if ($v -and $null -ne $v.Value -and "$($v.Value)" -ne '') { $s.$name = $v.Value }
    }
    $s
}

function New-SrHotkeys {
    <# Config -> the C# HotkeyConfig the tray reads. UI-only type. #>
    param([Parameter(Mandatory)]$Config)
    $h = [ScreenRender.HotkeyConfig]::Defaults()
    foreach ($pair in @{ HotkeyRegion = 'Region'; HotkeyWindow = 'Window'; HotkeyFull = 'Full'; HotkeyRepeat = 'Repeat' }.GetEnumerator()) {
        $v = $Config.PSObject.Properties[$pair.Key]
        if ($v -and "$($v.Value)".Trim()) { $h.($pair.Value) = [string]$v.Value }
    }
    $h
}

function New-SrProfileSet {
    <#  Every configured profile, fully resolved, so the tray can switch between them
        without a restart. #>
    param([Parameter(Mandatory)]$Config)
    $out = foreach ($name in $Config.Profiles.PSObject.Properties.Name) {
        $r = Resolve-SrProfile -Config $Config -Name $name
        $e = [ScreenRender.ProfileEntry]::new()
        $e.Name  = $name
        $e.Save  = New-SrSaveOptions -Config $r
        $e.Style = New-SrStyle -Config $r
        $e
    }
    [ScreenRender.ProfileEntry[]]$out
}

function New-SrSaveOptions {
    <# Resolved profile -> the C# SaveOptions the exporter reads. #>
    param([Parameter(Mandatory)]$Config)
    $o = [ScreenRender.SaveOptions]::new()
    $o.OutputDir      = $Config.OutputDir
    $o.FileNameFormat = $Config.FileNameFormat
    $o.ProfileName    = $Config.ProfileName
    if ($Config.MaxWidth)  { $o.MaxWidth  = [int]$Config.MaxWidth }
    if ($Config.Shadow)    { $o.Shadow    = [bool]$Config.Shadow }
    if ($Config.Corner)    { $o.Corner    = [float]$Config.Corner }
    if ($Config.Clipboard) { $o.Clipboard = [bool]$Config.Clipboard }
    if ($Config.StepsFile) { $o.StepsFile = [bool]$Config.StepsFile }
    if ($Config.Series)    { $o.Series    = [string]$Config.Series }
    if ($Config.Caption)   { $o.Caption   = [string]$Config.Caption }
    $o
}

#endregion

#region annotations -------------------------------------------------------------

function ConvertTo-SrAnn {
    <#  PowerShell annotation objects -> [ScreenRender.Ann[]].
        Round-tripping through JSON is deliberate: the CLI, the -Spec file and the sidecar
        all already speak that shape, so there is exactly one mapping to get wrong. #>
    param([AllowEmptyCollection()][object[]]$Annotations)

    if (-not $Annotations -or $Annotations.Count -eq 0) { return , ([ScreenRender.Ann[]]@()) }
    $json = ConvertTo-Json -InputObject @($Annotations) -Depth 8
    , [ScreenRender.Renderer]::FromJson($json)
}

function Get-SrSlug {
    param([string]$Text, [string]$Fallback = 'shot')
    [ScreenRender.Exporter]::Slug($Text, $Fallback)
}

#endregion

#region secret scanning ----------------------------------------------------------

function Invoke-SrOcr {
    <#  Runs the recognised words out of an image.

        Shells out to WINDOWS POWERSHELL 5.1 on purpose: Windows.Media.Ocr is WinRT and
        only 5.1 still resolves it by type name. Nothing to install - the engine and the
        en-us pack ship with Windows. #>
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$Path)

    $script = Join-Path $PSScriptRoot 'SrOcr.ps1'
    $full = (Resolve-Path -LiteralPath $Path).Path
    $json = & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $script -Path $full 2>&1 | Out-String
    if (-not $json.Trim()) { throw "OCR returned nothing for $full" }
    [ScreenRender.Secrets]::ParseOcrJson($json.Trim())
}

function Find-SrSecrets {
    <#  OCRs an image and returns the likely secrets in it, as objects carrying the
        bounding box each one occupies.

        This SUGGESTS. OCR can miss text it cannot resolve, so an empty result is not
        proof that a screenshot is safe to publish. #>
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$Path)

    # Cast explicitly: PowerShell hands a bare object[] to the strongly-typed overload.
    [ScreenRender.OcrWord[]]$words = Invoke-SrOcr -Path $Path
    [ScreenRender.Finding[]]$found = [ScreenRender.Secrets]::Detect($words)
    # No unary comma: callers type the result, and wrapping would nest it in an object[].
    $found
}

#endregion

#region capture ----------------------------------------------------------------

function Get-SrWindow {
    <#  Lists visible top-level windows, optionally filtered by a wildcard title pattern.
        Cloaked windows are excluded by the native side. #>
    [CmdletBinding()]
    param([string]$Pattern)

    $rows = foreach ($line in [ScreenRender.Native]::ListWindows()) {
        $f = $line -split '\|', 6
        $h = [IntPtr][int64]$f[0]
        [pscustomobject]@{
            Handle = $h
            Title  = $f[1]
            # A minimized window's bounds are the -32000 sentinel, not a real position;
            # capture restores it first, so the coordinates here are meaningless.
            Minimized = [ScreenRender.Native]::IsIconic($h)
            X = [int]$f[2]; Y = [int]$f[3]; Width = [int]$f[4]; Height = [int]$f[5]
        }
    }
    if ($Pattern) {
        $p = if ($Pattern -match '[\*\?]') { $Pattern } else { "*$Pattern*" }
        $rows = $rows | Where-Object { $_.Title -like $p }
    }
    # Restorable-but-minimized windows sort last: an on-screen match is nearly always the
    # one the caller meant.
    $rows | Sort-Object @{ e = { $_.Minimized } }, @{ e = { -($_.Width * $_.Height) } }
}

function Invoke-SrCapture {
    <#  Captures the screen, a monitor, a window, or an explicit region.
        Returns a hashtable: Bitmap, Origin ([Point] in virtual-screen space), Source. #>
    [CmdletBinding(DefaultParameterSetName = 'Full')]
    param(
        [Parameter(ParameterSetName = 'Full')][switch]$Full,
        [Parameter(ParameterSetName = 'Monitor', Mandatory)][int]$Monitor,
        [Parameter(ParameterSetName = 'Window', Mandatory)][string]$Window,
        [Parameter(ParameterSetName = 'Region', Mandatory)][int[]]$Region,
        [int]$DelayMs = 0,
        [switch]$NoActivate
    )

    switch ($PSCmdlet.ParameterSetName) {
        'Monitor' {
            $screens = [System.Windows.Forms.Screen]::AllScreens
            if ($Monitor -lt 1 -or $Monitor -gt $screens.Count) {
                throw "Monitor $Monitor out of range (1..$($screens.Count))."
            }
            $b = $screens[$Monitor - 1].Bounds
            $rect = [System.Drawing.Rectangle]::new($b.X, $b.Y, $b.Width, $b.Height)
            $source = "monitor:$Monitor"
        }
        'Window' {
            $hits = @(Get-SrWindow -Pattern $Window)
            if ($hits.Count -eq 0) { throw "No visible window matches '$Window'. Try: ScreenRender.ps1 windows" }
            $w = $hits[0]
            if ($hits.Count -gt 1) { Write-Verbose "'$Window' matched $($hits.Count) windows; using largest: $($w.Title)" }
            if (-not $NoActivate) {
                if ([ScreenRender.Native]::IsIconic($w.Handle)) { [void][ScreenRender.Native]::ShowWindow($w.Handle, 9) }
                [void][ScreenRender.Native]::SetForegroundWindow($w.Handle)
                Start-Sleep -Milliseconds 250
                # Re-read: activating can move or restore the window.
                $r = [ScreenRender.Native]::FrameBounds($w.Handle)
                $w = [pscustomobject]@{ Handle = $w.Handle; Title = $w.Title
                    X = $r.Left; Y = $r.Top; Width = $r.Right - $r.Left; Height = $r.Bottom - $r.Top }
            }
            $rect = [System.Drawing.Rectangle]::new($w.X, $w.Y, $w.Width, $w.Height)
            $source = "window:$($w.Title)"
        }
        'Region' {
            if ($Region.Count -ne 4) { throw "-Region needs x,y,w,h (got $($Region.Count) values)." }
            $rect = [System.Drawing.Rectangle]::new($Region[0], $Region[1], $Region[2], $Region[3])
            $source = "region:$($Region -join ',')"
        }
        default {
            $vb = [System.Windows.Forms.SystemInformation]::VirtualScreen
            $rect = [System.Drawing.Rectangle]::new($vb.X, $vb.Y, $vb.Width, $vb.Height)
            $source = 'full'
        }
    }

    if ($rect.Width -le 0 -or $rect.Height -le 0) { throw "Capture region is empty: $rect" }
    if ($DelayMs -gt 0) { Start-Sleep -Milliseconds $DelayMs }

    @{ Bitmap = [ScreenRender.Grab]::Screen($rect)
       Origin = [System.Drawing.Point]::new($rect.X, $rect.Y)
       Source = $source }
}

#endregion

#region window sizing and waiting --------------------------------------------------

function Set-SrWindowSize {
    <#  Sizes (and optionally moves) a window so its VISIBLE frame matches what you asked
        for. Worth doing before a training series: otherwise every step is whatever size
        the window happened to be, and the deck looks like it was assembled by accident. #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$Window,
        [int[]]$Size,        # w,h  - omit to leave the size alone
        [int[]]$Position,    # x,y  - omit to leave it where it is
        [switch]$NoRaise     # size it but leave it behind whatever is in front
    )

    $w = Get-SrWindow -Pattern $Window | Select-Object -First 1
    if (-not $w) { throw "No visible window matches '$Window'." }

    $cw = if ($Size)     { $Size[0] }     else { 0 }
    $ch = if ($Size)     { $Size[1] }     else { 0 }
    $px = if ($Position) { $Position[0] } else { [int]::MinValue }
    $py = if ($Position) { $Position[1] } else { [int]::MinValue }

    $ok = [ScreenRender.Native]::SetFrameSize($w.Handle, $cw, $ch, $px, $py)

    # Raise it. Sizing a window you cannot see is pointless: a screen capture of that
    # rectangle photographs whatever is in FRONT of it, and you end up with a picture of
    # some other app at exactly the right dimensions.
    if (-not $NoRaise) { [void][ScreenRender.Native]::SetForegroundWindow($w.Handle) }

    Start-Sleep -Milliseconds 250
    $r = [ScreenRender.Native]::FrameBounds($w.Handle)

    [pscustomobject]@{
        Title = $w.Title; Applied = $ok
        X = $r.Left; Y = $r.Top
        Width = $r.Right - $r.Left; Height = $r.Bottom - $r.Top
    }
}

function Wait-SrForText {
    <#  Polls a window or region with OCR until the text shows up.

        This replaces guessing with -Delay. A refresh that usually takes four seconds
        takes eleven when the capacity is busy, and a fixed delay either wastes time or
        photographs a spinner. #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$Pattern,
        [string]$Window,
        [int[]]$Region,
        [int]$TimeoutMs = 30000,
        [int]$PollMs = 700
    )

    $deadline = [datetime]::UtcNow.AddMilliseconds($TimeoutMs)
    $attempt = 0
    while ([datetime]::UtcNow -lt $deadline) {
        $attempt++
        $capArgs = @{ NoActivate = $true }
        if     ($Window) { $capArgs.Window = $Window }
        elseif ($Region) { $capArgs.Region = $Region }
        else             { $capArgs.Full = $true }

        $cap = Invoke-SrCapture @capArgs
        $temp = Join-Path ([System.IO.Path]::GetTempPath()) ("sr-wait-$([guid]::NewGuid().ToString('N')).png")
        try {
            $cap.Bitmap.Save($temp, [System.Drawing.Imaging.ImageFormat]::Png)
        } finally { $cap.Bitmap.Dispose() }

        try {
            $words = Invoke-SrOcr -Path $temp
            $all = ($words | ForEach-Object { $_.text }) -join ' '
            if ($all -match $Pattern) {
                return [pscustomobject]@{ Found = $true; Attempts = $attempt
                                          Waited = [int]($TimeoutMs - ($deadline - [datetime]::UtcNow).TotalMilliseconds) }
            }
        } finally { Remove-Item -LiteralPath $temp -Force -EA SilentlyContinue }

        Start-Sleep -Milliseconds $PollMs
    }
    [pscustomobject]@{ Found = $false; Attempts = $attempt; Waited = $TimeoutMs }
}

#endregion

#region scrolling capture ---------------------------------------------------------

function Invoke-SrScrollCapture {
    <#  Captures a region taller than the screen by scrolling it and stitching.

        Two ways to scroll. `Message` posts a wheel event straight at the window and
        touches nothing else on the desktop; it is the polite one, but apps that read raw
        input ignore it. `Pointer` parks the mouse over the target, turns the wheel and
        puts the pointer back - works everywhere, briefly borrows the mouse. `Auto` tries
        the polite one, checks whether the view actually moved, and falls back.

        Nothing here clicks or types. It turns a wheel over a region you named. #>
    [CmdletBinding()]
    param(
        [string]$Window,
        [int[]]$Region,
        [int]$Notches = 3,
        [int]$MaxShots = 30,
        [int]$SettleMs = 400,
        [ValidateSet('Auto', 'Message', 'Pointer')][string]$ScrollBy = 'Auto',
        [int]$MinOverlapRows = 20
    )

    # Work out what to photograph and where to aim the wheel.
    if ($Region) {
        if ($Region.Count -ne 4) { throw "-Region needs x,y,w,h" }
        $rect = [System.Drawing.Rectangle]::new($Region[0], $Region[1], $Region[2], $Region[3])
        $hwnd = [ScreenRender.Native]::TopLevelWindowAt(($rect.X + [int]($rect.Width / 2)),
                                                        ($rect.Y + [int]($rect.Height / 2)))
        $source = "scroll-region:$($Region -join ',')"
    } elseif ($Window) {
        $w = Get-SrWindow -Pattern $Window | Select-Object -First 1
        if (-not $w) { throw "No visible window matches '$Window'." }
        if ([ScreenRender.Native]::IsIconic($w.Handle)) { [void][ScreenRender.Native]::ShowWindow($w.Handle, 9) }
        [void][ScreenRender.Native]::SetForegroundWindow($w.Handle)
        Start-Sleep -Milliseconds 250
        $r = [ScreenRender.Native]::FrameBounds($w.Handle)
        $rect = [System.Drawing.Rectangle]::new($r.Left, $r.Top, $r.Right - $r.Left, $r.Bottom - $r.Top)
        $hwnd = $w.Handle
        $source = "scroll-window:$($w.Title)"
    } else { throw "Give -Window or -Region." }

    $aimX = $rect.X + [int]($rect.Width / 2)
    $aimY = $rect.Y + [int]($rect.Height / 2)

    $shots = [System.Collections.Generic.List[System.Drawing.Bitmap]]::new()
    $method = $ScrollBy
    try {
        $shots.Add([ScreenRender.Grab]::Screen($rect))

        for ($i = 1; $i -lt $MaxShots; $i++) {
            if ($method -eq 'Pointer') { [ScreenRender.Native]::WheelAtPoint($aimX, $aimY, -$Notches) }
            else { [ScreenRender.Native]::WheelMessage($hwnd, $aimX, $aimY, -$Notches) }
            Start-Sleep -Milliseconds $SettleMs

            $next = [ScreenRender.Grab]::Screen($rect)

            # Did the view actually MOVE? "Any pixel changed" is not the test: a blinking
            # caret alters a few rows while the content sits perfectly still, which is
            # exactly how a scroll method that does nothing passes for one that works.
            # A real scroll changes most rows; a caret changes ~3%.
            $a = [ScreenRender.Stitcher]::RowHashes($shots[$shots.Count - 1])
            $b = [ScreenRender.Stitcher]::RowHashes($next)
            $changed = 0
            for ($k = 0; $k -lt $a.Length; $k++) { if ($a[$k] -ne $b[$k]) { $changed++ } }
            $same = ($changed / [double]$a.Length) -lt 0.25

            if ($same) {
                $next.Dispose()
                if ($method -eq 'Auto' -and $i -eq 1) {
                    # The polite method was ignored. Say so, and take the mouse.
                    Write-Verbose "Posted wheel messages had no effect; falling back to pointer scrolling."
                    $method = 'Pointer'
                    $i--
                    continue
                }
                break        # genuinely at the bottom
            }
            if ($method -eq 'Auto') { $method = 'Message' }   # it worked; stay polite
            $shots.Add($next)
        }

        # Isolate the part that actually moves. Title bars, ribbons and status bars stay
        # put, and trying to stitch them guarantees no seam ever matches.
        $top = 0; $bottom = 0
        if ($shots.Count -ge 2) {
            $hashList = [System.Collections.Generic.List[UInt64[]]]::new()
            foreach ($s in $shots) { $hashList.Add([ScreenRender.Stitcher]::RowHashes($s)) }
            [ScreenRender.Stitcher]::StaticBandsMulti($hashList, [ref]$top, [ref]$bottom)
        }

        $bands = [System.Collections.Generic.List[System.Drawing.Bitmap]]::new()
        $steps = $null
        $stitched = $null
        try {
            if ($top -gt 0 -or $bottom -gt 0) {
                $bandH = $shots[0].Height - $top - $bottom
                foreach ($s in $shots) {
                    $bands.Add([ScreenRender.Renderer]::Crop($s,
                        [System.Drawing.Rectangle]::new(0, $top, $s.Width, $bandH)))
                }
                $core = [ScreenRender.Stitcher]::StitchAll($bands, $MinOverlapRows, [ref]$steps)

                # Put the chrome back once, top and bottom, around the long middle.
                $stitched = New-Object System.Drawing.Bitmap($shots[0].Width,
                    ($top + $core.Height + $bottom),
                    [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
                $g = [System.Drawing.Graphics]::FromImage($stitched)
                try {
                    $g.CompositingMode = 'SourceCopy'
                    if ($top -gt 0) {
                        $g.DrawImage($shots[0], [System.Drawing.Rectangle]::new(0, 0, $shots[0].Width, $top),
                                     [System.Drawing.Rectangle]::new(0, 0, $shots[0].Width, $top), 'Pixel')
                    }
                    $g.DrawImage($core, [System.Drawing.Rectangle]::new(0, $top, $core.Width, $core.Height),
                                 [System.Drawing.Rectangle]::new(0, 0, $core.Width, $core.Height), 'Pixel')
                    if ($bottom -gt 0) {
                        $last = $shots[$shots.Count - 1]
                        $g.DrawImage($last, [System.Drawing.Rectangle]::new(0, ($top + $core.Height), $last.Width, $bottom),
                                     [System.Drawing.Rectangle]::new(0, ($last.Height - $bottom), $last.Width, $bottom), 'Pixel')
                    }
                } finally { $g.Dispose(); $core.Dispose() }
            } else {
                $stitched = [ScreenRender.Stitcher]::StitchAll($shots, $MinOverlapRows, [ref]$steps)
            }
        } finally { foreach ($b in $bands) { $b.Dispose() } }

        [pscustomobject]@{
            Bitmap     = $stitched
            Source     = $source
            Shots      = $shots.Count
            Method     = $(if ($method -eq 'Auto') { 'Message' } else { $method })
            Steps      = $steps
            ChromeTop  = $top
            ChromeBottom = $bottom
            Origin     = [System.Drawing.Point]::new($rect.X, $rect.Y)
        }
    } finally {
        foreach ($s in $shots) { $s.Dispose() }
    }
}

#endregion

#region image operations ---------------------------------------------------------

function Invoke-SrCrop {
    param([Parameter(Mandatory)][System.Drawing.Bitmap]$Bitmap, [Parameter(Mandatory)][int[]]$Rect)
    [ScreenRender.Renderer]::Crop($Bitmap,
        [System.Drawing.Rectangle]::new($Rect[0], $Rect[1], $Rect[2], $Rect[3]))
}

function Assert-SrRedactions {
    param([System.Drawing.Bitmap]$Bitmap, [object[]]$Annotations)
    foreach ($a in $Annotations) {
        if ("$($a.type)" -ne 'redact') { continue }
        if ("$($a.mode)" -notin '', 'solid', 'pixelate', 'blur') { throw "Unknown redaction mode '$($a.mode)'. Use solid, pixelate or blur. Nothing was saved." }
        $r = @($a.rect)
        if ($r.Count -lt 4) { continue }   # the renderer reports a missing rect
        $x1 = [math]::Min([double]$r[0], [double]$r[0] + [double]$r[2]); $x2 = [math]::Max([double]$r[0], [double]$r[0] + [double]$r[2])
        $y1 = [math]::Min([double]$r[1], [double]$r[1] + [double]$r[3]); $y2 = [math]::Max([double]$r[1], [double]$r[1] + [double]$r[3])
        if ($x2 -le $x1 -or $y2 -le $y1 -or $x2 -le 0 -or $y2 -le 0 -or $x1 -ge $Bitmap.Width -or $y1 -ge $Bitmap.Height) {
            throw "Redaction $($r -join ',') covers nothing in this $($Bitmap.Width) x $($Bitmap.Height) image. Nothing was saved."
        }
    }
}

function Export-SrImage {
    <#  Renders and writes the PNG plus its .srx.json sidecar, handling profile naming,
        series folders, steps.md, downscale, shadow and clipboard. Returns a SaveResult. #>
    param(
        [Parameter(Mandatory)][System.Drawing.Bitmap]$Bitmap,
        [Parameter(Mandatory)]$Config,
        [object[]]$Annotations = @(),
        [string]$Path,
        [string]$Slug,
        [string]$Source = '',
        [hashtable]$Extra
    )

    $extraDict = [System.Collections.Generic.Dictionary[string, object]]::new()
    if ($Extra) { foreach ($k in $Extra.Keys) { $extraDict[$k] = $Extra[$k] } }

    Assert-SrRedactions -Bitmap $Bitmap -Annotations $Annotations

    try {
        [ScreenRender.Exporter]::Save(
            $Bitmap,
            (ConvertTo-SrAnn -Annotations $Annotations),
            (New-SrSaveOptions -Config $Config),
            $Path,
            $Slug,
            $Source,
            $extraDict,
            (New-SrStyle -Config $Config))
    } catch [System.Management.Automation.MethodInvocationException] {
        # Surface the renderer's own message instead of PowerShell's
        # 'Exception calling "Save" with "8" argument(s)' wrapper.
        throw $_.Exception.InnerException.Message
    }
}

#endregion

Export-ModuleMember -Function Initialize-SrCore, Get-SrConfig, Resolve-SrProfile, New-SrStyle,
    New-SrSaveOptions, New-SrHotkeys, New-SrProfileSet, Invoke-SrOcr, Find-SrSecrets, Invoke-SrScrollCapture, Set-SrWindowSize, Wait-SrForText, ConvertTo-SrAnn, Get-SrSlug, Get-SrWindow, Invoke-SrCapture,
    Invoke-SrCrop, Export-SrImage
