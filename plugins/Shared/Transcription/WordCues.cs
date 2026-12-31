using System.Globalization;
using System.Text;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Plugins.Shared.Transcription;

/// <summary>Groups a transcript's timed words into subtitle cues, with Soniox's limits.</summary>
internal static class WordCues
{
    private const int MaxCueCharacters = 84;
    private const double MaxCueMilliseconds = 6000;
    private const double PauseMilliseconds = 750;

    /// <summary>A sentence end closes a cue only from this length, so "Yes." joins the next sentence.</summary>
    private const int MinSentenceCharacters = 20;

    private static readonly char[] s_sentenceEnds = ['.', '!', '?', '…', '。', '！', '？', '؟', '।'];
    private static readonly char[] s_trailingClosers = ['"', '\'', '”', '’', '»', '«', ')', ']', '」', '』'];

    /// <summary>A trimmed, non-empty word with its times in milliseconds, or null where the provider sent none.</summary>
    internal readonly record struct Word(string Text, double? Start, double? End);

    // Cues are consecutive slices of the transcript, so none of its text is lost and languages written
    // without spaces get none. A word without usable times goes to the cue before or after it.
    // The timings cover the same text word by word, so local speaker labels can split a cue between voices.
    internal static (List<PluginTranscriptionSegment> Cues, List<VocabularyTokenTiming> Timings) Build(
        IReadOnlyList<Word> words,
        string text)
    {
        if (WordEnds(words, text) is not { } ends)
        {
            text = Join(words);
            ends = WordEnds(words, text)!;
        }

        var cues = new List<PluginTranscriptionSegment>();
        var timed = new List<(int Position, bool StartsCue, double Start, double End)>();
        var hasTimes = false;
        double start = 0, end = 0, lastWordStart = 0;
        int textStart = 0, textEnd = 0;

        for (var i = 0; i < words.Count; i++)
        {
            var fits = text.AsSpan(textStart, ends[i] - textStart).Trim().Length <= MaxCueCharacters;
            if (words[i] is not { Start: { } wordStart, End: { } wordEnd }
                || wordEnd <= wordStart
                || wordStart < lastWordStart)
            {
                if (hasTimes && fits && !EndsSentence(text.AsSpan(textStart, textEnd - textStart)))
                    textEnd = ends[i];
                continue;
            }

            if (hasTimes
                && (!fits
                    || wordStart - end > PauseMilliseconds
                    || Math.Max(end, wordEnd) - start > MaxCueMilliseconds
                    || EndsSentence(text.AsSpan(textStart, textEnd - textStart))))
            {
                Close();
                hasTimes = false;
            }

            timed.Add((textEnd, !hasTimes, wordStart, wordEnd));
            if (!hasTimes)
            {
                start = wordStart;
                end = wordEnd;
                hasTimes = true;
            }

            end = Math.Max(end, wordEnd);
            lastWordStart = wordStart;
            textEnd = ends[i];
        }

        if (!hasTimes)
            return ([], []);

        textEnd = text.Length;
        Close();
        // The host starts a word at a leading space; without one, a cue's first word could join the previous cue's last.
        var timings = timed.Select((word, i) => new VocabularyTokenTiming(
            (word.StartsCue ? " " : "") + text[word.Position..(i + 1 < timed.Count ? timed[i + 1].Position : text.Length)],
            word.Start / 1000,
            word.End / 1000));
        return (cues, timings.ToList());

        void Close()
        {
            cues.Add(new PluginTranscriptionSegment(text[textStart..textEnd].Trim(), start / 1000, end / 1000));
            textStart = textEnd;
        }
    }

    private static string Join(IReadOnlyList<Word> words)
    {
        var text = new StringBuilder();
        foreach (var (word, _, _) in words)
        {
            if (text.Length > 0 && !(IsUnspaced(text[^1]) && IsUnspaced(word[0])))
                text.Append(' ');
            text.Append(word);
        }

        return text.ToString();
    }

    // Chinese and Japanese, the same ranges as the host's SpeakerAttribution.
    private static bool IsUnspaced(char character) =>
        character is >= '\u3000' and <= '\u30FF'
            or >= '\u3400' and <= '\u4DBF'
            or >= '\u4E00' and <= '\u9FFF'
            or >= '\uFF00' and <= '\uFFEF';

    // Where each word ends in the transcript, or null when one can't be found after the previous.
    private static int[]? WordEnds(IReadOnlyList<Word> words, string text)
    {
        var ends = new int[words.Count];
        var cursor = 0;
        for (var i = 0; i < ends.Length; i++)
        {
            var match = text.IndexOf(words[i].Text, cursor, StringComparison.Ordinal);
            if (match < 0)
                return null;

            // Punctuation the words leave out belongs to the word before it.
            while (i > 0 && cursor < match)
            {
                // French puts a space before these marks.
                if (char.IsWhiteSpace(text[cursor]) && cursor + 1 < match && text[cursor + 1] is '?' or '!' or '…')
                    cursor++;
                if (!IsTrailingPunctuation(text[cursor]))
                    break;
                ends[i - 1] = ++cursor;
            }

            cursor = match + words[i].Text.Length;
            ends[i] = cursor;
        }

        return ends;
    }

    private static bool IsTrailingPunctuation(char character) =>
        char.IsPunctuation(character)
        && char.GetUnicodeCategory(character) is not (UnicodeCategory.OpenPunctuation or UnicodeCategory.InitialQuotePunctuation);

    private static bool EndsSentence(ReadOnlySpan<char> cue)
    {
        var trimmed = cue.Trim();
        if (trimmed.Length < MinSentenceCharacters)
            return false;

        trimmed = trimmed.TrimEnd(s_trailingClosers);
        return trimmed.Length > 0 && s_sentenceEnds.Contains(trimmed[^1]);
    }
}
