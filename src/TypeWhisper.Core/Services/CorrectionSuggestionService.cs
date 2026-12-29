using TypeWhisper.Core.Models;

namespace TypeWhisper.Core.Services;

/// <summary>
///     Derives a learnable find/replace <see cref="CorrectionSuggestion" /> from a single user edit
///     by diffing the inserted and corrected text, but only for small, safe word-level changes.
/// </summary>
public sealed class CorrectionSuggestionService
{
    private const int MaxChangedWords = 5;

    /// <summary>Only undo an individual idle edit when its original word is back at the same unambiguous position.</summary>
    public static IEnumerable<string> RestoredWords(string insertedText, string editedText, IEnumerable<string> learned)
    {
        var original = Tokenize(insertedText);
        var edited = Tokenize(editedText);
        if (original.Count != edited.Count)
            yield break;

        foreach (var word in learned)
        {
            Predicate<Token> matches = token => token.Trimmed.Equals(word, StringComparison.OrdinalIgnoreCase);
            var index = original.FindIndex(matches);
            if (index >= 0 && edited[index].Trimmed == word
                && original.FindLastIndex(matches) == index
                && edited.FindIndex(matches) == index && edited.FindLastIndex(matches) == index)
                yield return word;
        }
    }

    public static IReadOnlyList<CorrectionSuggestion> GenerateSuggestions(
        string insertedText,
        string correctedText
    )
    {
        var originalTokens = Tokenize(insertedText);
        var correctedTokens = Tokenize(correctedText);

        if (originalTokens.Count == 0 || correctedTokens.Count == 0)
        {
            return [];
        }

        var prefixLength = CountCommonPrefix(originalTokens, correctedTokens);
        var suffixLength = CountCommonSuffix(originalTokens, correctedTokens, prefixLength);

        var originalChanged = originalTokens
            .Skip(prefixLength)
            .Take(originalTokens.Count - prefixLength - suffixLength)
            .ToList();
        var correctedChanged = correctedTokens
            .Skip(prefixLength)
            .Take(correctedTokens.Count - prefixLength - suffixLength)
            .ToList();

        if (
            !IsSuggestionSafe(
                originalTokens.Count,
                correctedTokens.Count,
                originalChanged,
                correctedChanged
            )
        )
        {
            return [];
        }

        var original = string.Join(' ', originalChanged.Select(token => token.Trimmed));
        var replacement = string.Join(' ', correctedChanged.Select(token => token.Trimmed));
        if (string.Equals(original, replacement, StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        var changedWordCount = Math.Max(originalChanged.Count, correctedChanged.Count);
        var totalWordCount = Math.Max(originalTokens.Count, correctedTokens.Count);
        // Confidence is the fraction of unchanged words, clamped so it is never zero or perfect.
        var confidence = Math.Clamp(1.0 - changedWordCount / (double)totalWordCount, 0.1, 0.95);

        return
        [
            new CorrectionSuggestion
            {
                Original = original, Replacement = replacement, Confidence = Math.Round(confidence, 2),
            },
        ];
    }

    /// <summary>
    ///     Like <see cref="GenerateSuggestions" />, but returns one suggestion per run of changed words
    ///     instead of one block from the first to the last, so words fixed apart from each other stay
    ///     separate. Words that changed next to each other stay together.
    /// </summary>
    public static IReadOnlyList<CorrectionSuggestion> GenerateSeparateSuggestions(
        string insertedText,
        string correctedText
    )
    {
        var original = Tokenize(insertedText);
        var corrected = Tokenize(correctedText);
        var runs = FindChangedRuns(original, corrected);

        // More than half the words changed: a rewrite, not a set of corrections.
        var total = Math.Max(original.Count, corrected.Count);
        if (total > 3 && runs.Sum(run => Math.Max(run.Original.Count, run.Corrected.Count)) > total / 2)
        {
            return [];
        }

        return runs
            .Where(run => IsSuggestionSafe(original.Count, corrected.Count, run.Original, run.Corrected))
            .Select(run => new CorrectionSuggestion(
                string.Join(' ', run.Original.Select(token => token.Trimmed)),
                string.Join(' ', run.Corrected.Select(token => token.Trimmed))
            ))
            .ToList();
    }

    // The word runs left between the words that stay unchanged when one text is turned into the other
    // with the fewest edits.
    private static List<(List<Token> Original, List<Token> Corrected)> FindChangedRuns(
        List<Token> original,
        List<Token> corrected
    )
    {
        var prefix = CountCommonPrefix(original, corrected);
        var suffix = CountCommonSuffix(original, corrected, prefix);
        var originalEnd = original.Count - suffix;
        var correctedEnd = corrected.Count - suffix;

        // edits[i, j]: the fewest changed, added or removed words from words i and j on, up to the suffix.
        var edits = new int[originalEnd + 1, correctedEnd + 1];
        for (var i = originalEnd; i >= prefix; i--)
        {
            for (var j = correctedEnd; j >= prefix; j--)
            {
                if (i == originalEnd || j == correctedEnd)
                {
                    edits[i, j] = originalEnd - i + correctedEnd - j;
                }
                else if (TokensEqual(original[i], corrected[j]))
                {
                    edits[i, j] = edits[i + 1, j + 1];
                }
                else
                {
                    edits[i, j] = 1 + Math.Min(
                        edits[i + 1, j + 1],
                        Math.Min(edits[i + 1, j], edits[i, j + 1])
                    );
                }
            }
        }

        // Either side of a run can be empty: words added, removed, or nothing between two shared words.
        var runs = new List<(List<Token>, List<Token>)>();
        var (runO, runC) = (prefix, prefix);
        var (o, c) = (prefix, prefix);
        while (o < originalEnd && c < correctedEnd)
        {
            if (TokensEqual(original[o], corrected[c]))
            {
                runs.Add((original[runO..o], corrected[runC..c]));
                (runO, runC) = (++o, ++c);
            }
            else if (edits[o, c] == 1 + edits[o + 1, c + 1])
            {
                o++;
                c++;
            }
            else if (edits[o, c] == 1 + edits[o + 1, c])
            {
                o++;
            }
            else
            {
                c++;
            }
        }

        runs.Add((original[runO..originalEnd], corrected[runC..correctedEnd]));
        return runs;
    }

    private static bool IsSuggestionSafe(
        int originalTokenCount,
        int correctedTokenCount,
        IReadOnlyList<Token> originalChanged,
        IReadOnlyList<Token> correctedChanged
    )
    {
        if (originalChanged.Count == 0 || correctedChanged.Count == 0)
        {
            return false;
        }

        if (originalChanged.Count > MaxChangedWords || correctedChanged.Count > MaxChangedWords)
        {
            return false;
        }

        // If more than half the words changed, treat the edit as a full rewrite rather than a correction
        var maxTotal = Math.Max(originalTokenCount, correctedTokenCount);
        var maxChanged = Math.Max(originalChanged.Count, correctedChanged.Count);
        if (maxTotal > 3 && maxChanged > maxTotal / 2)
        {
            return false;
        }

        // Reject any changed token that straddles a line break. Tokenize only splits on
        // spaces, so a word adjacent to a newline gloms into one token (e.g. "foo\nbar");
        // a correction that embeds a line break is never a sensible word-level fix in
        // either the history or target-app flow.
        if (
            originalChanged
                .Concat(correctedChanged)
                .Any(token => token.Trimmed.Contains('\n') || token.Trimmed.Contains('\r'))
        )
        {
            return false;
        }

        // Avoid learning apostrophe-only churn from contractions or straight-vs-curly quote changes.
        return !originalChanged
            .Concat(correctedChanged)
            .Any(token => token.Trimmed.Contains('\'') || token.Trimmed.Contains('’'));
    }

    private static int CountCommonPrefix(
        IReadOnlyList<Token> original,
        IReadOnlyList<Token> corrected
    )
    {
        var count = 0;
        while (
            count < original.Count
            && count < corrected.Count
            && TokensEqual(original[count], corrected[count])
        )
        {
            count++;
        }

        return count;
    }

    private static int CountCommonSuffix(
        IReadOnlyList<Token> original,
        IReadOnlyList<Token> corrected,
        int prefixLength
    )
    {
        var count = 0;
        while (
            original.Count - count - 1 >= prefixLength
            && corrected.Count - count - 1 >= prefixLength
            && TokensEqual(
                original[original.Count - count - 1],
                corrected[corrected.Count - count - 1]
            )
        )
        {
            count++;
        }

        return count;
    }

    private static bool TokensEqual(Token left, Token right)
    {
        return string.Equals(left.Normalized, right.Normalized, StringComparison.OrdinalIgnoreCase);
    }

    private static List<Token> Tokenize(string text)
    {
        return text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(token =>
            {
                var trimmed = token.Trim(
                    ' ',
                    '\t',
                    '\r',
                    '\n',
                    '.',
                    ',',
                    ';',
                    ':',
                    '!',
                    '?',
                    '"',
                    '(',
                    ')',
                    '[',
                    ']'
                );
                return new Token(trimmed, trimmed.ToUpperInvariant());
            })
            .Where(token => token.Trimmed.Length > 0)
            .ToList();
    }

    private sealed record Token(string Trimmed, string Normalized);
}