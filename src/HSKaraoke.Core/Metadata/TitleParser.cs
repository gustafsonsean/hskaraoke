using System.Text;
using System.Text.RegularExpressions;
using HSKaraoke.Core.Domain;

namespace HSKaraoke.Core.Metadata;

public sealed record ParsedArtist(string NameNative, string? NameLatin, string? Group, ArtistRole Role);

public sealed record ParsedTitle(
    string TitleNative,
    string? TitleLatin,
    string? Alias,
    string? Source,
    bool IsOst,
    string? Language,
    IReadOnlyList<ParsedArtist> Artists,
    IReadOnlyList<string> ReviewReasons)
{
    public bool NeedsReview => ReviewReasons.Count > 0;
}

/// <summary>
/// Parses karaoke-channel video titles into title, artists and extras using a per-provider regex
/// with named groups <c>title</c> and <c>artist</c> (stored in <see cref="Provider.TitlePattern"/>).
/// </summary>
public static partial class TitleParser
{
    /// <summary>Built-in patterns for channels we know. Keys match the YouTube channel name.</summary>
    public static readonly IReadOnlyDictionary<string, string> KnownPatterns = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        // [TJ노래방] 달리기(언젠가는슬기로울전공의생활OST) - 고윤정,신시아 / TJ Karaoke
        ["TJ Karaoke"] = @"^\[TJ노래방\]\s*(?<title>.+?)\s+-\s+(?<artist>.+?)\s*/\s*TJ Karaoke\s*$",
        // 밤편지 - 아이유 (KY.27083) / KY Karaoke
        ["KY Karaoke"] = @"^(?<title>.+?)\s+-\s+(?<artist>.+?)\s*\(KY\.\d+\)\s*(/\s*KY Karaoke)?\s*$",
        // Adele - Hello (Karaoke Version)
        ["Sing King"] = @"^(?<artist>.+?)\s+-\s+(?<title>.+?)\s*\((?:Karaoke Version|Karaoke|Lower Key|Higher Key)[^)]*\)\s*$",
    };

    /// <summary>Fallback when the provider has no pattern: "Artist - Title".</summary>
    public const string GenericPattern = @"^(?<artist>.+?)\s+-\s+(?<title>.+?)$";

    /// <summary>
    /// Picks a title pattern for a channel: exact or prefix name match against the known providers
    /// (e.g. "TJ Karaoke Official Youtube Channel" → TJ Karaoke), else the first known pattern that
    /// matches <paramref name="sampleTitle"/>, else the generic "Artist - Title" pattern.
    /// </summary>
    public static string PatternFor(string? channelName, string? sampleTitle = null)
    {
        var name = channelName?.Trim();
        if (!string.IsNullOrEmpty(name))
        {
            foreach (var (provider, pattern) in KnownPatterns)
            {
                if (name.StartsWith(provider, StringComparison.OrdinalIgnoreCase)) return pattern;
            }
        }
        if (sampleTitle is not null)
        {
            var sample = sampleTitle.Normalize(NormalizationForm.FormC).Trim();
            foreach (var pattern in KnownPatterns.Values)
            {
                if (Regex.IsMatch(sample, pattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1))) return pattern;
            }
        }
        return GenericPattern;
    }

    public static ParsedTitle Parse(string rawTitle, string? pattern = null, string? defaultLanguage = null)
    {
        ArgumentNullException.ThrowIfNull(rawTitle);
        var reasons = new List<string>();
        var raw = rawTitle.Normalize(NormalizationForm.FormC).Trim();

        var m = new Regex(pattern ?? GenericPattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)).Match(raw);
        string titlePart, artistPart;
        if (m.Success)
        {
            titlePart = m.Groups["title"].Value.Trim();
            artistPart = m.Groups["artist"].Value.Trim();
        }
        else
        {
            titlePart = raw;
            artistPart = "";
            reasons.Add("title did not match the provider pattern");
        }

        // Title: peel trailing "(...)" groups: "(…OST)" is the source; "(feat. X)" adds artists; others are aliases.
        var (core, groups) = SplitTrailingParens(titlePart);
        string? alias = null, source = null;
        var featured = new List<string>();
        foreach (var g in groups)
        {
            if (FeatRegex().Match(g) is { Success: true } f) featured.AddRange(SplitTopLevel(f.Groups["who"].Value));
            else if (g.EndsWith("OST", StringComparison.OrdinalIgnoreCase)) source = g;
            else alias = alias is null ? g : $"{alias}, {g}";
        }

        // Artists: split the artist part; a trailing "feat." section is featured.
        var artists = new List<ParsedArtist>();
        var featSplit = FeatInlineRegex().Match(artistPart);
        var primaryPart = featSplit.Success ? artistPart[..featSplit.Index] : artistPart;
        if (featSplit.Success) featured.AddRange(SplitTopLevel(featSplit.Groups["who"].Value));

        var primaries = SplitTopLevel(primaryPart).Select(ParseArtist).ToList();
        // "리노,승민,아이엔(스트레이키즈)": a group on the last name applies to every name before it.
        if (primaries.Count > 1 && primaries[^1].Group is { } sharedGroup && primaries.Take(primaries.Count - 1).All(a => a.Group is null && a.NameLatin is null))
            primaries = [.. primaries.Select(a => a with { Group = sharedGroup })];

        artists.AddRange(primaries.Where(a => a.NameNative.Length > 0));
        artists.AddRange(featured.Select(ParseArtist).Where(a => a.NameNative.Length > 0).Select(a => a with { Role = ArtistRole.Featured }));

        if (artists.Count == 0) reasons.Add("no artist found");
        if (artists.Any(a => a.NameLatin is not null && ScriptDetector.IsLatin(a.NameLatin) && a.NameLatin.All(ch => !char.IsLetter(ch) || char.IsUpper(ch)) && a.NameLatin.Length <= 4))
            reasons.Add("short upper-case alias may be a group name (e.g. IVE) rather than a romanized name");

        var language = ScriptDetector.GuessLanguage(core + " " + artistPart) ?? defaultLanguage;
        if (language == "zh") reasons.Add("Han characters only: Chinese or Japanese?");

        var titleLatin = ScriptDetector.IsLatin(core) ? core
            : language == "ko" ? HangulRomanizer.RomanizeTitle(core)
            : null;

        // Fill in romanized names for Korean artists without an explicit Latin alias.
        artists = [.. artists.Select(a => a.NameLatin is null && ScriptDetector.HasHangul(a.NameNative)
            ? a with { NameLatin = HangulRomanizer.RomanizeTitle(a.NameNative) }
            : a)];

        return new ParsedTitle(core, titleLatin, alias, source, source is not null, language, artists, reasons);
    }

    /// <summary>"도경수(D.O.)" → native 도경수, latin D.O. · "도겸(세븐틴)" → native 도겸, group 세븐틴 · "Queen" → native Queen.</summary>
    private static ParsedArtist ParseArtist(string token)
    {
        var (name, parens) = SplitTrailingParens(token.Trim());
        string? latin = null, group = null;
        foreach (var p in parens)
        {
            if (ScriptDetector.IsLatin(p) && !ScriptDetector.IsLatin(name)) latin ??= p;
            else group ??= p;
        }
        return new ParsedArtist(name, latin, group, ArtistRole.Primary);
    }

    /// <summary>"숨(언젠가)(OST)" → ("숨", ["언젠가", "OST"]); balanced, so "민니((여자)아이들)" → ("민니", ["(여자)아이들"]).</summary>
    internal static (string Core, List<string> Groups) SplitTrailingParens(string s)
    {
        var groups = new List<string>();
        var end = s.Length;
        while (end > 0 && s[end - 1] == ')')
        {
            var depth = 0;
            var i = end - 1;
            for (; i >= 0; i--)
            {
                if (s[i] == ')') depth++;
                else if (s[i] == '(' && --depth == 0) break;
            }
            if (i <= 0) break;   // unbalanced, or the whole string is parenthesised
            groups.Insert(0, s[(i + 1)..(end - 1)].Trim());
            end = i;
            while (end > 0 && s[end - 1] == ' ') end--;
        }
        return (s[..end].Trim(), groups);
    }

    /// <summary>Splits on commas / &amp; / " x " that are not inside parentheses.</summary>
    internal static List<string> SplitTopLevel(string s)
    {
        var parts = new List<string>();
        var depth = 0;
        var start = 0;
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (c == '(') depth++;
            else if (c == ')') depth--;
            else if (depth == 0)
            {
                var sepLen = c is ',' or '&' or '、' ? 1
                    : c is ' ' && i + 2 < s.Length && (s[i + 1] is 'x' or 'X') && s[i + 2] == ' ' ? 3
                    : 0;
                if (sepLen == 0) continue;
                parts.Add(s[start..i]);
                start = i + sepLen;
                i += sepLen - 1;
            }
        }
        parts.Add(s[start..]);
        return [.. parts.Select(p => p.Trim()).Where(p => p.Length > 0)];
    }

    [GeneratedRegex(@"^(?:feat\.?|ft\.?|featuring|with)\s+(?<who>.+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FeatRegex();

    [GeneratedRegex(@"\s+(?:feat\.?|ft\.?|featuring)\s+(?<who>.+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FeatInlineRegex();
}
