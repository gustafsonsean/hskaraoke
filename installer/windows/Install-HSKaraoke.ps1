#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Installs (or upgrades) the HS Karaoke server as a Windows service that starts at boot.

.DESCRIPTION
    - Copies a published build to the install folder (default C:\Program Files\HSKaraoke).
    - Registers the "HSKaraoke" service under its own virtual account (NT SERVICE\HSKaraoke),
      automatic start, restarted by Windows if it crashes.
    - Gives that account write access to the data folder (default C:\ProgramData\HSKaraoke).
    - Opens the web port in Windows Firewall for Private networks only.
    Data (database, media, logs) is never touched on upgrade.

.EXAMPLE
    dotnet publish src\HSKaraoke.Server -c Release -r win-x64 --self-contained -o publish\win-x64
    .\installer\windows\Install-HSKaraoke.ps1 -SourceDir publish\win-x64
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $SourceDir,
    [string] $InstallDir = (Join-Path $env:ProgramFiles 'HSKaraoke'),
    [string] $DataDir = (Join-Path $env:ProgramData 'HSKaraoke'),
    [ValidateRange(1, 65535)] [int] $Port = 8080
)

$ErrorActionPreference = 'Stop'
$ServiceName = 'HSKaraoke'
$Account = "NT SERVICE\$ServiceName"
$FirewallRule = 'HS Karaoke (web)'

$exe = Join-Path (Resolve-Path $SourceDir) 'HSKaraoke.Server.exe'
if (-not (Test-Path $exe)) { throw "HSKaraoke.Server.exe not found in $SourceDir. Run dotnet publish first." }

# 1. Stop an existing install before replacing files.
$existing = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($existing -and $existing.Status -ne 'Stopped') {
    Write-Host "Stopping $ServiceName..."
    Stop-Service -Name $ServiceName -Force
    $existing.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
}

# 2. Copy the build.
Write-Host "Copying files to $InstallDir..."
New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
Copy-Item -Path (Join-Path (Resolve-Path $SourceDir) '*') -Destination $InstallDir -Recurse -Force
$binary = Join-Path $InstallDir 'HSKaraoke.Server.exe'

# 3. Register the service (first install) or update its path.
if (-not $existing) {
    Write-Host "Creating service $ServiceName..."
    & sc.exe create $ServiceName binPath= "`"$binary`"" start= auto obj= $Account DisplayName= 'HS Karaoke Server' | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "sc.exe create failed ($LASTEXITCODE)" }
} else {
    & sc.exe config $ServiceName binPath= "`"$binary`"" start= auto obj= $Account | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "sc.exe config failed ($LASTEXITCODE)" }
}
& sc.exe description $ServiceName 'Karaoke queue, library and phone web UI. The TV player connects to it.' | Out-Null
# Restart after 5 s, 5 s, then 30 s; reset the failure count after a day without crashes.
& sc.exe failure $ServiceName reset= 86400 actions= restart/5000/restart/5000/restart/30000 | Out-Null

# 4. Service environment: data folder and listen address.
$envValues = @("HSKaraoke__DataDir=$DataDir", "URLS=http://0.0.0.0:$Port")
Set-ItemProperty -Path "HKLM:\SYSTEM\CurrentControlSet\Services\$ServiceName" -Name Environment -Type MultiString -Value $envValues

# 5. Data folder writable by the service account only (plus Administrators and SYSTEM).
New-Item -ItemType Directory -Force -Path $DataDir | Out-Null
& icacls.exe $DataDir /grant "${Account}:(OI)(CI)M" /T /Q | Out-Null
if ($LASTEXITCODE -ne 0) { throw "icacls failed ($LASTEXITCODE)" }

# 6. Firewall: phones on the home (Private) network only.
Get-NetFirewallRule -DisplayName $FirewallRule -ErrorAction SilentlyContinue | Remove-NetFirewallRule
New-NetFirewallRule -DisplayName $FirewallRule -Direction Inbound -Action Allow -Protocol TCP -LocalPort $Port -Profile Private | Out-Null

# 7. Start and check health.
Start-Service -Name $ServiceName
$url = "http://localhost:$Port/health"
for ($i = 0; $i -lt 30; $i++) {
    try { $health = Invoke-RestMethod $url -TimeoutSec 5; break } catch { Start-Sleep -Seconds 1 }
}
if (-not $health) { throw "Service started but $url did not answer. Check $DataDir\logs." }

Write-Host ""
Write-Host "HS Karaoke $($health.version) is running: $($health.database.songs) songs, schema $($health.database.schema)."
Write-Host "Phones: http://$([System.Net.Dns]::GetHostName()):$Port   Data: $DataDir"
Write-Host "Set the host password from a browser on this PC: http://localhost:$Port"
Write-Host "Make sure this PC's network is set to Private, or phones won't get through the firewall."
