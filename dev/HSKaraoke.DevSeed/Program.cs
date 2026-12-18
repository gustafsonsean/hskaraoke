using System.Globalization;
using System.Text;
using System.Text.Json;
using HSKaraoke.Core.Configuration;
using HSKaraoke.Core.Data;
using HSKaraoke.Core.Domain;
using HSKaraoke.Core.Metadata;
using HSKaraoke.Core.Search;
using Microsoft.EntityFrameworkCore;

// Loads yt-dlp downloads (*.info.json + media) into a dev database.
//   dotnet run --project dev/HSKaraoke.DevSeed -- [--data-dir .devdata] [--info-dir .devdata/import/info]
// Media is expected at {data-dir}/media/youtube/{id}.mp4. Re-running updates songs in place.

Console.OutputEncoding = Encoding.UTF8;
var dataDir = Arg("--data-dir") ?? ".devdata";
var paths = KaraokePaths.From(new KaraokeOptions { DataDir = dataDir }, Directory.GetCurrentDirectory());
var infoDir = Path.GetFullPath(Arg("--info-dir") ?? Path.Combine(paths.DataDir, "import", "info"));
paths.EnsureCreated();

var infos = Directory.GetFiles(infoDir, "*.info.json").Order(StringComparer.Ordinal).ToList();
Console.WriteLine($"data dir : {paths.DataDir}\ninfo dir : {infoDir} ({infos.Count} files)\n");
if (infos.Count == 0) return 1;

await using var db = new KaraokeDbContext(new DbContextOptionsBuilder<KaraokeDbContext>()
    .UseSqlite(DatabaseInitializer.ConnectionString(paths.Database)).Options);
await DatabaseInitializer.InitializeAsync(db);

var now = DateTime.UtcNow;
var touched = new List<int>();
foreach (var file in infos)
{
    using var json = JsonDocument.Parse(await File.ReadAllBytesAsync(file));
    var j = json.RootElement;
    var id = Str(j, "id")!;
    var rawTitle = Str(j, "title") ?? id;
    var channel = Str(j, "channel") ?? Str(j, "uploader");
    var channelId = Str(j, "channel_id");

    // Provider: one per channel, created with the known title pattern if we have one.
    var provider = channelId is null ? null
        : await db.Providers.SingleOrDefaultAsync(p => p.YoutubeChannelId == channelId)
          ?? db.Providers.Add(new Provider
          {
              Name = channel ?? channelId,
              YoutubeChannelId = channelId,
              TitlePattern = TitleParser.PatternFor(channel, rawTitle),
              FeaturedSeparators = "feat.|ft.|featuring",
          }).Entity;

    // Fix up providers created by an earlier run with the generic pattern.
    if (provider is not null && provider.TitlePattern == TitleParser.GenericPattern)
        provider.TitlePattern = TitleParser.PatternFor(provider.Name, rawTitle);
    if (provider is not null && provider.Name == channel && TitleParser.KnownPatterns.FirstOrDefault(k => k.Value == provider.TitlePattern).Key is { } known)
        provider.Name = known;

    var parsed = TitleParser.Parse(rawTitle, provider?.TitlePattern, provider?.DefaultLanguage);

    var song = await db.Songs.Include(s => s.Artists).SingleOrDefaultAsync(s => s.YoutubeVideoId == id);
    if (song is null) song = db.Songs.Add(new Song { TitleNative = parsed.TitleNative, YoutubeVideoId = id }).Entity;

    var mediaRel = Path.Combine("youtube", $"{id}.mp4");
    song.TitleNative = parsed.TitleNative;
    song.TitleLatin = parsed.TitleLatin;
    song.Language = parsed.Language;
    song.Provider = provider;
    song.YoutubeTitleRaw = rawTitle;
    song.DurationSeconds = Int(j, "duration");
    song.ThumbnailUrl = Str(j, "thumbnail");
    song.Genre = parsed.IsOst ? "OST" : song.Genre;
    song.ReleaseYear = Str(j, "upload_date") is { Length: >= 4 } d ? int.Parse(d[..4], CultureInfo.InvariantCulture) : null;
    song.MediaPath = mediaRel.Replace('\\', '/');
    song.MediaStatus = File.Exists(Path.Combine(paths.Media, mediaRel)) ? MediaStatus.Ready : MediaStatus.Missing;
    song.MetadataStatus = parsed.NeedsReview ? MetadataStatus.NeedsReview : MetadataStatus.Auto;

    // Artists: reuse by native name, replace the song's links.
    song.Artists.Clear();
    var position = new Dictionary<ArtistRole, int>();
    foreach (var pa in parsed.Artists)
    {
        var artist = db.Artists.Local.FirstOrDefault(a => a.NameNative == pa.NameNative)
                     ?? await db.Artists.SingleOrDefaultAsync(a => a.NameNative == pa.NameNative)
                     ?? db.Artists.Add(new Artist { NameNative = pa.NameNative }).Entity;
        artist.NameLatin ??= pa.NameLatin;
        if (song.Artists.Any(sa => sa.Artist == artist && sa.Role == pa.Role)) continue;
        var pos = position.GetValueOrDefault(pa.Role);
        position[pa.Role] = pos + 1;
        song.Artists.Add(new SongArtist { Artist = artist, Role = pa.Role, Position = pos });
    }

    await db.SaveChangesAsync();

    // Popularity: record today's YouTube numbers (one snapshot per run).
    if (Long(j, "view_count") is { } views)
    {
        db.ViewSnapshots.Add(new ViewSnapshot { SongId = song.Id, CapturedAt = now, ViewCount = views, LikeCount = Long(j, "like_count") });
        var stats = await db.SongStats.FindAsync(song.Id) ?? db.SongStats.Add(new SongStats { SongId = song.Id }).Entity;
        stats.ViewsLatest = views;
        stats.ComputedAt = now;
        await db.SaveChangesAsync();
    }

    touched.Add(song.Id);
    var who = string.Join(", ", parsed.Artists.Select(a => a.Role == ArtistRole.Featured ? $"ft. {a.NameNative}" : a.NameNative));
    Console.WriteLine($"{id}  {song.MediaStatus,-7} {(parsed.NeedsReview ? "REVIEW" : "ok    ")}  {parsed.TitleNative} [{parsed.TitleLatin}] — {who}");
    foreach (var r in parsed.ReviewReasons) Console.WriteLine($"             ↳ {r}");
}

// Drop artists left without songs (e.g. from an earlier mis-parse).
var orphans = await db.Artists.Where(a => !db.Set<SongArtist>().Any(sa => sa.ArtistId == a.Id)).ToListAsync();
db.Artists.RemoveRange(orphans);
await db.SaveChangesAsync();
if (orphans.Count > 0) Console.WriteLine($"\nremoved {orphans.Count} orphaned artist(s)");

var index = new SearchIndex(db);
foreach (var songId in touched) await index.ReindexSongAsync(songId);

Console.WriteLine($"\n{touched.Count} songs seeded · {await db.Artists.CountAsync()} artists · {await db.Providers.CountAsync()} providers · database {paths.Database}");
foreach (var q in new[] { "달리기", "dalligi", "스트레이키즈", "IVE", "영원" })
    Console.WriteLine($"search \"{q}\" → {(await index.SearchAsync(q)).Count} hit(s)");
return 0;

string? Arg(string name) { var i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
static string? Str(JsonElement e, string p) => e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
static long? Long(JsonElement e, string p) => e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : null;
static int? Int(JsonElement e, string p) => e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.Number ? (int)v.GetDouble() : null;
