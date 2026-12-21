using System.Text.RegularExpressions;
using HSKaraoke.Core.Configuration;
using HSKaraoke.Core.Data;
using HSKaraoke.Core.Domain;
using HSKaraoke.Core.Import;
using HSKaraoke.Core.Queue;
using HSKaraoke.Core.Search;
using Microsoft.EntityFrameworkCore;

namespace HSKaraoke.Core.Library;

/// <summary>One row of the admin library: every song, including disabled and not-yet-downloaded ones.</summary>
public sealed record AdminSongRow(
    int Id,
    string TitleNative,
    string? TitleLatin,
    string? TitleEnglish,
    string? Language,
    string? Genre,
    int? ReleaseYear,
    int? ProviderId,
    string? Provider,
    string? YoutubeVideoId,
    string? YoutubeTitleRaw,
    int? DurationSeconds,
    string? ThumbnailUrl,
    MediaStatus MediaStatus,
    string? MediaError,
    double? LoudnessLufs,
    MetadataStatus MetadataStatus,
    bool IsEnabled,
    IReadOnlyList<DraftArtist> Artists,
    DateTime CreatedAt);

public sealed record AdminSongQuery
{
    public string? Text { get; init; }
    public MediaStatus? MediaStatus { get; init; }
    public MetadataStatus? MetadataStatus { get; init; }
    public bool? Enabled { get; init; }
    public int? ProviderId { get; init; }
    public int Limit { get; init; } = 500;
}

/// <summary>Full replacement of a song's editable metadata from the admin edit dialog.</summary>
public sealed record SongEdit(
    string TitleNative,
    string? TitleLatin,
    string? TitleEnglish,
    string? Language,
    string? Genre,
    int? ReleaseYear,
    int? ProviderId,
    bool IsEnabled,
    IReadOnlyList<DraftArtist> Artists);

public sealed record ProviderRow(int Id, string Name, string? YoutubeChannelId, string? TitlePattern, string? DefaultLanguage, int Songs);

/// <summary>Live-update events about the library that guests receive too.</summary>
public static class LibraryEvents
{
    /// <summary>A song finished the media pipeline: <c>{ songId, ready }</c> (ready false = download failed).</summary>
    public const string SongMedia = "song-media";
}

public enum SongDeleteResult
{
    Deleted,
    NotFound,
    /// <summary>It is on the TV right now.</summary>
    Playing,
    /// <summary>The pipeline is working on it; deleting now would leave its file behind.</summary>
    Busy,
}

/// <summary>Admin-side reads and edits of the library.</summary>
public sealed partial class LibraryEditor(KaraokeDbContext db, SearchIndex search, IKaraokeEvents events, KaraokePaths paths)
{
    public const int MaxLimit = 2000;

    /// <summary>
    /// Removes a song for good: its queue entries, play history, view history, search entry, downloaded file
    /// and info JSON. Artists left without songs are removed too. Refused while it plays or downloads.
    /// </summary>
    public async Task<SongDeleteResult> DeleteAsync(int id, CancellationToken ct = default)
    {
        var song = await db.Songs.SingleOrDefaultAsync(s => s.Id == id, ct);
        if (song is null) return SongDeleteResult.NotFound;
        if (song.MediaStatus is MediaStatus.Downloading or MediaStatus.Normalizing) return SongDeleteResult.Busy;
        if (await db.QueueEntries.AnyAsync(q => q.SongId == id && q.Status == QueueStatus.Playing, ct)) return SongDeleteResult.Playing;

        var queued = await db.QueueEntries.AnyAsync(q => q.SongId == id && q.Status == QueueStatus.Queued, ct);
        db.Songs.Remove(song);   // queue entries, history, snapshots, stats and artist links cascade
        await db.SaveChangesAsync(ct);
        await search.ReindexSongAsync(id, ct);   // the song is gone, so this removes its search row
        await db.Artists.Where(a => !a.Songs.Any()).ExecuteDeleteAsync(ct);
        DeleteFiles(song);

        events.Publish(AdminEvents.LibraryChanged, new { songId = id, deleted = true });
        if (queued) events.Publish(QueueEvents.Removed, new { songId = id, reason = "deleted" });
        return SongDeleteResult.Deleted;
    }

    /// <summary>Deletes every song whose download failed. Returns how many were removed.</summary>
    public async Task<int> DeleteFailedAsync(CancellationToken ct = default)
    {
        var ids = await db.Songs.AsNoTracking().Where(s => s.MediaStatus == MediaStatus.Failed).Select(s => s.Id).ToListAsync(ct);
        var removed = 0;
        foreach (var id in ids)
        {
            db.ChangeTracker.Clear();
            if (await DeleteAsync(id, ct) == SongDeleteResult.Deleted) removed++;
        }
        return removed;
    }

    /// <summary>Best effort: a file that can't be deleted now is only wasted space.</summary>
    private void DeleteFiles(Song song)
    {
        var root = Path.GetFullPath(paths.Media);
        var candidates = new List<string>();
        if (song.MediaPath is { } media)
        {
            var full = Path.GetFullPath(Path.Combine(root, media));
            if (full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) candidates.Add(full);
        }
        if (song.YoutubeVideoId is { } vid && YoutubeUrls.IsVideoId(vid))
            candidates.Add(Path.Combine(paths.DataDir, "import", "info", vid + ".info.json"));
        foreach (var file in candidates)
        {
            try { File.Delete(file); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public async Task<IReadOnlyList<AdminSongRow>> ListAsync(AdminSongQuery query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var songs = Rows();
        IReadOnlyList<int>? ranked = null;
        if (!string.IsNullOrWhiteSpace(query.Text))
        {
            ranked = await search.SearchAsync(query.Text, MaxLimit, ct);
            var ids = ranked.ToList();
            songs = songs.Where(s => ids.Contains(s.Id));
        }
        if (query.MediaStatus is { } ms) songs = songs.Where(s => s.MediaStatus == ms);
        if (query.MetadataStatus is { } md) songs = songs.Where(s => s.MetadataStatus == md);
        if (query.Enabled is { } en) songs = songs.Where(s => s.IsEnabled == en);
        if (query.ProviderId is { } pid) songs = songs.Where(s => s.ProviderId == pid);

        var list = await songs.OrderByDescending(s => s.Id).Take(Math.Clamp(query.Limit, 1, MaxLimit)).ToListAsync(ct);
        if (ranked is not null)
        {
            var order = ranked.Select((id, i) => (id, i)).ToDictionary(x => x.id, x => x.i);
            list = [.. list.OrderBy(s => order.GetValueOrDefault(s.Id, int.MaxValue))];
        }
        return [.. list.Select(ToRow)];
    }

    public async Task<AdminSongRow?> GetAsync(int id, CancellationToken ct = default) =>
        await Rows().Where(s => s.Id == id).FirstOrDefaultAsync(ct) is { } s ? ToRow(s) : null;

    /// <returns>The updated row, or an error message (null row and message when not found).</returns>
    public Task<(AdminSongRow? Song, string? Error)> UpdateAsync(int id, SongEdit edit, CancellationToken ct = default) =>
        UpdateAsync(id, edit, notify: true, ct);

    /// <param name="notify">False for bulk updates, which publish one event at the end.</param>
    public async Task<(AdminSongRow? Song, string? Error)> UpdateAsync(int id, SongEdit edit, bool notify, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(edit);
        if (Validate(edit) is { } invalid) return (null, invalid);
        var artists = (edit.Artists ?? []).Where(a => !string.IsNullOrWhiteSpace(a.NameNative)).ToList();

        var song = await db.Songs.Include(s => s.Artists).ThenInclude(a => a.Artist).SingleOrDefaultAsync(s => s.Id == id, ct);
        if (song is null) return (null, null);
        if (edit.ProviderId is { } pid && !await db.Providers.AnyAsync(p => p.Id == pid, ct)) return (null, "unknown provider");

        song.TitleNative = edit.TitleNative.Trim()[..Math.Min(edit.TitleNative.Trim().Length, 500)];
        song.TitleLatin = Clean(edit.TitleLatin, 500);
        song.TitleEnglish = Clean(edit.TitleEnglish, 500);
        song.Language = Clean(edit.Language, 20);
        song.Genre = Clean(edit.Genre, 100);
        song.ReleaseYear = edit.ReleaseYear;
        song.ProviderId = edit.ProviderId;
        song.IsEnabled = edit.IsEnabled;
        song.MetadataStatus = MetadataStatus.Verified;
        await ArtistCredits.ApplyAsync(db, song, artists, authoritative: true, ct);
        await db.SaveChangesAsync(ct);
        await RemoveOrphanArtistsAsync(ct);
        await search.ReindexSongAsync(id, ct);
        if (notify) events.Publish(AdminEvents.LibraryChanged, new { songId = id });
        return (await GetAsync(id, ct), null);
    }

    /// <returns>Why the edit can't be saved, or null when it is fine (the provider is checked on save).</returns>
    public static string? Validate(SongEdit edit)
    {
        ArgumentNullException.ThrowIfNull(edit);
        if (string.IsNullOrWhiteSpace(edit.TitleNative)) return "title is required";
        if (edit.ReleaseYear is < 1900 or > 2100) return "release year must be between 1900 and 2100";
        var artists = (edit.Artists ?? []).Where(a => !string.IsNullOrWhiteSpace(a.NameNative)).ToList();
        if (artists.Count > 20 || artists.Any(a => a.NameNative.Trim().Length > 300)) return "at most 20 artists of up to 300 characters";
        if (edit.Language is { Length: > 0 } lang && !LanguageTag().IsMatch(lang.Trim())) return "language must be a tag like en, ko or zh-Hans";
        return null;
    }

    public async Task<IReadOnlyList<ProviderRow>> ProvidersAsync(CancellationToken ct = default) =>
        await db.Providers.AsNoTracking().OrderBy(p => p.Name)
            .Select(p => new ProviderRow(p.Id, p.Name, p.YoutubeChannelId, p.TitlePattern, p.DefaultLanguage, p.Songs.Count))
            .ToListAsync(ct);

    public async Task<IReadOnlyDictionary<MediaStatus, int>> MediaCountsAsync(CancellationToken ct = default) =>
        (await db.Songs.AsNoTracking().GroupBy(s => s.MediaStatus).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct))
        .ToDictionary(x => x.Key, x => x.Count);

    private async Task RemoveOrphanArtistsAsync(CancellationToken ct) =>
        await db.Artists.Where(a => !db.SongArtists.Any(sa => sa.ArtistId == a.Id)).ExecuteDeleteAsync(ct);

    private IQueryable<Song> Rows() =>
        db.Songs.AsNoTracking().Include(s => s.Provider).Include(s => s.Artists).ThenInclude(a => a.Artist).AsSplitQuery();

    private static AdminSongRow ToRow(Song s) => new(
        s.Id, s.TitleNative, s.TitleLatin, s.TitleEnglish, s.Language, s.Genre, s.ReleaseYear,
        s.ProviderId, s.Provider?.Name, s.YoutubeVideoId, s.YoutubeTitleRaw, s.DurationSeconds, s.ThumbnailUrl,
        s.MediaStatus, s.MediaError, s.LoudnessLufs, s.MetadataStatus, s.IsEnabled,
        [.. s.Artists.OrderBy(a => a.Role).ThenBy(a => a.Position).Select(a => new DraftArtist(a.Artist.NameNative, a.Artist.NameLatin, a.Role))],
        s.CreatedAt);

    private static string? Clean(string? s, int max) =>
        string.IsNullOrWhiteSpace(s) ? null : s.Trim() is var t && t.Length > max ? t[..max] : s.Trim();

    [GeneratedRegex("^[A-Za-z]{2,3}(-[A-Za-z0-9]{2,8})*$")]
    private static partial Regex LanguageTag();
}

/// <summary>Replaces a song's artist credits, reusing artists by native name.</summary>
internal static class ArtistCredits
{
    /// <param name="db">Context the song is tracked in.</param>
    /// <param name="song">Song whose credits are replaced.</param>
    /// <param name="artists">New credits in order.</param>
    /// <param name="authoritative">
    /// True when a human typed these names: a given Latin name replaces the artist's existing one.
    /// Otherwise (parser output) it only fills in a missing Latin name.
    /// </param>
    /// <param name="ct">Cancellation.</param>
    public static async Task ApplyAsync(KaraokeDbContext db, Song song, IEnumerable<DraftArtist> artists, bool authoritative, CancellationToken ct)
    {
        song.Artists.Clear();
        var position = new Dictionary<ArtistRole, int>();
        foreach (var a in artists)
        {
            var native = a.NameNative?.Trim() ?? "";
            if (native.Length == 0) continue;
            var latin = string.IsNullOrWhiteSpace(a.NameLatin) ? null : a.NameLatin.Trim();
            var artist = db.Artists.Local.FirstOrDefault(x => x.NameNative == native)
                         ?? await db.Artists.SingleOrDefaultAsync(x => x.NameNative == native, ct)
                         ?? db.Artists.Add(new Artist { NameNative = native }).Entity;
            if (authoritative && latin is not null) artist.NameLatin = latin;
            else artist.NameLatin ??= latin;
            if (song.Artists.Any(sa => sa.Artist == artist && sa.Role == a.Role)) continue;
            var pos = position.GetValueOrDefault(a.Role);
            position[a.Role] = pos + 1;
            song.Artists.Add(new SongArtist { Artist = artist, Role = a.Role, Position = pos });
        }
    }
}
