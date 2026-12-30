using System.Globalization;
using System.Text;

namespace TypeWhisper.Core.Services;

/// <summary>Joins the segments a live transcription confirms one after another.</summary>
internal static class TranscriptSegmentJoiner
{
    // Without ’, », “ and straight quotes, which can also open a word or a quotation.
    private const string ClosingMarks = ".,!?;:)]}”…،؛؟۔।॥。，、！？；：．）］｝」』】》〉";

    /// <summary>
    ///     Appends <paramref name="segment" /> to <paramref name="text" /> with a space, or with nothing
    ///     between two Chinese or Japanese characters and before closing punctuation. Both arguments are
    ///     expected without surrounding whitespace.
    /// </summary>
    public static string Append(string text, string segment)
    {
        if (text.Length == 0 || segment.Length == 0)
        {
            return text + segment;
        }

        var joinsDirectly = StartsWithClosingPunctuation(segment)
            || (IsCjkEdge(text, fromEnd: true) && (segment[0] == '”' || IsCjkEdge(segment, fromEnd: false)));
        return joinsDirectly ? text + segment : $"{text} {segment}";
    }

    private static bool StartsWithClosingPunctuation(string segment)
    {
        var rest = segment.AsSpan().TrimStart(ClosingMarks);
        if (rest.Length == segment.Length)
        {
            return false;
        }

        // A dot can also start a word, as in ".NET", ".5" or "...and", and Swedish opens quotations with ”.
        return segment[0] is not ('.' or '…' or '”') || rest.IsEmpty || !char.IsLetterOrDigit(rest[0]);
    }

    private static bool IsCjkEdge(string text, bool fromEnd)
    {
        var rest = text.AsSpan();
        while (!rest.IsEmpty)
        {
            Rune rune;
            int length;
            if (fromEnd)
            {
                Rune.DecodeLastFromUtf16(rest, out rune, out length);
                rest = rest[..^length];
            }
            else
            {
                Rune.DecodeFromUtf16(rest, out rune, out length);
                rest = rest[length..];
            }

            // Chinese shares these marks with Western text, so the character behind them decides. The
            // same goes for a combining mark or variation selector and its base character.
            if (rune.Value is '“' or '”' or '‘' or '’' or '…' or '—'
                || Rune.GetUnicodeCategory(rune) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            return DictationInsertionText.IsCjk(rune.ToString())
                || (rune.Value is >= 0xFF01 and <= 0xFF60 && !Rune.IsLetterOrDigit(rune)); // Fullwidth punctuation
        }

        return false;
    }
}
