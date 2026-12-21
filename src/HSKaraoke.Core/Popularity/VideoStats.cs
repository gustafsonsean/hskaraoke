using System.Globalization;
using System.Net;
using System.Text.Json;
using HSKaraoke.Core.Import;
using HSKaraoke.Core.Media;

namespace HSKaraoke.Core.Popularity;

public sealed record VideoStats(long Views, long? Likes);

/// <summary>What one fetch returned, which source answered, and any problems worth showing the admin.</summary>
public sealed record VideoStatsResult(string Source, IReadOnlyDictionary<string, VideoStats> Stats, IReadOnlyList<string> Errors);

/// <summary>Current YouTube view counts for a set of videos. Faked in tests.</summary>
public interface IVideoStatsProvider
{
    /// <param name="videoIds">YouTube video ids.</param>
    /// <param name="apiKey">YouTube Data API key; null or empty uses yt-dlp instead.</param>
    /// <param name="ct">Cancellation.</param>
    Task<VideoStatsResult> FetchAsync(IReadOnlyList<string> videoIds, string? apiKey, CancellationToken ct);
}

/// <summary>
/// YouTube Data API v3 (<c>videos.list?part=statistics</c>, 50 ids = 1 quota unit) when a key is
/// configured; otherwise, or if the API refuses (bad key, quota), yt-dlp reads each video page.
/// </summary>
public sealed class VideoStatsProvider(HttpClient http, MediaToolPaths tools) : IVideoStatsProvider
{
    public const string ApiSource = "youtube-api";
    public const string YtDlpSource = "yt-dlp";
    private const int ApiBatch = 50;
    private const int YtDlpBatch = 25;

    public async Task<VideoStatsResult> FetchAsync(IReadOnlyList<string> videoIds, string? apiKey, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(videoIds);
        var ids = videoIds.Where(YoutubeUrls.IsVideoId).Distinct(StringComparer.Ordinal).ToList();
        var errors = new List<string>();
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            try
            {
                return new VideoStatsResult(ApiSource, await FetchApiAsync(ids, apiKey.Trim(), ct), errors);
            }
            catch (Exception ex) when (ex is YoutubeApiException or HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
            {
                errors.Add($"YouTube API: {ex.Message}; used yt-dlp instead");
            }
        }
        var stats = await FetchYtDlpAsync(ids, errors, ct);
        return new VideoStatsResult(YtDlpSource, stats, errors);
    }

    private async Task<Dictionary<string, VideoStats>> FetchApiAsync(List<string> ids, string key, CancellationToken ct)
    {
        var result = new Dictionary<string, VideoStats>(StringComparer.Ordinal);
        foreach (var batch in ids.Chunk(ApiBatch))
        {
            var url = new Uri("https://www.googleapis.com/youtube/v3/videos?part=statistics&maxResults=50"
                              + "&id=" + string.Join(',', batch) + "&key=" + Uri.EscapeDataString(key));
            using var response = await http.GetAsync(url, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode) throw new YoutubeApiException(YoutubeDataApi.ErrorReason(body, response.StatusCode));
            foreach (var (id, s) in YoutubeDataApi.ParseVideosList(body)) result[id] = s;
        }
        return result;
    }

    private async Task<Dictionary<string, VideoStats>> FetchYtDlpAsync(List<string> ids, List<string> errors, CancellationToken ct)
    {
        var result = new Dictionary<string, VideoStats>(StringComparer.Ordinal);
        foreach (var batch in ids.Chunk(YtDlpBatch))
        {
            var args = new List<string> { "--no-warnings", "--ignore-config", "--no-color", "--ignore-errors", "--skip-download", "--ignore-no-formats-error" };
            if (tools.Deno is not null) args.AddRange(["--js-runtimes", "deno:" + tools.Deno]);
            args.AddRange(["--print", "%(id)s %(view_count)s %(like_count)s", "--"]);
            args.AddRange(batch.Select(YoutubeUrls.VideoUrl));
            var run = await ProcessRunner.RunAsync(tools.YtDlp, args, TimeSpan.FromMinutes(15), ct);
            foreach (var (id, s) in YtDlpStatsParser.Parse(run.StdOut)) result[id] = s;
            if (run.ExitCode != 0 && ProcessRunner.LastError(run.StdErr) is { } err) errors.Add("yt-dlp: " + err);
        }
        return result;
    }
}

internal sealed class YoutubeApiException(string message) : Exception(message);

/// <summary>Parsers for the YouTube Data API responses.</summary>
public static class YoutubeDataApi
{
    /// <summary>Reads <c>items[].id</c> + <c>statistics.viewCount/likeCount</c> (counts are JSON strings).</summary>
    public static IEnumerable<(string Id, VideoStats Stats)> ParseVideosList(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("items", out var items)) yield break;
        foreach (var item in items.EnumerateArray())
        {
            var id = item.TryGetProperty("id", out var i) ? i.GetString() : null;
            if (id is null || !item.TryGetProperty("statistics", out var st)) continue;
            var views = Count(st, "viewCount");
            if (views is null) continue;
            yield return (id, new VideoStats(views.Value, Count(st, "likeCount")));
        }
    }

    /// <summary>"quotaExceeded", "API key not valid…" etc. from an error body, without echoing the request.</summary>
    public static string ErrorReason(string body, HttpStatusCode status)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var e))
            {
                var reason = e.TryGetProperty("errors", out var list) && list.GetArrayLength() > 0 && list[0].TryGetProperty("reason", out var r) ? r.GetString() : null;
                var message = e.TryGetProperty("message", out var m) ? m.GetString() : null;
                return ImportService.Truncate($"{(int)status} {reason} {message}".Trim(), 300)!;
            }
        }
        catch (JsonException) { /* not JSON */ }
        return $"HTTP {(int)status}";
    }

    private static long? Count(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n
        : e.TryGetProperty(name, out v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : null;
}

/// <summary>Parses lines of <c>--print "%(id)s %(view_count)s %(like_count)s"</c>; "NA" means unknown.</summary>
public static class YtDlpStatsParser
{
    public static IEnumerable<(string Id, VideoStats Stats)> Parse(string stdout)
    {
        foreach (var line in (stdout ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split(' ');
            if (parts.Length < 2 || !YoutubeUrls.IsVideoId(parts[0])) continue;
            if (!long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var views)) continue;
            long? likes = parts.Length > 2 && long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var l) ? l : null;
            yield return (parts[0], new VideoStats(views, likes));
        }
    }
}
