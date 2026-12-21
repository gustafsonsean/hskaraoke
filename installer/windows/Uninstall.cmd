@echo off
rem Runs Uninstall-HSKaraoke.ps1. Right-click > Run as administrator. Data is kept unless -RemoveData.
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Uninstall-HSKaraoke.ps1" %*
pause
