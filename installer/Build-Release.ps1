<#
.SYNOPSIS
    Builds a self-contained HS Karaoke release folder (and optionally a zip / tar.gz) for one platform.

.DESCRIPTION
    Layout of release\HSKaraoke-<version>-<runtime>\:
        server\          self-contained server (+ server\tools\ with yt-dlp, Deno and ffmpeg on Windows)
        player\          self-contained TV player (+ libmpv-2.dll on Windows)
        Install / Uninstall scripts for that platform
    No .NET runtime is needed on the karaoke PC.

    Windows bundles the binaries already in tools\ (yt-dlp, deno, ffmpeg, mpv); see README "Tools".
    Linux uses the distribution's packages instead (install.sh checks for them).

.EXAMPLE
    .\installer\Build-Release.ps1                      # win-x64 folder
    .\installer\Build-Release.ps1 -Runtime linux-x64 -Archive
#>
[CmdletBinding()]
param(
    [ValidateSet('win-x64', 'win-arm64', 'linux-x64', 'linux-arm64')] [string] $Runtime = 'win-x64',
    [string] $Output,   # default: release\ in the repo
    [switch] $Archive
)

$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path   # $PSScriptRoot is empty in param defaults under Windows PowerShell -File
$root = Resolve-Path (Join-Path $here '..')
if (-not $Output) { $Output = Join-Path $root 'release' }
$windows = $Runtime.StartsWith('win')

$version = (& dotnet msbuild (Join-Path $root 'src\HSKaraoke.Server\HSKaraoke.Server.csproj') -getProperty:Version).Trim()
if ($LASTEXITCODE -ne 0 -or -not $version) { throw 'Could not read the version from the server project.' }
$name = "HSKaraoke-$version-$Runtime"
$Output = [IO.Path]::GetFullPath($Output)
$dest = Join-Path $Output $name

if (Test-Path $dest) {
    Write-Host "Replacing $dest"
    Remove-Item -Recurse -Force $dest
}
New-Item -ItemType Directory -Force -Path $dest | Out-Null

function Publish([string] $project, [string] $to) {
    Write-Host "Publishing $project ($Runtime)..."
    & dotnet publish (Join-Path $root "src\$project") -c Release -r $Runtime --self-contained `
        -p:DebugType=None -p:DebugSymbols=false -o $to -nologo -v quiet
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish $project failed ($LASTEXITCODE)" }
}

Publish 'HSKaraoke.Server' (Join-Path $dest 'server')
Publish 'HSKaraoke.Player' (Join-Path $dest 'player')

# Development settings point at the repo's .devdata and tools; a release must never pick them up.
Get-ChildItem (Join-Path $dest 'server') -Filter 'appsettings.Development.json' | Remove-Item

if ($windows) {
    $tools = Join-Path $root 'tools'
    $bundle = @(
        @{ Sub = 'yt-dlp'; Files = @('yt-dlp.exe') },
        @{ Sub = 'deno'; Files = @('deno.exe') },
        @{ Sub = 'ffmpeg'; Files = @('ffmpeg.exe', 'ffprobe.exe') }
    )
    foreach ($b in $bundle) {
        foreach ($f in $b.Files) {
            $src = Join-Path $tools "$($b.Sub)\$f"
            if (-not (Test-Path $src)) { Write-Warning "Missing $src - the release will rely on PATH for $f"; continue }
            $to = Join-Path $dest "server\tools\$($b.Sub)"
            New-Item -ItemType Directory -Force -Path $to | Out-Null
            Copy-Item $src $to
        }
    }
    if (-not (Test-Path (Join-Path $dest 'player\libmpv-2.dll'))) { Write-Warning 'libmpv-2.dll is missing from player\ (tools\mpv\libmpv-2.dll); the player will not start.' }

    Copy-Item (Join-Path $here 'windows\*') $dest
} else {
    Copy-Item (Join-Path $here 'linux\*') $dest
}

Set-Content -Path (Join-Path $dest 'VERSION') -Value $version -Encoding ascii
$size = (Get-ChildItem $dest -Recurse -File | Measure-Object Length -Sum).Sum / 1MB
Write-Host ("Release folder: {0} ({1:N0} MB)" -f $dest, $size)

if ($Archive) {
    # tar.exe ships with Windows 10+; it writes zip with -a and keeps Linux execute bits in tar.gz.
    $file = if ($windows) { "$name.zip" } else { "$name.tar.gz" }
    $path = Join-Path $Output $file
    if (Test-Path $path) { Remove-Item $path }
    Push-Location $Output
    try {
        if ($windows) { & tar.exe -a -c -f $file $name } else { & tar.exe -c -z -f $file $name }
        if ($LASTEXITCODE -ne 0) { throw "tar failed ($LASTEXITCODE)" }
    } finally { Pop-Location }
    Write-Host ("Archive: {0} ({1:N0} MB)" -f $path, ((Get-Item $path).Length / 1MB))
}
