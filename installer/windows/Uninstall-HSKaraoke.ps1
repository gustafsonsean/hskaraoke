#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Removes the HS Karaoke Windows service, program files and firewall rule.

.DESCRIPTION
    The data folder (database, downloaded media, logs) is kept unless -RemoveData is given.
    -RemoveData permanently deletes the library and every downloaded video.
#>
[CmdletBinding(SupportsShouldProcess, ConfirmImpact = 'High')]
param(
    [string] $InstallDir = (Join-Path $env:ProgramFiles 'HSKaraoke'),
    [string] $DataDir = (Join-Path $env:ProgramData 'HSKaraoke'),
    [switch] $RemoveData
)

$ErrorActionPreference = 'Stop'
$ServiceName = 'HSKaraoke'

$service = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($service) {
    if ($service.Status -ne 'Stopped') { Stop-Service -Name $ServiceName -Force }
    & sc.exe delete $ServiceName | Out-Null
    Write-Host "Service removed."
}

Get-NetFirewallRule -DisplayName 'HS Karaoke (web)' -ErrorAction SilentlyContinue | Remove-NetFirewallRule

if (Test-Path $InstallDir) {
    Remove-Item -Recurse -Force $InstallDir
    Write-Host "Removed $InstallDir."
}

if ($RemoveData -and (Test-Path $DataDir)) {
    if ($PSCmdlet.ShouldProcess($DataDir, 'Permanently delete the karaoke database and all downloaded media')) {
        Remove-Item -Recurse -Force $DataDir
        Write-Host "Removed $DataDir."
    }
} elseif (Test-Path $DataDir) {
    Write-Host "Kept data in $DataDir."
}
