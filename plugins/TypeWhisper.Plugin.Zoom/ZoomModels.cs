using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Plugin.Zoom;

/// <summary>
///     A Scribe model as the plugin offers it. <c>Languages</c> are the two-letter codes it takes;
///     <c>UsesVocabulary</c> says whether it sends <c>vocabulary.phrases</c>. Zoom's multilingual model
///     accepts the list but applies none of it (a live session reports <c>phrase_count: 0</c>), so it sends none.
/// </summary>
internal sealed record ZoomModel(string Id, string Name, IReadOnlyList<string> Languages, bool UsesVocabulary);

/// <summary>How dictations are transcribed.</summary>
internal static class ZoomModes
{
    /// <summary>Dictations stream to Scribe's Live mode. Recordings and files use the Fast mode.</summary>
    internal const string Live = "live";

    /// <summary>Every recording goes to the Fast mode after it stops; no live preview from Zoom.</summary>
    internal const string Batch = "batch";

    internal static string Normalize(string? mode) => mode is Live or Batch ? mode : Live;
}

internal static class ZoomModels
{
    internal const string MultilingualId = "zoom-scribe-multilingual";

    /// <summary>Not a Zoom model ID: requests go to <c>zoom-scribe-&lt;language&gt;</c> for the dictation language.</summary>
    internal const string LanguageId = "zoom-scribe-language";

    private const string EnglishProId = "zoom-scribe-en-pro";

    internal static ZoomModel Multilingual { get; } = new(
        MultilingualId,
        "Scribe Multilingual",
        ["en", "de", "es", "fr", "it", "pt", "ja", "ko", "zh", "ar"],
        UsesVocabulary: false
    );

    /// <summary>Without a dictation language, or for Korean, Scribe Multilingual takes the request.</summary>
    internal static ZoomModel Language { get; } = new(
        LanguageId,
        "Scribe Single Language",
        ["en", "de", "es", "fr", "it", "pt", "ja", "zh", "ar"],
        UsesVocabulary: true
    );

    internal static ZoomModel EnglishPro { get; } = new(EnglishProId, "Scribe English Pro", ["en"], UsesVocabulary: true);

    internal static IReadOnlyList<ZoomModel> All { get; } = [Multilingual, Language, EnglishPro];

    internal static ZoomModel Default => Multilingual;

    /// <summary>Zoom takes at most 100 inline vocabulary phrases.</summary>
    internal static DictionaryTermsBudget Budget { get; } = new(MaxTerms: 100, MaxCharsPerTerm: 100);

    private static readonly IReadOnlyDictionary<string, string> s_locales = new Dictionary<string, string>
    {
        ["en"] = "en-US",
        ["de"] = "de-DE",
        ["es"] = "es-ES",
        ["fr"] = "fr-FR",
        ["it"] = "it-IT",
        ["pt"] = "pt-BR",
        ["ja"] = "ja-JP",
        ["ko"] = "ko-KR",
        ["zh"] = "zh-CN",
        ["ar"] = "ar-SA",
    };

    internal static ZoomModel? Find(string? id) => All.FirstOrDefault(model => model.Id == id);

    internal static ZoomModel Resolve(string? id) => Find(id) ?? Default;

    /// <summary>The two-letter code of a language such as <c>de</c>, <c>de-DE</c> or <c>pt_BR</c>; null for none or <c>auto</c>.</summary>
    internal static string? LanguageCode(string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
            return null;
        var code = language.Trim().Split('-', '_')[0].ToLowerInvariant();
        return code is "" or "auto" ? null : code;
    }

    internal static string? Locale(string code) => s_locales.GetValueOrDefault(code);

    internal static IReadOnlyList<string> Terms(string? prompt) =>
        PluginDictionaryTerms.Clip(PluginTranscriptionPrompt.Parse(prompt).DictionaryTerms, Budget);
}

/// <summary>The settings of one Fast request or Live session.</summary>
/// <param name="Model">Scribe's <c>config.model</c>.</param>
/// <param name="Locale">Scribe's <c>config.language</c>, or null when Scribe detects the language.</param>
/// <param name="Vocabulary">Scribe's <c>config.vocabulary.phrases</c>.</param>
internal sealed record ZoomRequest(string Model, string? Locale, IReadOnlyList<string> Vocabulary)
{
    internal string? LanguageCode => ZoomModels.LanguageCode(Locale);

    /// <summary>
    ///     A language the model does not take, or none, goes to the multilingual model, with that language when
    ///     it takes it and with language detection otherwise.
    /// </summary>
    internal static ZoomRequest For(ZoomModel model, string? language, string? prompt)
    {
        var code = ZoomModels.LanguageCode(language);
        if (code is not null && model.Languages.Contains(code) && ZoomModels.Locale(code) is { } locale)
        {
            var id = model.Id == ZoomModels.LanguageId ? "zoom-scribe-" + code : model.Id;
            return new ZoomRequest(id, locale, model.UsesVocabulary ? ZoomModels.Terms(prompt) : []);
        }

        var multilingual = ZoomModels.Multilingual;
        return code is not null && multilingual.Languages.Contains(code)
            ? new ZoomRequest(multilingual.Id, ZoomModels.Locale(code), [])
            : new ZoomRequest(multilingual.Id, null, []);
    }

    /// <summary>Scribe's <c>config</c> object; <paramref name="interimResults" /> asks a live session for partial text.</summary>
    internal Dictionary<string, object> Config(bool interimResults = false)
    {
        var config = new Dictionary<string, object> { ["model"] = Model };
        if (Locale is not null)
            config["language"] = Locale;
        else
            // "once" picked English for German speech in upstream's macOS tests.
            config["language_detection"] = new Dictionary<string, object> { ["mode"] = "continuous" };
        if (Vocabulary.Count > 0)
            config["vocabulary"] = new Dictionary<string, object> { ["phrases"] = Vocabulary };
        if (interimResults)
            config["interim_results"] = true;
        return config;
    }
}
