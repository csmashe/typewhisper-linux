using System.Globalization;
using System.Text;
using System.Text.Json;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.Plugins.Shared.Transcription;

namespace TypeWhisper.Plugin.OpenRouter;

/// <summary>Turns the timed words of an answer into cues, if they carry its text and have plausible times.</summary>
internal static class OpenRouterWords
{
    private const int MaxUntimedInARow = 3;
    private const double MaxStepBackMilliseconds = 1000;

    // Services round the duration they report, and a word may end in the silence after it.
    private const double DurationTolerance = 1.1;
    private const double DurationMarginSeconds = 2;

    /// <summary>The cues and word timings; both empty when the words are missing or unfit.</summary>
    internal static (List<PluginTranscriptionSegment> Cues, List<VocabularyTokenTiming> Timings) Read(
        JsonElement root, string text, double lengthSeconds, bool removeSpeakerMarkers)
    {
        var entries = ReadEntries(root, removeSpeakerMarkers);
        // Some services write a sound such as "(laughter)" into the text too.
        var words = InTextSpelling(entries.Where(entry => !entry.IsEvent), text) ?? InTextSpelling(entries, text);
        return words is not null && HasPlausibleTimes(words, lengthSeconds) ? WordCues.Build(words, text) : ([], []);
    }

    // The spoken words as the text writes them, or null when they aren't exactly the words of the text. Case,
    // punctuation and symbols don't count: many services leave them out of the words.
    private static List<WordCues.Word>? InTextSpelling(IEnumerable<(WordCues.Word Word, bool IsEvent)> entries, string text)
    {
        var result = new List<WordCues.Word>();
        var position = 0;
        int? eventStart = null;
        foreach (var (word, isEvent) in entries)
        {
            var start = -1;
            foreach (var letter in word.Text.EnumerateRunes().Where(IsLetter))
            {
                if (NextLetter() is not { } expected || Rune.ToUpperInvariant(expected) != Rune.ToUpperInvariant(letter))
                    return null;

                if (start < 0)
                    start = position;
                position += expected.Utf16SequenceLength;
            }

            if (start < 0)
                continue;

            // The sign in "5€" stays with its number.
            while (position < text.Length && char.IsSymbol(text[position]))
                position++;

            // A sound in the text goes to the word after it, which can otherwise be mistaken for it: "(music) music".
            if (isEvent)
            {
                eventStart ??= start;
                continue;
            }

            result.Add(word with { Text = text[(eventStart ?? start)..position] });
            eventStart = null;
        }

        return NextLetter() is null ? result : null;

        Rune? NextLetter()
        {
            for (; position < text.Length; position++)
            {
                if (Rune.TryGetRuneAt(text, position, out var rune) && IsLetter(rune))
                    return rune;
            }

            return null;
        }
    }

    /// <summary>A letter or digit, or part of a letter such as a vowel sign in Hindi.</summary>
    internal static bool IsLetter(Rune character) =>
        Rune.IsLetterOrDigit(character)
        // The second half of an emoji such as "☀️" is a mark too.
        || character.Value is not (>= 0xFE00 and <= 0xFE0F)
        && Rune.GetUnicodeCategory(character) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark;

    // A cue also takes the words without a usable time around it. With many of those, or after a word that is
    // timed far too late, one short cue would hold much of the text.
    private static bool HasPlausibleTimes(List<WordCues.Word> words, double lengthSeconds)
    {
        var limit = lengthSeconds > 0 ? (lengthSeconds * DurationTolerance + DurationMarginSeconds) * 1000 : double.MaxValue;
        int untimed = 0, untimedInARow = 0;
        double lastStart = 0;
        foreach (var word in words)
        {
            if (word is { Start: { } start, End: { } end } && end > start)
            {
                if (start < lastStart - MaxStepBackMilliseconds || end > limit)
                    return false;

                if (start >= lastStart)
                {
                    lastStart = start;
                    untimedInARow = 0;
                    continue;
                }
            }

            untimed++;
            if (++untimedInARow > MaxUntimedInARow)
                return false;
        }

        return untimed * 3 <= words.Count;
    }

    private static List<(WordCues.Word Word, bool IsEvent)> ReadEntries(JsonElement root, bool removeSpeakerMarkers)
    {
        var result = new List<(WordCues.Word, bool)>();
        var afterMarker = false;
        if (!root.TryGetProperty("words", out var words) || words.ValueKind != JsonValueKind.Array)
            return result;

        foreach (var word in words.EnumerateArray())
        {
            if (word.ValueKind != JsonValueKind.Object
                || !word.TryGetProperty("word", out var wordText)
                || wordText.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            var text = wordText.GetString()!;
            // An audio event is a sound such as "(laughter)", not speech.
            var isEvent = word.TryGetProperty("type", out var type)
                && type.ValueKind == JsonValueKind.String
                && type.ValueEquals("audio_event");
            if (removeSpeakerMarkers)
            {
                // The words of a split description can be the same as the spoken ones.
                if (!isEvent && FishAudioSpeakerMarkers.EndsInSound(text, afterMarker))
                    return [];
                text = FishAudioSpeakerMarkers.Remove(text, ref afterMarker);
            }

            result.Add((new WordCues.Word(text, Milliseconds(word, "start"), Milliseconds(word, "end")), isEvent));
        }

        return result;

        // Rounded, so that 0.07 s is 70 ms and not 70.00000000000001.
        static double? Milliseconds(JsonElement word, string name) =>
            OpenRouterPlugin.Seconds(word, name) is { } seconds ? Math.Round(seconds * 1000) : null;
    }
}
