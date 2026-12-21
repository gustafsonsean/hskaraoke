<#
.SYNOPSIS
    Downloads the Windows binaries HS Karaoke uses into tools\ (they are too big for git).

.DESCRIPTION
    All from the projects' official GitHub releases:
        tools\yt-dlp\yt-dlp.exe          yt-dlp, latest release (YouTube changes often; old versions break)
        tools\deno\deno.exe              Deno 2.9.9 (JavaScript runtime yt-dlp needs for some videos)
        tools\ffmpeg\ffmpeg.exe, ffprobe.exe   FFmpeg 9.1 LGPL build (FFmpeg-Builds)
        tools\mpv\libmpv-2.dll           libmpv (shinchiro mpv-winbuild-cmake, mpv-dev-x86_64 20261210)
    Files already present are kept unless -Force. Pinned downloads are checked against known SHA-256
    hashes; yt-dlp is checked against the SHA2-256SUMS file published with its release.
    About 200 MB to download, 525 MB unpacked.

.EXAMPLE
    .\installer\Get-Tools.ps1
    .\installer\Get-Tools.ps1 -Force -Only yt-dlp     # update yt-dlp
#>
[CmdletBinding()]
param(
    [string] $ToolsDir,   # default: tools\ next to installer\
    [ValidateSet('yt-dlp', 'deno', 'ffmpeg', 'mpv')] [string[]] $Only = @('yt-dlp', 'deno', 'ffmpeg', 'mpv'),
    [switch] $Force
)

$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path   # $PSScriptRoot is empty in param defaults under Windows PowerShell -File
if (-not $ToolsDir) { $ToolsDir = Join-Path $here '..\tools' }
$ProgressPreference = 'SilentlyContinue'   # Invoke-WebRequest is many times slower with the progress bar
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12

$ToolsDir = [IO.Path]::GetFullPath($ToolsDir)
# Windows' own tar (bsdtar) reads .7z; a Git-for-Windows GNU tar earlier on PATH would not.
$tar = Join-Path $env:SystemRoot 'System32\tar.exe'

$tools = [ordered]@{
    'yt-dlp' = @{
        Url = 'https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe'
        SumsUrl = 'https://github.com/yt-dlp/yt-dlp/releases/latest/download/SHA2-256SUMS'
        Files = @{ 'yt-dlp.exe' = $null }
    }
    'deno' = @{
        Url = 'https://github.com/denoland/deno/releases/download/v2.9.9/deno-x86_64-pc-windows-msvc.zip'
        Files = @{ 'deno.exe' = '0c4af03c7512cd49fb3133539a75d4df13359ea4dc60fbf0029c8303ec061b88' }
    }
    'ffmpeg' = @{
        # "latest" builds of the 9.1 branch are rebuilt over time, so the hash isn't pinned.
        Url = 'https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-n9.1-latest-win64-lgpl-9.1.zip'
        Files = @{ 'ffmpeg.exe' = $null; 'ffprobe.exe' = $null }
        Extra = @('LICENSE.txt')
    }
    'mpv' = @{
        Url = 'https://github.com/shinchiro/mpv-winbuild-cmake/releases/download/20261210/mpv-dev-x86_64-20261210-git-afd386480c.7z'
        Files = @{ 'libmpv-2.dll' = '0cdea144d82472c0fa7b74e6184d30cbea123d2bcad9f4f8dec9bded4fccb62a' }
    }
}

function Test-Hash([string] $path, [string] $expected) {
    if (-not $expected) { return }
    $actual = (Get-FileHash $path -Algorithm SHA256).Hash
    if ($actual -ne $expected) { throw "$path has SHA-256 $actual, expected $expected. The download may be damaged or changed; not using it." }
}

$work = Join-Path ([IO.Path]::GetTempPath()) ("hskaraoke-tools-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
try {
    foreach ($name in $tools.Keys) {
        if ($Only -notcontains $name) { continue }
        $t = $tools[$name]
        $dest = Join-Path $ToolsDir $name
        $missing = @($t.Files.Keys | Where-Object { -not (Test-Path (Join-Path $dest $_)) })
        if (-not $Force -and $missing.Count -eq 0) { Write-Host "$name - already in $dest"; continue }

        $file = Join-Path $work ([IO.Path]::GetFileName(([Uri]$t.Url).AbsolutePath))
        Write-Host "$name - downloading $($t.Url)"
        Invoke-WebRequest -Uri $t.Url -OutFile $file -UseBasicParsing

        # Unpack into a fresh folder, then pick the wanted files out of it wherever they are.
        $unpacked = Join-Path $work "$name-files"
        New-Item -ItemType Directory -Path $unpacked | Out-Null
        if ($file.EndsWith('.exe')) { Copy-Item $file $unpacked }
        else {
            & $tar -x -f $file -C $unpacked
            if ($LASTEXITCODE -ne 0) { throw "Could not unpack $file ($LASTEXITCODE)" }
        }

        $hashes = @{}
        if ($t.ContainsKey('SumsUrl')) {
            $sums = (Invoke-WebRequest -Uri $t.SumsUrl -UseBasicParsing).Content
            if ($sums -is [byte[]]) { $sums = [Text.Encoding]::UTF8.GetString($sums) }
            foreach ($line in $sums -split "`n") {
                $parts = $line.Trim() -split '\s+', 2
                if ($parts.Count -eq 2) { $hashes[$parts[1].TrimStart('*')] = $parts[0].ToUpperInvariant() }
            }
        }

        New-Item -ItemType Directory -Force -Path $dest | Out-Null
        $wanted = @($t.Files.Keys) + @($(if ($t.ContainsKey('Extra')) { $t.Extra } else { @() }))
        foreach ($f in $wanted) {
            $found = Get-ChildItem $unpacked -Recurse -File -Filter $f | Select-Object -First 1
            if (-not $found) {
                if ($t.Files.ContainsKey($f)) { throw "$f not found in $($t.Url)" }
                continue
            }
            $expected = if ($t.Files.ContainsKey($f) -and $t.Files[$f]) { $t.Files[$f].ToUpperInvariant() } elseif ($hashes.ContainsKey($f)) { $hashes[$f] } else { $null }
            if ($t.ContainsKey('SumsUrl') -and -not $expected) { throw "No published checksum for $f." }
            Test-Hash $found.FullName $expected
            Copy-Item $found.FullName (Join-Path $dest $f) -Force
            $how = if ($expected) { 'SHA-256 checked' } else { 'not pinned' }
            Write-Host ("  {0} ({1:N0} MB, {2})" -f (Join-Path $dest $f), ($found.Length / 1MB), $how)
        }
    }
} finally {
    Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
}
Write-Host "Tools ready in $ToolsDir"
