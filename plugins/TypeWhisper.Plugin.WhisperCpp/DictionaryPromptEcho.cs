using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Plugin.WhisperCpp;

/// <summary>One decode, with its token count and geometric mean token probability (null when not measured).</summary>
internal sealed record WhisperDecode(
    PluginTranscriptionResult Result,
    int TokenCount = 0,
    double? TokenProbability = null
);

/// <summary>
/// Recognizes transcripts that may only repeat the dictionary prompt. Without speech, Whisper often returns
/// the terms or pieces of them ("Kwek" for "Kwyjibo"), or markers such as "[BLANK_AUDIO]" it would otherwise drop.
/// </summary>
internal static partial class DictionaryPromptEcho
{
    // Measured with Base and Small Q5 on household noise and speech.
    private const double ConfidentTokenProbability = 0.7;
    private const double SpeechTokensPerSecond = 2.5;

    /// <summary>
    /// Whether the transcript is only non-speech markers or sounds, or every word of it matches a prompt word
    /// or starts with the same two letters.
    /// </summary>
    internal static bool IsSuspected(string? text, string prompt)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var words = SpokenWords(text);
        if (words.Count == 0)
            return NonSpeechMarkerRegex().IsMatch(text) || SoundRegex().IsMatch(text);

        // Unstripped: a dictionary term such as "(OpenAI)" is not a non-speech marker.
        var promptWords = Words(prompt);
        return words.All(word => promptWords.Any(promptWord => Resembles(word, promptWord)));
    }

    /// <summary>
    /// Whether the decoder wrote little text for the audio's length, or was unsure of it, as it mostly is with
    /// noise. Slow, quiet and very short speech looks the same, so this alone never justifies dropping text.
    /// A single word is never doubted: without the terms, Whisper misses some that were spoken.
    /// </summary>
    internal static bool MayBeInvented(WhisperDecode decode) =>
        decode.TokenProbability is { } probability
        && !IsSingleWord(decode.Result.Text)
        && (probability < ConfidentTokenProbability
            || decode.TokenCount < SpeechTokensPerSecond * decode.Result.DurationSeconds);

    /// <summary>Whether the transcript holds non-speech markers and nothing else but punctuation and whitespace.</summary>
    internal static bool IsOnlyNonSpeechMarkers(string? text) =>
        !string.IsNullOrWhiteSpace(text)
        && NonSpeechMarkerRegex().IsMatch(text)
        && Words(NonSpeechMarkerRegex().Replace(text, " ")).Count == 0;

    /// <summary>Whether the transcript contains anything besides punctuation, whitespace and non-speech markers.</summary>
    internal static bool HasWords(string? text) => SpokenWords(text).Count > 0;

    // Count whitespace-delimited words so "Don't" stays together. Annotations and
    // detached punctuation do not turn a short answer into a sentence.
    private static bool IsSingleWord(string text) =>
        WithoutAnnotations(text).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Count(part => part.EnumerateRunes().Any(Rune.IsLetterOrDigit)) == 1;

    private static bool Resembles(string word, string promptWord) =>
        string.Equals(word, promptWord, StringComparison.OrdinalIgnoreCase)
        || TwoLetterPrefix(word) is { } prefix
        && string.Equals(prefix, TwoLetterPrefix(promptWord), StringComparison.OrdinalIgnoreCase);

    // Two runes, not two UTF-16 units, so a supplementary letter is not a prefix on its own.
    private static string? TwoLetterPrefix(string word)
    {
        var length = 0;
        var letters = 0;
        foreach (var rune in word.EnumerateRunes())
        {
            length += rune.Utf16SequenceLength;
            if (++letters == 2)
                return word[..length];
        }

        return null;
    }

    private static List<string> SpokenWords(string? text) =>
        Words(text is null ? null : WithoutAnnotations(text));

    private static string WithoutAnnotations(string text) =>
        SoundRegex().Replace(NonSpeechMarkerRegex().Replace(text, " "), " ");

    // NFC, so a precomposed and a decomposed "é" compare equal. Runes, so supplementary letters such as "𠮷"
    // count; combining marks keep Indic and Thai words whole.
    private static List<string> Words(string? text)
    {
        var words = new List<string>();
        if (string.IsNullOrWhiteSpace(text))
            return words;

        var word = new StringBuilder();
        foreach (var rune in text.Normalize(NormalizationForm.FormC).EnumerateRunes())
        {
            if (Rune.IsLetterOrDigit(rune)
                || Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark)
            {
                word.Append(rune);
                continue;
            }

            if (word.Length == 0)
                continue;

            words.Add(word.ToString());
            word.Clear();
        }

        if (word.Length > 0)
            words.Add(word.ToString());
        return words;
    }

    // The same markers as the host's WhisperHallucinationFilter.IsNonSpeechAnnotation.
    [GeneratedRegex(@"\[[^\[\]]*\]|\([^()]*\)")]
    private static partial Regex NonSpeechMarkerRegex();

    // Sounds as Large v3 Turbo writes them ("*Rain*"). They don't confirm speech, but unlike the markers above
    // they are not removed from the transcript.
    [GeneratedRegex(@"\*[^*]*\*")]
    private static partial Regex SoundRegex();
}
