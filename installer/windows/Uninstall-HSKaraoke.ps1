#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Reverses Install-HSKaraoke.ps1: player task, auto-logon, power plan, service, firewall rule and program files.

.DESCRIPTION
    Uses <install folder>\install-state.json to put back what was there before (the previous power plan and
    sign-in settings). The data folder (database, downloaded media, logs) is kept unless -RemoveData is given.

    -RemoveData        permanently deletes the library and every downloaded video.
    -RemoveKioskUser   deletes the TV user and its profile folder, but only if the installer created it.
    Both ask for confirmation (add -Confirm:$false to skip).
#>
[CmdletBinding(SupportsShouldProcess, ConfirmImpact = 'High')]
param(
    [string] $InstallDir = (Join-Path $env:ProgramFiles 'HSKaraoke'),
    [string] $DataDir = (Join-Path $env:ProgramData 'HSKaraoke'),
    [switch] $RemoveData,
    [switch] $RemoveKioskUser
)

$ErrorActionPreference = 'Stop'
$ServiceName = 'HSKaraoke'
$TaskPath = '\HSKaraoke\'
$TaskName = 'HS Karaoke Player'
$PowerScheme = '6b1a7c64-3c1e-4f0e-9a52-6d5b2b7f4a11'
$StateFile = Join-Path $InstallDir 'install-state.json'
$Winlogon = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon'

$state = if (Test-Path $StateFile) { Get-Content $StateFile -Raw | ConvertFrom-Json } else { $null }
function Get-Value($object, [string] $name) { if ($null -eq $object) { return $null }; $p = $object.PSObject.Properties[$name]; if ($p) { $p.Value } else { $null } }

# 1. Player task and running player.
if (Get-ScheduledTask -TaskPath $TaskPath -TaskName $TaskName -ErrorAction SilentlyContinue) {
    Stop-ScheduledTask -TaskPath $TaskPath -TaskName $TaskName
    Unregister-ScheduledTask -TaskPath $TaskPath -TaskName $TaskName -Confirm:$false
    Write-Host 'Player task removed.'
}
$playerDir = Join-Path $InstallDir 'player'
Get-Process -Name 'HSKaraoke.Player' -ErrorAction SilentlyContinue |
    Where-Object { $_.Path -and $_.Path.StartsWith($playerDir, [StringComparison]::OrdinalIgnoreCase) } |
    Stop-Process -Force

# 2. Auto-logon: delete the LSA secret and restore the previous sign-in settings.
$autoLogon = Get-Value $state 'AutoLogon'
if ($autoLogon) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class HSKaraokeLsaRemove
{
    [StructLayout(LayoutKind.Sequential)] private struct LsaUnicodeString { public ushort Length; public ushort MaximumLength; public IntPtr Buffer; }
    [StructLayout(LayoutKind.Sequential)] private struct LsaObjectAttributes { public int Length; public IntPtr RootDirectory; public IntPtr ObjectName; public uint Attributes; public IntPtr SecurityDescriptor; public IntPtr SecurityQualityOfService; }
    [DllImport("advapi32.dll")] private static extern uint LsaOpenPolicy(IntPtr systemName, ref LsaObjectAttributes attributes, uint access, out IntPtr policy);
    [DllImport("advapi32.dll")] private static extern uint LsaStorePrivateData(IntPtr policy, ref LsaUnicodeString keyName, IntPtr privateData);
    [DllImport("advapi32.dll")] private static extern uint LsaClose(IntPtr policy);
    [DllImport("advapi32.dll")] private static extern int LsaNtStatusToWinError(uint status);
    public static void Delete(string key)
    {
        var attributes = new LsaObjectAttributes();
        IntPtr policy;
        var status = LsaOpenPolicy(IntPtr.Zero, ref attributes, 0x000F0FFF, out policy);
        if (status != 0) throw new System.ComponentModel.Win32Exception(LsaNtStatusToWinError(status), "LsaOpenPolicy failed");
        var buffer = Marshal.StringToHGlobalUni(key);
        try
        {
            var name = new LsaUnicodeString { Buffer = buffer, Length = (ushort)(key.Length * 2), MaximumLength = (ushort)(key.Length * 2 + 2) };
            status = LsaStorePrivateData(policy, ref name, IntPtr.Zero);
            if (status != 0 && status != 0xC0000034) throw new System.ComponentModel.Win32Exception(LsaNtStatusToWinError(status), "LsaStorePrivateData failed");
        }
        finally { Marshal.FreeHGlobal(buffer); LsaClose(policy); }
    }
}
'@
    [HSKaraokeLsaRemove]::Delete('DefaultPassword')
    foreach ($name in 'AutoAdminLogon', 'DefaultUserName', 'DefaultDomainName') {
        $previous = Get-Value $autoLogon $name
        if ($null -eq $previous) { Remove-ItemProperty -Path $Winlogon -Name $name -ErrorAction SilentlyContinue }
        else { Set-ItemProperty -Path $Winlogon -Name $name -Value $previous -Type String }
    }
    if ((Get-Value $autoLogon 'AutoAdminLogon') -ne '1') { Set-ItemProperty -Path $Winlogon -Name AutoAdminLogon -Value '0' -Type String }
    Write-Host 'Automatic sign-in removed.'
}

# 3. Power plan: back to the one that was active before, then delete ours.
& powercfg.exe /query $PowerScheme 2>&1 | Out-Null
if ($LASTEXITCODE -eq 0) {
    $previous = Get-Value (Get-Value $state 'Power') 'Previous'
    $active = ([regex]'[0-9a-fA-F]{8}-([0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}').Match((& powercfg.exe /getactivescheme)).Value
    if ($active -eq $PowerScheme) {
        & powercfg.exe /setactive $(if ($previous) { $previous } else { 'SCHEME_BALANCED' })
        if ($LASTEXITCODE -ne 0) { & powercfg.exe /setactive SCHEME_BALANCED }
    }
    & powercfg.exe /delete $PowerScheme
    Write-Host 'Power plan "HS Karaoke" removed.'
}

# 4. Service and firewall.
$service = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($service) {
    if ($service.Status -ne 'Stopped') {
        Stop-Service -Name $ServiceName -Force
        $service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
    }
    & sc.exe delete $ServiceName | Out-Null
    Write-Host 'Service removed.'
}
Get-NetFirewallRule -DisplayName 'HS Karaoke (web)' -ErrorAction SilentlyContinue | Remove-NetFirewallRule

# 5. TV user (only one the installer created).
$kioskUser = Get-Value $state 'KioskUser'
if ($RemoveKioskUser) {
    if (-not $kioskUser -or -not (Get-Value $state 'CreatedKioskUser')) {
        Write-Warning 'The installer did not create a TV user, so none is removed.'
    } elseif (Get-LocalUser -Name $kioskUser -ErrorAction SilentlyContinue) {
        if ($PSCmdlet.ShouldProcess($kioskUser, 'Delete the local user and its profile folder')) {
            $sid = (Get-LocalUser -Name $kioskUser).SID.Value
            Remove-LocalUser -Name $kioskUser
            Get-CimInstance Win32_UserProfile -Filter "SID = '$sid'" -ErrorAction SilentlyContinue | Remove-CimInstance
            Write-Host "Removed user $kioskUser."
        }
    }
} elseif ($kioskUser) {
    Write-Host "Kept local user $kioskUser (use -RemoveKioskUser to delete it)."
}

# 6. Program files and data.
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
