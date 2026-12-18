using HSKaraoke.Core.Configuration;
using HSKaraoke.Core.Data;
using HSKaraoke.Core.Domain;
using HSKaraoke.Core.Library;
using HSKaraoke.Core.Queue;
using HSKaraoke.Core.Search;
using HSKaraoke.Core.Settings;
using Microsoft.EntityFrameworkCore;

namespace HSKaraoke.Core.Tests;

public sealed class QueueServiceTests : IAsyncLifetime
{
    private static readonly QueueCaller Alice = new("token-alice");
    private static readonly QueueCaller Bob = new("token-bob");

    private TestDatabase _t = null!;
    private KaraokeDbContext _db = null!;
    private readonly QueueGate _gate = new();
    private readonly RecordingEvents _events = new();
    private QueueService _queue = null!;
    private SongCatalog _catalog = null!;
    private int _songA, _songB, _songC, _notReady;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _t = await TestDatabase.CreateAsync();
        _db = _t.NewContext();
        _songA = await AddSongAsync("밤편지", "Bam Pyeonji", "아이유", "IU");
        _songB = await AddSongAsync("Dynamite", null, "BTS", null);
        _songC = await AddSongAsync("Shallow", null, "Lady Gaga", null);
        _notReady = await AddSongAsync("Not Downloaded", null, "Nobody", null, MediaStatus.Pending);
        var paths = KaraokePaths.From(new KaraokeOptions { DataDir = _t.Directory }, _t.Directory);
        _catalog = new SongCatalog(_db, new SearchIndex(_db));
        _queue = new QueueService(_db, _catalog, new SettingsStore(_db), _gate, paths, _events, TimeProvider.System);
    }

    public async ValueTask DisposeAsync()
    {
        await _db.DisposeAsync();
        _gate.Dispose();
        await _t.DisposeAsync();
    }

    [Fact]
    public async Task Reserve_appends_and_next_jumps_to_the_front()
    {
        await Reserve(Alice, _songA);
        await Reserve(Bob, _songB);
        var next = await Reserve(Alice, _songC, next: true);

        Assert.Equal(1, next.Position);
        var queue = await _queue.GetQueueAsync(Alice, Ct);
        Assert.Equal([_songC, _songA, _songB], queue.Select(q => q.Song.Id));
        Assert.Equal([1, 2, 3], queue.Select(q => q.Position));
        Assert.Equal([true, true, false], queue.Select(q => q.IsMine));
        Assert.Equal(3, _events.Count(QueueEvents.Added));
    }

    [Fact]
    public async Task Reserve_rejects_unknown_and_not_downloaded_songs()
    {
        Assert.Equal(QueueError.SongNotFound, (await _queue.ReserveAsync(Alice, 9999, "A", false, Ct)).Error);
        Assert.Equal(QueueError.SongNotPlayable, (await _queue.ReserveAsync(Alice, _notReady, "A", false, Ct)).Error);
        Assert.Empty(await _queue.GetQueueAsync(Alice, Ct));
    }

    [Fact]
    public async Task Guests_cannot_reserve_next_when_the_setting_is_off()
    {
        await new SettingsStore(_db).SetAsync(SettingKeys.GuestsCanReserveNext, false, Ct);

        Assert.Equal(QueueError.NextNotAllowed, (await _queue.ReserveAsync(Alice, _songA, "A", true, Ct)).Error);
        Assert.True((await _queue.ReserveAsync(QueueCaller.Admin, _songA, "Host", true, Ct)).Ok);
    }

    [Fact]
    public async Task Guests_can_remove_only_their_own_entries()
    {
        var mine = await Reserve(Alice, _songA);
        var theirs = await Reserve(Bob, _songB);

        Assert.Equal(QueueError.NotAllowed, (await _queue.RemoveAsync(Alice, theirs.Id, Ct)).Error);
        Assert.Equal(QueueError.NotAllowed, (await _queue.RemoveAsync(new QueueCaller(null), mine.Id, Ct)).Error);
        Assert.True((await _queue.RemoveAsync(Alice, mine.Id, Ct)).Ok);
        Assert.True((await _queue.RemoveAsync(QueueCaller.Admin, theirs.Id, Ct)).Ok);
        Assert.Empty(await _queue.GetQueueAsync(Alice, Ct));
        Assert.Equal(QueueError.EntryNotFound, (await _queue.RemoveAsync(QueueCaller.Admin, mine.Id, Ct)).Error);
    }

    [Fact]
    public async Task Only_staff_can_reorder_and_positions_are_clamped()
    {
        var a = await Reserve(Alice, _songA);
        await Reserve(Bob, _songB);
        await Reserve(Bob, _songC);

        Assert.Equal(QueueError.NotAllowed, (await _queue.MoveAsync(Alice, a.Id, 3, Ct)).Error);
        Assert.Equal(3, (await _queue.MoveAsync(QueueCaller.Admin, a.Id, 99, Ct)).Value);
        Assert.Equal([_songB, _songC, _songA], (await _queue.GetQueueAsync(Alice, Ct)).Select(q => q.Song.Id));
        Assert.Equal(1, (await _queue.MoveAsync(QueueCaller.Admin, a.Id, 0, Ct)).Value);
        Assert.Equal([_songA, _songB, _songC], (await _queue.GetQueueAsync(Alice, Ct)).Select(q => q.Song.Id));
    }

    [Fact]
    public async Task Player_starts_the_first_entry_and_a_natural_end_counts_as_a_play()
    {
        await Reserve(Alice, _songB);
        await Reserve(Bob, _songA);

        var started = await _queue.StartNextAsync(Ct);
        Assert.NotNull(started);
        Assert.Equal(_songB, started.Item.Song.Id);
        Assert.Equal(QueueStatus.Playing, started.Item.Status);
        Assert.Equal(Path.Combine(_t.Directory, "media", "youtube", "Dynamite.mp4"), started.MediaPath);

        // Asking again while a song is playing returns the same entry.
        Assert.Equal(started.Item.Id, (await _queue.StartNextAsync(Ct))!.Item.Id);
        var state = await _queue.GetPlayerStateAsync(Alice, Ct);
        Assert.Equal(started.Item.Id, state.Playing!.Id);
        Assert.Equal([1], state.Upcoming.Select(u => u.Position));

        Assert.True((await _queue.FinishAsync(started.Item.Id, completed: true, Ct)).Value);
        var history = await _db.PlayHistory.AsNoTracking().SingleAsync(Ct);
        Assert.True(history.Completed);
        Assert.Equal("Alice", history.Nickname);

        var popular = await _catalog.ListAsync(new SongQuery { Sort = SongSort.Popular }, Ct);
        Assert.Equal(_songB, popular[0].Id);
        Assert.Equal(1, popular[0].Plays);
    }

    [Fact]
    public async Task Owner_can_skip_their_playing_song_and_skips_do_not_count_as_plays()
    {
        var entry = await Reserve(Alice, _songA);
        await _queue.StartNextAsync(Ct);

        Assert.Equal(QueueError.NotAllowed, (await _queue.SkipAsync(Bob, Ct)).Error);
        Assert.Equal(entry.Id, (await _queue.SkipAsync(Alice, Ct)).Value);

        // The player reports the end after the skip: nothing more is recorded.
        Assert.False((await _queue.FinishAsync(entry.Id, completed: true, Ct)).Value);
        var history = await _db.PlayHistory.AsNoTracking().SingleAsync(Ct);
        Assert.False(history.Completed);
        Assert.Null(await _queue.StartNextAsync(Ct));
        Assert.Equal(0, (await _catalog.GetAsync(_songA, Ct))!.Plays);
    }

    [Fact]
    public async Task Removing_the_playing_entry_stops_it()
    {
        var entry = await Reserve(Alice, _songA);
        await _queue.StartNextAsync(Ct);

        var removed = await _queue.RemoveAsync(Alice, entry.Id, Ct);

        Assert.True(removed.Value);
        Assert.Null((await _queue.GetPlayerStateAsync(Alice, Ct)).Playing);
        Assert.Equal(1, _events.Count(QueueEvents.CurrentChanged, "skip"));
    }

    [Fact]
    public async Task Catalog_filters_sorts_and_searches()
    {
        var byTitle = await _catalog.ListAsync(new SongQuery { Sort = SongSort.Title }, Ct);
        Assert.Equal(["Bam Pyeonji", "Dynamite", "Not Downloaded", "Shallow"], byTitle.Select(s => s.TitleLatin ?? s.TitleNative));
        Assert.False(byTitle.Single(s => s.Id == _notReady).Playable);

        var hits = await _catalog.ListAsync(new SongQuery { Text = "pyeonji" }, Ct);
        Assert.Equal(_songA, Assert.Single(hits).Id);
        Assert.Equal("IU", hits[0].Artists[0].NameLatin);

        var korean = await _catalog.ListAsync(new SongQuery { Language = "ko" }, Ct);
        Assert.Equal(_songA, Assert.Single(korean).Id);

        var facets = await _catalog.FacetsAsync(Ct);
        Assert.Contains(new Facet("ko", 1), facets.Languages);
        Assert.Contains(new Facet("Pop", 4), facets.Genres);

        var artistId = hits[0].Artists[0].Id;
        var page = await _catalog.GetArtistAsync(artistId, Ct);
        Assert.Equal("아이유", page!.NameNative);
        Assert.Single(page.Songs);
    }

    [Theory]
    [InlineData(null, "Guest")]
    [InlineData("   ", "Guest")]
    [InlineData("  Sean   G  ", "Sean G")]
    [InlineData("ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789", "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123")]
    public void Nicknames_are_trimmed_and_limited(string? input, string expected) =>
        Assert.Equal(expected, QueueService.CleanNickname(input));

    private async Task<QueueItem> Reserve(QueueCaller who, int songId, bool next = false)
    {
        var name = who == Alice ? "Alice" : "Bob";
        var r = await _queue.ReserveAsync(who, songId, name, next, Ct);
        Assert.True(r.Ok, r.Error.ToString());
        return r.Value!;
    }

    private async Task<int> AddSongAsync(string title, string? latin, string artist, string? artistLatin, MediaStatus status = MediaStatus.Ready)
    {
        var song = new Song
        {
            TitleNative = title,
            TitleLatin = latin,
            Language = latin is null ? "en" : "ko",
            Genre = "Pop",
            MediaPath = $"youtube/{title}.mp4",
            MediaStatus = status,
        };
        song.Artists.Add(new SongArtist { Artist = new Artist { NameNative = artist, NameLatin = artistLatin }, Role = ArtistRole.Primary });
        _db.Songs.Add(song);
        await _db.SaveChangesAsync(Ct);
        await new SearchIndex(_db).ReindexSongAsync(song.Id, Ct);
        _db.ChangeTracker.Clear();
        return song.Id;
    }

    private sealed class RecordingEvents : IKaraokeEvents
    {
        private readonly List<(string Type, object? Data)> _events = [];

        public void Publish(string type, object? data = null)
        {
            lock (_events) _events.Add((type, data));
        }

        public int Count(string type, string? reason = null)
        {
            lock (_events)
            {
                return _events.Count(e => e.Type == type
                    && (reason is null || e.Data?.GetType().GetProperty("reason")?.GetValue(e.Data) as string == reason));
            }
        }
    }
}
