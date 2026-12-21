using System.Net;
using HSKaraoke.Core.Data;
using HSKaraoke.Core.Domain;
using HSKaraoke.Core.Library;
using HSKaraoke.Core.Popularity;
using HSKaraoke.Core.Queue;
using HSKaraoke.Core.Search;
using HSKaraoke.Core.Settings;
using Microsoft.EntityFrameworkCore;

namespace HSKaraoke.Core.Tests;

public sealed class VideoStatsParserTests
{
    [Fact]
    public void Parses_videos_list_statistics()
    {
        var stats = YoutubeDataApi.ParseVideosList("""
            {"items":[
              {"id":"AAAAAAAAAA1","statistics":{"viewCount":"159000","likeCount":"1200"}},
              {"id":"AAAAAAAAAA2","statistics":{"viewCount":"42"}},
              {"id":"AAAAAAAAAA3","statistics":{}}
            ]}
            """).ToDictionary(x => x.Id, x => x.Stats);
        Assert.Equal(2, stats.Count);
        Assert.Equal(new VideoStats(159000, 1200), stats["AAAAAAAAAA1"]);
        Assert.Null(stats["AAAAAAAAAA2"].Likes);
    }

    [Fact]
    public void Api_errors_are_summarised_without_the_request()
    {
        var reason = YoutubeDataApi.ErrorReason("""{"error":{"code":403,"message":"The request cannot be completed because you have exceeded your quota.","errors":[{"reason":"quotaExceeded"}]}}""", HttpStatusCode.Forbidden);
        Assert.StartsWith("403 quotaExceeded The request cannot be completed", reason, StringComparison.Ordinal);
        Assert.Equal("HTTP 502", YoutubeDataApi.ErrorReason("<html>bad gateway</html>", HttpStatusCode.BadGateway));
    }

    [Fact]
    public void Parses_yt_dlp_print_lines()
    {
        var stats = YtDlpStatsParser.Parse("AAAAAAAAAA1 1000 NA\nAAAAAAAAAA2 NA NA\ngarbage\nAAAAAAAAAA3 5 2\n").ToDictionary(x => x.Id, x => x.Stats);
        Assert.Equal(new VideoStats(1000, null), stats["AAAAAAAAAA1"]);
        Assert.False(stats.ContainsKey("AAAAAAAAAA2"));
        Assert.Equal(new VideoStats(5, 2), stats["AAAAAAAAAA3"]);
    }
}

public sealed class HotnessMathTests
{
    private static readonly DateTime Now = new(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Delta_uses_a_real_baseline_when_history_is_long_enough()
    {
        var h = new List<(DateTime, long)> { (Now.AddDays(-10), 100), (Now.AddDays(-7), 200), (Now.AddDays(-1), 900), (Now, 1000) };
        Assert.Equal(800, PopularityService.Delta(h, Now, TimeSpan.FromDays(7)));
        Assert.Equal(100, PopularityService.Delta(h, Now, TimeSpan.FromDays(1)));
    }

    [Fact]
    public void Delta_extrapolates_short_history_and_needs_two_points()
    {
        var sixHours = new List<(DateTime, long)> { (Now.AddHours(-6), 1000), (Now, 1100) };
        Assert.Equal(2800, PopularityService.Delta(sixHours, Now, TimeSpan.FromDays(7))); // 100 per 6 h × 28
        Assert.Null(PopularityService.Delta([(Now, 1000)], Now, TimeSpan.FromDays(7)));
        Assert.Null(PopularityService.Delta([(Now.AddMinutes(-5), 1000), (Now, 1001)], Now, TimeSpan.FromDays(7)));
    }

    [Fact]
    public void Views_going_down_count_as_zero_growth()
    {
        var h = new List<(DateTime, long)> { (Now.AddDays(-8), 1000), (Now, 990) };
        Assert.Equal(0, PopularityService.Delta(h, Now, TimeSpan.FromDays(7)));
    }

    [Fact]
    public void ZScores_of_identical_values_are_zero()
    {
        Assert.All(PopularityService.ZScores([3, 3, 3]), z => Assert.Equal(0, z));
        var z = PopularityService.ZScores([1, 2, 3]);
        Assert.True(z[0] < 0 && z[1] == 0 && z[2] > 0);
    }

    [Fact]
    public void Daily_deltas_cover_the_last_seven_days()
    {
        var h = Enumerable.Range(0, 9).Select(d => (Now.AddDays(-8 + d), (long)(d * d * 10))).ToList();
        var daily = PopularityService.DailyDeltas(h, Now);
        Assert.Equal(7, daily.Count);
        Assert.Equal(new long?[] { 30, 50, 70, 90, 110, 130, 150 }, daily);
        Assert.All(PopularityService.DailyDeltas([(Now, 5)], Now), v => Assert.Null(v));
    }
}

public sealed class PopularityServiceTests : IAsyncLifetime
{
    private TestDatabase _t = null!;
    private KaraokeDbContext _db = null!;
    private readonly ManualClock _clock = new(new DateTime(2026, 12, 20, 9, 0, 0, DateTimeKind.Utc));
    private readonly FakeStats _stats = new();
    private PopularityService _popularity = null!;
    private int _big, _mid, _small;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _t = await TestDatabase.CreateAsync();
        _db = _t.NewContext();
        _big = await AddAsync("Big hit", "BBBBBBBBBB1");
        _mid = await AddAsync("Mid song", "BBBBBBBBBB2");
        _small = await AddAsync("Small riser", "BBBBBBBBBB3");
        _popularity = new PopularityService(_db, new SettingsStore(_db), _stats, new SongCatalog(_db, new SearchIndex(_db)), new NullKaraokeEvents(), _clock);
    }

    public async ValueTask DisposeAsync()
    {
        await _db.DisposeAsync();
        await _t.DisposeAsync();
    }

    private async Task<int> AddAsync(string title, string videoId)
    {
        var s = _db.Songs.Add(new Song { TitleNative = title, YoutubeVideoId = videoId, MediaStatus = MediaStatus.Ready }).Entity;
        await _db.SaveChangesAsync(Ct);
        return s.Id;
    }

    private void Views(long big, long mid, long small) => _stats.Next = new()
    {
        ["BBBBBBBBBB1"] = new(big, null),
        ["BBBBBBBBBB2"] = new(mid, null),
        ["BBBBBBBBBB3"] = new(small, null),
    };

    private async Task<HotChart> ChartAsync()
    {
        _db.ChangeTracker.Clear();
        return await _popularity.ChartAsync(ct: Ct);
    }

    [Fact]
    public async Task First_snapshot_ranks_by_views_then_growth_takes_over()
    {
        Views(10_000_000, 500_000, 20_000);
        var report = await _popularity.SnapshotAsync(Ct);
        Assert.Equal(3, report.Updated);
        Assert.Equal("fake", report.Source);

        var chart = await ChartAsync();
        Assert.Equal(HotMode.Views, chart.Mode);
        Assert.Equal([_big, _mid, _small], chart.Entries.Select(e => e.Song.Id));
        Assert.All(chart.Entries, e => Assert.Null(e.PrevRank)); // all NEW on day one

        // Six hours later the small song has doubled; the big one barely moved.
        _clock.Advance(TimeSpan.FromHours(6));
        Views(10_001_000, 500_500, 40_000);
        await _popularity.SnapshotAsync(Ct);
        chart = await ChartAsync();
        Assert.Equal(HotMode.Growth, chart.Mode);
        Assert.Equal(6, chart.HistoryHours);
        Assert.Equal(_small, chart.Entries[0].Song.Id);
        Assert.Equal(20_000 * 28, chart.Entries[0].Delta7d); // extrapolated to a week
        Assert.All(chart.Entries, e => Assert.Null(e.PrevRank)); // same day: still NEW

        // Next day: yesterday's ranks become the previous ranks.
        _clock.Advance(TimeSpan.FromDays(1));
        Views(10_100_000, 900_000, 41_000);
        await _popularity.SnapshotAsync(Ct);
        chart = await ChartAsync();
        var mid = chart.Entries.Single(e => e.Song.Id == _mid);
        Assert.NotNull(mid.PrevRank);
        Assert.Equal(1, mid.Rank); // +400k beat the others
    }

    [Fact]
    public async Task Local_plays_count_with_their_weight()
    {
        Views(1_000, 1_000, 1_000);
        await _popularity.SnapshotAsync(Ct);
        for (var i = 0; i < 3; i++) _db.PlayHistory.Add(new PlayHistory { SongId = _small, PlayedAt = _clock.GetUtcNow().UtcDateTime, Completed = true });
        _db.PlayHistory.Add(new PlayHistory { SongId = _mid, PlayedAt = _clock.GetUtcNow().UtcDateTime.AddDays(-40), Completed = true }); // too old
        await _db.SaveChangesAsync(Ct);

        await _popularity.RecomputeAsync(Ct);
        var chart = await ChartAsync();
        Assert.Equal(_small, chart.Entries[0].Song.Id);
        Assert.Equal(3, (await _db.SongStats.AsNoTracking().SingleAsync(s => s.SongId == _small, Ct)).LocalPlays30d);
        Assert.Equal(0, (await _db.SongStats.AsNoTracking().SingleAsync(s => s.SongId == _mid, Ct)).LocalPlays30d);

        // With the local weight at zero, plays no longer matter: ties fall back to views, then id.
        await new SettingsStore(_db).SetAsync(SettingKeys.WeightLocal, 0.0, Ct);
        await _popularity.RecomputeAsync(Ct);
        Assert.Equal(_big, (await ChartAsync()).Entries[0].Song.Id);
    }

    [Fact]
    public async Task Disabled_songs_leave_the_chart_and_missing_videos_are_reported()
    {
        _stats.Next = new() { ["BBBBBBBBBB1"] = new(5, null), ["BBBBBBBBBB2"] = new(4, null) };
        _stats.Errors = ["yt-dlp: ERROR: [youtube] BBBBBBBBBB3: Video unavailable"];
        var report = await _popularity.SnapshotAsync(Ct);
        Assert.Equal(1, report.Missing);
        Assert.Single(report.Errors);
        var saved = await _popularity.LastRunAsync(Ct);
        Assert.Equal((report.At, report.Updated, report.Missing), (saved!.At, saved.Updated, saved.Missing));
        Assert.Equal(report.Errors, saved.Errors);

        await _db.Songs.Where(s => s.Id == _big).ExecuteUpdateAsync(u => u.SetProperty(s => s.IsEnabled, false), Ct);
        await _popularity.RecomputeAsync(Ct);
        var chart = await ChartAsync();
        Assert.DoesNotContain(chart.Entries, e => e.Song.Id == _big);
        Assert.Equal(2, chart.Entries.Count);
    }

    [Fact]
    public async Task Snapshots_older_than_30_days_are_thinned_to_one_per_day()
    {
        var old = _clock.GetUtcNow().UtcDateTime.AddDays(-40).Date;
        foreach (var h in new[] { 1, 7, 13, 19 })
            _db.ViewSnapshots.Add(new ViewSnapshot { SongId = _big, CapturedAt = old.AddHours(h), ViewCount = h });
        _db.ViewSnapshots.Add(new ViewSnapshot { SongId = _big, CapturedAt = _clock.GetUtcNow().UtcDateTime.AddDays(-2), ViewCount = 50 });
        await _db.SaveChangesAsync(Ct);

        Views(100, 100, 100);
        await _popularity.SnapshotAsync(Ct);
        var left = await _db.ViewSnapshots.AsNoTracking().Where(v => v.SongId == _big).OrderBy(v => v.CapturedAt).ToListAsync(Ct);
        Assert.Equal(3, left.Count);
        Assert.Equal(19, left[0].ViewCount); // the day's last snapshot survives
    }

    private sealed class FakeStats : IVideoStatsProvider
    {
        public Dictionary<string, VideoStats> Next { get; set; } = [];
        public List<string> Errors { get; set; } = [];
        public string? LastKey { get; private set; }

        public Task<VideoStatsResult> FetchAsync(IReadOnlyList<string> videoIds, string? apiKey, CancellationToken ct)
        {
            LastKey = apiKey;
            return Task.FromResult(new VideoStatsResult("fake", Next.Where(kv => videoIds.Contains(kv.Key)).ToDictionary(), Errors));
        }
    }

    private sealed class ManualClock(DateTime start) : TimeProvider
    {
        private DateTimeOffset _now = new(start, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public void Advance(TimeSpan by) => _now += by;
    }
}
