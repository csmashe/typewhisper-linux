using System.Globalization;
using System.Text;

namespace TypeWhisper.Plugin.Soniox;

/// <summary>Joins the pieces of words that Soniox sends into whole words, with their punctuation.</summary>
internal static class SonioxWords
{
    private const string SentenceEnds = ".!?。！？";
    private const string ClosingMarks = " \"')]}”’“»）」』";

    // A longer word breaks between its pieces, or text without any spaces would become one word.
    internal static List<SonioxPlugin.SonioxTimedToken> Join(
        IReadOnlyList<SonioxPlugin.SonioxTimedToken> pieces,
        int maximumCharacters,
        double maximumSeconds)
    {
        var words = new List<SonioxPlugin.SonioxTimedToken>();
        foreach (var piece in pieces)
        {
            if (words.Count == 0)
            {
                // Punctuation with no text before it, such as a leading "...", would start a subtitle.
                if (!ContinuesWord(" " + piece.Text) || piece.Text.Any(char.IsLetterOrDigit))
                    words.Add(piece);
                continue;
            }

            var last = words[^1];
            var joined = new SonioxPlugin.SonioxTimedToken(
                last.Text + piece.Text,
                last.HasDuration ? last.Start : piece.Start,
                piece.HasDuration ? piece.End : last.End);
            // A word without a duration can't be a subtitle, so it takes the next piece along.
            var joins = !last.HasDuration
                || EndsWithOpeningMark(last.Text)
                || ContinuesWord(piece.Text)
                || (!StartsWord(last.Text, piece.Text)
                    && joined.Text.Trim().Length <= maximumCharacters
                    && joined.End - joined.Start <= maximumSeconds);
            if (joins)
                words[^1] = joined;
            else
                words.Add(piece);
        }

        if (words.Count == 0 || words[^1].HasDuration)
            return words;

        var trailing = words[^1];
        words.RemoveAt(words.Count - 1);
        if (words.Count > 0)
            words[^1] = words[^1] with { Text = words[^1].Text + trailing.Text };
        return words;
    }

    internal static bool EndsSentence(string text)
    {
        var trimmed = text.AsSpan().TrimEnd(ClosingMarks);
        return trimmed.Length > 0 && SentenceEnds.Contains(trimmed[^1]);
    }

    // Marks that belong to the text before them, even after a space, as in the French "Pourquoi ?".
    private static bool ContinuesWord(string piece)
    {
        var first = FirstRune(piece.TrimStart());
        return IsThaiFollowingVowel(first)
            || first.Value is '.' or ',' or ':' or ';' or '!' or '?' or '…' or '%'
                or '。' or '、' or '！' or '？' or '，' or '．' or '：' or '；' or '・'
            || (!char.IsWhiteSpace(piece[0]) && first.Value is '"' or '\'')
            || Rune.GetUnicodeCategory(first) is UnicodeCategory.ClosePunctuation
                or UnicodeCategory.FinalQuotePunctuation
                or UnicodeCategory.DashPunctuation
                or UnicodeCategory.ModifierLetter
                or UnicodeCategory.NonSpacingMark
                or UnicodeCategory.SpacingCombiningMark;
    }

    private static bool StartsWord(string previous, string piece)
    {
        if (char.IsWhiteSpace(piece[0]) || char.IsWhiteSpace(previous[^1]))
            return true;

        var first = FirstRune(piece);
        Rune.DecodeLastFromUtf16(previous, out var before, out _);
        var afterUnspaced = IsUnspaced(before) || IsUnspacedPunctuation(before);
        if (IsOpeningMark(first))
            return afterUnspaced || (!IsOpeningQuote(first) && EndsSentence(previous));
        if (!Rune.IsLetterOrDigit(first))
            return false;

        return IsUnspaced(first)
            || IsUnspaced(before)
            || (afterUnspaced && Rune.IsLetter(first))
            || StartsSentence(previous, first);
    }

    // Soniox puts no space where the speaker or the language changes: "?" "I". A dot counts only
    // after two small letters and before a letter that isn't small, so "3.5", "example.com" and
    // "Ph.D." stay whole.
    private static bool StartsSentence(string previous, Rune first)
    {
        if (!EndsSentence(previous))
            return false;

        var sentence = previous.AsSpan().TrimEnd(ClosingMarks);
        if (sentence[^1] != '.')
            return true;

        return sentence.Length > 2
            && IsUncapitalized(sentence[^3])
            && IsUncapitalized(sentence[^2])
            && Rune.IsLetter(first)
            && !Rune.IsLower(first);

        // Korean and other scripts without capitals count too.
        static bool IsUncapitalized(char letter) => char.IsLetter(letter) && !char.IsUpper(letter);
    }

    private static bool EndsWithOpeningMark(string text)
    {
        var trimmed = text.AsSpan().TrimEnd();
        if (trimmed.IsEmpty)
            return true;

        Rune.DecodeLastFromUtf16(trimmed, out var last, out var length);
        if (!IsOpeningMark(last))
            return false;
        if (!IsOpeningQuote(last))
            return true;

        // “ also closes a German quote. It opens one unless a word or its punctuation runs into it.
        var rest = trimmed[..^length];
        if (rest.IsEmpty || char.IsWhiteSpace(rest[^1]))
            return true;

        Rune.DecodeLastFromUtf16(rest, out var before, out _);
        return IsUnspaced(before) || IsUnspacedPunctuation(before) || IsOpeningMark(before);
    }

    private static bool IsOpeningMark(Rune rune) =>
        rune.Value is '¿' or '¡'
        || Rune.GetUnicodeCategory(rune) is UnicodeCategory.OpenPunctuation or UnicodeCategory.InitialQuotePunctuation;

    private static bool IsOpeningQuote(Rune rune) =>
        Rune.GetUnicodeCategory(rune) is UnicodeCategory.InitialQuotePunctuation;

    // Letters of Japanese, Chinese and Thai, which are written without spaces. Korean has spaces.
    private static bool IsUnspaced(Rune rune) =>
        rune.Value is >= 0x3005 and <= 0x3007 // 々, 〆 and 〇
            or >= 0x3040 and <= 0x30FA or >= 0x30FC and <= 0x30FF or >= 0x31F0 and <= 0x31FF // Kana
            or >= 0xFF66 and <= 0xFF9F // Halfwidth Katakana
            or >= 0x3400 and <= 0x4DBF or >= 0x4E00 and <= 0x9FFF // Chinese characters
            or >= 0xF900 and <= 0xFAFF or >= 0x20000 and <= 0x3FFFF
            or >= 0x0E01 and <= 0x0E3A or >= 0x0E40 and <= 0x0E4E; // Thai

    private static bool IsUnspacedPunctuation(Rune rune) =>
        rune.Value is >= 0x3000 and <= 0x303F or 0x30FB or >= 0xFF00 and <= 0xFF65 && !Rune.IsLetterOrDigit(rune);

    // Vowels written after their consonant that Unicode counts as letters.
    private static bool IsThaiFollowingVowel(Rune rune) => rune.Value is 0x0E30 or 0x0E32 or 0x0E33 or 0x0E45;

    private static Rune FirstRune(string text)
    {
        Rune.DecodeFromUtf16(text, out var first, out _);
        return first;
    }
}
