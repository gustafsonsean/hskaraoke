using System.Text.Json;

namespace HSKaraoke.Core.Import;

/// <summary>One video as seen in a playlist/channel listing (no download yet).</summary>
public sealed record ListedVideo(
    string Id,
    string Title,
    string? ChannelName,
    string? ChannelId,
    int? DurationSeconds,
    long? ViewCount,
    bool Unavailable);

/// <summary>What a listing returned: the source's own title/channel and its videos in order.</summary>
public sealed record Listing(string? Title, string? ChannelName, string? ChannelId, IReadOnlyList<ListedVideo> Videos);

/// <summary>Lists the videos behind a YouTube URL (yt-dlp in production, a fake in tests).</summary>
public interface IYoutubeLister
{
    Task<Listing> ListAsync(YoutubeSource source, CancellationToken ct);
}

/// <summary>Searches YouTube (yt-dlp "ytsearch" in production, a fake in tests).</summary>
public interface IYoutubeSearch
{
    Task<IReadOnlyList<ListedVideo>> SearchAsync(string query, int count, CancellationToken ct);
}

/// <summary>Reads the output of <c>yt-dlp -J --flat-playlist</c> (a playlist, or a single video's info).</summary>
public static class YtDlpListingParser
{
    public static Listing Parse(JsonElement root)
    {
        if (!root.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Array)
        {
            var single = Video(root);
            return new Listing(single?.Title, single?.ChannelName, single?.ChannelId, single is null ? [] : [single]);
        }

        var videos = new List<ListedVideo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in entries.EnumerateArray())
        {
            // Channel listings nest tabs as playlists; flatten one level.
            if (e.TryGetProperty("entries", out var nested) && nested.ValueKind == JsonValueKind.Array)
            {
                foreach (var n in nested.EnumerateArray())
                    if (Video(n) is { } nv && seen.Add(nv.Id)) videos.Add(nv);
                continue;
            }
            if (Video(e) is { } v && seen.Add(v.Id)) videos.Add(v);
        }
        return new Listing(Str(root, "title"), Str(root, "channel") ?? Str(root, "uploader"), Str(root, "channel_id"), videos);
    }

    private static ListedVideo? Video(JsonElement e)
    {
        var id = Str(e, "id");
        if (!YoutubeUrls.IsVideoId(id)) return null;
        var title = Str(e, "title") ?? id!;
        var availability = Str(e, "availability");
        var unavailable = title is "[Private video]" or "[Deleted video]"
                          || availability is "private" or "premium_only" or "subscriber_only" or "needs_auth";
        return new ListedVideo(
            id!,
            title,
            Str(e, "channel") ?? Str(e, "uploader"),
            Str(e, "channel_id"),
            e.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number ? (int)Math.Round(d.GetDouble()) : null,
            e.TryGetProperty("view_count", out var vc) && vc.ValueKind == JsonValueKind.Number ? vc.GetInt64() : null,
            unavailable);
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
