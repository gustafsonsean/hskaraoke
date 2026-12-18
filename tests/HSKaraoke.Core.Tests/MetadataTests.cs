using HSKaraoke.Core.Domain;
using HSKaraoke.Core.Metadata;

namespace HSKaraoke.Core.Tests;

public class HangulRomanizerTests
{
    [Theory]
    [InlineData("밤편지", "bampyeonji")]
    [InlineData("달리기", "dalligi")]          // ㄹ+ㄹ → ll
    [InlineData("그날이오면", "geunariomyeon")] // liaison: 날이 → nari
    [InlineData("영원해", "yeongwonhae")]       // ㅇ final never moves
    [InlineData("숨", "sum")]
    [InlineData("너인데", "neoinde")]
    [InlineData("그런날", "geureonnal")]
    [InlineData("아이유", "aiyu")]
    [InlineData("안유진", "anyujin")]
    [InlineData("좋아", "joa")]                // ㅎ final before ㅇ drops
    [InlineData("사랑해 love", "saranghae love")] // non-Hangul passes through
    public void Romanizes(string input, string expected) =>
        Assert.Equal(expected, HangulRomanizer.Romanize(input));

    [Fact]
    public void Title_case_capitalises_each_word() =>
        Assert.Equal("Geunari Omyeon", HangulRomanizer.RomanizeTitle("그날이 오면"));
}

public class TitleParserTests
{
    private static readonly string Tj = TitleParser.PatternFor("TJ Karaoke");

    [Fact]
    public void TJ_title_with_ost_source_and_four_singers()
    {
        var p = TitleParser.Parse("[TJ노래방] 달리기(언젠가는슬기로울전공의생활OST) - 고윤정,신시아,강유석,한예지 / TJ Karaoke", Tj);

        Assert.Equal("달리기", p.TitleNative);
        Assert.Equal("Dalligi", p.TitleLatin);
        Assert.Equal("언젠가는슬기로울전공의생활OST", p.Source);
        Assert.True(p.IsOst);
        Assert.Equal("ko", p.Language);
        Assert.Equal(["고윤정", "신시아", "강유석", "한예지"], p.Artists.Select(a => a.NameNative));
        Assert.All(p.Artists, a => Assert.Equal(ArtistRole.Primary, a.Role));
        Assert.Equal("Goyunjeong", p.Artists[0].NameLatin);
        Assert.False(p.NeedsReview);
    }

    [Fact]
    public void TJ_alias_in_title_is_separated_from_source()
    {
        var p = TitleParser.Parse("[TJ노래방] 언젠가눈부시게빛날테니(언눈빛)(언젠가는슬기로울전공의생활OST) - 미도와파라솔 / TJ Karaoke", Tj);
        Assert.Equal("언젠가눈부시게빛날테니", p.TitleNative);
        Assert.Equal("언눈빛", p.Alias);
        Assert.Equal("언젠가는슬기로울전공의생활OST", p.Source);
        Assert.Equal("미도와파라솔", Assert.Single(p.Artists).NameNative);
    }

    [Fact]
    public void Latin_alias_in_parentheses_becomes_the_latin_name()
    {
        var p = TitleParser.Parse("[TJ노래방] 영원해(언젠가는슬기로울전공의생활OST) - 도경수(D.O.) / TJ Karaoke", Tj);
        var a = Assert.Single(p.Artists);
        Assert.Equal(("도경수", "D.O.", (string?)null), (a.NameNative, a.NameLatin, a.Group));
    }

    [Fact]
    public void Hangul_in_parentheses_is_a_group_including_nested_parentheses()
    {
        var p = TitleParser.Parse("[TJ노래방] 숨(언젠가는슬기로울전공의생활OST) - 민니((여자)아이들) / TJ Karaoke", Tj);
        var a = Assert.Single(p.Artists);
        Assert.Equal(("민니", "(여자)아이들"), (a.NameNative, a.Group));
        Assert.Equal("Minni", a.NameLatin);
    }

    [Fact]
    public void Group_on_last_singer_applies_to_all()
    {
        var p = TitleParser.Parse("[TJ노래방] START!(언젠가는슬기로울전공의생활OST) - 리노,승민,아이엔(스트레이키즈) / TJ Karaoke", Tj);
        Assert.Equal("START!", p.TitleNative);
        Assert.Equal("START!", p.TitleLatin);           // already Latin
        Assert.Equal("ko", p.Language);                 // from the singers' names
        Assert.Equal(["리노", "승민", "아이엔"], p.Artists.Select(a => a.NameNative));
        Assert.All(p.Artists, a => Assert.Equal("스트레이키즈", a.Group));
    }

    [Fact]
    public void Short_uppercase_alias_is_flagged_for_review()
    {
        // IVE is the group, not a romanization of 안유진; the parser can't know that.
        var p = TitleParser.Parse("[TJ노래방] Sunny Day(언젠가는슬기로울전공의생활OST) - 안유진(IVE) / TJ Karaoke", Tj);
        Assert.True(p.NeedsReview);
        Assert.Equal("IVE", p.Artists[0].NameLatin);
    }

    [Fact]
    public void KY_format_title_first()
    {
        var p = TitleParser.Parse("밤편지 - 아이유 (KY.27083) / KY Karaoke", TitleParser.PatternFor("KY Karaoke"));
        Assert.Equal("밤편지", p.TitleNative);
        Assert.Equal("Bampyeonji", p.TitleLatin);
        Assert.Equal("아이유", Assert.Single(p.Artists).NameNative);
    }

    [Fact]
    public void Sing_King_format_with_featured_artist()
    {
        var p = TitleParser.Parse("Calvin Harris feat. Rihanna - This Is What You Came For (Karaoke Version)", TitleParser.PatternFor("Sing King"));
        Assert.Equal("This Is What You Came For", p.TitleNative);
        Assert.Equal("This Is What You Came For", p.TitleLatin);
        Assert.Null(p.Language);
        Assert.Equal([("Calvin Harris", ArtistRole.Primary), ("Rihanna", ArtistRole.Featured)],
            p.Artists.Select(a => (a.NameNative, a.Role)));
    }

    [Fact]
    public void Feat_in_title_parentheses_adds_featured_artists()
    {
        var p = TitleParser.Parse("Queen - Under Pressure (feat. David Bowie)");
        Assert.Equal("Under Pressure", p.TitleNative);
        Assert.Equal([("Queen", ArtistRole.Primary), ("David Bowie", ArtistRole.Featured)],
            p.Artists.Select(a => (a.NameNative, a.Role)));
    }

    [Fact]
    public void Unmatched_title_is_kept_whole_and_flagged()
    {
        var p = TitleParser.Parse("Some random upload", Tj);
        Assert.Equal("Some random upload", p.TitleNative);
        Assert.Empty(p.Artists);
        Assert.True(p.NeedsReview);
    }

    [Theory]
    [InlineData("A, B & C", new[] { "A", "B", "C" })]
    [InlineData("Lisa x Rosé", new[] { "Lisa", "Rosé" })]
    [InlineData("민니((여자)아이들), 우기", new[] { "민니((여자)아이들)", "우기" })]
    public void Splits_artists_outside_parentheses(string input, string[] expected) =>
        Assert.Equal(expected, TitleParser.SplitTopLevel(input));

    [Fact]
    public void Pattern_lookup_matches_real_channel_names_and_sample_titles()
    {
        Assert.Equal(Tj, TitleParser.PatternFor("TJ Karaoke Official Youtube Channel"));
        Assert.Equal(Tj, TitleParser.PatternFor("Some Reupload Channel", "[TJ노래방] 그런날 - 윈터(WINTER) / TJ Karaoke"));
        Assert.Equal(TitleParser.GenericPattern, TitleParser.PatternFor("Unknown", "Artist - Song"));
    }
}
