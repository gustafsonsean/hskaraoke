# HS Karaoke v4

Rebuild of HS Karaoke as a .NET 10 appliance: an ASP.NET Core server (phone UI, admin, imports, popularity) plus a native Avalonia + libmpv full-screen player. The full design is in [`../hs-karaoke-rebuild-plan.md`](../hs-karaoke-rebuild-plan.md).

## Status

| Phase | State |
|---|---|
| 0. Spikes | Video confirmed (Avalonia + libmpv, GPU decode). Mic latency deferred until real hardware is available. See [`spikes/README.md`](spikes/README.md) |
| 1. Foundation | ✅ Solution layout, EF Core schema + migrations, FTS5 search, settings store, data paths, logging, `/health`, tests, CI |
| 2. v3.4 migration | Skipped: no data carried over from v3.4 |
| Test data | ✅ Title parser (TJ / KY / Sing King), Hangul romanizer, dev seed tool, 9 songs from a TJ Karaoke playlist |
| 3. Import + admin | Next |

## Layout

```
HSKaraoke.slnx
src/HSKaraoke.Core      Domain model, EF Core DbContext + migrations, search index, settings, paths
src/HSKaraoke.Server    ASP.NET Core host (port 8080), Serilog, /health
dev/HSKaraoke.DevSeed   Loads yt-dlp downloads (*.info.json + mp4) into a database
tests/                  xUnit v3 (Microsoft Testing Platform)
spikes/                 Phase 0 prototypes (separate solution: HSKaraoke.Spikes.sln)
tools/                  Local yt-dlp / Deno / ffmpeg binaries (not in git)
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

## Test data

The dev database is seeded from a YouTube playlist downloaded with the local tools. Nothing here is committed: videos and metadata stay in `.devdata\`.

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
