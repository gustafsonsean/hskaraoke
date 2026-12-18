# HS Karaoke v4

Rebuild of HS Karaoke as a .NET 10 appliance: an ASP.NET Core server (phone UI, admin, imports, popularity) plus a native Avalonia + libmpv full-screen player. The full design is in [`../hs-karaoke-rebuild-plan.md`](../hs-karaoke-rebuild-plan.md).

## Status

| Phase | State |
|---|---|
| 0. Spikes | Video confirmed (Avalonia + libmpv, GPU decode). Mic latency deferred until real hardware is available. See [`spikes/README.md`](spikes/README.md) |
| 1. Foundation | ✅ Solution layout, EF Core schema + migrations, FTS5 search, settings store, data paths, logging, `/health`, tests, CI |
| 2. v3.4 migration | Next |

## Layout

```
HSKaraoke.slnx
src/HSKaraoke.Core      Domain model, EF Core DbContext + migrations, search index, settings, paths
src/HSKaraoke.Server    ASP.NET Core host (port 8080), Serilog, /health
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
