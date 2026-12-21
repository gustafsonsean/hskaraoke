@echo off
setlocal EnableExtensions
rem ============================================================================================
rem  HS Karaoke: build a release from this git checkout and install it on this PC.
rem
rem    Install.bat                                              server + player for whoever signs in
rem    Install.bat -KioskUser karaoke -CreateKioskUser -AutoLogon   dedicated TV user, signed in at boot
rem
rem  Options go to installer\windows\Install-HSKaraoke.ps1 (also -SkipPlayer, -SkipPower, -Screen N,
rem  -Port N). Run again after "git pull" to upgrade; data in C:\ProgramData\HSKaraoke is kept.
rem
rem  Needs: the .NET 10 SDK (https://dot.net) and the tools\ folder, which is not in git. Copy it
rem  from the dev PC: tools\mpv\libmpv-2.dll (required for the player), tools\yt-dlp\yt-dlp.exe,
rem  tools\deno\deno.exe, tools\ffmpeg\ffmpeg.exe and ffprobe.exe.
rem ============================================================================================

cd /d "%~dp0"

rem ---- Administrator rights (asks once, then re-runs this file elevated) ----
net session >nul 2>&1
if errorlevel 1 (
  echo Asking for administrator rights...
  if "%~1"=="" (
    powershell.exe -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
  ) else (
    powershell.exe -NoProfile -Command "Start-Process -FilePath '%~f0' -ArgumentList '%*' -Verb RunAs"
  )
  exit /b
)

echo.
echo === HS Karaoke install from %CD%
echo.

rem ---- .NET SDK ----
where dotnet >nul 2>&1
if errorlevel 1 goto :no_sdk
dotnet --version >nul 2>&1
if errorlevel 1 goto :no_sdk

rem ---- tools\ (not in git) ----
set "SKIP_PLAYER="
echo %* | findstr /i /c:"-SkipPlayer" >nul && set "SKIP_PLAYER=1"
if not defined SKIP_PLAYER if not exist "tools\mpv\libmpv-2.dll" (
  echo ERROR: tools\mpv\libmpv-2.dll is missing, so the TV player can't play video.
  echo        Copy the tools folder from the dev PC into %CD%\tools and run this again,
  echo        or add -SkipPlayer to install the server only.
  goto :fail
)
for %%t in (yt-dlp\yt-dlp.exe deno\deno.exe ffmpeg\ffmpeg.exe ffmpeg\ffprobe.exe) do (
  if not exist "tools\%%t" echo WARNING: tools\%%t is missing; YouTube imports and downloads need it.
)

rem ---- Build ----
echo.
echo === Building the release (first time takes a few minutes)...
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "installer\Build-Release.ps1"
if errorlevel 1 (
  echo ERROR: the build failed. See the messages above.
  goto :fail
)

rem Newest release folder = the one just built.
set "REL="
for /f "delims=" %%d in ('dir /b /ad /o-d "release\HSKaraoke-*-win-x64" 2^>nul') do if not defined REL set "REL=%%d"
if not defined REL (
  echo ERROR: no release folder was produced under %CD%\release.
  goto :fail
)

rem ---- Install ----
echo.
echo === Installing release\%REL%
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "release\%REL%\Install-HSKaraoke.ps1" %*
if errorlevel 1 (
  echo ERROR: the install did not finish. See the messages above.
  goto :fail
)

echo.
echo === Done. Restart the PC to check that the TV comes up on its own.
pause
exit /b 0

:no_sdk
echo ERROR: the .NET 10 SDK was not found. Install it from https://dot.net and run this again.
:fail
echo.
pause
exit /b 1
