using System.Globalization;
using System.Text;
using HSKaraoke.Core.Data;
using HSKaraoke.Core.Domain;
using Microsoft.EntityFrameworkCore;

namespace HSKaraoke.Core.Search;

/// <summary>
/// Full-text search over native, romanized and English titles plus artist names, backed by the
/// SQLite FTS5 table <c>song_search</c> (trigram tokenizer, so substring search works for any
/// script, including Hangul, Kana and Han). The FTS rowid is the song id.
/// </summary>
public sealed class SearchIndex(KaraokeDbContext db)
{
    /// <summary>Created by the AddSearchIndex migration.</summary>
    public const string Table = "song_search";

    /// <summary>(Re)index one song, or remove it from the index if it no longer exists.</summary>
    public async Task ReindexSongAsync(int songId, CancellationToken ct = default)
    {
        var song = await db.Songs.AsNoTracking()
            .Include(s => s.Artists).ThenInclude(a => a.Artist)
            .SingleOrDefaultAsync(s => s.Id == songId, ct);

        await db.Database.ExecuteSqlAsync($"DELETE FROM song_search WHERE rowid = {songId}", ct);
        if (song is null) return;

        var artists = string.Join(" ", song.Artists
            .OrderBy(a => a.Role).ThenBy(a => a.Position)
            .SelectMany(a => new[] { a.Artist.NameNative, a.Artist.NameLatin })
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct());
        var compact = Compact($"{song.TitleLatin} {song.TitleEnglish} {song.TitleNative}");

        await db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO song_search(rowid, title_native, title_latin, title_english, artists, latin_compact)
            VALUES ({song.Id}, {song.TitleNative}, {song.TitleLatin}, {song.TitleEnglish}, {artists}, {compact})
            """, ct);
    }

    /// <summary>Drops and rebuilds the whole index from the songs table.</summary>
    public async Task RebuildAllAsync(CancellationToken ct = default)
    {
        await db.Database.ExecuteSqlRawAsync($"DELETE FROM {Table}", ct);
        var ids = await db.Songs.Select(s => s.Id).ToListAsync(ct);
        foreach (var id in ids) await ReindexSongAsync(id, ct);
    }

    /// <summary>
    /// Returns matching song ids, best first. Queries of 3+ characters use FTS ranking; shorter
    /// ones (common in Korean/Chinese, e.g. "사랑") fall back to a substring scan.
    /// "bam pyeonji" also matches "bampyeonji" and vice versa via the compact column.
    /// </summary>
    public async Task<IReadOnlyList<int>> SearchAsync(string query, int limit = 100, CancellationToken ct = default)
    {
        var q = Normalize(query);
        if (q.Length == 0) return [];
        var compact = Compact(q);

        if (new StringInfo(q).LengthInTextElements < 3)
        {
            var like = "%" + q.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            return await db.Database.SqlQuery<int>(
                $"""
                SELECT rowid AS Value FROM song_search
                WHERE title_native LIKE {like} ESCAPE '\' OR title_latin LIKE {like} ESCAPE '\'
                   OR title_english LIKE {like} ESCAPE '\' OR artists LIKE {like} ESCAPE '\'
                LIMIT {limit}
                """).ToListAsync(ct);
        }

        var match = Phrase(q);
        if (compact.Length >= 3 && compact != q) match += $" OR latin_compact:{Phrase(compact)}";

        return await db.Database.SqlQuery<int>(
            $"""
            SELECT rowid AS Value FROM song_search
            WHERE song_search MATCH {match}
            ORDER BY bm25(song_search, 4.0, 4.0, 3.0, 2.0, 1.0)
            LIMIT {limit}
            """).ToListAsync(ct);
    }

    private static string Phrase(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";

    internal static string Normalize(string s) =>
        string.Join(' ', s.Normalize(NormalizationForm.FormC)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>Letters and digits only, lower-cased: "Bam Pyeon-ji!" → "bampyeonji".</summary>
    internal static string Compact(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s.Normalize(NormalizationForm.FormC))
            if (char.IsLetterOrDigit(ch)) sb.Append(char.ToLowerInvariant(ch));
        return sb.ToString();
    }
}
