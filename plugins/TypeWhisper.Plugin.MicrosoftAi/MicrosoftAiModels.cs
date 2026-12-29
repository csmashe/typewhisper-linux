using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Plugin.MicrosoftAi;

internal sealed record MicrosoftAiModel(
    string Id,
    string DisplayName,
    IReadOnlyList<string> Languages,
    DictionaryTermsBudget Budget);

// The MAI Transcribe models of Azure LLM speech, as documented on 3 December 2026.
internal static class MicrosoftAiModels
{
    private static readonly string[] s_mai2Languages =
    [
        "af", "ar", "as", "az", "bg", "bn", "bs", "ca", "cs", "da", "de", "el", "en", "es", "et",
        "fa", "fi", "fil", "fr", "gl", "gu", "he", "hi", "hu", "hy", "id", "is", "it", "ja", "kk",
        "kn", "ko", "lt", "lv", "mk", "ml", "mr", "ms", "nb", "ne", "nl", "or", "pa", "pl", "pt",
        "ro", "ru", "sk", "sl", "sv", "sw", "ta", "te", "th", "tr", "uk", "ur", "vi", "yue", "zh",
    ];

    // 2.5 adds Welsh, Croatian, Javanese, Burmese and Serbian. Its phrase list takes up to 10,000
    // words; like upstream, the plugin sends at most 500 terms.
    internal static MicrosoftAiModel Default { get; } = new(
        "MAI-Transcribe-2.5",
        "MAI Transcribe 2.5",
        [.. s_mai2Languages.Concat(["cy", "hr", "jv", "my", "sr"]).Order(StringComparer.Ordinal)],
        new DictionaryTermsBudget(MaxTerms: 500, MaxTotalChars: 20_000));

    private static readonly MicrosoftAiModel s_mai2 = new(
        "MAI-Transcribe-2",
        "MAI Transcribe 2",
        s_mai2Languages,
        new DictionaryTermsBudget(MaxTerms: 200, MaxTotalChars: 20_000));

    // Initialized after the fields above, which it lists.
    internal static IReadOnlyList<MicrosoftAiModel> All { get; } = [Default, s_mai2];

    // An unknown or retired ID, such as MAI-Transcribe-1.5, is null; callers fall back to the default.
    internal static MicrosoftAiModel? Find(string? id) =>
        All.FirstOrDefault(model => string.Equals(model.Id, id?.Trim(), StringComparison.OrdinalIgnoreCase));

    // The MAI code of a dictation language such as de-DE, pt_BR or zh-Hans when the model
    // transcribes it; null lets MAI detect the language.
    internal static string? LanguageCode(string? language, MicrosoftAiModel model)
    {
        var value = language?.Trim().Replace('_', '-').ToLowerInvariant();
        if (string.IsNullOrEmpty(value) || value == "auto")
            return null;

        var code = value.Split('-')[0] switch
        {
            "no" or "nn" => "nb",
            "tl" => "fil",
            "iw" => "he",
            var primary => primary,
        };
        // zh-HK and zh-Hant are written Chinese, which MAI detects; Cantonese is its own code (yue).
        if (code == "zh" && value is not ("zh" or "zh-cn" or "zh-sg" or "zh-hans" or "zh-hans-cn"))
            return null;
        return model.Languages.Contains(code, StringComparer.Ordinal) ? code : null;
    }

    // One language only when the hints name exactly one the model transcribes; otherwise MAI detects it.
    internal static string? LanguageCode(IEnumerable<string?> languageHints, MicrosoftAiModel model)
    {
        var codes = languageHints
            .Select(hint => LanguageCode(hint, model))
            .OfType<string>()
            .Distinct()
            .ToArray();
        return codes is [{ } single] ? single : null;
    }
}
