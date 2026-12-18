<#
.SYNOPSIS
    Soak test: keeps the karaoke queue fed with random songs for a few hours, then summarises the player log.

.DESCRIPTION
    Run the server and the player first. Every 10 s this reserves a random playable song (nickname "Soak")
    whenever fewer than 2 are waiting. At the end it counts, from the player's log for the test period:
    natural ends, failed plays, stalls, lost connections and the dropped-frame counters.

    Note: the songs it plays are recorded as plays by "Soak" in that server's database, so they affect
    the POPULAR ranking. Use a dev or test library if that matters.

.EXAMPLE
    .\dev\soak.ps1 -Hours 4
#>
param(
    [string] $Server = 'http://localhost:8080',
    [double] $Hours = 4
)

$ErrorActionPreference = 'Stop'
$start = Get-Date
$end = $start.AddHours($Hours)
$headers = @{ 'X-Guest-Token' = 'soak-' + [guid]::NewGuid().ToString('N') }
$playable = @(Invoke-RestMethod "$Server/api/songs?sort=title&limit=500" | Where-Object playable)
if ($playable.Count -eq 0) { throw "No playable songs on $Server." }
Write-Host "Soak test: $($playable.Count) playable songs, until $($end.ToString('HH:mm')). Ctrl+C stops early (the summary is skipped)."

$reserved = 0; $errors = 0; $lastReport = $start
while ((Get-Date) -lt $end) {
    try {
        $state = Invoke-RestMethod "$Server/api/player/state" -TimeoutSec 10
        if (@($state.upcoming).Count -lt 2) {
            $song = $playable | Get-Random
            $body = [Text.Encoding]::UTF8.GetBytes((@{ songId = $song.id; nickname = 'Soak'; next = $false } | ConvertTo-Json))
            Invoke-RestMethod -Method Post "$Server/api/queue" -Headers $headers -ContentType 'application/json; charset=utf-8' -Body $body -TimeoutSec 10 | Out-Null
            $reserved++
        }
    }
    catch {
        $errors++
        Write-Warning "Server call failed: $($_.Exception.Message)"
    }
    if (((Get-Date) - $lastReport).TotalMinutes -ge 5) {
        $lastReport = Get-Date
        Write-Host ("{0:HH:mm} reserved {1}, server errors {2}" -f $lastReport, $reserved, $errors)
    }
    Start-Sleep -Seconds 10
}

# ---- Summary from the player's log ----------------------------------------------------------------
$logDir = Join-Path $env:LOCALAPPDATA 'HSKaraoke\logs'
$lines = Get-ChildItem "$logDir\player-*.log" | Where-Object LastWriteTime -ge $start | Get-Content -Encoding utf8 |
    Where-Object { $_ -match '^(\d{4}-\d\d-\d\d \d\d:\d\d:\d\d)' -and [datetime]::Parse($Matches[1]) -ge $start }
$count = { param($pattern) @($lines | Where-Object { $_ -match $pattern }).Count }
$lastStats = $lines | Where-Object { $_ -match 'Playback hwdec=' } | Select-Object -Last 1

Write-Host ""
Write-Host "==== Soak summary ($Hours h) ===="
Write-Host "Reserved by soak:        $reserved"
Write-Host "Natural ends:            $(& $count 'PlayerController: Finished')"
Write-Host "Failed plays:            $(& $count 'Playback failed')"
Write-Host "Stalls:                  $(& $count 'no progress')"
Write-Host "Server connection lost:  $(& $count 'Server connection lost')"
Write-Host "Player errors:           $(& $count '\[(ERR|FTL)\]')"
Write-Host "Last playback stats:     $lastStats"
Write-Host "Pass = failed plays, stalls and player errors all 0 (dropped frames should stay near 0 per song)."
