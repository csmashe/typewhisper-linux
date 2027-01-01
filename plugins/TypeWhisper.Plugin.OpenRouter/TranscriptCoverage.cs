using System.Globalization;
using System.Text;

namespace TypeWhisper.Plugin.OpenRouter;

/// <summary>
///     Tells whether timed segments carry a whole transcript. Where they have nothing in place of its words,
///     speech is missing. Where they have as much of something else, as in "$5" for "five dollars", it is only
///     written differently, up to a few words. In doubt it is missing.
/// </summary>
internal static class TranscriptCoverage
{
    // Costs are in tenths of a word, since languages without spaces are compared character by character.
    private const int WordCost = 10;
    private const int MaxRewordedInARow = 3 * WordCost;
    private const int MinRewordedInTotal = 2 * WordCost;

    /// <summary>This much equal text after a difference ends it.</summary>
    private const int AnchorCost = 15;

    /// <summary>How many tokens a difference may span on either side.</summary>
    private const int MaxDifference = 60;

    // A unit is the sign after a number, as in "50%" or "5 €", which every language says as a word.
    private enum Kind { Word, Number, Unit, Symbol }

    // InWords holds the ways to say a number or a symbol.
    private readonly record struct Token(string Text, Kind Kind, int Cost, IReadOnlyList<string[]>? InWords = null);

    public static bool IsComplete(string transcript, IEnumerable<string> segments)
    {
        var expected = Tokenize(transcript);
        var actual = Tokenize(string.Join(' ', segments));
        var total = expected.Sum(token => token.Cost);
        // Without words in the transcript, any in the segments are made up, such as "Thank you." for silence.
        if (total == 0)
            return actual.TrueForAll(token => token.Cost == 0);

        var reworded = 0;
        int i = 0, j = 0;
        while (i < expected.Count || j < actual.Count)
        {
            if (SameAt(expected, i, actual, j) is var (same, written))
            {
                i += same;
                j += written;
                continue;
            }

            if (DifferenceAt(expected, i, actual, j) is not var (missing, instead)
                || !IsRewording(expected.GetRange(i, missing), actual.GetRange(j, instead), ref reworded))
            {
                return false;
            }

            i += missing;
            j += instead;
        }

        return reworded <= Math.Max(MinRewordedInTotal, total / 10);
    }

    // How many tokens on each side are the same words, if any. A number or contraction can be several on the other.
    private static (int Expected, int Actual)? SameAt(List<Token> expected, int i, List<Token> actual, int j)
    {
        if (i >= expected.Count || j >= actual.Count)
            return null;
        if (expected[i].Text == actual[j].Text)
            return (1, 1);
        if (SameWriting.LengthAt(expected[i], actual, j) is > 0 and var written)
            return (1, written);
        return SameWriting.LengthAt(actual[j], expected, i) is > 0 and var spoken ? (spoken, 1) : null;
    }

    // The shortest difference after which both sides agree again.
    private static (int Missing, int Instead)? DifferenceAt(List<Token> expected, int i, List<Token> actual, int j)
    {
        for (var length = 1; length <= 2 * MaxDifference; length++)
        {
            for (var missing = Math.Max(0, length - MaxDifference); missing <= Math.Min(length, MaxDifference); missing++)
            {
                if (AgreeFrom(expected, i + missing, actual, j + length - missing))
                    return (missing, length - missing);
            }
        }

        return null;
    }

    private static bool AgreeFrom(List<Token> expected, int i, List<Token> actual, int j)
    {
        if (i > expected.Count || j > actual.Count)
            return false;

        for (var cost = 0; cost < AnchorCost;)
        {
            if (i == expected.Count || j == actual.Count)
                return i == expected.Count && j == actual.Count;
            if (SameAt(expected, i, actual, j) is not var (same, written))
                return false;
            cost += expected[i].Cost;
            i += same;
            j += written;
        }

        return true;
    }

    // Splits a difference at the words both sides have, since each stretch between them stands on its own.
    private static bool IsRewording(List<Token> expected, List<Token> actual, ref int reworded)
    {
        // Written out, a word of the segments still can't stand for more than one, but each missing one counts.
        var spelledOut = SameWriting.Expand(actual, expected, restCost: 0);
        expected = SameWriting.Expand(expected, actual, restCost: WordCost);
        actual = spelledOut;

        // The length of the longest common sequence from each pair of positions on.
        var common = new int[expected.Count + 1, actual.Count + 1];
        for (var i = expected.Count - 1; i >= 0; i--)
        {
            for (var j = actual.Count - 1; j >= 0; j--)
            {
                common[i, j] = expected[i].Text == actual[j].Text
                    ? common[i + 1, j + 1] + 1
                    : Math.Max(common[i + 1, j], common[i, j + 1]);
            }
        }

        var missing = new List<Token>();
        var instead = new List<Token>();
        int e = 0, a = 0;
        while (e < expected.Count || a < actual.Count)
        {
            if (e < expected.Count && a < actual.Count && expected[e].Text == actual[a].Text)
            {
                if (!StandsFor(instead, missing, ref reworded))
                    return false;
                missing.Clear();
                instead.Clear();
                e++;
                a++;
            }
            else if (a == actual.Count || (e < expected.Count && common[e + 1, a] >= common[e, a + 1]))
            {
                missing.Add(expected[e++]);
            }
            else
            {
                instead.Add(actual[a++]);
            }
        }

        return StandsFor(instead, missing, ref reworded);
    }

    // A word, number or unit stands for one word. Any other symbol stands only for its own names, which are matched before.
    private static bool StandsFor(List<Token> instead, List<Token> missing, ref int reworded)
    {
        var cost = missing.Sum(token => token.Cost);
        var stoodFor = instead.Where(token => token.Kind != Kind.Symbol).Sum(token => token.Cost);
        reworded += cost;
        return cost <= Math.Min(MaxRewordedInARow, stoodFor);
    }

    private static List<Token> Tokenize(string transcript)
    {
        var tokens = new List<Token>();
        var word = new StringBuilder();
        var isNumber = false;
        // One form for accents, ligatures and full-width letters.
        var runes = WithoutInvalidCharacters(transcript).Normalize(NormalizationForm.FormKC).EnumerateRunes().ToArray();
        for (var i = 0; i < runes.Length; i++)
        {
            var rune = runes[i];
            var betweenLetters = i > 0 && i + 1 < runes.Length
                && Rune.IsLetterOrDigit(runes[i - 1]) && Rune.IsLetterOrDigit(runes[i + 1]);
            var nextToDigits = betweenLetters && Rune.IsDigit(runes[i - 1]) && Rune.IsDigit(runes[i + 1]);
            if (UnspacedCost(rune) is { } cost)
            {
                EndWord();
                if (OpenRouterWords.IsLetter(rune))
                    tokens.Add(new Token(rune.ToString(), Kind.Word, cost));
            }
            else if (OpenRouterWords.IsLetter(rune))
            {
                var isDigit = Rune.IsDigit(rune);
                if (isDigit != isNumber && !IsMark(rune))
                    EndWord();
                if (word.Length == 0)
                {
                    // An accent without a letter, as "´" becomes, is no word.
                    if (IsMark(rune))
                        continue;
                    isNumber = isDigit;
                }

                word.Append(Rune.ToUpperInvariant(rune));
            }
            // "don't" and "dont" are one word, "1,250" and "1250" one number.
            else if (!(betweenLetters && (rune.Value is '\'' or '’' or 'ʼ' || (rune.Value == ',' && nextToDigits))))
            {
                EndWord();
                // Only these are always spoken. Others, such as "♪" or ">>", are left out.
                var isSpoken = rune.Value is '%' or '&' or '+' or '°' || Rune.GetUnicodeCategory(rune) == UnicodeCategory.CurrencySymbol;
                // "example.com" can be "example dot com", "km/h" "kilometers per hour" and "3-4" "three to four".
                if (isSpoken || rune.Value is '@' or '#' || (betweenLetters && rune.Value is '.' or '/') || (nextToDigits && rune.Value == '-'))
                {
                    tokens.Add(new Token(
                        rune.ToString(), Kind.Symbol, isSpoken ? WordCost : 0, SameWriting.ForSymbol(rune.ToString())));
                }
            }
        }

        EndWord();
        MoveCurrencyBehindNumbers(tokens);
        MarkUnits(tokens);
        return tokens;

        void EndWord()
        {
            if (word.Length == 0)
                return;

            var text = word.ToString();
            tokens.Add(isNumber
                ? new Token(text, Kind.Number, WordCost, SameWriting.ForNumber(text))
                : new Token(text, Kind.Word, WordCost));
            word.Clear();
        }
    }

    // Normalize throws for unpaired surrogates and for code points that are no characters, such as U+FFFE.
    private static string WithoutInvalidCharacters(string text)
    {
        var result = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
            result.Append((rune.Value & 0xFFFE) == 0xFFFE || rune.Value is >= 0xFDD0 and <= 0xFDEF ? Rune.ReplacementChar : rune);
        return result.ToString();
    }

    // "$5" is spoken "five dollars".
    private static void MoveCurrencyBehindNumbers(List<Token> tokens)
    {
        for (var i = 0; i + 1 < tokens.Count; i++)
        {
            if (tokens[i].Kind != Kind.Symbol
                || char.GetUnicodeCategory(tokens[i].Text, 0) != UnicodeCategory.CurrencySymbol
                || tokens[i + 1].Kind != Kind.Number)
            {
                continue;
            }

            var end = i + 1;
            while (end + 2 < tokens.Count && tokens[end + 1].Text == "." && tokens[end + 2].Kind == Kind.Number)
                end += 2;
            var currency = tokens[i];
            for (; i < end; i++)
                tokens[i] = tokens[i + 1];
            tokens[end] = currency;
        }
    }

    private static void MarkUnits(List<Token> tokens)
    {
        for (var i = 1; i < tokens.Count; i++)
        {
            if (tokens[i - 1].Kind == Kind.Number && tokens[i].Kind == Kind.Symbol
                && (tokens[i].Text is "%" or "°" || char.GetUnicodeCategory(tokens[i].Text, 0) == UnicodeCategory.CurrencySymbol))
            {
                tokens[i] = tokens[i] with { Kind = Kind.Unit };
            }
        }
    }

    private static bool IsMark(Rune rune) =>
        Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark;

    // About what share of a word one character is, in languages written without spaces; null in others.
    private static int? UnspacedCost(Rune rune) => rune.Value switch
    {
        >= 0x3400 and <= 0x4DBF or >= 0x4E00 and <= 0x9FFF or >= 0xF900 and <= 0xFAFF or >= 0x20000 and <= 0x3347F
            => 5, // Chinese characters
        >= 0x3040 and <= 0x30FF or >= 0x31F0 and <= 0x31FF => 3, // Hiragana, Katakana
        >= 0x0E00 and <= 0x0FFF or >= 0x1000 and <= 0x109F or >= 0x1780 and <= 0x17FF
            => 2, // Thai, Lao, Tibetan, Burmese, Khmer
        _ => null,
    };

    /// <summary>Finds words that the other text writes with several, such as "105" and "one hundred and five".</summary>
    private static class SameWriting
    {
        private static readonly string[] s_small =
        [
            "ZERO", "ONE", "TWO", "THREE", "FOUR", "FIVE", "SIX", "SEVEN", "EIGHT", "NINE", "TEN", "ELEVEN", "TWELVE",
            "THIRTEEN", "FOURTEEN", "FIFTEEN", "SIXTEEN", "SEVENTEEN", "EIGHTEEN", "NINETEEN",
        ];

        private static readonly string[] s_tens =
            ["", "", "TWENTY", "THIRTY", "FORTY", "FIFTY", "SIXTY", "SEVENTY", "EIGHTY", "NINETY"];

        // Without apostrophes, as the tokens are: "don't", "it's", "I'd".
        private static readonly Dictionary<string, string> s_shortenings = new()
        {
            ["AM"] = "M", ["ARE"] = "RE", ["IS"] = "S", ["HAS"] = "S", ["US"] = "S", ["HAVE"] = "VE",
            ["WILL"] = "LL", ["WOULD"] = "D", ["HAD"] = "D", ["NOT"] = "NT",
        };

        private static readonly Dictionary<string, string> s_irregular = new()
        {
            ["CAN NOT"] = "CANT", ["WILL NOT"] = "WONT", ["GOING TO"] = "GONNA", ["WANT TO"] = "WANNA", ["GOT TO"] = "GOTTA",
        };

        private static readonly Dictionary<string, string[][]> s_symbols = new()
        {
            ["%"] = [["PERCENT"], ["PER", "CENT"]], ["&"] = [["AND"]], ["+"] = [["PLUS"]], ["°"] = [["DEGREES"], ["DEGREE"]],
            ["$"] = [["DOLLARS"], ["DOLLAR"]], ["€"] = [["EUROS"], ["EURO"]], ["£"] = [["POUNDS"], ["POUND"]],
            ["@"] = [["AT"]], ["#"] = [["NUMBER"]], ["."] = [["POINT"], ["DOT"]], ["/"] = [["PER"], ["SLASH"]], ["-"] = [["TO"]],
        };

        public static string[][]? ForSymbol(string symbol) => s_symbols.GetValueOrDefault(symbol);

        /// <summary>Replaces each token that <paramref name="other" /> writes with several by those.</summary>
        public static List<Token> Expand(List<Token> tokens, List<Token> other, int restCost)
        {
            var result = new List<Token>();
            foreach (var token in tokens)
            {
                var found = false;
                for (var start = 0; start < other.Count && !found; start++)
                {
                    var length = LengthAt(token, other, start);
                    found = length > 0;
                    if (found)
                    {
                        result.Add(token with { Text = other[start].Text });
                        result.AddRange(other.GetRange(start + 1, length - 1).Select(rest => rest with { Cost = Math.Min(rest.Cost, restCost) }));
                    }
                }

                if (!found)
                    result.Add(token);
            }

            return result;
        }

        /// <summary>How many tokens from <paramref name="start" /> on are the same as this one token; 0 when they aren't.</summary>
        public static int LengthAt(Token token, List<Token> other, int start)
        {
            if (token.Kind == Kind.Word)
            {
                return start + 1 < other.Count && IsShortFor(token.Text, other[start].Text, other[start + 1].Text)
                    ? 2
                    : DottedLengthAt(token.Text, other, start);
            }

            return token.InWords?.FirstOrDefault(words => IsAt(other, start, words))?.Length ?? 0;
        }

        // "PM" as "p.m.": the same letters with dots between them.
        private static int DottedLengthAt(string word, List<Token> other, int start)
        {
            var matched = 0;
            for (var i = start; i < other.Count && other[i].Kind == Kind.Word; i += 2)
            {
                if (string.CompareOrdinal(word, matched, other[i].Text, 0, other[i].Text.Length) != 0)
                    return 0;
                matched += other[i].Text.Length;
                if (matched == word.Length)
                    return i - start + 1;
                if (i + 1 == other.Count || other[i + 1].Text != ".")
                    return 0;
            }

            return 0;
        }

        private static bool IsAt(List<Token> tokens, int start, string[] words) =>
            tokens[start].Text == words[0]
            && start + words.Length <= tokens.Count && !words.Where((word, index) => tokens[start + index].Text != word).Any();

        private static bool IsShortFor(string word, string first, string second) =>
            word[0] == first[0]
            && (word == first + second
            || (s_shortenings.TryGetValue(second, out var ending) && word == first + ending)
            || (s_irregular.TryGetValue($"{first} {second}", out var irregular) && word == irregular));

        // The ways to say a number: in English also as a year or digit by digit, and in Chinese characters.
        public static List<string[]> ForNumber(string digits)
        {
            var result = new List<string>();
            if (long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number < 1_000_000_000_000)
            {
                result.Add(English(number, " AND "));
                result.Add(English(number, " "));
                if (result[0].StartsWith("ONE ", StringComparison.Ordinal))
                    result.AddRange(result.ConvertAll(spelling => $"A{spelling[3..]}"));
                if (digits.Length == 4 && number % 100 > 0)
                    result.Add($"{English(number / 100, " ")} {(number % 100 < 10 ? "OH " : "")}{English(number % 100, " ")}");
                // The minutes of "7:05"
                if (digits.Length == 2 && digits[0] == '0')
                    result.Add($"OH {English(number, " ")}");
                if (number is > 0 and < 10_000)
                {
                    result.Add(Chinese((int)number, oneBeforeTen: false));
                    // 110 is usually written with a one before the ten, 10 never.
                    if (number > 100 && number / 10 % 10 == 1)
                        result.Add(Chinese((int)number, oneBeforeTen: true));
                }
            }

            result.Add(string.Join(' ', digits.Select(digit => char.IsAsciiDigit(digit) ? s_small[digit - '0'] : digit.ToString())));
            return result.ConvertAll(spelling => spelling.Split(' '));
        }

        private static string English(long number, string and)
        {
            foreach (var (size, name) in ((long, string)[])[(1_000_000_000, "BILLION"), (1_000_000, "MILLION"), (1000, "THOUSAND"), (100, "HUNDRED")])
            {
                if (number < size)
                    continue;

                var rest = number % size;
                return $"{English(number / size, and)} {name}" + (rest == 0 ? "" : $"{(rest < 100 ? and : " ")}{English(rest, and)}");
            }

            return number < 20 ? s_small[number]
                : number % 10 == 0 ? s_tens[number / 10]
                : $"{s_tens[number / 10]} {s_small[number % 10]}";
        }

        private static string Chinese(int number, bool oneBeforeTen)
        {
            var result = new List<string>();
            foreach (var (size, name) in ((int, string)[])[(1000, "千"), (100, "百"), (10, "十"), (1, "")])
            {
                var digit = number / size % 10;
                if (digit == 0)
                {
                    // 105 has a zero for the skipped tens: without it, it would be 150.
                    if (result.Count > 0 && result[^1] != "零" && number % size > 0)
                        result.Add("零");
                    continue;
                }

                if (digit > 1 || size != 10 || oneBeforeTen)
                    result.Add("一二三四五六七八九"[digit - 1].ToString());
                if (name.Length > 0)
                    result.Add(name);
            }

            return string.Join(' ', result);
        }
    }
}
