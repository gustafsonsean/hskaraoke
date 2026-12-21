using HSKaraoke.Core.Data;
using HSKaraoke.Core.Domain;
using HSKaraoke.Core.Search;
using Microsoft.EntityFrameworkCore;

namespace HSKaraoke.Core.Library;

public sealed record ArtistCredit(int Id, string NameNative, string? NameLatin, ArtistRole Role);

/// <summary>What the guest UI and the player need to show a song.</summary>
public sealed record SongSummary(
    int Id,
    string TitleNative,
    string? TitleLatin,
    string? TitleEnglish,
    string? Language,
    string? Provider,
    string? Genre,
    int? DurationSeconds,
    string? ThumbnailUrl,
    bool Playable,
    IReadOnlyList<ArtistCredit> Artists,
    int Plays,
    int Reserves,
    long? YoutubeViews);

public enum SongSort
{
    /// <summary>Search relevance when there is a query, otherwise <see cref="Popular"/>.</summary>
    Default,
    Popular,
    Title,
    Artist,
    New,
}

public sealed record SongQuery
{
    public string? Text { get; init; }
    public string? Genre { get; init; }
    public string? Language { get; init; }
    public string? Provider { get; init; }
    public int? ArtistId { get; init; }
    public SongSort Sort { get; init; }
    public int Limit { get; init; } = 250;
}

public sealed record Facet(string Value, int Count);

public sealed record CatalogFacets(IReadOnlyList<Facet> Genres, IReadOnlyList<Facet> Languages, IReadOnlyList<Facet> Providers);

public sealed record ArtistPage(int Id, string NameNative, string? NameLatin, IReadOnlyList<SongSummary> Songs);

/// <summary>Read-side queries over the enabled library.</summary>
public sealed class SongCatalog(KaraokeDbContext db, SearchIndex search)
{
    public const int MaxLimit = 500;

    public async Task<IReadOnlyList<SongSummary>> ListAsync(SongQuery query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var limit = Math.Clamp(query.Limit, 1, MaxLimit);
        // Failed or missing downloads would only show as "not ready" forever, so guests don't see them.
        var songs = db.Songs.AsNoTracking().Where(s => s.IsEnabled && s.MediaStatus != MediaStatus.Failed && s.MediaStatus != MediaStatus.Missing);

        IReadOnlyList<int>? ranked = null;
        if (!string.IsNullOrWhiteSpace(query.Text))
        {
            ranked = await search.SearchAsync(query.Text, MaxLimit, ct);
            if (ranked.Count == 0) return [];
            songs = songs.Where(s => ranked.Contains(s.Id));
        }
        if (!string.IsNullOrWhiteSpace(query.Genre)) songs = songs.Where(s => s.Genre == query.Genre);
        if (!string.IsNullOrWhiteSpace(query.Language)) songs = songs.Where(s => s.Language == query.Language);
        if (!string.IsNullOrWhiteSpace(query.Provider)) songs = songs.Where(s => s.Provider != null && s.Provider.Name == query.Provider);
        if (query.ArtistId is { } artistId) songs = songs.Where(s => s.Artists.Any(a => a.ArtistId == artistId));

        var sort = query.Sort == SongSort.Default && ranked is null ? SongSort.Popular : query.Sort;
        songs = sort switch
        {
            SongSort.Popular => songs
                .OrderByDescending(s => db.PlayHistory.Count(p => p.SongId == s.Id && p.Completed))
                .ThenByDescending(s => db.QueueEntries.Count(e => e.SongId == s.Id))
                .ThenByDescending(s => s.Stats != null ? s.Stats.ViewsLatest : 0)
                .ThenBy(s => s.TitleLatin ?? s.TitleNative),
            SongSort.Title => songs.OrderBy(s => s.TitleLatin ?? s.TitleNative).ThenBy(s => s.Id),
            SongSort.Artist => songs
                .OrderBy(s => s.Artists.Where(a => a.Role == ArtistRole.Primary).OrderBy(a => a.Position)
                    .Select(a => a.Artist.NameLatin ?? a.Artist.NameNative).FirstOrDefault())
                .ThenBy(s => s.TitleLatin ?? s.TitleNative),
            SongSort.New => songs.OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id),
            _ => songs,
        };

        var result = await ProjectAsync(songs.Take(limit), ct);
        if (sort == SongSort.Default && ranked is not null)
        {
            var order = ranked.Select((id, i) => (id, i)).ToDictionary(x => x.id, x => x.i);
            result = [.. result.OrderBy(s => order[s.Id])];
        }
        return result;
    }

    public async Task<SongSummary?> GetAsync(int id, CancellationToken ct = default) =>
        (await ProjectAsync(db.Songs.AsNoTracking().Where(s => s.Id == id), ct)).FirstOrDefault();

    public async Task<IReadOnlyDictionary<int, SongSummary>> GetManyAsync(IEnumerable<int> ids, CancellationToken ct = default)
    {
        var set = ids.Distinct().ToList();
        return (await ProjectAsync(db.Songs.AsNoTracking().Where(s => set.Contains(s.Id)), ct)).ToDictionary(s => s.Id);
    }

    public async Task<CatalogFacets> FacetsAsync(CancellationToken ct = default)
    {
        var enabled = db.Songs.AsNoTracking().Where(s => s.IsEnabled && s.MediaStatus != MediaStatus.Failed && s.MediaStatus != MediaStatus.Missing);
        var genres = await enabled.Where(s => s.Genre != null).GroupBy(s => s.Genre!)
            .Select(g => new Facet(g.Key, g.Count())).ToListAsync(ct);
        var languages = await enabled.Where(s => s.Language != null).GroupBy(s => s.Language!)
            .Select(g => new Facet(g.Key, g.Count())).ToListAsync(ct);
        var providers = await enabled.Where(s => s.Provider != null).GroupBy(s => s.Provider!.Name)
            .Select(g => new Facet(g.Key, g.Count())).ToListAsync(ct);
        static List<Facet> Sorted(List<Facet> f) => [.. f.OrderByDescending(x => x.Count).ThenBy(x => x.Value, StringComparer.Ordinal)];
        return new CatalogFacets(Sorted(genres), Sorted(languages), Sorted(providers));
    }

    public async Task<ArtistPage?> GetArtistAsync(int id, CancellationToken ct = default)
    {
        var artist = await db.Artists.AsNoTracking().SingleOrDefaultAsync(a => a.Id == id, ct);
        if (artist is null) return null;
        var songs = await ListAsync(new SongQuery { ArtistId = id, Sort = SongSort.Popular, Limit = MaxLimit }, ct);
        return new ArtistPage(artist.Id, artist.NameNative, artist.NameLatin, songs);
    }

    private async Task<List<SongSummary>> ProjectAsync(IQueryable<Song> songs, CancellationToken ct)
    {
        var rows = await songs.Select(s => new
        {
            s.Id,
            s.TitleNative,
            s.TitleLatin,
            s.TitleEnglish,
            s.Language,
            Provider = s.Provider != null ? s.Provider.Name : null,
            s.Genre,
            s.DurationSeconds,
            s.ThumbnailUrl,
            Playable = s.MediaStatus == MediaStatus.Ready && s.IsEnabled,
            Artists = s.Artists.Select(a => new { a.ArtistId, a.Artist.NameNative, a.Artist.NameLatin, a.Role, a.Position }).ToList(),
            Plays = db.PlayHistory.Count(p => p.SongId == s.Id && p.Completed),
            Reserves = db.QueueEntries.Count(e => e.SongId == s.Id),
            Views = s.Stats != null ? (long?)s.Stats.ViewsLatest : null,
        }).ToListAsync(ct);

        return [.. rows.Select(r => new SongSummary(
            r.Id, r.TitleNative, r.TitleLatin, r.TitleEnglish, r.Language, r.Provider, r.Genre, r.DurationSeconds, r.ThumbnailUrl,
            r.Playable,
            [.. r.Artists.OrderBy(a => a.Role == ArtistRole.Primary ? 0 : 1).ThenBy(a => a.Position)
                .Select(a => new ArtistCredit(a.ArtistId, a.NameNative, a.NameLatin, a.Role))],
            r.Plays, r.Reserves, r.Views))];
    }
}
