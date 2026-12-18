using System.Globalization;
using System.Text;

namespace HSKaraoke.Core.Metadata;

/// <summary>
/// Simplified Revised Romanization of Korean (국어의 로마자 표기법), done algorithmically from
/// Hangul syllable decomposition. Implements the rules that matter most for song titles:
/// initial/final consonant values, liaison of a final consonant into a following ㅇ syllable,
/// and ㄹ+ㄹ → "ll". Deeper sound-change rules (nasalisation, aspiration) are not applied, so
/// results can differ from official spellings; the admin review grid is the safety net.
/// </summary>
public static class HangulRomanizer
{
    private const int SBase = 0xAC00, SCount = 11172, VCount = 21, TCount = 28, NCount = VCount * TCount;
    private const int InitialIeung = 11;   // ㅇ as initial = silent
    private const int InitialRieul = 5;

    private static readonly string[] Initials =
        ["g", "kk", "n", "d", "tt", "r", "m", "b", "pp", "s", "ss", "", "j", "jj", "ch", "k", "t", "p", "h"];

    private static readonly string[] Vowels =
        ["a", "ae", "ya", "yae", "eo", "e", "yeo", "ye", "o", "wa", "wae", "oe", "yo", "u", "wo", "we", "wi", "yu", "eu", "ui", "i"];

    private static readonly string[] Finals =
        ["", "k", "k", "k", "n", "n", "n", "t", "l", "k", "m", "l", "l", "l", "p", "l", "m", "p", "p", "t", "t", "ng", "t", "t", "k", "t", "p", "t"];

    /// <summary>Final index → initial index for liaison into a following ㅇ syllable (-1 = keep as final).</summary>
    private static readonly int[] FinalToInitial =
    [
        -1, 0, 1, -1, 2, -1, -1, 3, 5, -1, -1, -1, -1, -1, -1, -1,
        6, 7, -1, 9, 10, -1, 12, 14, 15, 16, 17, -1,
    ];

    private const int FinalHieut = 27;
    private const int FinalRieul = 8;

    public static bool IsHangulSyllable(char c) => c >= SBase && c < SBase + SCount;

    /// <summary>Lower-case romanization; non-Hangul characters pass through unchanged.</summary>
    public static string Romanize(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var sb = new StringBuilder(text.Length * 3);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (!IsHangulSyllable(c)) { sb.Append(c); continue; }

            var (l, v, t) = Decompose(c);
            var next = i + 1 < text.Length && IsHangulSyllable(text[i + 1]) ? Decompose(text[i + 1]) : ((int L, int V, int T)?)null;

            // Initial: ㄹ after a ㄹ final is "l" (달리기 → dal-li-gi).
            var prevFinalRieul = i > 0 && IsHangulSyllable(text[i - 1]) && Decompose(text[i - 1]).T == FinalRieul;
            sb.Append(l == InitialRieul && prevFinalRieul ? "l" : Initials[l]);
            sb.Append(Vowels[v]);

            if (t == 0) continue;
            if (next is { L: InitialIeung })
            {
                if (t == FinalHieut) continue;                 // 좋아 → joa
                if (FinalToInitial[t] >= 0)
                {
                    // Liaison: write the consonant as the next syllable's initial, which then has no initial of its own.
                    sb.Append(Initials[FinalToInitial[t]]);
                    continue;
                }
            }
            sb.Append(Finals[t]);
        }
        return sb.ToString();
    }

    /// <summary>Romanization with each whitespace-separated word capitalised: "그날이 오면" → "Geunari Omyeon".</summary>
    public static string RomanizeTitle(string text)
    {
        var words = Romanize(text).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return string.Join(' ', words.Select(w => w.Length == 0 ? w : char.ToUpper(w[0], CultureInfo.InvariantCulture) + w[1..]));
    }

    private static (int L, int V, int T) Decompose(char c)
    {
        var s = c - SBase;
        return (s / NCount, s % NCount / TCount, s % TCount);
    }
}
