using System.Globalization;
using System.Text.Json;
using HSKaraoke.Core.Configuration;
using HSKaraoke.Core.Data;
using HSKaraoke.Core.Domain;
using HSKaraoke.Core.Import;
using HSKaraoke.Core.Library;
using HSKaraoke.Core.Queue;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace HSKaraoke.Core.Media;

/// <summary>Where one song is in the pipeline, for the admin dashboard.</summary>
public sealed record MediaProgress(int SongId, string Title, MediaStatus Stage, double? Percent);

/// <summary>
/// Takes one Pending song to Ready: download (yt-dlp) → probe (must have video and audio) →
/// loudness (EBU R128) → refresh duration/views from the info JSON. Failures are stored on the
/// song as <see cref="Song.MediaError"/>. No transcoding: mpv plays whatever YouTube serves.
/// </summary>
public sealed partial class MediaProcessor(
    KaraokeDbContext db,
    KaraokePaths paths,
    IMediaTools tools,
    IKaraokeEvents events,
    TimeProvider clock,
    ILogger<MediaProcessor> log)
{
    public const string YoutubeFolder = "youtube";

    public string InfoDir => Path.Combine(paths.DataDir, "import", "info");

    /// <summary>Songs interrupted mid-download by a restart go back to Pending.</summary>
    public Task<int> ResetInterruptedAsync(CancellationToken ct = default) =>
        db.Songs.Where(s => s.MediaStatus == MediaStatus.Downloading || s.MediaStatus == MediaStatus.Normalizing)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.MediaStatus, MediaStatus.Pending), ct);

    public async Task<IReadOnlyList<int>> NextPendingAsync(IReadOnlyCollection<int> exclude, int take, CancellationToken ct = default)
    {
        if (take <= 0) return [];
        var ex = exclude.ToList();
        return await db.Songs.AsNoTracking()
            .Where(s => s.MediaStatus == MediaStatus.Pending && s.YoutubeVideoId != null && !ex.Contains(s.Id))
            .OrderBy(s => s.Id).Select(s => s.Id).Take(take).ToListAsync(ct);
    }

    /// <summary>Marks a song for (re-)download. Returns false if it doesn't exist or has no YouTube id.</summary>
    public async Task<bool> RequeueAsync(int songId, CancellationToken ct = default)
    {
        var song = await db.Songs.SingleOrDefaultAsync(s => s.Id == songId, ct);
        if (song?.YoutubeVideoId is null) return false;
        song.MediaStatus = MediaStatus.Pending;
        song.MediaError = null;
        await db.SaveChangesAsync(ct);
        events.Publish(AdminEvents.LibraryChanged, new { songId });
        return true;
    }

    public async Task ProcessAsync(int songId, Action<MediaProgress> report, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(report);
        var song = await db.Songs.SingleOrDefaultAsync(s => s.Id == songId, ct);
        if (song is null || song.MediaStatus != MediaStatus.Pending || song.YoutubeVideoId is null) return;
        var videoId = song.YoutubeVideoId;
        var final = MediaStatus.Ready;

        try
        {
            await SetStageAsync(song, MediaStatus.Downloading, report, ct);
            var mediaDir = Path.Combine(paths.Media, YoutubeFolder);
            var lastReport = DateTime.MinValue;
            var download = await tools.DownloadAsync(videoId, mediaDir, InfoDir, pct =>
            {
                var now = clock.GetUtcNow().UtcDateTime;
                if (pct < 100 && now - lastReport < TimeSpan.FromSeconds(1)) return;
                lastReport = now;
                report(new MediaProgress(song.Id, song.TitleNative, MediaStatus.Downloading, Math.Round(pct, 1)));
            }, ct);

            await SetStageAsync(song, MediaStatus.Normalizing, report, ct);
            var probe = await tools.ProbeAsync(download.FilePath, ct);
            if (!probe.HasVideo || !probe.HasAudio)
                throw new InvalidOperationException($"downloaded file has no {(probe.HasVideo ? "audio" : "video")} stream");
            var lufs = await tools.MeasureLoudnessAsync(download.FilePath, ct);

            song.MediaPath = Path.GetRelativePath(paths.Media, download.FilePath).Replace('\\', '/');
            if (probe.DurationSeconds is { } d) song.DurationSeconds = (int)Math.Round(d);
            song.LoudnessLufs = lufs is { } l ? Math.Round(l, 1) : null;
            if (download.InfoJsonPath is not null) await ApplyInfoAsync(song, download.InfoJsonPath, ct);
            song.MediaStatus = MediaStatus.Ready;
            song.MediaError = null;
            await db.SaveChangesAsync(ct);
            Log.Ready(log, videoId, song.MediaPath, probe.VideoCodec, probe.Height, song.LoudnessLufs);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Shutting down: try again next start.
            db.ChangeTracker.Clear();
            await db.Songs.Where(s => s.Id == songId).ExecuteUpdateAsync(u => u.SetProperty(s => s.MediaStatus, MediaStatus.Pending), CancellationToken.None);
            throw;
        }
#pragma warning disable CA1031 // any tool failure is recorded on the song
        catch (Exception ex)
#pragma warning restore CA1031
        {
            final = MediaStatus.Failed;
            Log.Failed(log, ex, videoId);
            db.ChangeTracker.Clear();
            var error = ImportService.Truncate(ex.Message, 1000);
            await db.Songs.Where(s => s.Id == songId).ExecuteUpdateAsync(u => u
                .SetProperty(s => s.MediaStatus, MediaStatus.Failed)
                .SetProperty(s => s.MediaError, error), CancellationToken.None);
        }
        events.Publish(AdminEvents.LibraryChanged, new { songId });
        events.Publish(LibraryEvents.SongMedia, new { songId, ready = final == MediaStatus.Ready });
        report(new MediaProgress(songId, song.TitleNative, final, null));
    }

    private async Task SetStageAsync(Song song, MediaStatus stage, Action<MediaProgress> report, CancellationToken ct)
    {
        song.MediaStatus = stage;
        song.MediaError = null;
        await db.SaveChangesAsync(ct);
        report(new MediaProgress(song.Id, song.TitleNative, stage, stage == MediaStatus.Downloading ? 0 : null));
    }

    /// <summary>Takes duration/thumbnail/view count from yt-dlp's info JSON and records a view snapshot.</summary>
    private async Task ApplyInfoAsync(Song song, string infoPath, CancellationToken ct)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(await File.ReadAllBytesAsync(infoPath, ct));
        }
        catch (JsonException)
        {
            return;
        }
        using (doc)
        {
            var j = doc.RootElement;
            if (song.DurationSeconds is null && j.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number)
                song.DurationSeconds = (int)Math.Round(d.GetDouble());
            if (song.ReleaseYear is null && j.TryGetProperty("upload_date", out var ud) && ud.GetString() is { Length: >= 4 } date
                && int.TryParse(date[..4], NumberStyles.None, CultureInfo.InvariantCulture, out var year))
                song.ReleaseYear = year;
            if (j.TryGetProperty("view_count", out var vc) && vc.ValueKind == JsonValueKind.Number)
            {
                var now = clock.GetUtcNow().UtcDateTime;
                long? likes = j.TryGetProperty("like_count", out var lc) && lc.ValueKind == JsonValueKind.Number ? lc.GetInt64() : null;
                db.ViewSnapshots.Add(new ViewSnapshot { SongId = song.Id, CapturedAt = now, ViewCount = vc.GetInt64(), LikeCount = likes });
                var stats = await db.SongStats.FindAsync([song.Id], ct) ?? db.SongStats.Add(new SongStats { SongId = song.Id }).Entity;
                stats.ViewsLatest = vc.GetInt64();
                stats.ComputedAt = now;
            }
        }
    }

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Information, Message = "Media ready for {VideoId}: {Path} ({Codec} {Height}p, {Lufs} LUFS)")]
        public static partial void Ready(ILogger logger, string videoId, string path, string? codec, int? height, double? lufs);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Media processing failed for {VideoId}")]
        public static partial void Failed(ILogger logger, Exception ex, string videoId);
    }
}
