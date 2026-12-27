using System.Buffers;
using System.Globalization;
using System.Text;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Plugin.FishAudio;

// Models, languages and dictionary rules follow upstream's Fish Audio 1.0.0 (TypeWhisper/typewhisper-win#839).

/// <summary>How dictations are transcribed.</summary>
internal static class FishAudioModes
{
    /// <summary>Dictations stream to Transcribe Stream 2, which also writes the final text. Recordings and files use Transcribe 2 Pro.</summary>
    internal const string Live = "live";

    /// <summary>Every recording goes to Transcribe 2 Pro after it stops; nothing streams to Fish Audio.</summary>
    internal const string Batch = "batch";

    internal static IReadOnlyList<string> All { get; } = [Live, Batch];

    internal static string Normalize(string? mode) => mode is not null && All.Contains(mode) ? mode : Live;
}

internal static class FishAudioModels
{
    /// <summary>
    /// The model for recordings and files, sent in the <c>model</c> header: a missing or misspelled header silently falls
    /// back to Transcribe 1.
    /// </summary>
    internal const string BatchModelId = "transcribe-2-pro";
    internal const string BatchModelName = "Transcribe 2 Pro";

    /// <summary>The model for live dictation; without the header the realtime endpoint uses Transcribe Stream 1.</summary>
    internal const string StreamModelId = "transcribe-stream-2";

    /// <summary>
    /// The languages Fish Audio's speech-to-text labels (<c>language_code</c> in the realtime reference). Transcribe 2 Pro
    /// takes more, but these are the ones both models know.
    /// </summary>
    internal static IReadOnlyList<string> Languages { get; } = Array.AsReadOnly(
    [
        "ar", "zh", "cs", "da", "nl", "en", "fi", "fr", "de", "el", "hi", "hu", "id", "it", "ja",
        "ko", "mk", "ms", "fa", "pl", "pt", "ro", "ru", "es", "sv", "tl", "th", "tr", "vi",
    ]);

    /// <summary>
    /// The codes Transcribe Stream 2 takes as <c>language_hints</c>. Not the same set as <see cref="Languages"/>: it lacks
    /// <c>fi</c>, <c>hu</c>, <c>mk</c> and <c>sv</c>, and Fish Audio refuses the session for a code outside it.
    /// </summary>
    private static readonly IReadOnlyList<string> s_streamHintLanguages = Array.AsReadOnly(
    [
        "ar", "as", "az", "bn", "bs", "cs", "da", "de", "el", "en", "es", "fa", "fr", "gu", "he", "hi", "hr", "hy",
        "id", "it", "ja", "jv", "kk", "kn", "ko", "lv", "ml", "mr", "ms", "ne", "nl", "or", "pa", "pl", "ps", "pt",
        "ro", "ru", "sk", "sr", "sw", "ta", "te", "th", "tl", "tr", "uk", "ur", "uz", "vi", "yue", "zh",
    ]);

    /// <summary><c>de</c> for <c>de</c>, <c>de-DE</c> or <c>de_AT</c>; null for none, <c>auto</c> or a language Fish Audio does not list.</summary>
    internal static string? LanguageCode(string? language)
    {
        var code = BaseCode(language);
        return code is not null && Languages.Contains(code) ? code : null;
    }

    /// <summary>
    /// The live session's <c>language_hints</c>: one code when the hints name exactly one language Transcribe Stream 2
    /// takes as a hint, otherwise none, so the model detects the language. Fish Audio refuses several distinct hints.
    /// </summary>
    internal static IReadOnlyList<string> StreamLanguageHints(IEnumerable<string?> hints)
    {
        var codes = hints
            .Select(BaseCode)
            .OfType<string>()
            .Where(code => Languages.Contains(code) || s_streamHintLanguages.Contains(code))
            .Distinct()
            .ToList();
        return codes is [var only] && s_streamHintLanguages.Contains(only) ? [only] : [];
    }

    private static string? BaseCode(string? language) =>
        string.IsNullOrWhiteSpace(language) ? null : language.Trim().Split('-', '_')[0].ToLowerInvariant();

    /// <summary>The codes Fish Audio knows from <paramref name="hints"/>, in order and without repeats; empty means detection.</summary>
    internal static IReadOnlyList<string> LanguageCodes(IEnumerable<string?> hints)
    {
        var codes = new List<string>();
        foreach (var hint in hints)
        {
            if (LanguageCode(hint) is { } code && !codes.Contains(code))
                codes.Add(code);
        }

        return codes;
    }
}

/// <summary>Transcribe 2 Pro's <c>keyterms</c> and Transcribe Stream 2's <c>context.terms</c>.</summary>
internal static class FishAudioKeyterms
{
    /// <summary>
    /// Transcribe 2 Pro takes up to 128 terms of up to 50 characters and 8 words. The 1,000 characters keep the list under
    /// its 1,024 tokens also for Chinese and Japanese terms.
    /// </summary>
    internal static DictionaryTermsBudget Budget { get; } =
        new(MaxTerms: 128, MaxCharsPerTerm: 50, MaxWordsPerTerm: 8, MaxTotalChars: 1_000);

    /// <summary>A live session takes up to 100 <c>context.terms</c> of up to 32 characters.</summary>
    private const int MaximumStreamTermCount = 100;
    private const int MaximumStreamTermLength = 32;

    private static readonly SearchValues<char> s_forbiddenCharacters = SearchValues.Create(",\\<>[]{}");
    private static readonly string[] s_reservedPrefixes = ["style:", "format:", "verbatim:", "tags:", "language hint:", "glossary:"];

    /// <summary>
    /// The dictionary terms in <paramref name="prompt"/> that Transcribe 2 Pro takes, within its limits. Fish Audio refuses
    /// the whole request for one bad term, so terms it would refuse are left out: commas, <c>\ &lt; &gt; [ ] { }</c>,
    /// control and invisible formatting characters, reserved prefixes, and repeats that differ only in case or width. Free
    /// prompt text is not sent: Fish Audio has no prompt field.
    /// </summary>
    internal static IReadOnlyList<string> Terms(string? prompt)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var accepted = PluginTranscriptionPrompt.Parse(prompt).DictionaryTerms.Where(term =>
            !term.AsSpan().ContainsAny(s_forbiddenCharacters)
            && !term.EnumerateRunes().Any(IsRefusedCharacter)
            && !s_reservedPrefixes.Any(prefix => term.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            && seen.Add(term.Normalize(NormalizationForm.FormKC).ToUpperInvariant()));
        return PluginDictionaryTerms.Clip(accepted, Budget);
    }

    /// <summary>Control and invisible formatting characters such as a zero-width space; Fish Audio takes only the zero-width non-joiner and joiner.</summary>
    private static bool IsRefusedCharacter(Rune rune) =>
        Rune.IsControl(rune)
        || (Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format && rune.Value is not (0x200C or 0x200D));

    /// <summary>Whether a live session takes all <paramref name="terms"/>: at most 100, each of up to 32 characters.</summary>
    internal static bool FitLiveSession(IReadOnlyList<string> terms) =>
        terms.Count <= MaximumStreamTermCount && terms.All(term => term.Length <= MaximumStreamTermLength);
}

/// <summary>The settings of one Transcribe Stream 2 session.</summary>
/// <param name="LanguageHints"><c>language_hints</c>; empty when the model detects the language.</param>
/// <param name="Terms"><c>context.terms</c>.</param>
internal sealed record FishAudioStreamRequest(IReadOnlyList<string> LanguageHints, IReadOnlyList<string> Terms)
{
    /// <summary>The single hint, which is then the transcript's language when Fish Audio reports none.</summary>
    internal string? PinnedLanguage => LanguageHints.Count == 1 ? LanguageHints[0] : null;

    /// <summary>
    /// The <c>config</c> message: push-to-talk dictation with manual turn detection (the turn ends when the audio does),
    /// live drafts, and plain text without speaker markers or sound cues.
    /// </summary>
    internal Dictionary<string, object?> Config()
    {
        var config = new Dictionary<string, object?>
        {
            ["type"] = "config",
            ["audio"] = new Dictionary<string, object?> { ["format"] = "pcm_s16le", ["sample_rate"] = 16_000, ["channels"] = 1 },
            ["turn_detection"] = new Dictionary<string, object?> { ["mode"] = "manual" },
            ["results"] = new Dictionary<string, object?> { ["drafts"] = true, ["diarize"] = false, ["tag_audio_events"] = false },
        };
        if (LanguageHints.Count > 0)
            config["language_hints"] = LanguageHints.ToArray();
        if (Terms.Count > 0)
            config["context"] = new Dictionary<string, object?> { ["terms"] = Terms.ToArray() };
        return config;
    }

    /// <summary>The same session without dictionary terms, after Fish Audio refused the settings with them.</summary>
    internal FishAudioStreamRequest WithoutTerms() => this with { Terms = [] };
}
