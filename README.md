# HS Karaoke v4

Rebuild of HS Karaoke as a .NET 10 appliance: an ASP.NET Core server (phone UI, admin, imports, popularity) plus a native Avalonia + libmpv full-screen player. The full design is in [`../hs-karaoke-rebuild-plan.md`](../hs-karaoke-rebuild-plan.md).

## Status

| Phase | State |
|---|---|
| 0. Spikes | Video confirmed (Avalonia + libmpv, GPU decode). Mic latency deferred until real hardware is available. See [`spikes/README.md`](spikes/README.md) |
| 1. Foundation | ✅ Solution layout, EF Core schema + migrations, FTS5 search, settings store, data paths, logging, `/health`, tests, CI |
| 2. v3.4 migration | Skipped: no data carried over from v3.4 |
| Test data | ✅ Title parser (TJ / KY / Sing King), Hangul romanizer, dev seed tool, 9 songs from a TJ Karaoke playlist |
| 3. Server core | ✅ Queue + player API, live updates (Server-Sent Events), guest phone UI, host login, Windows service / systemd install scripts. Not yet installed as a service on the karaoke PC |
| 4. Player | ✅ Avalonia + libmpv full-screen player: idle/QR screen, "next up" card, up-next banner, toasts, Home Assistant webhook, sleep blocking, outage-safe playback. **4-hour soak on the karaoke PC still to run** (`dev\soak.ps1`) |
| 5. Import + admin | ✅ Admin page at `/admin`: YouTube playlist/video/channel import with a review grid, background download pipeline (yt-dlp → probe → EBU R128 loudness), library editing, dashboard, settings. YouTube Data API listing and spectrum files are deferred (Phases 6 and 8) |
| 6. Popularity | ✅ View-count snapshots every 6 h (YouTube Data API with a key, yt-dlp without), hotness score + daily rank movement, HOT tab with sparklines, admin status + "Snapshot now" |
| 9. Packaging & kiosk | ✅ Self-contained release build, Windows installer (service, player at sign-in with watchdog, firewall, power plan, optional auto-logon user), Linux install/uninstall, kiosk player (on top, Alt+F4 ignored, admin password to quit). **Fresh-PC install + reboot test still to run on the karaoke PC.** No MSI yet (WiX not downloaded) |
| Next | 10. Hardening; 7–8 (audio and visualizer) wait for the hardware |

## Layout

```
HSKaraoke.slnx
src/HSKaraoke.Core      Domain model, EF Core DbContext + migrations, search, song catalog, queue rules, title parser,
                        imports (Import/), media pipeline steps and tool wrappers (Media/), library editing,
                        view-count snapshots and hotness ranking (Popularity/)
src/HSKaraoke.Server    ASP.NET Core host (port 8080): REST API, live events, host login, background import +
                        download + view-count workers, guest UI (wwwroot) and admin UI (wwwroot/admin)
src/HSKaraoke.Player    Native TV player: Avalonia window + libmpv video, overlays, Home Assistant lights
dev/HSKaraoke.DevSeed   Loads yt-dlp downloads (*.info.json + mp4) into a database
dev/*.ps1               soak.ps1 (keeps the queue fed, summarises the player log), fake-home-assistant.ps1
tests/                  xUnit v3 (Microsoft Testing Platform)
spikes/                 Phase 0 prototypes (separate solution: HSKaraoke.Spikes.sln)
installer/Build-Release.ps1  Self-contained release folder / archive for one platform
installer/windows       Install / Uninstall scripts (+ .cmd launchers): service, player task, firewall, power, auto-logon
installer/linux         hskaraoke.service, install.sh, uninstall.sh (systemd + desktop autostart)
tools/                  yt-dlp / Deno / ffmpeg / libmpv binaries (not in git: too big; installer\Get-Tools.ps1 downloads them)
```

## Build, test, run

Requires the .NET 10 SDK or newer.

```powershell
dotnet build HSKaraoke.slnx
```

```powershell
dotnet test --solution HSKaraoke.slnx
```

```powershell
dotnet run --project src\HSKaraoke.Server
```

`dotnet run` uses the Development profile, so data goes to `.devdata\` in this folder. Check it with `http://localhost:8080/health`.

## Guests, host and player

- **Guests** open `http://<pc-name>:8080` on their phones. They pick a nickname (stored in the browser), browse, search, reserve, and reserve next (the setting `guests.can_reserve_next`, on by default). A random per-browser token lets them remove or skip only their own songs, unless the host turns on **"Any guest may skip, reorder and remove songs"** (Settings, `guests.can_manage_queue`, off by default): then every phone gets SKIP, ⤒ (play next), ↑ ↓ and ✕ on the whole queue, like the host. Meant for a party of friends.
- **Songs not in the library:** when a search finds nothing, the guest page searches YouTube for the words plus "karaoke" (typos are fine: "Wicked Defying gravbitty" finds the Sing King version) and lists up to 12 videos with thumbnails. **SEARCH YOUTUBE** under any search does the same, and pasting a YouTube video link into the search box adds that video. **ADD + RESERVE** adds the video to the library (it shows in the admin's import history as "Added from a phone by <nickname>"), the server downloads it, and the phone reserves it under the guest's name as soon as it is ready. Private, live and over-15-minute videos are left out. Limits: 10 searches and 6 adds a minute per phone, two YouTube searches at a time. The host can turn this off (Settings → "Guests may search YouTube…", setting `guests.can_add_youtube`, on by default). Songs whose download failed are hidden from guests.
- **Host:** the first time, set the host password from a browser **on the karaoke PC itself** (👤 → Set host password). Then log in from any phone to reorder, remove and skip anything. The password is stored as a PBKDF2 hash; the login cookie lasts 30 days, and login attempts are limited to 5 a minute.
- **Player:** `/api/player/*` accepts only requests from the same PC (or a logged-in host). `POST /api/player/next` returns the next entry with the absolute media path; `POST /api/player/{id}/finish` with `{"completed":true}` records a play. Only a natural end counts as a play.
- **Live updates:** `GET /api/events` is a Server-Sent Events stream (`hello`, `queue-added`, `queue-removed`, `queue-reordered`, `current-changed`, `hot-changed`, `song-media` when a download finishes or fails, `ping` every 20 s). Clients reload state on any event. Each client has its own small buffer, so a sleeping phone can't hold anyone up.

## TV player

The player runs on the PC connected to the TV, in the signed-in desktop session (a service can't show a window). It talks to the server on the same PC and plays videos straight from the server's media folder.

One-time on Windows: put `libmpv-2.dll` in `tools\mpv\` (the Phase 0 build: shinchiro `mpv-dev-x86_64`); the build copies it next to the player. Linux uses the system `libmpv2` package.

```powershell
dotnet run --project src\HSKaraoke.Player -- --windowed --dev
```

Full screen is the default. Options (`--help` lists them): `--server URL` (default `http://localhost:8080`), `--windowed`, `--screen N`, `--hwdec`, `--audio-device`, `--intro SECONDS`, `--mute`, `--dev`, `--watchdog` (runs the player as a child process and restarts it after a crash; a normal quit ends both).

| Key | Action |
|---|---|
| N | Skip the current song (not counted as a play) |
| Space | Pause / resume |
| Ctrl+Shift+Q | Quit. Full screen (kiosk) asks for the admin password on the TV first: type it, Enter; Esc cancels. With no admin password set up, it quits at once. `--windowed` / `--dev` quit without asking |
| F11, D, S | With `--dev`: window toggle, jump to 25 s before the end, playback stats |

How it behaves:
- **Idle:** title, "scan to join" QR code with the join address, and the next 4 songs. **Song:** 2-second "next up" card (title, romanization, artists, singer), then the video with a small QR code, an "UP NEXT" banner in the last 20 seconds, and "added to queue" toasts.
- Only a natural end counts as a play. Skips from phones stop the video at once.
- Missing or unplayable videos, and playback that stops progressing for 20 seconds, show an error and move on to the next song.
- If the server goes away, the current song keeps playing. Its end is reported when the server is back and is never replayed.
- Full screen stays on top of other windows and ignores Alt+F4; signing out and shutting down still close it.
- Keeps the PC and screen awake. One player per desktop session. Logs: `%LOCALAPPDATA%\HSKaraoke\logs\player-*.log` (playback stats every minute).

**Join address and Home Assistant** come from server settings, which the host edits on the admin page (**Settings**) or with `GET/PUT /api/admin/settings`:

| Setting | Default | Meaning |
|---|---|---|
| `server.public_url` | LAN IP of the PC | Address in the QR code |
| `home_assistant.webhook_url` | off | POSTs `{"state":"playing"}` / `{"state":"idle"}`, same body as v3.4 |
| `home_assistant.idle_seconds` | 15 | Idle time before "idle" is sent |
| `guests.can_reserve_next` | true | Guests may use NEXT |

The v3.4 zip contained a Home Assistant webhook ID; **create a new webhook ID** in Home Assistant before setting it here. `dev\fake-home-assistant.ps1` prints webhook calls for testing without Home Assistant.

**Soak test** (Phase 4 acceptance: 4 hours, no stalls), with the server and player running on the karaoke PC:

```powershell
.\dev\soak.ps1 -Hours 4
```

## Install on the karaoke PC

**Quickest, from a git checkout on the karaoke PC:** install the [.NET 10 SDK](https://dot.net), then double-click `Install.bat` or run it with options:

```powershell
.\Install.bat -KioskUser karaoke -CreateKioskUser -AutoLogon
```

It asks for administrator rights, downloads any missing `tools\` binaries (about 200 MB, first run only), builds the release (step 1 below) and runs the installer (step 2). After a `git pull`, run it again to upgrade. The steps below do the same by hand, or for installing on a PC without the SDK.

**1. Build a release** (on a dev machine with the .NET SDK). The `tools\` binaries are too big for git (GitHub's limit is 100 MB a file); `installer\Get-Tools.ps1` downloads the missing ones from their official releases: yt-dlp (latest), Deno 2.9.9, FFmpeg 9.1 LGPL, libmpv 20261210. Pinned files are checked against SHA-256 hashes, and yt-dlp against its published checksums. `-Force -Only yt-dlp` updates yt-dlp when YouTube breaks it.

```powershell
.\installer\Build-Release.ps1 -Archive
```

This makes `release\HSKaraoke-<version>-win-x64\` (about 820 MB) and a `.zip`: a self-contained `server\` (with yt-dlp, Deno and ffmpeg in `server\tools\`), `player\` (with libmpv) and the install scripts. The karaoke PC needs no .NET install. `-Runtime linux-x64` builds the Linux version (no bundled tools; the distribution's packages are used).

**2. Windows:** copy the folder to the karaoke PC and run, as Administrator, from inside it:

```powershell
.\Install-HSKaraoke.ps1 -KioskUser karaoke -CreateKioskUser -AutoLogon
```

(or right-click `Install.cmd` → Run as administrator, which runs it without options). What it does, each step safe to repeat:

| Step | Detail |
|---|---|
| Files | `C:\Program Files\HSKaraoke\server` and `\player`, mirrored on upgrade. Data stays in `C:\ProgramData\HSKaraoke` |
| Server | `HSKaraoke` service: automatic start, restart on failure, virtual account `NT SERVICE\HSKaraoke` with write access to the data folder only |
| Firewall | TCP 8080 inbound, **Private** profile only (set the PC's network to Private) |
| TV user (`-KioskUser`, `-CreateKioskUser`) | A standard (non-admin) local user. You choose its password at the prompt; it is typed hidden |
| Auto-logon (`-AutoLogon`) | Windows signs that user in at boot. The password is checked, then stored only as an LSA secret (as Sysinternals Autologon does), never in a file or plain-text registry value |
| Power (`-SkipPower` to leave alone) | Activates a copy of the current plan named "HS Karaoke": never sleep, hibernate or turn off the display, no password on wake |
| Player (`-SkipPlayer` to leave out) | Task Scheduler `\HSKaraoke\HS Karaoke Player` starts the player at sign-in (the TV user's, or anyone's without `-KioskUser`) with `--watchdog`, normal priority, no time limit. `-Screen N` picks the display |

Afterwards: sign in as the TV user once with a keyboard to finish Windows' first-run screens, set the admin password at `http://localhost:8080/admin`, then **restart**. Done when: the TV shows the HS Karaoke join screen with no keyboard. Windows Update active hours (Settings → Windows Update → Advanced) are worth setting to cover karaoke evenings.

Uninstall: `Uninstall-HSKaraoke.ps1` (or `Uninstall.cmd`) removes the task, auto-logon (deletes the LSA secret and restores the previous sign-in settings), the power plan (back to the previous one), service, firewall rule and program files, using `C:\Program Files\HSKaraoke\install-state.json`. It keeps the data folder unless `-RemoveData`, and the TV user unless `-RemoveKioskUser` (only if the installer created it). Both ask first, because they delete for good.

**Linux** (Debian/Ubuntu tested layout; needs `libmpv2`, `ffmpeg` and `yt-dlp`, plus `deno` recommended; the script warns about missing ones). Create the TV user yourself (`sudo adduser karaoke`), unpack the `.tar.gz`, then:

```bash
sudo bash install.sh --kiosk-user karaoke --autologin
```

Server: systemd `hskaraoke.service` (`Restart=always`, data in `/var/lib/hskaraoke`). Player: desktop autostart entry for that user with `--watchdog`. `--autologin` configures GDM or LightDM; turn off screen blanking and lock in the desktop settings. ufw (if active): port 8080 from private address ranges only. Uninstall: `sudo /opt/hskaraoke/uninstall.sh` (`--remove-data` also deletes the library, after asking).

## Admin page

Open `http://<pc-name>:8080/admin` (or 👤 → ADMIN on the guest page) and log in with the host password. The first time, set the password from a browser on the karaoke PC itself.

- **Dashboard:** what's playing (skip), the queue (reorder, play next, remove), and the download pipeline with live progress.
- **Imports:** paste a YouTube playlist, video or channel link and press LIST VIDEOS. The server lists the videos with yt-dlp (nothing is downloaded yet) and parses each title with the provider's pattern. In the review grid you can fix titles, romanization, language, genre and artists (`Native / Latin`, one per line, `ft.` for featured), or skip rows. Rows flagged with an orange reason need a look. Videos already in the library show "In library", so pasting the same playlist again only picks up new videos. **COMMIT** adds the songs and starts downloading them, two at a time. Edited rows are saved as *Verified*.
- **Library:** every song, including hidden and not-yet-downloaded ones. Filter by media/metadata status, edit metadata and artists, hide a song from guests, re-download it (↻), or delete it (✕: removes the song, its queue entries, play history and downloaded file, after asking; refused while it plays or downloads). Failed downloads show yt-dlp's error, and **REMOVE ALL FAILED** (library and dashboard) deletes them in one go. A deleted video can be imported or added again.
- **Bulk edit with a spreadsheet (e.g. filled in by an AI assistant):** Library → **EXPORT SHEET** downloads every song as `hs-karaoke-library-<date>.xlsx`. Grey columns (`id`, `youtube_title`, provider, video id, duration, statuses) are context and are ignored on upload. The white columns are editable: `title_native` (required), `title_latin`, `title_english`, `artists` (`Native / Latin; ft. Featured / Latin`), `language` (tag such as `ko`, `ja`, `en`, `zh-Hans`), `genre`, `release_year`, `visible` (yes/no). The *Instructions* sheet explains each column and has a ready-made prompt. Hand the file to the AI, save its answer as `.xlsx` or `.csv`, then **IMPORT SHEET**. You see a preview first: every changed field (was → becomes), unchanged rows, and rows with problems (unknown id, empty title, bad year or language). **APPLY** saves the valid rows; problem rows are skipped. Rows are matched by `id` and only cells that differ change. Deleting a column or row leaves those fields or songs alone, but an empty cell in a kept column clears that field. Updated songs are marked *Verified*. Old `.xls` files are refused; the limits are 10 MB and 20,000 rows. API: `GET /api/admin/songs/export`, `POST /api/admin/songs/import[?apply=true]` with the file as the request body.
- **Settings:** the server and Home Assistant settings above, the YouTube API key and popularity settings (below), and the admin password.

Downloads go to `{media}/youtube/{id}.mp4` (720p, H.264 + AAC when YouTube offers it, otherwise whatever mpv can play; nothing is transcoded), with yt-dlp's info JSON in `{data}/import/info/`. Each file is checked with ffprobe (must have video and audio) and its loudness is measured (EBU R128, stored for playback normalization). Downloads interrupted by a restart start again automatically.

The server finds the tools in `tools\` next to the executable (`yt-dlp\yt-dlp.exe`, `deno\deno.exe`, `ffmpegfmpeg.exe` + `ffprobe.exe`), else on `PATH`. Override with `HSKaraoke:Tools:Dir` or the per-tool `HSKaraoke:Tools:YtDlp` / `Deno` / `Ffmpeg` / `Ffprobe` settings. Development uses the repo's `tools\` folder. yt-dlp needs Deno to download from YouTube.

Admin live updates use `GET /api/admin/events` (everything on `/api/events` plus `import-changed`, `library-changed` and `pipeline-progress`); guests never receive import or download progress, only `song-media` when a song is ready or failed.

**"Sign in to confirm you're not a bot"** in a failed download means YouTube is refusing downloads from that network or IP address (common on office and some ISP networks). Listing and searching usually still work. Try again later, or from another network.

## HOT chart (popularity)

The guest page opens on **HOT 🔥**: songs ranked by how fast they're growing on YouTube, plus what your own guests sing.

- **View counts** are fetched every `popularity.snapshot_interval_hours` (default 6, counted from the last run, so restarts don't add fetches) and on **SNAPSHOT NOW** on the admin Dashboard. The Dashboard shows the last run, its source and any errors.
  - **With a YouTube Data API key** (admin → Settings): `videos.list?part=statistics`, 50 songs per quota unit, a few seconds for any library size. Create the key in Google Cloud (YouTube Data API v3) and paste it in. It is write-only: the admin page never shows it again. If the API refuses (bad key, quota), that run falls back to yt-dlp and the error is shown.
  - **Without a key**: yt-dlp reads each video page, about 10 seconds per song (9 songs ≈ 1.5 minutes). Fine for a small library. This is outside YouTube's Terms of Service. *This is general guidance only and should be reviewed by the appropriate department before use.*
- **Score:** `0.6·z(log(1 + views gained in 7 days)) + 0.2·z(views gained ÷ total views) + 0.2·z(plays + reserves here in 30 days)`. The three weights are in admin → Settings.
- **Cold start:** with one round of counts the chart ranks by total views. From the second round (at least an hour apart) it ranks by growth, extrapolated to a week and labelled "estimated from N hours/days of data" until 7 days of history exist.
- **Movement:** ▲/▼ compare with yesterday's ranks (local time); songs without a rank yesterday show NEW. The sparkline shows the views gained on each of the last 7 days.
- **Retention:** counts older than 30 days are thinned to one per song per day.
- `GET /api/hot?limit=50` returns the chart; guests get a `hot-changed` event when it is re-ranked (after each fetch, and hourly for local plays).

## Test data

The easiest way to add songs is now the admin page's **Imports** tab. The steps below are the original seed path, kept for rebuilding a dev database from downloaded files. Nothing here is committed: videos and metadata stay in `.devdata\`.

1. Download the playlist (720p H.264 + AAC, with metadata) into `.devdata\media\youtube\` and `.devdata\import\info\`:

```powershell
tools\yt-dlp\yt-dlp.exe --yes-playlist --js-runtimes deno:tools\deno\deno.exe --ffmpeg-location tools\ffmpeg -f "bv*[height<=720][vcodec^=avc1]+ba[acodec^=mp4a]/b[height<=720][vcodec^=avc1]" --merge-output-format mp4 --write-info-json --no-write-playlist-metafiles --download-archive .devdata\import\archive.txt -o ".devdata\media\youtube\%(id)s.%(ext)s" -o "infojson:.devdata\import\info\%(id)s" "<playlist URL>"
```

2. Load it into the database. Running it again updates songs in place:

```powershell
dotnet run --project dev\HSKaraoke.DevSeed
```

The seed tool picks the provider's title pattern from the channel name (or a sample title), parses the title and artists, romanizes Korean, and marks unclear results as `NeedsReview`. It also records a view-count snapshot and rebuilds the search index.

## Data directory

Set with `HSKaraoke:DataDir` in `appsettings.json` or the environment variable `HSKARAOKE__DATADIR`. Defaults:
- Windows: `%ProgramData%\HSKaraoke`
- Linux: `/var/lib/hskaraoke`

```
<DataDir>/db/karaoke.db   SQLite (WAL mode)
<DataDir>/media/          song videos (or HSKaraoke:MediaDir)
<DataDir>/spectra/        precomputed song spectra
<DataDir>/logs/           server-YYYYMMDD.log, 14 days kept
<DataDir>/backups/
```

## Database changes

Migrations live in `src/HSKaraoke.Core/Data/Migrations` and are applied automatically when the server starts. To add one:

```powershell
dotnet tool restore
```

```powershell
dotnet ef migrations add <Name> --project src\HSKaraoke.Core --output-dir Data\Migrations
```

The FTS5 table `song_search` is created by a hand-written migration (`AddSearchIndex`) and kept up to date by `SearchIndex`, not by triggers.

## Search

`SearchIndex` uses an FTS5 trigram tokenizer, so partial matches work in any script:
- `밤편지`, `편지`, `bam pyeonji`, `bampyeonji`, `through the night`, `아이유` and `IU` all find the same song.
- Queries shorter than 3 characters fall back to a substring scan.
- Title matches rank above artist matches.
