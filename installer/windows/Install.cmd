@echo off
rem Runs Install-HSKaraoke.ps1 from this folder. Right-click > Run as administrator. Options pass through, e.g.
rem   Install.cmd -KioskUser karaoke -CreateKioskUser -AutoLogon
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Install-HSKaraoke.ps1" %*
pause
