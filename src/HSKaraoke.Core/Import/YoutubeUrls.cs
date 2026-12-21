using System.Text.RegularExpressions;
using HSKaraoke.Core.Domain;

namespace HSKaraoke.Core.Import;

/// <summary>A recognised YouTube source: one video, a playlist or a channel's uploads.</summary>
/// <param name="Kind">What to list.</param>
/// <param name="Id">Video id, playlist id, channel id (UC…) or @handle.</param>
/// <param name="Url">Canonical URL handed to yt-dlp.</param>
public sealed record YoutubeSource(ImportKind Kind, string Id, string Url);

/// <summary>
/// Parses what an admin pastes into the import box: watch/short/embed/live/youtu.be/music links,
/// playlist links, channel links, or a bare video or playlist id. Only YouTube hosts are accepted,
/// so the URL handed to yt-dlp is always one we built.
/// </summary>
public static partial class YoutubeUrls
{
    private static readonly string[] Hosts = ["youtube.com", "www.youtube.com", "m.youtube.com", "music.youtube.com", "youtu.be", "www.youtube-nocookie.com", "youtube-nocookie.com"];

    public static bool IsVideoId(string? s) => s is not null && VideoIdRegex().IsMatch(s);

    public static bool IsPlaylistId(string? s) => s is not null && PlaylistIdRegex().IsMatch(s);

    public static string VideoUrl(string videoId) => $"https://www.youtube.com/watch?v={videoId}";

    public static string PlaylistUrl(string playlistId) => $"https://www.youtube.com/playlist?list={playlistId}";

    public static bool TryParse(string? input, out YoutubeSource source)
    {
        source = null!;
        var text = input?.Trim();
        if (string.IsNullOrEmpty(text)) return false;

        if (IsVideoId(text)) { source = Video(text); return true; }
        if (text.Length > 11 && IsPlaylistId(text) && PlaylistPrefixRegex().IsMatch(text)) { source = Playlist(text); return true; }

        if (!text.Contains("://", StringComparison.Ordinal)) text = "https://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return false;
        var host = uri.Host.ToLowerInvariant();
        if (!Hosts.Contains(host)) return false;

        var query = ParseQuery(uri.Query);
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);

        string? videoId = null;
        if (host == "youtu.be") videoId = segments.FirstOrDefault();
        else if (segments is ["watch", ..]) videoId = query.GetValueOrDefault("v");
        else if (segments is [("shorts" or "embed" or "live" or "v"), var id, ..]) videoId = id;

        var list = query.GetValueOrDefault("list");
        // Auto-generated mixes ("RD…") and the watch-later/liked pseudo-lists are endless or private: take the video.
        var usableList = IsPlaylistId(list) && !list!.StartsWith("RD", StringComparison.Ordinal) && list is not ("WL" or "LL");

        if (usableList && (segments is ["playlist", ..] || videoId is null || IsVideoId(videoId)))
        {
            source = Playlist(list!);
            return true;
        }
        if (IsVideoId(videoId)) { source = Video(videoId!); return true; }

        // Channels: /channel/UC…, /@handle (optionally followed by /videos etc.)
        if (segments is ["channel", var channelId, ..] && ChannelIdRegex().IsMatch(channelId))
        {
            source = new YoutubeSource(ImportKind.Channel, channelId, $"https://www.youtube.com/channel/{channelId}/videos");
            return true;
        }
        if (segments is [var handle, ..] && HandleRegex().IsMatch(handle))
        {
            source = new YoutubeSource(ImportKind.Channel, handle, $"https://www.youtube.com/{handle}/videos");
            return true;
        }
        return false;
    }

    private static YoutubeSource Video(string id) => new(ImportKind.SingleVideo, id, VideoUrl(id));

    private static YoutubeSource Playlist(string id) => new(ImportKind.Playlist, id, PlaylistUrl(id));

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0) continue;
            result.TryAdd(Uri.UnescapeDataString(part[..eq]), Uri.UnescapeDataString(part[(eq + 1)..]));
        }
        return result;
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{11}$")]
    private static partial Regex VideoIdRegex();

    [GeneratedRegex("^[A-Za-z0-9_-]{2,64}$")]
    private static partial Regex PlaylistIdRegex();

    /// <summary>Bare ids are only taken as playlists with a known prefix (PL, OL, UU, FL, …).</summary>
    [GeneratedRegex("^(PL|OL|UU|FL|LL|EL|UL|UM|PU)[A-Za-z0-9_-]+$")]
    private static partial Regex PlaylistPrefixRegex();

    [GeneratedRegex("^UC[A-Za-z0-9_-]{22}$")]
    private static partial Regex ChannelIdRegex();

    [GeneratedRegex(@"^@[\p{L}\p{N}._-]{1,100}$")]
    private static partial Regex HandleRegex();
}
