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
    ///     The German spelling of a word written with an umlaut or "ß": "mueller" for "müller", "strasse" for
    ///     "straße". Null for other words.
    /// </summary>
    public static string? GermanSpelling(string word)
    {
        var spelling = word;
        foreach (var (letter, replacement) in s_germanSpellings)
        {
            spelling = spelling.Replace(letter, replacement, StringComparison.Ordinal);
        }

        return spelling == word ? null : spelling;
    }

    /// <summary>
    ///     The text the index stores for a passage: without accents, then the German spelling of each word that has
    ///     one. Without accents "Müller" reads "muller", so "mueller" finds it through that spelling alone, and a
    ///     search for "poems" never finds "POMS".
    /// </summary>
    public static string Indexed(string text)
    {
        var spellings = Words(text).Select(GermanSpelling).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        return Folded(spellings.Length == 0 ? text : text + "\n" + string.Join(' ', spellings));
    }

    /// <summary>
    ///     The query for passages that hold any of the words. A word long enough to be a prefix makes its German
    ///     spelling one too. Null when there is nothing to search for.
    /// </summary>
    public static string? Expression(IEnumerable<string> words)
    {
        var terms = words
            .SelectMany(Words)
            .Take(MaximumWords)
            .SelectMany(word =>
            {
                var prefix = new StringInfo(word).LengthInTextElements >= PrefixLength ? "*" : "";
                return Forms(word).Select(form => '"' + form + '"' + prefix);
            })
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return terms.Length == 0 ? null : string.Join(" OR ", terms);
    }

    /// <summary>
    ///     A word or text as the index stores it: without accents, in every script. SQLite alone would remove them from
    ///     Latin letters only.
    /// </summary>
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

        return Composed(string.Concat(decomposed.Where((character, index) =>
            CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark
            || FormsLetter(decomposed, index))));
    }

    // Marks that make another letter rather than an accent, as SQLite keeps them: "が" is not "か", "й" is not "и". A
    // kana mark that composes with nothing would split the word in SQLite, so it goes.
    private static bool FormsLetter(string decomposed, int index)
    {
        if (index == 0)
        {
            return false;
        }

        var letter = decomposed[index - 1];
        var mark = decomposed[index];
        return (mark is '\u3099' or '\u309A' && letter is >= '\u3040' and <= '\u30FF'
                || mark == '\u0306' && letter is >= '\u0400' and <= '\u04FF')
            && string.Concat(letter, mark).Normalize(NormalizationForm.FormC).Length == 1;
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

    private static IEnumerable<string> Forms(string word) =>
        GermanSpelling(word) is { } spelling ? [Folded(word), Folded(spelling)] : [Folded(word)];
}
