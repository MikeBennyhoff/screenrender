<#
.SYNOPSIS
    ScreenRender interactive - tray app, drag-to-select overlay, and annotation editor.

.DESCRIPTION
    With no arguments this runs as a tray app with global hotkeys:

        PrintScreen    capture a region (dimmed overlay; click a window to snap to it)
        Shift+PrintScreen  capture the window under the cursor
        Ctrl+PrintScreen   capture the full screen

    Each capture opens the editor. Save writes through the same code the CLI uses, so the
    profile, sidecar and steps.md behaviour is identical.

    One-shot forms skip the tray and exit after a single capture.

.EXAMPLE
    .\ScreenRenderUI.ps1                        # tray app

.EXAMPLE
    .\ScreenRenderUI.ps1 -Region -Profile email # one capture, then exit

.EXAMPLE
    .\ScreenRenderUI.ps1 -Edit .\shot.png
#>
[CmdletBinding()]
param(
    [switch]$Region,
    [switch]$WindowUnderCursor,
    [switch]$FullScreen,
    [string]$Edit,
    [string]$ProfileName = 'default',
    [string]$Series,
    [string]$Caption,
    [switch]$NoEditor,
    [switch]$InstallStartup,
    [switch]$UninstallStartup,
    [switch]$Quiet
)

$ErrorActionPreference = 'Stop'

#region start-with-Windows -------------------------------------------------------

$script:AppName     = 'Bennyhoff Screen Capture'
$script:StartupLink = Join-Path ([Environment]::GetFolderPath('Startup')) "$script:AppName.lnk"
$script:LegacyLink  = Join-Path ([Environment]::GetFolderPath('Startup')) 'ScreenRender.lnk'
$script:IconPath    = Join-Path $PSScriptRoot 'ScreenRender.ico'

function Write-SrIcoFile {
    <#  Writes a multi-size .ico from the same drawing code the tray icon uses, so the
        shortcut and the tray never show different marks. Uses the PNG-in-ICO form, which
        Windows has accepted since Vista and which avoids hand-rolling DIB masks. #>
    param([Parameter(Mandatory)][string]$Path)

    $sizes = 16, 32, 48, 256
    $pngs = foreach ($s in $sizes) {
        $bmp = [ScreenRender.TrayContext]::MakeIconBitmap($s)
        try {
            $ms = [System.IO.MemoryStream]::new()
            $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
            , $ms.ToArray()
        } finally { $bmp.Dispose() }
    }

    $fs = [System.IO.File]::Create($Path)
    $bw = [System.IO.BinaryWriter]::new($fs)
    try {
        $bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$sizes.Count)  # ICONDIR
        $offset = 6 + 16 * $sizes.Count
        for ($i = 0; $i -lt $sizes.Count; $i++) {
            $dim = if ($sizes[$i] -ge 256) { 0 } else { $sizes[$i] }   # 0 means 256
            $bw.Write([byte]$dim); $bw.Write([byte]$dim)
            $bw.Write([byte]0);   $bw.Write([byte]0)
            $bw.Write([uint16]1); $bw.Write([uint16]32)
            $bw.Write([uint32]$pngs[$i].Length)
            $bw.Write([uint32]$offset)
            $offset += $pngs[$i].Length
        }
        foreach ($p in $pngs) { $bw.Write($p) }
    } finally { $bw.Dispose(); $fs.Dispose() }
}

function Install-SrStartup {
    <#  Points the shortcut straight at pwsh rather than at srui.cmd: going via the .cmd
        would flash a console window at every login. #>
    if (-not (Test-Path -LiteralPath $script:IconPath)) { Write-SrIcoFile -Path $script:IconPath }

    # Prefer a version-STABLE pwsh path. The running process path for a Store install is
    # C:\Program Files\WindowsApps\Microsoft.PowerShell_7.6.4.0_x64__...\pwsh.exe, which
    # stops existing the next time PowerShell updates - a login shortcut pointing there
    # would quietly stop working. The WindowsApps alias survives updates.
    $target = @(
        (Join-Path $env:LOCALAPPDATA 'Microsoft\WindowsApps\pwsh.exe'),
        'C:\Program Files\PowerShell\7\pwsh.exe',
        (Get-Process -Id $PID).Path
    ) | Where-Object { $_ -and (Test-Path -LiteralPath $_) } | Select-Object -First 1
    if (-not $target) { throw "Could not find pwsh.exe to point the shortcut at." }

    $shell = New-Object -ComObject WScript.Shell
    $lnk = $shell.CreateShortcut($script:StartupLink)
    $lnk.TargetPath       = $target
    $lnk.Arguments        = '-sta -NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File "' +
                            (Join-Path $PSScriptRoot 'ScreenRenderUI.ps1') + '"'
    $lnk.WorkingDirectory = $PSScriptRoot
    $lnk.IconLocation     = "$($script:IconPath),0"
    $lnk.Description      = "$script:AppName - screen capture with annotation and redaction"
    $lnk.WindowStyle      = 7                  # minimized, so nothing flashes at login
    $lnk.Save()

    # Clear out the shortcut from before the rename, so login does not start two copies.
    if (Test-Path -LiteralPath $script:LegacyLink) {
        Remove-Item -LiteralPath $script:LegacyLink -Force
        Write-Host "  removed the old ScreenRender.lnk" -ForegroundColor DarkGray
    }

    Write-Host "Installed: $($script:StartupLink)" -ForegroundColor Green
    Write-Host "  runs at login: $target $($lnk.Arguments)" -ForegroundColor DarkGray
    Write-Host "  remove it with: srui -UninstallStartup" -ForegroundColor DarkGray
}

function Uninstall-SrStartup {
    $removed = $false
    foreach ($p in @($script:StartupLink, $script:LegacyLink)) {
        if (Test-Path -LiteralPath $p) {
            Remove-Item -LiteralPath $p -Force
            Write-Host "Removed: $p" -ForegroundColor Green
            $removed = $true
        }
    }
    if (-not $removed) { Write-Host "Not installed: $($script:StartupLink)" -ForegroundColor DarkGray }
}

# Handled before the STA relaunch below: neither needs a message loop.
if ($InstallStartup -or $UninstallStartup) {
    Import-Module (Join-Path $PSScriptRoot 'lib\SrCore.psm1') -ArgumentList $true -Force
    if ($UninstallStartup) { Uninstall-SrStartup } else { Install-SrStartup }
    return
}

#endregion

# WinForms needs a single-threaded apartment. PowerShell 7 starts MTA, so re-launch
# ourselves with -sta rather than failing in a way that looks like a WinForms bug.
if ([System.Threading.Thread]::CurrentThread.GetApartmentState() -ne 'STA') {
    $argv = @('-sta', '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $PSCommandPath)
    foreach ($kv in $PSBoundParameters.GetEnumerator()) {
        if ($kv.Value -is [switch]) { if ($kv.Value.IsPresent) { $argv += "-$($kv.Key)" } }
        else { $argv += @("-$($kv.Key)", [string]$kv.Value) }
    }
    & pwsh @argv
    exit $LASTEXITCODE
}

Import-Module (Join-Path $PSScriptRoot 'lib\SrCore.psm1') -ArgumentList $true -Force

[System.Windows.Forms.Application]::EnableVisualStyles()
[System.Windows.Forms.Application]::SetCompatibleTextRenderingDefault($false)

$config = Get-SrConfig
$cfg    = Resolve-SrProfile -Config $config -Name $ProfileName
if ($Series)  { $cfg.Series  = $Series }
if ($Caption) { $cfg.Caption = $Caption }

$style = New-SrStyle      -Config $cfg
$save  = New-SrSaveOptions -Config $cfg

function Write-Result {
    param($Result)
    if (-not $Result) { if (-not $Quiet) { Write-Host 'Cancelled.' -ForegroundColor DarkGray }; return }
    if ($Quiet) { Write-Output $Result.Path; return }
    Write-Host "Saved: $($Result.Path)" -ForegroundColor Green
    $bits = @("$($Result.Width) x $($Result.Height)", "profile=$($cfg.ProfileName)")
    if ($Result.Clipboard) { $bits += 'clipboard=yes' }
    Write-Host ("  " + ($bits -join '  ')) -ForegroundColor DarkGray
    if ($Result.StepsPath) { Write-Host "  steps: $($Result.StepsPath)" -ForegroundColor DarkGray }
    Write-Output $Result.Path
}

if ($Edit) {
    if (-not (Test-Path -LiteralPath $Edit)) { throw "Image not found: $Edit" }
    Write-Result ([ScreenRender.Session]::EditFile((Resolve-Path -LiteralPath $Edit).Path, $save, $style))
    return
}

if ($Region -or $WindowUnderCursor -or $FullScreen) {
    $mode = if     ($FullScreen)        { [ScreenRender.Session+Mode]::Full }
            elseif ($WindowUnderCursor) { [ScreenRender.Session+Mode]::Window }
            else                        { [ScreenRender.Session+Mode]::Region }
    Write-Result ([ScreenRender.Session]::CaptureAndEdit($mode, $save, $style, [bool]$NoEditor))
    return
}

if (-not $Quiet) {
    Write-Host "$script:AppName is in the tray." -ForegroundColor Cyan
    Write-Host '  Hotkeys come from config.json: PrintScreen or F9 for a region, with Shift for a window, Ctrl for full screen' -ForegroundColor DarkGray
    Write-Host "  Output: $($cfg.OutputDir)  (profile '$($cfg.ProfileName)')" -ForegroundColor DarkGray
}
[System.Windows.Forms.Application]::Run(
    [ScreenRender.TrayContext]::new(
        (New-SrProfileSet -Config $config), $ProfileName, (New-SrHotkeys -Config $cfg)))
