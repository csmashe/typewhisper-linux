using System.Text;
using System.Text.RegularExpressions;
using TypeWhisper.Core.Models;

namespace TypeWhisper.Core.Services;

/// <summary>
///     Strips recognized trailing spoken commands ("press enter", "new line", "new paragraph",
///     "cancel") from transcribed text, including stacked commands, and reports the resulting
///     <see cref="VoiceCommandParseResult" />.
/// </summary>
public static partial class VoiceCommandParser
{
    private static readonly Regex s_pressEnterSuffix = BuildSuffixRegex("press enter");
    private static readonly Regex s_newParagraphSuffix = BuildSuffixRegex("new paragraph");
    private static readonly Regex s_newLineSuffix = BuildSuffixRegex("new line");
    private static readonly Regex s_cancelSuffix = BuildSuffixRegex("cancel");

    /// <summary>Strips trailing spoken commands from <paramref name="text" /> and returns the resulting text and insertion flags.</summary>
    /// <param name="text">The transcribed text.</param>
    /// <param name="recognizePressEnter">False keeps a trailing "press enter" as words.</param>
    public static VoiceCommandParseResult Parse(string text, bool recognizePressEnter = true)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return new VoiceCommandParseResult(text);
        }

        var trailingOutput = new StringBuilder();
        // Earlier steps may already have turned "new line" into a break.
        var current = EdgeLineBreaks.Leading(text) + text.TrimStart();
        current = EdgeLineBreaks.Trailing(current).Length > 0
            ? TakeTrailingBreaks(current, trailingOutput)
            : current.TrimEnd();
        var autoEnter = false;
        var sawCancel = false;

        // Repeatedly strip recognized trailing commands so stacked commands like
        // "hello new line press enter" are handled correctly.
        while (true)
        {
            // Resolved after the loop: reparsing the remainder per "cancel" is exponential.
            if (TryRemoveSuffix(current, s_cancelSuffix, out var withoutCancel))
            {
                sawCancel = true;
                current = TrimBeforeCommand(withoutCancel, trailingOutput);
                continue;
            }

            if (recognizePressEnter && TryRemoveSuffix(current, s_pressEnterSuffix, out var withoutEnter))
            {
                autoEnter = true;
                current = TrimBeforeCommand(withoutEnter, trailingOutput);
                continue;
            }

            if (TryRemoveSuffix(current, s_newParagraphSuffix, out var withoutParagraph))
            {
                trailingOutput.Insert(0, "\n\n");
                current = TrimBeforeCommand(withoutParagraph, trailingOutput);
                continue;
            }

            if (TryRemoveSuffix(current, s_newLineSuffix, out var withoutLine))
            {
                trailingOutput.Insert(0, "\n");
                current = TrimBeforeCommand(withoutLine, trailingOutput);
                continue;
            }

            break;
        }

        if (sawCancel && string.IsNullOrWhiteSpace(current))
        {
            return new VoiceCommandParseResult("", CancelInsertion: true);
        }

        return new VoiceCommandParseResult(current + trailingOutput, autoEnter);
    }

    private static Regex BuildSuffixRegex(string phrase)
    {
        var escaped = Regex.Escape(phrase).Replace(@"\ ", @"\s+");
        return new Regex(
            $@"(?<=^|\s){escaped}[\s,.;:!?]*$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled
        );
    }

    private static bool TryRemoveSuffix(string text, Regex suffix, out string result)
    {
        if (!suffix.IsMatch(text))
        {
            result = text;
            return false;
        }

        result = suffix.Replace(text, "");
        return true;
    }

    private static string TrimBeforeCommand(string text, StringBuilder trailingOutput)
    {
        // Breaks after orphaned punctuation would hide it from the regex.
        var trimmed = TakeTrailingBreaks(text, trailingOutput);
        return TakeTrailingBreaks(OrphanedPunctuationRegex().Replace(trimmed, ""), trailingOutput);
    }

    /// <summary>Moves line breaks at the end of the text to the output and drops the spaces and clause marks around them.</summary>
    private static string TakeTrailingBreaks(string text, StringBuilder trailingOutput)
    {
        var end = text.Length;
        while (end > 0 && (char.IsWhiteSpace(text[end - 1]) || text[end - 1] is ',' or ';' or ':'))
        {
            end--;
        }

        trailingOutput.Insert(0, string.Concat(text[end..].Where(character => character is '\n' or '\r')));
        return text[..end];
    }

    // Punctuation alone on the last line belongs to a removed command, not to a sentence.
    [GeneratedRegex(@"(?<=^|\n)[ \t]*[,.;:!?][ \t,.;:!?]*$")]
    private static partial Regex OrphanedPunctuationRegex();
}
