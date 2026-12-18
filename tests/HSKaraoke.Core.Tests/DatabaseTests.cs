using HSKaraoke.Core.Data;
using HSKaraoke.Core.Domain;
using Microsoft.EntityFrameworkCore;

namespace HSKaraoke.Core.Tests;

public class DatabaseTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Empty_database_migrates_to_latest_with_all_tables_and_WAL()
    {
        await using var t = await TestDatabase.CreateAsync();
        await using var db = t.NewContext();

        Assert.Empty(await db.Database.GetPendingMigrationsAsync(Ct));

        var tables = await db.Database
            .SqlQuery<string>($"SELECT name AS Value FROM sqlite_master WHERE type = 'table'")
            .ToListAsync(Ct);
        foreach (var expected in new[]
                 {
                     "providers", "artists", "songs", "song_artists", "view_snapshots", "song_stats",
                     "queue_entries", "play_history", "import_jobs", "import_items", "settings", "song_search",
                 })
            Assert.Contains(expected, tables);

        var mode = await db.Database.SqlQuery<string>($"SELECT journal_mode AS Value FROM pragma_journal_mode").SingleAsync(Ct);
        Assert.Equal("wal", mode);
    }

    [Fact]
    public async Task Initialize_is_idempotent()
    {
        await using var t = await TestDatabase.CreateAsync();
        await using var db = t.NewContext();
        await DatabaseInitializer.InitializeAsync(db, Ct);   // second run on an up-to-date DB
        Assert.Empty(await db.Database.GetPendingMigrationsAsync(Ct));
    }

    [Fact]
    public async Task Song_round_trips_with_primary_and_featured_artists_in_order()
    {
        await using var t = await TestDatabase.CreateAsync();
        int songId;
        await using (var db = t.NewContext())
        {
            var provider = new Provider { Name = "Sing King", DefaultLanguage = "en" };
            var song = new Song
            {
                TitleNative = "Under Pressure", Language = "en", Provider = provider,
                YoutubeVideoId = "abc123DEF45", MediaStatus = MediaStatus.Ready,
            };
            song.Artists.Add(new SongArtist { Artist = new Artist { NameNative = "Queen" }, Role = ArtistRole.Primary, Position = 0 });
            song.Artists.Add(new SongArtist { Artist = new Artist { NameNative = "David Bowie" }, Role = ArtistRole.Featured, Position = 0 });
            db.Songs.Add(song);
            await db.SaveChangesAsync(Ct);
            songId = song.Id;
            Assert.NotEqual(default, song.CreatedAt);
            Assert.Equal(song.CreatedAt, song.UpdatedAt);
        }

        await using (var db = t.NewContext())
        {
            var s = await db.Songs.Include(x => x.Provider).Include(x => x.Artists).ThenInclude(a => a.Artist)
                .SingleAsync(x => x.Id == songId, Ct);
            Assert.Equal("Sing King", s.Provider!.Name);
            var ordered = s.Artists.OrderBy(a => a.Role).ThenBy(a => a.Position).ToList();
            Assert.Equal(("Queen", ArtistRole.Primary), (ordered[0].Artist.NameNative, ordered[0].Role));
            Assert.Equal(("David Bowie", ArtistRole.Featured), (ordered[1].Artist.NameNative, ordered[1].Role));

            // Enums are stored as readable text.
            var raw = await db.Database.SqlQuery<string>($"SELECT MediaStatus AS Value FROM songs WHERE Id = {songId}").SingleAsync(Ct);
            Assert.Equal("Ready", raw);
        }
    }

    [Fact]
    public async Task Updating_a_song_advances_UpdatedAt_only()
    {
        await using var t = await TestDatabase.CreateAsync();
        await using var db = t.NewContext();
        var clock = new ManualClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        db.Clock = clock;

        var song = new Song { TitleNative = "Test" };
        db.Songs.Add(song);
        await db.SaveChangesAsync(Ct);

        clock.Now = clock.Now.AddHours(5);
        song.TitleLatin = "Test (latin)";
        await db.SaveChangesAsync(Ct);

        Assert.Equal(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), song.CreatedAt);
        Assert.Equal(new DateTime(2026, 1, 1, 5, 0, 0, DateTimeKind.Utc), song.UpdatedAt);
    }

    [Fact]
    public async Task Duplicate_youtube_video_id_is_rejected()
    {
        await using var t = await TestDatabase.CreateAsync();
        await using var db = t.NewContext();
        db.Songs.Add(new Song { TitleNative = "A", YoutubeVideoId = "dup00000001" });
        db.Songs.Add(new Song { TitleNative = "B", YoutubeVideoId = "dup00000001" });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
    }

    [Fact]
    public async Task Duplicate_native_artist_name_is_rejected()
    {
        await using var t = await TestDatabase.CreateAsync();
        await using var db = t.NewContext();
        db.Artists.Add(new Artist { NameNative = "아이유", NameLatin = "IU" });
        db.Artists.Add(new Artist { NameNative = "아이유" });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
    }

    [Fact]
    public async Task Deleting_a_song_cascades_to_links_snapshots_and_stats_but_keeps_artists()
    {
        await using var t = await TestDatabase.CreateAsync();
        await using var db = t.NewContext();
        var song = new Song { TitleNative = "X" };
        song.Artists.Add(new SongArtist { Artist = new Artist { NameNative = "Keep Me" }, Role = ArtistRole.Primary });
        song.Stats = new SongStats { ViewsLatest = 10 };
        db.Songs.Add(song);
        db.ViewSnapshots.Add(new ViewSnapshot { Song = song, CapturedAt = DateTime.UtcNow, ViewCount = 10 });
        await db.SaveChangesAsync(Ct);

        db.Songs.Remove(song);
        await db.SaveChangesAsync(Ct);

        Assert.Equal(0, await db.SongArtists.CountAsync(Ct));
        Assert.Equal(0, await db.ViewSnapshots.CountAsync(Ct));
        Assert.Equal(0, await db.SongStats.CountAsync(Ct));
        Assert.Equal(1, await db.Artists.CountAsync(Ct));
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
