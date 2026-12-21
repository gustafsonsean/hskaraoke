using System.Collections.Concurrent;
using System.Threading.RateLimiting;
using HSKaraoke.Core.Data;
using HSKaraoke.Core.Domain;
using HSKaraoke.Core.Import;
using HSKaraoke.Core.Queue;
using HSKaraoke.Core.Settings;
using HSKaraoke.Server.Security;
using Microsoft.EntityFrameworkCore;

namespace HSKaraoke.Server.Api;

internal sealed record YoutubeAddRequest(string VideoId, string? Nickname);

/// <summary>One YouTube search hit for the guest page; <see cref="SongId"/> is set when it is already in the library.</summary>
internal sealed record YoutubeHit(
    string VideoId, string Title, string? Channel, int? DurationSeconds, long? Views, string Thumbnail,
    int? SongId, bool Playable, bool Failed);

internal sealed record YoutubeAddResult(int SongId, bool Playable, bool Added);

/// <summary>
/// Guest "not in the library? search YouTube": runs yt-dlp searches (at most two at once, cached for a while)
/// and remembers what each search returned, so adding a hit doesn't need a second YouTube lookup.
/// </summary>
internal sealed class GuestYoutube(IYoutubeSearch search, IYoutubeLister lister, TimeProvider clock) : IDisposable
{
    public const int Results = 12;
    public const int MinQuery = 2, MaxQuery = 100;

    /// <summary>Longer videos are compilations or streams, not karaoke tracks.</summary>
    public static readonly TimeSpan MaxDuration = TimeSpan.FromMinutes(15);

    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(30);
    private readonly SemaphoreSlim _searches = new(2, 2);
    private readonly ConcurrentDictionary<string, (DateTimeOffset At, IReadOnlyList<ListedVideo> Videos)> _queries = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (DateTimeOffset At, ListedVideo Video)> _videos = new(StringComparer.Ordinal);

    /// <summary>Adds "karaoke" unless the guest already typed it, so YouTube favours sing-along versions.</summary>
    public static string QueryFor(string text)
    {
        var q = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return q.Contains("karaoke", StringComparison.OrdinalIgnoreCase) ? q : q + " karaoke";
    }

    /// <summary>Playable-looking hits only: no private, deleted, live or over-long videos.</summary>
    public static bool Suitable(ListedVideo v) =>
        !v.Unavailable && v.DurationSeconds is > 0 && v.DurationSeconds <= MaxDuration.TotalSeconds;

    public async Task<IReadOnlyList<ListedVideo>> SearchAsync(string text, CancellationToken ct)
    {
        var query = QueryFor(text);
        var now = clock.GetUtcNow();
        if (_queries.TryGetValue(query, out var hit) && now - hit.At < CacheFor) return hit.Videos;

        await _searches.WaitAsync(ct);
        try
        {
            var videos = (await search.SearchAsync(query, Results + 6, ct)).Where(Suitable).Take(Results).ToList();
            Prune(now);
            _queries[query] = (now, videos);
            foreach (var v in videos) _videos[v.Id] = (now, v);
            return videos;
        }
        finally { _searches.Release(); }
    }

    /// <summary>The video's details from a recent search, or from YouTube (a pasted link).</summary>
    public async Task<ListedVideo?> VideoAsync(string videoId, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (_videos.TryGetValue(videoId, out var hit) && now - hit.At < CacheFor) return hit.Video;
        if (!YoutubeUrls.TryParse(YoutubeUrls.VideoUrl(videoId), out var source)) return null;
        await _searches.WaitAsync(ct);
        try
        {
            var listing = await lister.ListAsync(source, ct);
            var video = listing.Videos.FirstOrDefault(v => v.Id == videoId);
            if (video is not null) _videos[videoId] = (now, video);
            return video;
        }
        finally { _searches.Release(); }
    }

    public void Dispose() => _searches.Dispose();

    private void Prune(DateTimeOffset now)
    {
        if (_queries.Count < 200 && _videos.Count < 2000) return;
        foreach (var (k, v) in _queries) if (now - v.At >= CacheFor) _queries.TryRemove(k, out _);
        foreach (var (k, v) in _videos) if (now - v.At >= CacheFor) _videos.TryRemove(k, out _);
    }
}

/// <summary>Guest YouTube search and add (<c>/api/youtube</c>). The host can turn it off in Settings.</summary>
internal static partial class YoutubeApi
{
    public const string SearchLimit = "youtube-search";
    public const string AddLimit = "youtube-add";

    public static IServiceCollection AddGuestYoutube(this IServiceCollection services)
    {
        services.AddSingleton<GuestYoutube>();
        // Each search runs yt-dlp for a few seconds; per phone (IP) limits keep one guest from hogging it.
        services.AddRateLimiter(o =>
        {
            o.AddPolicy(SearchLimit, http => RateLimitPartition.GetFixedWindowLimiter(
                http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1) }));
            o.AddPolicy(AddLimit, http => RateLimitPartition.GetFixedWindowLimiter(
                http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 6, Window = TimeSpan.FromMinutes(1) }));
        });
        return services;
    }

    public static void MapYoutubeApi(this IEndpointRouteBuilder app)
    {
        var yt = app.MapGroup("/api/youtube");

        yt.MapGet("/search", async (string? q, HttpContext http, GuestYoutube youtube, KaraokeDbContext db, SettingsStore settings,
            ILoggerFactory logs, CancellationToken ct) =>
        {
            if (await Disabled(http, settings, ct) is { } off) return off;
            var text = q?.Trim() ?? "";
            if (text.Length is < GuestYoutube.MinQuery or > GuestYoutube.MaxQuery)
                return Results.Problem($"Type {GuestYoutube.MinQuery} to {GuestYoutube.MaxQuery} characters.", statusCode: StatusCodes.Status400BadRequest);

            IReadOnlyList<ListedVideo> videos;
            try { videos = await youtube.SearchAsync(text, ct); }
            catch (InvalidOperationException ex)
            {
                SearchFailed(logs.CreateLogger(typeof(YoutubeApi)), ex.Message);
                return Results.Problem("YouTube search isn't working right now. Try again in a minute.", statusCode: StatusCodes.Status502BadGateway);
            }

            var ids = videos.Select(v => v.Id).ToList();
            var known = await db.Songs.AsNoTracking().Where(s => s.YoutubeVideoId != null && ids.Contains(s.YoutubeVideoId))
                .Select(s => new { s.YoutubeVideoId, s.Id, s.MediaStatus, s.IsEnabled }).ToListAsync(ct);
            return Results.Ok(videos.Select(v =>
            {
                var song = known.FirstOrDefault(k => k.YoutubeVideoId == v.Id);
                return new YoutubeHit(v.Id, v.Title, v.ChannelName, v.DurationSeconds, v.ViewCount, ImportService.ThumbnailFor(v.Id),
                    song?.Id, song is { MediaStatus: MediaStatus.Ready, IsEnabled: true },
                    song is not null && (song.MediaStatus is MediaStatus.Failed or MediaStatus.Missing || !song.IsEnabled));
            }));
        }).RequireRateLimiting(SearchLimit);

        yt.MapPost("/add", async (YoutubeAddRequest req, HttpContext http, GuestYoutube youtube, ImportService imports, KaraokeDbContext db,
            SettingsStore settings, CancellationToken ct) =>
        {
            if (await Disabled(http, settings, ct) is { } off) return off;
            var id = req.VideoId?.Trim();
            if (!YoutubeUrls.IsVideoId(id) && YoutubeUrls.TryParse(id, out var pasted) && pasted.Kind == ImportKind.SingleVideo)
                id = pasted.Id;   // a pasted link works too
            if (!YoutubeUrls.IsVideoId(id)) return Results.Problem("That isn't a YouTube video.", statusCode: StatusCodes.Status400BadRequest);

            var existing = await db.Songs.AsNoTracking().Where(s => s.YoutubeVideoId == id).Select(s => new { s.Id, s.MediaStatus, s.IsEnabled }).FirstOrDefaultAsync(ct);
            if (existing is not null)
            {
                if (existing.MediaStatus is MediaStatus.Failed or MediaStatus.Missing || !existing.IsEnabled)
                    return Results.Problem("That video is in the library but can't be played. Ask the host.", statusCode: StatusCodes.Status409Conflict);
                return Results.Ok(new YoutubeAddResult(existing.Id, existing.MediaStatus == MediaStatus.Ready, Added: false));
            }

            ListedVideo? video;
            try { video = await youtube.VideoAsync(id!, ct); }
            catch (InvalidOperationException) { video = null; }
            if (video is null) return Results.Problem("Couldn't find that video on YouTube.", statusCode: StatusCodes.Status404NotFound);
            if (!GuestYoutube.Suitable(video))
                return Results.Problem($"Only videos up to {GuestYoutube.MaxDuration.TotalMinutes:0} minutes that aren't private or live can be added.", statusCode: StatusCodes.Status400BadRequest);

            var nickname = req.Nickname?.Trim() is { Length: > 0 } n ? n[..Math.Min(n.Length, QueueService.MaxNicknameLength)] : null;
            var note = nickname is null ? "Added from a phone" : $"Added from a phone by {nickname}";
            var result = await imports.AddVideoAsync(video, note, ct);
            if (!result.Ok) return Results.Problem(result.Message ?? "The video could not be added.", statusCode: StatusCodes.Status400BadRequest);
            return Results.Json(new YoutubeAddResult(result.Value, Playable: false, Added: true), statusCode: StatusCodes.Status201Created);
        }).RequireRateLimiting(AddLimit);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "YouTube search failed: {Error}")]
    private static partial void SearchFailed(ILogger logger, string error);

    private static async Task<IResult?> Disabled(HttpContext http, SettingsStore settings, CancellationToken ct) =>
        AdminAuth.IsAdmin(http) || await settings.GetAsync(SettingKeys.GuestsCanAddYoutube, true, ct)
            ? null
            : Results.Problem("The host has turned off adding songs from YouTube.", statusCode: StatusCodes.Status403Forbidden);
}
