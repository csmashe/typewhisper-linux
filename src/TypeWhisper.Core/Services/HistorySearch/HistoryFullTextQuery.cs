using System.Globalization;
using System.Text;

namespace TypeWhisper.Core.Services.HistorySearch;

/// <summary>Builds full-text queries for the History search index.</summary>
/// <remarks>
///     Only the letters and digits of the search text reach a query, every word in quotes. FTS5 operators in it, such
///     as <c>NEAR</c>, <c>NOT</c>, <c>-</c> and <c>"</c>, therefore have no effect.
/// </remarks>
public static class HistoryFullTextQuery
{
    /// <summary>From this length on, a word also finds the words that start with it.</summary>
    public const int PrefixLength = 4;

    /// <summary>A query has at most this many words, however long the search text is.</summary>
    public const int MaximumWords = 32;

    private static readonly (string Letter, string Spelling)[] s_germanSpellings =
        [("ä", "ae"), ("ö", "oe"), ("ü", "ue"), ("ß", "ss")];

    /// <summary>
    ///     The words of a text as the index splits them, lowercased and composed: letters and digits, with the accents
    ///     and other combining marks that follow them.
    /// </summary>
    public static IReadOnlyList<string> Words(string text)
    {
        var normalized = Composed(text).ToLowerInvariant();
        var words = new List<string>();
        var start = -1;
        var index = 0;
        foreach (var rune in normalized.EnumerateRunes())
        {
            var inWord = Rune.IsLetter(rune) || Rune.IsNumber(rune) || start >= 0 && IsMark(rune);
            // ReSharper disable once ConvertIfStatementToSwitchStatement -- a word starts or ends; a switch on two flags reads worse.
            if (inWord && start < 0)
            {
                start = index;
            }
            else if (!inWord && start >= 0)
            {
                words.Add(normalized[start..index]);
                start = -1;
            }

            index += rune.Utf16SequenceLength;
        }

        if (start >= 0)
        {
            words.Add(normalized[start..]);
        }

        return words;
    }

    /// <summary>
    ///     The other spelling of a German word: "mueller" for "müller", "strasse" for "straße", and back. The index
    ///     folds "ü" to "u", which "ue" does not match. Null when the word has no other spelling.
    /// </summary>
    public static string? Variant(string word)
    {
        var variant = word;
        var hasUmlaut = s_germanSpellings.Any(pair => word.Contains(pair.Letter, StringComparison.Ordinal));
        foreach (var (letter, spelling) in s_germanSpellings)
        {
            variant = hasUmlaut
                ? variant.Replace(letter, spelling, StringComparison.Ordinal)
                : variant.Replace(spelling, letter, StringComparison.Ordinal);
        }

        return variant == word ? null : variant;
    }

    /// <summary>The query for passages that hold any of the words. Null when there is nothing to search for.</summary>
    public static string? Expression(IEnumerable<string> words)
    {
        var terms = words
            .SelectMany(Words)
            .Take(MaximumWords)
            .SelectMany(Forms)
            .Select(form => '"' + form + '"' + (new StringInfo(form).LengthInTextElements >= PrefixLength ? "*" : ""))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return terms.Length == 0 ? null : string.Join(" OR ", terms);
    }

    /// <summary>A word as the index stores it: lowercased, without accents.</summary>
    public static string Folded(string word)
    {
        string decomposed;
        try
        {
            decomposed = word.Normalize(NormalizationForm.FormD);
        }
        catch (ArgumentException)
        {
            // A lone surrogate cannot be normalized and has no accents to remove.
            return word;
        }

        return Composed(string.Concat(decomposed.Where(character =>
            CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark)));
    }

    private static string Composed(string text)
    {
        try
        {
            return text.Normalize(NormalizationForm.FormC);
        }
        catch (ArgumentException)
        {
            // A lone surrogate cannot be normalized; the tokenizer reads such text as it is too.
            return text;
        }
    }

    private static bool IsMark(Rune rune) => Rune.GetUnicodeCategory(rune)
        is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;

    private static IEnumerable<string> Forms(string word) => Variant(word) is { } variant ? [word, variant] : [word];
}
