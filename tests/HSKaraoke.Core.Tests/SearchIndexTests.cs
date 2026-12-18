using HSKaraoke.Core.Domain;
using HSKaraoke.Core.Search;

namespace HSKaraoke.Core.Tests;

public class SearchIndexTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Library: a Korean song with romanized + English titles, and two English songs.</summary>
    private static async Task<(TestDatabase Db, int Korean, int Bowie, int Hello)> SeedAsync()
    {
        var t = await TestDatabase.CreateAsync();
        await using var db = t.NewContext();

        var korean = new Song { TitleNative = "밤편지", TitleLatin = "Bam Pyeonji", TitleEnglish = "Through the Night", Language = "ko" };
        korean.Artists.Add(new SongArtist { Artist = new Artist { NameNative = "아이유", NameLatin = "IU" }, Role = ArtistRole.Primary });

        var bowie = new Song { TitleNative = "Under Pressure", Language = "en" };
        bowie.Artists.Add(new SongArtist { Artist = new Artist { NameNative = "Queen" }, Role = ArtistRole.Primary });
        bowie.Artists.Add(new SongArtist { Artist = new Artist { NameNative = "David Bowie" }, Role = ArtistRole.Featured });

        var hello = new Song { TitleNative = "Hello", Language = "en" };
        hello.Artists.Add(new SongArtist { Artist = new Artist { NameNative = "Adele" }, Role = ArtistRole.Primary });

        db.Songs.AddRange(korean, bowie, hello);
        await db.SaveChangesAsync(Ct);
        await new SearchIndex(db).RebuildAllAsync(Ct);
        return (t, korean.Id, bowie.Id, hello.Id);
    }

    [Theory]
    [InlineData("밤편지")]            // native, exact
    [InlineData("편지")]              // native, 2 characters → substring fallback
    [InlineData("bam pyeonji")]       // romanized
    [InlineData("BAM PYEON")]         // case-insensitive prefix
    [InlineData("bampyeonji")]        // romanized without the space
    [InlineData("through the night")] // English title
    [InlineData("아이유")]            // artist, native
    [InlineData("IU")]                // artist, latin, 2 characters
    public async Task Finds_korean_song_by_any_form(string query)
    {
        var (t, korean, _, _) = await SeedAsync();
        await using var _t = t;
        await using var db = t.NewContext();

        var ids = await new SearchIndex(db).SearchAsync(query, ct: Ct);

        Assert.Equal([korean], ids);
    }

    [Fact]
    public async Task Featured_artist_finds_the_song()
    {
        var (t, _, bowie, _) = await SeedAsync();
        await using var _t = t;
        await using var db = t.NewContext();

        Assert.Equal([bowie], await new SearchIndex(db).SearchAsync("bowie", ct: Ct));
    }

    [Fact]
    public async Task Title_match_ranks_above_artist_match()
    {
        var (t, _, _, hello) = await SeedAsync();
        await using var _t = t;
        await using var db = t.NewContext();
        var other = new Song { TitleNative = "Someone Like You" };
        other.Artists.Add(new SongArtist { Artist = new Artist { NameNative = "Hello Kitty Band" }, Role = ArtistRole.Primary });
        db.Songs.Add(other);
        await db.SaveChangesAsync(Ct);
        var index = new SearchIndex(db);
        await index.ReindexSongAsync(other.Id, Ct);

        var ids = await index.SearchAsync("hello", ct: Ct);

        Assert.Equal(hello, ids[0]);
        Assert.Contains(other.Id, ids);
    }

    [Fact]
    public async Task Reindex_reflects_edits_and_deletes()
    {
        var (t, korean, _, _) = await SeedAsync();
        await using var _t = t;
        await using var db = t.NewContext();
        var index = new SearchIndex(db);

        var song = await db.Songs.FindAsync([korean], Ct);
        song!.TitleEnglish = "Night Letter";
        await db.SaveChangesAsync(Ct);
        await index.ReindexSongAsync(korean, Ct);
        Assert.Empty(await index.SearchAsync("through the night", ct: Ct));
        Assert.Equal([korean], await index.SearchAsync("night letter", ct: Ct));

        db.Songs.Remove(song);
        await db.SaveChangesAsync(Ct);
        await index.ReindexSongAsync(korean, Ct);
        Assert.Empty(await index.SearchAsync("밤편지", ct: Ct));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\"")]               // FTS syntax characters must not throw
    [InlineData("a OR b NOT c")]
    [InlineData("100%_")]
    public async Task Odd_queries_do_not_throw(string query)
    {
        var (t, _, _, _) = await SeedAsync();
        await using var _t = t;
        await using var db = t.NewContext();
        _ = await new SearchIndex(db).SearchAsync(query, ct: Ct);
    }

    [Theory]
    [InlineData("Bam Pyeon-ji!", "bampyeonji")]
    [InlineData("밤 편지", "밤편지")]
    public void Compact_keeps_letters_and_digits_only(string input, string expected) =>
        Assert.Equal(expected, SearchIndex.Compact(input));
}
