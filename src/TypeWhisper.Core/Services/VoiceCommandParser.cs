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
    // Room for a misheard command and a few fillers.
    private const int MaxSpokenCommandWords = 8;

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
        var current = TrimEdges(text, trailingOutput);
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

    /// <summary>
    ///     Like <see cref="Parse" />, for text that later steps will still correct and expand: finds the commands
    ///     as those steps would read them, and leaves words alone that belong to a snippet or a longer correction.
    /// </summary>
    /// <param name="text">The spoken text, before anything generated is added to it.</param>
    /// <param name="recognizePressEnter">False keeps a trailing "press enter" as words.</param>
    /// <param name="correct">Repairs misheard words, such as "presenter" for "press enter".</param>
    /// <param name="clean">Removes fillers, such as the "uh" in "press enter uh".</param>
    /// <param name="isSnippet">Whether a snippet trigger covers any of the text from the given index on.</param>
    public static VoiceCommandParseResult ParseSpoken(
        string text,
        bool recognizePressEnter,
        Func<string, string> correct,
        Func<string, string> clean,
        Func<string, int, bool> isSnippet
    )
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return new VoiceCommandParseResult(text);
        }

        var trailingOutput = new StringBuilder();
        var current = TrimEdges(text, trailingOutput);
        var autoEnter = false;
        var sawCancel = false;
        var sawCommand = false;

        while (TryFindSpokenCommand(out var start, out var command))
        {
            sawCommand = true;
            autoEnter |= command.AutoEnter;
            sawCancel |= command.CancelInsertion;
            trailingOutput.Insert(0, command.Text);
            current = TrimBeforeCommand(current[..start], trailingOutput);
        }

        // A filler before the command, as in "uh, press enter", is nothing to insert or answer.
        if (sawCommand && string.IsNullOrWhiteSpace(correct(clean(current))))
        {
            current = "";
        }

        return sawCancel && current.Length == 0
            ? new VoiceCommandParseResult("", CancelInsertion: true)
            : new VoiceCommandParseResult(current + trailingOutput, autoEnter);

        bool TryFindSpokenCommand(out int start, out VoiceCommandParseResult command)
        {
            foreach (var word in WordStartFromEndRegex().Matches(current).Take(MaxSpokenCommandWords))
            {
                start = word.Index;
                var ending = current[start..];
                var corrected = correct(ending);
                if ((IsOnlyCommands(corrected, out command) || IsOnlyCommands(correct(clean(ending)), out command))
                    && correct(current) == correct(current[..start]) + corrected)
                {
                    return !isSnippet(current, start);
                }
            }

            start = 0;
            command = new VoiceCommandParseResult("");
            return false;
        }

        bool IsOnlyCommands(string words, out VoiceCommandParseResult command)
        {
            command = Parse(words, recognizePressEnter);
            return !string.IsNullOrWhiteSpace(words) && string.IsNullOrWhiteSpace(command.Text);
        }
    }

    /// <summary>Trims the text but keeps line breaks at either end, without the spaces and clause marks around them.</summary>
    public static string TrimEdges(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return text;
        }

        var trailingOutput = new StringBuilder();
        return TrimEdges(text, trailingOutput) + trailingOutput;
    }

    private static string TrimEdges(string text, StringBuilder trailingOutput)
    {
        // Earlier steps may already have turned "new line" into a break.
        var current = EdgeLineBreaks.Leading(text) + text.TrimStart();
        return EdgeLineBreaks.Trailing(current).Length > 0
            ? TakeTrailingBreaks(current, trailingOutput)
            : current.TrimEnd();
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

    [GeneratedRegex(@"(?<!\S)\S", RegexOptions.RightToLeft)]
    private static partial Regex WordStartFromEndRegex();
}
