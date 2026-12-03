@echo off
rem ScreenRender launcher - put this folder on PATH and just type: sr capture -Window "Fabric*"
pwsh -NoProfile -ExecutionPolicy Bypass -File "%~dp0ScreenRender.ps1" %*
