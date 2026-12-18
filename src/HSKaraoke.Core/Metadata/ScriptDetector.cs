namespace HSKaraoke.Core.Metadata;

/// <summary>Cheap language/script detection from Unicode ranges.</summary>
public static class ScriptDetector
{
    public static bool HasHangul(string s) => s.Any(c => c is >= '\uAC00' and <= '\uD7A3' or >= '\u1100' and <= '\u11FF' or >= '\u3130' and <= '\u318F');
    public static bool HasKana(string s) => s.Any(c => c is >= '\u3040' and <= '\u30FF');
    public static bool HasHan(string s) => s.Any(c => c is >= '\u4E00' and <= '\u9FFF' or >= '\u3400' and <= '\u4DBF');

    /// <summary>True when every letter is basic/extended Latin (digits, spaces and punctuation are ignored).</summary>
    public static bool IsLatin(string s) => s.Where(char.IsLetter).All(c => c <= '\u024F');

    /// <summary>
    /// BCP-47 tag guessed from script: Hangul → ko, Kana → ja, Han only → zh (ambiguous with
    /// Japanese; caller should flag for review), otherwise null (Latin script needs a real detector).
    /// </summary>
    public static string? GuessLanguage(string s) =>
        HasHangul(s) ? "ko" : HasKana(s) ? "ja" : HasHan(s) ? "zh" : null;
}
