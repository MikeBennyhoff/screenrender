# SrVideo.ps1 - turns a capture series into a narrated slideshow MP4.
#
# Why a slideshow rather than a screen recording:
#   * the stills are already annotated, already redacted, already scanned for secrets. A
#     live recording puts a password that flashed on screen for two frames into the file
#     forever, and nobody notices.
#   * fixing step 7 means recapturing one image, not reshooting twelve minutes.
#   * the narration comes from an editable script, so no retakes for a fluffed line.
#
# Narration is OPTIONAL and arrives as FILES: `<image stem>.wav` (or .mp3) beside the
# images. Make them with any text-to-speech tool from the file New-SrSeriesScript writes.
# Nothing here needs the GPU or a model server - if there is no audio, slides get a fixed
# duration and the video is silent.
#
# Requires ffmpeg/ffprobe on PATH.

. (Join-Path $PSScriptRoot 'SrDoc.ps1')

function Get-SrFfmpeg {
    foreach ($n in 'ffmpeg', 'ffprobe') {
        if (-not (Get-Command $n -EA SilentlyContinue)) { throw "$n is not on PATH - install ffmpeg." }
    }
}

function Get-SrMediaDuration {
    param([Parameter(Mandatory)][string]$Path)
    $v = & ffprobe -v error -show_entries format=duration -of default=nw=1:nk=1 -- "$Path" 2>$null
    $d = 0.0
    if ($v -and [double]::TryParse([string]$v, [Globalization.NumberStyles]::Float, [Globalization.CultureInfo]::InvariantCulture, [ref]$d)) { $d } else { 0 }
}

function Get-SrStepAudio {
    <# The narration clip for a step, if one has been rendered. #>
    param([Parameter(Mandatory)][string]$Folder, [Parameter(Mandatory)][string]$ImageName)
    $stem = [System.IO.Path]::GetFileNameWithoutExtension($ImageName)
    foreach ($dir in @($Folder, (Join-Path $Folder 'narration'))) {
        foreach ($ext in '.wav', '.mp3', '.m4a') {
            $p = Join-Path $dir ($stem + $ext)
            if (Test-Path -LiteralPath $p) { return (Resolve-Path -LiteralPath $p).Path }
        }
    }
    $null
}

function New-SrSeriesScript {
    <#  Writes a narration script (JSON) for a series: one line per step, slug matching the
        image stem so the rendered .wav lands where New-SrSeriesVideo looks for it.
        Seeded from each step's caption - edit the text before rendering. #>
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$Folder, [string]$Out)

    $Folder = (Resolve-Path -LiteralPath $Folder).Path
    if (-not $Out) { $Out = Join-Path $Folder 'narration.json' }
    $steps = @(Get-SrSeriesSteps -Folder $Folder)
    if ($steps.Count -eq 0) { throw "No .png steps found in $Folder" }

    $lines = foreach ($s in $steps) {
        [ordered]@{
            slug = [System.IO.Path]::GetFileNameWithoutExtension($s.Name)
            text = $(if ($s.Caption) { $s.Caption } else { 'Describe this step.' })
        }
    }
    ($lines | ConvertTo-Json -Depth 4) | Set-Content -LiteralPath $Out -Encoding utf8
    [pscustomobject]@{ Path = $Out; Lines = $steps.Count }
}

function New-SrSeriesVideo {
    <#  Builds the MP4. Returns the path plus the per-slide verification table. #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$Folder,
        [string]$Out,
        [double]$Seconds = 4.0,       # per slide when there is no narration
        [double]$TailPad = 0.8,       # breathing room after a narration clip
        [double]$Fade = 0.7,          # crossfade between slides; 0 for hard cuts
        [int]$Width = 1920,
        [int]$Height = 1080,
        [switch]$NoVerify
    )

    Get-SrFfmpeg
    $Folder = (Resolve-Path -LiteralPath $Folder).Path
    if (-not $Out) { $Out = Join-Path $Folder ((Split-Path $Folder -Leaf) + '.mp4') }
    $steps = @(Get-SrSeriesSteps -Folder $Folder)
    if ($steps.Count -eq 0) { throw "No .png steps found in $Folder" }

    $work = Join-Path ([System.IO.Path]::GetTempPath()) ("sr-vid-" + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $work -Force | Out-Null

    try {
        # --- 1. plan: how long is each slide on screen -----------------------------
        $plan = @()
        $i = 0
        foreach ($s in $steps) {
            $i++
            $audio = Get-SrStepAudio -Folder $Folder -ImageName $s.Name
            $dur = if ($audio) { [math]::Round((Get-SrMediaDuration -Path $audio) + $TailPad, 3) } else { $Seconds }
            if ($dur -le 0.2) { $dur = $Seconds }
            $plan += [pscustomobject]@{ Step = $i; Image = $s.File; Name = $s.Name
                                        Caption = $s.Caption; Audio = $audio; Duration = $dur }
        }

        # A crossfade has to fit inside the quiet tail after the narration, or it dissolves
        # over someone mid-sentence. Clamp it well under the shortest slide.
        $minDur = ($plan | Measure-Object Duration -Minimum).Minimum
        if ($Fade -gt 0 -and $Fade -ge $minDur / 2) { $Fade = [math]::Round($minDur / 3, 2) }
        if ($plan.Count -lt 2) { $Fade = 0 }
        # The tail pad is the silence the fade is meant to live in. Longer than that and it
        # starts dissolving over the end of the narration - legitimate if you want it, but
        # not something to discover afterwards.
        if ($Fade -gt $TailPad -and @($plan | Where-Object Audio).Count -gt 0) {
            Write-Warning ("Fade {0}s is longer than the {1}s silence after each narration clip, so it will overlap the end of the speech. Lower -Fade or raise -TailPad." -f $Fade, $TailPad)
        }

        # --- 2. video: images held for their planned durations ----------------------
        # Sizes vary between shots, so everything is fitted into one frame and padded
        # rather than stretched.
        $scalePad = "scale=${Width}:${Height}:force_original_aspect_ratio=decrease," +
                    "pad=${Width}:${Height}:(ow-iw)/2:(oh-ih)/2:color=0x1E1E1E,format=yuv420p,setsar=1"
        $silent = Join-Path $work 'video.mp4'

        if ($Fade -le 0) {
            $listPath = Join-Path $work 'list.txt'
            $sb = New-Object System.Text.StringBuilder
            foreach ($p in $plan) {
                [void]$sb.AppendLine("file '" + ($p.Image -replace '\\', '/' -replace "'", "'\''") + "'")
                [void]$sb.AppendLine("duration $($p.Duration)")
            }
            # The concat demuxer drops the final image without a repeat of the last entry.
            [void]$sb.AppendLine("file '" + ($plan[-1].Image -replace '\\', '/' -replace "'", "'\''") + "'")
            Set-Content -LiteralPath $listPath -Value $sb.ToString() -Encoding utf8NoBOM

            & ffmpeg -hide_banner -loglevel error -y -f concat -safe 0 -i $listPath `
                     -vf $scalePad -r 30 -fps_mode cfr -c:v libx264 -preset medium -crf 20 -- $silent 2>&1 |
                Where-Object { $_ } | ForEach-Object { Write-Verbose $_ }
        } else {
            # xfade chain. Each image is its own input held for its full duration; the
            # k-th transition starts at (sum of the durations before it) - k*Fade,
            # because every completed crossfade has already pulled the timeline back.
            $args = @('-hide_banner', '-loglevel', 'error', '-y')
            foreach ($p in $plan) { $args += @('-loop', '1', '-t', "$($p.Duration)", '-i', $p.Image) }

            $fg = New-Object System.Text.StringBuilder
            for ($k = 0; $k -lt $plan.Count; $k++) { [void]$fg.Append("[${k}:v]$scalePad[v$k];") }

            $cur = 'v0'
            $acc = 0.0
            for ($k = 1; $k -lt $plan.Count; $k++) {
                $acc += $plan[$k - 1].Duration
                $offset = [math]::Round($acc - $k * $Fade, 3)
                $lbl = "x$k"
                [void]$fg.Append("[$cur][v$k]xfade=transition=fade:duration=$Fade" +
                                 ":offset=$offset[$lbl];")
                $cur = $lbl
            }
            $graph = $fg.ToString().TrimEnd(';')

            $args += @('-filter_complex', $graph, '-map', "[$cur]",
                       '-r', '30', '-fps_mode', 'cfr',
                       '-c:v', 'libx264', '-preset', 'medium', '-crf', '20', '--', $silent)
            & ffmpeg @args 2>&1 | Where-Object { $_ } | ForEach-Object { Write-Verbose $_ }
        }
        if (-not (Test-Path $silent)) { throw "ffmpeg produced no video." }

        # --- 3. audio: one segment per slide, padded to the slide's length ----------
        $haveAudio = @($plan | Where-Object Audio).Count -gt 0
        $finalOut = $Out
        if ($haveAudio) {
            # Every crossfade pulls the following slides earlier by Fade, so each audio
            # segment is shortened to match or the narration drifts out of sync - the
            # error accumulating with each slide.
            $segs = @()
            for ($n = 0; $n -lt $plan.Count; $n++) {
                $p = $plan[$n]
                $isLast = ($n -eq $plan.Count - 1)
                $segLen = [math]::Round($(if ($isLast) { $p.Duration } else { $p.Duration - $Fade }), 3)
                $seg = Join-Path $work ("a{0:d3}.wav" -f ($n + 1))
                if ($p.Audio) {
                    & ffmpeg -hide_banner -loglevel error -y -i $p.Audio `
                             -af "apad" -t $segLen -ar 48000 -ac 2 -- $seg 2>&1 | Out-Null
                } else {
                    & ffmpeg -hide_banner -loglevel error -y -f lavfi `
                             -i "anullsrc=channel_layout=stereo:sample_rate=48000" `
                             -t $segLen -- $seg 2>&1 | Out-Null
                }
                if (Test-Path $seg) { $segs += $seg }
            }
            $alist = Join-Path $work 'alist.txt'
            Set-Content -LiteralPath $alist -Encoding utf8NoBOM `
                -Value (($segs | ForEach-Object { "file '" + ($_ -replace '\\', '/' -replace "'", "'\''") + "'" }) -join "`n")
            $track = Join-Path $work 'audio.wav'
            & ffmpeg -hide_banner -loglevel error -y -f concat -safe 0 -i $alist -c copy -- $track 2>&1 | Out-Null

            & ffmpeg -hide_banner -loglevel error -y -i $silent -i $track `
                     -c:v copy -c:a aac -b:a 160k -shortest -- $finalOut 2>&1 | Out-Null
        } else {
            Copy-Item -LiteralPath $silent -Destination $finalOut -Force
        }
        if (-not (Test-Path $finalOut)) { throw "ffmpeg produced no output file." }

        # --- 4. verify -------------------------------------------------------------
        # A valid-looking MP4 can be entirely black - gdigrab does exactly that on
        # composited windows - and every metadata check still passes. So look at pixels.
        $checks = @()
        if (-not $NoVerify) {
            Add-Type -AssemblyName System.Drawing
            # Sample each slide at its own midpoint on the FADED timeline, which is
            # earlier than the naive sum once crossfades start pulling it back.
            $t = 0.0
            for ($k = 0; $k -lt $plan.Count; $k++) {
                $p = $plan[$k]
                $mid = $t + $p.Duration / 2.0
                $t += $p.Duration - $(if ($k -lt $plan.Count - 1) { $Fade } else { 0 })
                $frame = Join-Path $work ("v{0:d3}.png" -f $p.Step)
                & ffmpeg -hide_banner -loglevel error -y -ss $mid -i $finalOut -frames:v 1 -- $frame 2>&1 | Out-Null
                $lum = -1.0; $ok = $false
                if (Test-Path $frame) {
                    $bmp = [System.Drawing.Bitmap]::new($frame)
                    try {
                        $lum = [ScreenRender.Renderer]::MeanLuminance($bmp,
                            (New-Object System.Drawing.RectangleF 0, 0, $bmp.Width, $bmp.Height))
                    } finally { $bmp.Dispose() }
                    $ok = $lum -gt 6
                }
                $checks += [pscustomobject]@{
                    Step = $p.Step; At = [math]::Round($mid, 2); Luminance = [math]::Round($lum, 1)
                    NotBlank = $ok; Narrated = [bool]$p.Audio; Seconds = $p.Duration
                }
            }
        }

        [pscustomobject]@{
            Path      = $finalOut
            Steps     = $plan.Count
            Narrated  = @($plan | Where-Object Audio).Count
            Duration  = [math]::Round((Get-SrMediaDuration -Path $finalOut), 2)
            HasAudio  = $haveAudio
            Checks    = $checks
        }
    } finally {
        Remove-Item -LiteralPath $work -Recurse -Force -EA SilentlyContinue
    }
}
