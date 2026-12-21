#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Installs (or upgrades) HS Karaoke as a TV appliance: server service, player at logon, firewall, power,
    and optionally a dedicated auto-logon user.

.DESCRIPTION
    Run from an unzipped release folder (installer\Build-Release.ps1 makes one). Each step can be repeated safely.

    1. Copies server\ and player\ to the install folder (default C:\Program Files\HSKaraoke).
    2. Registers the "HSKaraoke" service under its own virtual account (NT SERVICE\HSKaraoke): automatic start,
       restarted by Windows if it crashes. Data stays in C:\ProgramData\HSKaraoke and is never touched on upgrade.
    3. Opens the web port in Windows Firewall for Private networks only.
    4. Optional: creates a standard (non-admin) local user for the TV (-KioskUser -CreateKioskUser).
    5. Optional: signs that user in automatically at boot (-AutoLogon). The password is asked for here, typed
       hidden, and stored only as an LSA secret (the same place Sysinternals Autologon uses) - never in a file,
       the registry in plain text, or this script.
    6. Power: activates a copy of the current power plan named "HS Karaoke" that never sleeps, hibernates or
       turns the display off, and doesn't ask for a password on wake (-SkipPower to leave power settings alone).
    7. Player: a Task Scheduler task starts the full-screen player at logon (the kiosk user's, or anyone's),
       with a watchdog that restarts it if it crashes.
    Every change is recorded in <install folder>\install-state.json so Uninstall-HSKaraoke.ps1 can reverse it.

.EXAMPLE
    # Everything, with a new TV user that signs in by itself:
    .\Install-HSKaraoke.ps1 -KioskUser karaoke -CreateKioskUser -AutoLogon

.EXAMPLE
    # Server and player only; you sign in yourself:
    .\Install-HSKaraoke.ps1
#>
[CmdletBinding()]
param(
    [string] $SourceDir,   # default: the folder this script is in (the release folder)
    [string] $InstallDir = (Join-Path $env:ProgramFiles 'HSKaraoke'),
    [string] $DataDir = (Join-Path $env:ProgramData 'HSKaraoke'),
    [ValidateRange(1, 65535)] [int] $Port = 8080,
    # Local user the TV runs as. Without it the player starts for whoever signs in.
    [ValidatePattern('^[A-Za-z0-9._-]{1,20}$')] [string] $KioskUser,
    [switch] $CreateKioskUser,
    [switch] $AutoLogon,
    # Display number for the player (0 = first); default is the primary display.
    [ValidateRange(0, 16)] [Nullable[int]] $Screen,
    [switch] $SkipPlayer,
    [switch] $SkipPower
)

$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path   # $PSScriptRoot is empty in param defaults under Windows PowerShell -File
if (-not $SourceDir) { $SourceDir = $here }
Set-StrictMode -Version Latest

$ServiceName = 'HSKaraoke'
$Account = "NT SERVICE\$ServiceName"
$FirewallRule = 'HS Karaoke (web)'
$TaskPath = '\HSKaraoke\'
$TaskName = 'HS Karaoke Player'
# Fixed id so upgrades find the plan again.
$PowerScheme = '6b1a7c64-3c1e-4f0e-9a52-6d5b2b7f4a11'
$StateFile = Join-Path $InstallDir 'install-state.json'
$Winlogon = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon'

if ($AutoLogon -and -not $KioskUser) { throw '-AutoLogon needs -KioskUser.' }
if ($CreateKioskUser -and -not $KioskUser) { throw '-CreateKioskUser needs -KioskUser.' }

$SourceDir = (Resolve-Path $SourceDir).Path
$serverSrc = Join-Path $SourceDir 'server'
$playerSrc = Join-Path $SourceDir 'player'
if (-not (Test-Path (Join-Path $serverSrc 'HSKaraoke.Server.exe'))) {
    throw "server\HSKaraoke.Server.exe not found in $SourceDir. Run this from a release folder (installer\Build-Release.ps1)."
}
if (-not $SkipPlayer -and -not (Test-Path (Join-Path $playerSrc 'HSKaraoke.Player.exe'))) {
    throw "player\HSKaraoke.Player.exe not found in $SourceDir (or use -SkipPlayer)."
}

# Earlier runs' state: keeps the *original* power plan and logon settings across upgrades.
$state = [ordered]@{ Version = ''; KioskUser = $null; CreatedKioskUser = $false; AutoLogon = $null; Power = $null; PlayerTask = $false }
if (Test-Path $StateFile) {
    $old = Get-Content $StateFile -Raw | ConvertFrom-Json
    foreach ($p in $old.PSObject.Properties) { $state[$p.Name] = $p.Value }
}
function Save-State { New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null; $state | ConvertTo-Json -Depth 5 | Set-Content -Path $StateFile -Encoding utf8 }

function Get-Value($object, [string] $name) { $p = $object.PSObject.Properties[$name]; if ($p) { $p.Value } else { $null } }
function Step([string] $text) { Write-Host ''; Write-Host "== $text" -ForegroundColor Cyan }

# ---------------------------------------------------------------------------------------------------------
Step 'Stopping a running install'
$existing = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($existing -and $existing.Status -ne 'Stopped') {
    Stop-Service -Name $ServiceName -Force
    $existing.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
}
if (Get-ScheduledTask -TaskPath $TaskPath -TaskName $TaskName -ErrorAction SilentlyContinue) {
    Stop-ScheduledTask -TaskPath $TaskPath -TaskName $TaskName
}
# Only this install's player (and its watchdog); files can't be replaced while they run.
$playerDir = Join-Path $InstallDir 'player'
Get-Process -Name 'HSKaraoke.Player' -ErrorAction SilentlyContinue |
    Where-Object { $_.Path -and $_.Path.StartsWith($playerDir, [StringComparison]::OrdinalIgnoreCase) } |
    Stop-Process -Force

# ---------------------------------------------------------------------------------------------------------
Step "Copying files to $InstallDir"
if (Test-Path (Join-Path $InstallDir 'HSKaraoke.Server.exe')) {
    Write-Warning "An older single-folder install is in $InstallDir. The new layout uses server\ and player\; the old files are left in place - delete them after checking the new install works."
}
function Copy-Folder([string] $from, [string] $to) {
    # /MIR removes files that are no longer in the release, so upgrades don't leave stale assemblies behind.
    & robocopy.exe $from $to /MIR /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "robocopy $from -> $to failed ($LASTEXITCODE)" }
}
Copy-Folder $serverSrc (Join-Path $InstallDir 'server')
if (-not $SkipPlayer) { Copy-Folder $playerSrc $playerDir }
$state.Version = if (Test-Path (Join-Path $SourceDir 'VERSION')) { (Get-Content (Join-Path $SourceDir 'VERSION') -Raw).Trim() } else { 'unknown' }
Save-State
$binary = Join-Path $InstallDir 'server\HSKaraoke.Server.exe'

# ---------------------------------------------------------------------------------------------------------
Step 'Server service'
if (-not $existing) {
    & sc.exe create $ServiceName binPath= "`"$binary`"" start= auto obj= $Account DisplayName= 'HS Karaoke Server' | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "sc.exe create failed ($LASTEXITCODE)" }
} else {
    & sc.exe config $ServiceName binPath= "`"$binary`"" start= auto obj= $Account | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "sc.exe config failed ($LASTEXITCODE)" }
}
& sc.exe description $ServiceName 'Karaoke queue, library and phone web UI. The TV player connects to it.' | Out-Null
# Restart after 5 s, 5 s, then 30 s; reset the failure count after a day without crashes.
& sc.exe failure $ServiceName reset= 86400 actions= restart/5000/restart/5000/restart/30000 | Out-Null
Set-ItemProperty -Path "HKLM:\SYSTEM\CurrentControlSet\Services\$ServiceName" -Name Environment -Type MultiString `
    -Value @("HSKaraoke__DataDir=$DataDir", "URLS=http://0.0.0.0:$Port")

# Data folder writable by the service account (plus Administrators and SYSTEM, inherited).
New-Item -ItemType Directory -Force -Path $DataDir | Out-Null
& icacls.exe $DataDir /grant "${Account}:(OI)(CI)M" /T /Q | Out-Null
if ($LASTEXITCODE -ne 0) { throw "icacls failed ($LASTEXITCODE)" }

Step 'Firewall (Private networks only)'
Get-NetFirewallRule -DisplayName $FirewallRule -ErrorAction SilentlyContinue | Remove-NetFirewallRule
New-NetFirewallRule -DisplayName $FirewallRule -Direction Inbound -Action Allow -Protocol TCP -LocalPort $Port -Profile Private | Out-Null

# ---------------------------------------------------------------------------------------------------------
# LSA secret storage (auto-logon) and a password check, without the password ever becoming a .NET string.
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class HSKaraokeLogon
{
    [StructLayout(LayoutKind.Sequential)]
    private struct LsaUnicodeString { public ushort Length; public ushort MaximumLength; public IntPtr Buffer; }

    [StructLayout(LayoutKind.Sequential)]
    private struct LsaObjectAttributes { public int Length; public IntPtr RootDirectory; public IntPtr ObjectName; public uint Attributes; public IntPtr SecurityDescriptor; public IntPtr SecurityQualityOfService; }

    [DllImport("advapi32.dll")] private static extern uint LsaOpenPolicy(IntPtr systemName, ref LsaObjectAttributes attributes, uint access, out IntPtr policy);
    [DllImport("advapi32.dll")] private static extern uint LsaStorePrivateData(IntPtr policy, ref LsaUnicodeString keyName, IntPtr privateData);
    [DllImport("advapi32.dll")] private static extern uint LsaClose(IntPtr policy);
    [DllImport("advapi32.dll")] private static extern int LsaNtStatusToWinError(uint status);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool LogonUserW(string user, string domain, IntPtr password, int logonType, int provider, out IntPtr token);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);

    private const uint PolicyAllAccess = 0x000F0FFF;
    private const uint StatusObjectNameNotFound = 0xC0000034;

    /// <summary>Stores (password != 0) or deletes (password == 0) an LSA private-data secret. password points to UTF-16 chars.</summary>
    public static void Store(string key, IntPtr password, int chars)
    {
        var attributes = new LsaObjectAttributes();
        IntPtr policy;
        Check(LsaOpenPolicy(IntPtr.Zero, ref attributes, PolicyAllAccess, out policy), "LsaOpenPolicy");
        var keyBuffer = Marshal.StringToHGlobalUni(key);
        var data = IntPtr.Zero;
        try
        {
            var name = new LsaUnicodeString { Buffer = keyBuffer, Length = (ushort)(key.Length * 2), MaximumLength = (ushort)(key.Length * 2 + 2) };
            if (password != IntPtr.Zero)
            {
                data = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(LsaUnicodeString)));
                Marshal.StructureToPtr(new LsaUnicodeString { Buffer = password, Length = (ushort)(chars * 2), MaximumLength = (ushort)(chars * 2 + 2) }, data, false);
            }
            var status = LsaStorePrivateData(policy, ref name, data);
            if (password == IntPtr.Zero && status == StatusObjectNameNotFound) return;   // nothing to delete
            Check(status, "LsaStorePrivateData");
        }
        finally
        {
            if (data != IntPtr.Zero) Marshal.FreeHGlobal(data);
            Marshal.FreeHGlobal(keyBuffer);
            LsaClose(policy);
        }
    }

    /// <summary>Compares two UTF-16 buffers without copying them into strings.</summary>
    public static bool Same(IntPtr a, int aChars, IntPtr b, int bChars)
    {
        if (aChars != bChars) return false;
        var diff = 0;
        for (var i = 0; i < aChars; i++) diff |= Marshal.ReadInt16(a, i * 2) ^ Marshal.ReadInt16(b, i * 2);
        return diff == 0;
    }

    /// <summary>True when the local account accepts this password for an interactive sign-in.</summary>
    public static bool Validate(string user, string domain, IntPtr password)
    {
        IntPtr token;
        if (!LogonUserW(user, domain, password, 2 /* interactive */, 0, out token)) return false;
        CloseHandle(token);
        return true;
    }

    private static void Check(uint status, string call)
    {
        if (status != 0) throw new System.ComponentModel.Win32Exception(LsaNtStatusToWinError(status), call + " failed");
    }
}
'@

function Use-Password([Security.SecureString] $secure, [scriptblock] $action) {
    $ptr = [Runtime.InteropServices.Marshal]::SecureStringToGlobalAllocUnicode($secure)
    try { & $action $ptr $secure.Length } finally { [Runtime.InteropServices.Marshal]::ZeroFreeGlobalAllocUnicode($ptr) }
}

function Read-NewPassword([string] $user) {
    while ($true) {
        $a = Read-Host -AsSecureString "Choose a password for the TV user '$user'"
        $b = Read-Host -AsSecureString 'Type it again'
        if ($a.Length -eq 0) { Write-Warning 'An empty password is not allowed.'; continue }
        $same = Use-Password $a { param($pa, $na) Use-Password $b { param($pb, $nb) [HSKaraokeLogon]::Same($pa, $na, $pb, $nb) } }
        $b.Dispose()
        if ($same) { return $a }
        Write-Warning "The passwords don't match."
    }
}

$kioskPassword = $null
if ($KioskUser) {
    Step "TV user '$KioskUser'"
    $user = Get-LocalUser -Name $KioskUser -ErrorAction SilentlyContinue
    if (-not $user) {
        if (-not $CreateKioskUser) { throw "Local user '$KioskUser' doesn't exist. Add -CreateKioskUser to create it." }
        $kioskPassword = Read-NewPassword $KioskUser
        New-LocalUser -Name $KioskUser -Password $kioskPassword -FullName 'HS Karaoke TV' -Description 'Signs in to show the karaoke player on the TV.' -PasswordNeverExpires -AccountNeverExpires | Out-Null
        Add-LocalGroupMember -SID 'S-1-5-32-545' -Member $KioskUser   # Users (standard, not Administrators)
        $state.CreatedKioskUser = $true
        Write-Host "Created standard user $KioskUser."
    } else {
        $admins = Get-LocalGroupMember -SID 'S-1-5-32-544' -ErrorAction SilentlyContinue | Where-Object { $_.Name -like "*\$KioskUser" }
        if ($admins) { Write-Warning "$KioskUser is an administrator. A standard user is safer for an unattended TV." }
    }
    $state.KioskUser = $KioskUser
    Save-State
}

if ($AutoLogon) {
    Step "Automatic sign-in as $KioskUser"
    if (-not $kioskPassword) {
        while ($true) {
            $kioskPassword = Read-Host -AsSecureString "Password of '$KioskUser' (stored encrypted by Windows for automatic sign-in)"
            if (Use-Password $kioskPassword { param($p) [HSKaraokeLogon]::Validate($KioskUser, $env:COMPUTERNAME, $p) }) { break }
            Write-Warning "Windows didn't accept that password for $KioskUser. Try again (Ctrl+C to stop)."
        }
    }
    if (-not $state.AutoLogon) {
        # Remember what was there so the uninstaller can put it back.
        $wl = Get-ItemProperty -Path $Winlogon
        $state.AutoLogon = [ordered]@{
            AutoAdminLogon = Get-Value $wl 'AutoAdminLogon'
            DefaultUserName = Get-Value $wl 'DefaultUserName'
            DefaultDomainName = Get-Value $wl 'DefaultDomainName'
        }
    }
    Use-Password $kioskPassword { param($p, $n) [HSKaraokeLogon]::Store('DefaultPassword', $p, $n) }
    Set-ItemProperty -Path $Winlogon -Name AutoAdminLogon -Value '1' -Type String
    Set-ItemProperty -Path $Winlogon -Name DefaultUserName -Value $KioskUser -Type String
    Set-ItemProperty -Path $Winlogon -Name DefaultDomainName -Value $env:COMPUTERNAME -Type String
    # A plain-text password left by older tools would win over the LSA secret; a sign-in count would stop it after N boots.
    Remove-ItemProperty -Path $Winlogon -Name DefaultPassword -ErrorAction SilentlyContinue
    Remove-ItemProperty -Path $Winlogon -Name AutoLogonCount -ErrorAction SilentlyContinue
    $kioskPassword.Dispose()
    Save-State
    Write-Host "Windows will sign in as $KioskUser at boot. The password is stored as an LSA secret."
}

# ---------------------------------------------------------------------------------------------------------
if (-not $SkipPower) {
    Step 'Power plan "HS Karaoke" (never sleep)'
    $active = ([regex]'[0-9a-fA-F]{8}-([0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}').Match((& powercfg.exe /getactivescheme)).Value
    & powercfg.exe /query $PowerScheme 2>&1 | Out-Null
    $exists = $LASTEXITCODE -eq 0
    if (-not $state.Power) { $state.Power = [ordered]@{ Previous = $(if ($active -ne $PowerScheme) { $active } else { $null }); Ours = $PowerScheme } }
    if (-not $exists) {
        & powercfg.exe /duplicatescheme $active $PowerScheme | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "powercfg /duplicatescheme failed ($LASTEXITCODE)" }
    }
    & powercfg.exe /changename $PowerScheme 'HS Karaoke' 'Karaoke TV: never sleeps, hibernates or turns the display off.' | Out-Null
    foreach ($mode in '/setacvalueindex', '/setdcvalueindex') {
        & powercfg.exe $mode $PowerScheme SUB_SLEEP STANDBYIDLE 0
        & powercfg.exe $mode $PowerScheme SUB_SLEEP HIBERNATEIDLE 0
        & powercfg.exe $mode $PowerScheme SUB_VIDEO VIDEOIDLE 0
        & powercfg.exe $mode $PowerScheme SUB_NONE CONSOLELOCK 0   # no password prompt after the display wakes
    }
    & powercfg.exe /setactive $PowerScheme
    if ($LASTEXITCODE -ne 0) { throw "powercfg /setactive failed ($LASTEXITCODE)" }
    Save-State
}

# ---------------------------------------------------------------------------------------------------------
if (-not $SkipPlayer) {
    Step 'Player at sign-in'
    $exe = Join-Path $playerDir 'HSKaraoke.Player.exe'
    $arguments = "--watchdog --server http://localhost:$Port/"
    if ($null -ne $Screen) { $arguments += " --screen $Screen" }
    $action = New-ScheduledTaskAction -Execute $exe -Argument $arguments -WorkingDirectory $playerDir
    if ($KioskUser) {
        $who = "$env:COMPUTERNAME\$KioskUser"
        $trigger = New-ScheduledTaskTrigger -AtLogOn -User $who
        $principal = New-ScheduledTaskPrincipal -UserId $who -LogonType Interactive -RunLevel Limited
    } else {
        $users = (New-Object Security.Principal.SecurityIdentifier 'S-1-5-32-545').Translate([Security.Principal.NTAccount]).Value
        $trigger = New-ScheduledTaskTrigger -AtLogOn
        $principal = New-ScheduledTaskPrincipal -GroupId $users -RunLevel Limited
    }
    $trigger.Delay = 'PT5S'   # let the desktop and display settle first
    # Priority 4 = normal: the default (7) would also lower CPU and disk priority for video playback.
    $settings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
        -MultipleInstances IgnoreNew -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1) -Priority 4
    Register-ScheduledTask -TaskPath $TaskPath -TaskName $TaskName -Action $action -Trigger $trigger -Principal $principal -Settings $settings `
        -Description 'Shows the HS Karaoke player full screen on the TV. The --watchdog restarts it if it crashes.' -Force | Out-Null
    $state.PlayerTask = $true
    Save-State
}

# ---------------------------------------------------------------------------------------------------------
Step 'Starting the server'
Start-Service -Name $ServiceName
$url = "http://localhost:$Port/health"
$health = $null
for ($i = 0; $i -lt 30 -and -not $health; $i++) {
    try { $health = Invoke-RestMethod $url -TimeoutSec 5 } catch { Start-Sleep -Seconds 1 }
}
if (-not $health) { throw "Service started but $url did not answer. Check $DataDir\logs." }

Write-Host ''
Write-Host "HS Karaoke $($health.version) is running: $($health.database.songs) songs, schema $($health.database.schema)." -ForegroundColor Green
Write-Host "Phones: http://$([System.Net.Dns]::GetHostName()):$Port   Data: $DataDir"
Write-Host "Set the admin password from a browser on this PC: http://localhost:$Port/admin"
Write-Host "Make sure this PC's network is set to Private, or phones won't get through the firewall."
if ($KioskUser -and $state.CreatedKioskUser) {
    Write-Host "Sign in as $KioskUser once with a keyboard to finish Windows' first-run screens; after that the TV starts by itself."
}
if (-not $SkipPlayer) { Write-Host 'Restart the PC to check: the TV should show the HS Karaoke join screen without a keyboard.' }
Write-Host 'To quit the player on the TV: Ctrl+Shift+Q, then the admin password.'
