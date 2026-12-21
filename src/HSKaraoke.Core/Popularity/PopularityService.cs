using HSKaraoke.Core.Data;
using HSKaraoke.Core.Domain;
using HSKaraoke.Core.Library;
using HSKaraoke.Core.Queue;
using HSKaraoke.Core.Settings;
using Microsoft.EntityFrameworkCore;

namespace HSKaraoke.Core.Popularity;

/// <summary>Result of one view-count snapshot run (stored as the "popularity.last_run" setting).</summary>
public sealed record SnapshotReport(DateTime At, string Source, int Songs, int Updated, int Missing, IReadOnlyList<string> Errors);

/// <summary>How the chart is ranked right now.</summary>
public enum HotMode
{
    /// <summary>Fewer than two snapshot rounds: ranked by total views.</summary>
    Views,

    /// <summary>Ranked by view growth (extrapolated to a week while there is less than 7 days of history).</summary>
    Growth,
}

/// <param name="Rank">1-based position.</param>
/// <param name="PrevRank">Yesterday's rank; null means NEW.</param>
/// <param name="Views">Latest YouTube view count.</param>
/// <param name="Delta7d">Views gained over 7 days (estimated while history is shorter).</param>
/// <param name="Daily">Views gained on each of the last 7 days, oldest first (null = no data).</param>
/// <param name="Song">The song.</param>
public sealed record HotEntry(int Rank, int? PrevRank, long? Views, long? Delta7d, IReadOnlyList<long?> Daily, SongSummary Song);

/// <param name="Mode">Ranking basis.</param>
/// <param name="HistoryHours">Hours of snapshot history behind the growth numbers (capped at 7 days).</param>
/// <param name="LastSnapshotAt">When views were last fetched.</param>
/// <param name="Entries">Ranked songs.</param>
public sealed record HotChart(HotMode Mode, double HistoryHours, DateTime? LastSnapshotAt, IReadOnlyList<HotEntry> Entries);

public sealed record HotWeights(double Growth, double Rising, double Local)
{
    public static readonly HotWeights Default = new(0.6, 0.2, 0.2);
}

/// <summary>
/// Popularity: fetches YouTube view counts into <c>view_snapshots</c>, turns the deltas plus local
/// plays/reserves into a hotness score and rank (§6 of the plan), and serves the HOT chart.
/// </summary>
public sealed class PopularityService(
    KaraokeDbContext db,
    SettingsStore settings,
    IVideoStatsProvider stats,
    SongCatalog catalog,
    IKaraokeEvents events,
    TimeProvider clock)
{
    public const string HotChanged = "hot-changed";
    public const int DefaultIntervalHours = 6;
    private static readonly TimeSpan Week = TimeSpan.FromDays(7);
    private static readonly TimeSpan Retention = TimeSpan.FromDays(30);

    /// <summary>Below this much history, growth can't be measured and the chart ranks by total views.</summary>
    public static readonly TimeSpan MinHistory = TimeSpan.FromHours(1);

    // ------------------------------------------------------------------ snapshots

    public async Task<SnapshotReport> SnapshotAsync(CancellationToken ct = default)
    {
        var now = Now();
        var songs = await db.Songs.AsNoTracking()
            .Where(s => s.IsEnabled && s.YoutubeVideoId != null)
            .Select(s => new { s.Id, s.YoutubeVideoId }).ToListAsync(ct);
        var key = await settings.GetAsync<string?>(SettingKeys.YoutubeApiKey, null, ct);
        var result = await stats.FetchAsync([.. songs.Select(s => s.YoutubeVideoId!)], key, ct);

        var updated = 0;
        foreach (var s in songs)
        {
            if (!result.Stats.TryGetValue(s.YoutubeVideoId!, out var v)) continue;
            db.ViewSnapshots.Add(new ViewSnapshot { SongId = s.Id, CapturedAt = now, ViewCount = v.Views, LikeCount = v.Likes });
            updated++;
        }
        await db.SaveChangesAsync(ct);
        await DownsampleAsync(now, ct);

        var report = new SnapshotReport(now, result.Source, songs.Count, updated, songs.Count - updated, [.. result.Errors.Take(10)]);
        await settings.SetAsync(SettingKeys.LastSnapshotRun, report, ct);
        await RecomputeAsync(ct);
        return report;
    }

    public Task<SnapshotReport?> LastRunAsync(CancellationToken ct = default) =>
        settings.GetAsync<SnapshotReport?>(SettingKeys.LastSnapshotRun, null, ct);

    /// <summary>Snapshots older than 30 days are thinned to the last one per song per day.</summary>
    private async Task DownsampleAsync(DateTime now, CancellationToken ct)
    {
        var cutoff = now - Retention;
        var old = await db.ViewSnapshots.Where(v => v.CapturedAt < cutoff).ToListAsync(ct);
        var drop = old.GroupBy(v => (v.SongId, v.CapturedAt.Date))
            .SelectMany(g => g.OrderByDescending(v => v.CapturedAt).Skip(1)).ToList();
        if (drop.Count == 0) return;
        db.ViewSnapshots.RemoveRange(drop);
        await db.SaveChangesAsync(ct);
    }

    // ------------------------------------------------------------------ scoring

    public async Task<HotWeights> WeightsAsync(CancellationToken ct = default) => new(
        await settings.GetAsync(SettingKeys.WeightGrowth, HotWeights.Default.Growth, ct),
        await settings.GetAsync(SettingKeys.WeightRising, HotWeights.Default.Rising, ct),
        await settings.GetAsync(SettingKeys.WeightLocal, HotWeights.Default.Local, ct));

    /// <summary>Recomputes <c>song_stats</c> (deltas, local activity, hotness, ranks) for enabled songs.</summary>
    public async Task RecomputeAsync(CancellationToken ct = default)
    {
        var now = Now();
        var weights = await WeightsAsync(ct);
        // Failed downloads are left out so the chart only ranks songs guests can see.
        var songIds = await db.Songs.AsNoTracking().Where(s => s.IsEnabled && s.MediaStatus != MediaStatus.Failed && s.MediaStatus != MediaStatus.Missing).Select(s => s.Id).ToListAsync(ct);
        var since = now - Retention - TimeSpan.FromDays(1);
        var history = (await db.ViewSnapshots.AsNoTracking()
                .Where(v => v.CapturedAt >= since)
                .Select(v => new { v.SongId, v.CapturedAt, v.ViewCount }).ToListAsync(ct))
            .GroupBy(v => v.SongId)
            .ToDictionary(g => g.Key, g => g.OrderBy(v => v.CapturedAt).Select(v => (At: v.CapturedAt, Views: v.ViewCount)).ToList());
        var span = HistorySpan(history.Values.SelectMany(h => h.Select(x => x.At)), now);
        var mode = span >= MinHistory ? HotMode.Growth : HotMode.Views;

        var monthAgo = now - Retention;
        var plays = await db.PlayHistory.AsNoTracking().Where(p => p.Completed && p.PlayedAt >= monthAgo)
            .GroupBy(p => p.SongId).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);
        var reserves = await db.QueueEntries.AsNoTracking().Where(e => e.CreatedAt >= monthAgo)
            .GroupBy(e => e.SongId).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);

        var rows = songIds.Select(id =>
        {
            var h = history.GetValueOrDefault(id);
            var latest = h is { Count: > 0 } ? h[^1].Views : (long?)null;
            return new ScoreRow(id, latest,
                Delta(h, now, TimeSpan.FromDays(1)), Delta(h, now, Week), Delta(h, now, TimeSpan.FromDays(30)),
                plays.GetValueOrDefault(id), reserves.GetValueOrDefault(id));
        }).ToList();

        var growth = rows.Select(r => mode == HotMode.Views ? Math.Log(1 + (r.Latest ?? 0)) : Math.Log(1 + Math.Max(0, r.Delta7d ?? 0))).ToArray();
        var rising = rows.Select(r => mode == HotMode.Views || r.Latest is not > 0 ? 0 : Math.Max(0, r.Delta7d ?? 0) / (double)r.Latest.Value).ToArray();
        var local = rows.Select(r => (double)(r.Plays + r.Reserves)).ToArray();
        var zg = ZScores(growth);
        var zr = ZScores(rising);
        var zl = ZScores(local);
        var scored = rows.Select((r, i) => (Row: r, Score: weights.Growth * zg[i] + weights.Rising * zr[i] + weights.Local * zl[i]))
            .OrderByDescending(x => x.Score).ThenByDescending(x => x.Row.Latest ?? 0).ThenBy(x => x.Row.SongId).ToList();

        // Yesterday's ranks drive the arrows: on the first run of a new local day, keep the old ranks as "previous".
        var today = DateOnly.FromDateTime(clock.GetLocalNow().DateTime).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var rollOver = await settings.GetAsync<string?>(SettingKeys.RankDay, null, ct) != today;

        var existing = await db.SongStats.ToDictionaryAsync(s => s.SongId, ct);
        for (var i = 0; i < scored.Count; i++)
        {
            var (r, score) = scored[i];
            if (!existing.TryGetValue(r.SongId, out var st))
            {
                st = new SongStats { SongId = r.SongId };
                db.SongStats.Add(st);
            }
            if (rollOver) st.HotRankPrev = st.HotRank;
            st.ViewsLatest = r.Latest ?? st.ViewsLatest;
            st.ViewsDelta1d = r.Delta1d;
            st.ViewsDelta7d = r.Delta7d;
            st.ViewsDelta30d = r.Delta30d;
            st.LocalPlays30d = r.Plays;
            st.LocalReserves30d = r.Reserves;
            st.HotnessScore = Math.Round(score, 4);
            st.HotRank = i + 1;
            st.ComputedAt = now;
        }
        // Disabled songs drop out of the chart.
        var ranked = scored.Select(x => x.Row.SongId).ToHashSet();
        foreach (var st in existing.Values.Where(s => !ranked.Contains(s.SongId)))
        {
            st.HotRank = null;
            if (rollOver) st.HotRankPrev = null;
        }
        await db.SaveChangesAsync(ct);
        if (rollOver) await settings.SetAsync(SettingKeys.RankDay, today, ct);
        events.Publish(HotChanged, new { mode, songs = scored.Count });
    }

    private sealed record ScoreRow(int SongId, long? Latest, long? Delta1d, long? Delta7d, long? Delta30d, int Plays, int Reserves);

    /// <summary>
    /// Views gained over <paramref name="window"/>: latest minus the last snapshot at or before
    /// now − window. With less history than the window, the growth over the history so far is
    /// extrapolated (needs at least <see cref="MinHistory"/>). Null when it can't be measured.
    /// </summary>
    internal static long? Delta(IReadOnlyList<(DateTime At, long Views)>? h, DateTime now, TimeSpan window)
    {
        if (h is not { Count: >= 2 }) return null;
        var latest = h[^1];
        var cutoff = now - window;
        var baseline = h.LastOrDefault(x => x.At <= cutoff);
        if (baseline != default) return Math.Max(0, latest.Views - baseline.Views);
        var first = h[0];
        var span = latest.At - first.At;
        if (span < MinHistory) return null;
        return (long)Math.Round(Math.Max(0, latest.Views - first.Views) * (window / span));
    }

    internal static double[] ZScores(double[] x)
    {
        if (x.Length == 0) return x;
        var mean = x.Average();
        var sd = Math.Sqrt(x.Sum(v => (v - mean) * (v - mean)) / x.Length);
        return sd < 1e-9 ? new double[x.Length] : [.. x.Select(v => (v - mean) / sd)];
    }

    private static TimeSpan HistorySpan(IEnumerable<DateTime> times, DateTime now)
    {
        var list = times.ToList();
        if (list.Count == 0) return TimeSpan.Zero;
        var span = list.Max() - list.Min();
        return span > Week ? Week : span < TimeSpan.Zero ? TimeSpan.Zero : span;
    }

    // ------------------------------------------------------------------ chart

    public async Task<HotChart> ChartAsync(int limit = 50, CancellationToken ct = default)
    {
        var now = Now();
        limit = Math.Clamp(limit, 1, 200);
        var top = await db.SongStats.AsNoTracking()
            .Where(s => s.HotRank != null && s.Song.IsEnabled && s.Song.MediaStatus != MediaStatus.Failed && s.Song.MediaStatus != MediaStatus.Missing)
            .OrderBy(s => s.HotRank).Take(limit)
            .Select(s => new { s.SongId, s.HotRank, s.HotRankPrev, s.ViewsLatest, s.ViewsDelta7d }).ToListAsync(ct);
        var ids = top.Select(t => t.SongId).ToList();
        var since = now - TimeSpan.FromDays(8);
        var snapshots = (await db.ViewSnapshots.AsNoTracking().Where(v => ids.Contains(v.SongId) && v.CapturedAt >= since)
                .Select(v => new { v.SongId, v.CapturedAt, v.ViewCount }).ToListAsync(ct))
            .GroupBy(v => v.SongId)
            .ToDictionary(g => g.Key, g => g.OrderBy(v => v.CapturedAt).Select(v => (At: v.CapturedAt, Views: v.ViewCount)).ToList());
        var songs = await catalog.GetManyAsync(ids, ct);

        var weekAgo = now - Week;
        var recent = db.ViewSnapshots.AsNoTracking().Where(v => v.CapturedAt >= weekAgo).Select(v => (DateTime?)v.CapturedAt);
        var (min, max) = (await recent.MinAsync(ct), await recent.MaxAsync(ct));
        var span = min is { } a && max is { } b ? b - a : TimeSpan.Zero;
        var last = await LastRunAsync(ct);

        var entries = top.Where(t => songs.ContainsKey(t.SongId)).Select(t => new HotEntry(
            t.HotRank!.Value, t.HotRankPrev, t.ViewsLatest == 0 ? null : t.ViewsLatest, t.ViewsDelta7d,
            DailyDeltas(snapshots.GetValueOrDefault(t.SongId), now), songs[t.SongId])).ToList();
        return new HotChart(span >= MinHistory ? HotMode.Growth : HotMode.Views, Math.Round(span.TotalHours, 1), last?.At, entries);
    }

    /// <summary>Views gained on each of the last 7 days (oldest first), from the snapshot at or before each day boundary.</summary>
    internal static IReadOnlyList<long?> DailyDeltas(IReadOnlyList<(DateTime At, long Views)>? h, DateTime now)
    {
        var result = new long?[7];
        if (h is not { Count: >= 2 }) return result;
        long? ViewsAt(DateTime t)
        {
            long? views = null;
            foreach (var x in h)
            {
                if (x.At > t) break;
                views = x.Views;
            }
            return views;
        }
        for (var i = 0; i < 7; i++)
        {
            var end = now - TimeSpan.FromDays(6 - i);
            var start = end - TimeSpan.FromDays(1);
            if (ViewsAt(end) is { } e && ViewsAt(start) is { } s) result[i] = Math.Max(0, e - s);
        }
        return result;
    }

    private DateTime Now() => clock.GetUtcNow().UtcDateTime;
}
