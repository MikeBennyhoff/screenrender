<#
.SYNOPSIS
    OCR a PNG and emit every recognised word with its bounding box as JSON.

.DESCRIPTION
    Runs under WINDOWS POWERSHELL 5.1, not pwsh 7. Windows.Media.Ocr is a WinRT API and
    only 5.1 still carries the projection that resolves it by type name; pwsh 7 needs
    CsWinRT projections that are not present. Callers therefore shell out:

        powershell.exe -NoProfile -ExecutionPolicy Bypass -File SrOcr.ps1 -Path shot.png

    Output on stdout is a single JSON object:
        { "ok": true, "width": 900, "height": 560,
          "words": [ { "text": "Password:", "x": 240, "y": 254, "w": 78, "h": 17 }, ... ] }
    or { "ok": false, "error": "..." }.

    No install required - the OCR engine and its language pack ship with Windows.
#>
param([Parameter(Mandatory)][string]$Path)

$ErrorActionPreference = 'Stop'

function Fail($msg) {
    [Console]::Out.WriteLine((@{ ok = $false; error = $msg } | ConvertTo-Json -Compress))
    exit 1
}

try {
    if (-not (Test-Path -LiteralPath $Path)) { Fail "File not found: $Path" }
    $full = (Resolve-Path -LiteralPath $Path).Path

    Add-Type -AssemblyName System.Runtime.WindowsRuntime | Out-Null

    # WinRT IAsyncOperation<T> -> Task<T>. There is no await in 5.1, so the generic
    # AsTask overload has to be found and closed by hand.
    $asTaskGeneric = ([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
        $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and
        $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' })[0]

    function Await($op, $type) {
        $task = $asTaskGeneric.MakeGenericMethod($type).Invoke($null, @($op))
        $task.Wait(-1) | Out-Null
        $task.Result
    }

    [void][Windows.Storage.StorageFile,             Windows.Storage,       ContentType = WindowsRuntime]
    [void][Windows.Graphics.Imaging.BitmapDecoder,  Windows.Graphics,      ContentType = WindowsRuntime]
    [void][Windows.Graphics.Imaging.SoftwareBitmap, Windows.Graphics,      ContentType = WindowsRuntime]
    [void][Windows.Media.Ocr.OcrEngine,             Windows.Media,         ContentType = WindowsRuntime]

    $file    = Await ([Windows.Storage.StorageFile]::GetFileFromPathAsync($full)) ([Windows.Storage.StorageFile])
    $stream  = Await ($file.OpenAsync([Windows.Storage.FileAccessMode]::Read)) ([Windows.Storage.Streams.IRandomAccessStream])
    $decoder = Await ([Windows.Graphics.Imaging.BitmapDecoder]::CreateAsync($stream)) ([Windows.Graphics.Imaging.BitmapDecoder])
    $bitmap  = Await ($decoder.GetSoftwareBitmapAsync()) ([Windows.Graphics.Imaging.SoftwareBitmap])

    $engine = [Windows.Media.Ocr.OcrEngine]::TryCreateFromUserProfileLanguages()
    if (-not $engine) { Fail 'No OCR language pack is installed for the current user profile.' }

    $result = Await ($engine.RecognizeAsync($bitmap)) ([Windows.Media.Ocr.OcrResult])

    $words = New-Object System.Collections.ArrayList
    foreach ($line in $result.Lines) {
        foreach ($w in $line.Words) {
            $r = $w.BoundingRect
            [void]$words.Add([ordered]@{
                text = $w.Text
                x = [int][math]::Floor($r.X)
                y = [int][math]::Floor($r.Y)
                w = [int][math]::Ceiling($r.Width)
                h = [int][math]::Ceiling($r.Height)
                line = $line.Text
            })
        }
    }

    $out = [ordered]@{
        ok     = $true
        width  = [int]$decoder.PixelWidth
        height = [int]$decoder.PixelHeight
        words  = $words
    }
    [Console]::Out.WriteLine(($out | ConvertTo-Json -Depth 5 -Compress))
    $bitmap.Dispose(); $stream.Dispose()
}
catch { Fail $_.Exception.Message }
