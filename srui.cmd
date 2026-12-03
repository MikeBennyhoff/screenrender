@echo off
rem ScreenRender interactive launcher.
rem   srui                       tray app with global hotkeys (no console window)
rem   srui -Region               one capture, then exit
rem   srui -Edit "C:\shot.png"   open an existing image in the editor
rem
rem With no arguments this is the long-running tray app, so it is launched detached and
rem hidden - a console window sitting in the taskbar for the rest of the day is not what
rem a tray app should leave behind. With arguments it runs in the current console so you
rem can see the saved path.
if "%~1"=="" (
    start "" pwsh -sta -NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File "%~dp0ScreenRenderUI.ps1"
) else (
    pwsh -sta -NoProfile -ExecutionPolicy Bypass -File "%~dp0ScreenRenderUI.ps1" %*
)
