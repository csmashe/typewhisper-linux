using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Plugin.AssemblyAi;

// AsyncModels is the async API's speech_models list: the model, then the one it falls back to for a detected
// language it does not support. LiveLanguages is null when the model has no live sessions.
// AsyncMaxTermCharacters caps the total keyterm text of an async job; null when the model has no such limit.
internal sealed record AssemblyAiModel(
    string Id,
    string DisplayName,
    IReadOnlyList<string> Languages,
    DictionaryTermsBudget Budget,
    IReadOnlyList<string> AsyncModels,
    AssemblyAiSyncLimits? Sync = null,
    IReadOnlyList<string>? LiveLanguages = null,
    int? AsyncMaxTermCharacters = null
);

// The Sync API rejects anything outside these limits, so such recordings go to the async API.
internal sealed record AssemblyAiSyncLimits(
    string ModelId,
    IReadOnlyList<string> Languages,
    TimeSpan MaxDuration,
    long MaxBytes,
    int MaxTerms,
    int MaxTermCharacters
);

// How dictations stream and how recordings are transcribed.
internal static class AssemblyAiModes
{
    // Dictations stream; recordings use the Sync API.
    internal const string Live = "live";
    // No streaming; recordings use the Sync API.
    internal const string Sync = "sync";
    // No streaming; recordings use the async API: cheapest, a few seconds slower.
    internal const string Async = "async";

    private static IReadOnlyList<string> All { get; } = [Live, Sync, Async];

    internal static string Normalize(string? mode) => mode is not null && All.Contains(mode) ? mode : Live;
}

// The realtime models a live session can stream to; both take the same languages and dictionary terms.
internal static class AssemblyAiLiveModels
{
    // Built for voice agents: the preview rarely changes once shown. $0.45/h.
    internal const string RealtimeAgent = "assemblyai-stt-3-7-realtime-agent";
    // Built for captions: cheaper, but the preview is revised more often while you speak. $0.30/h.
    internal const string Realtime = "assemblyai-stt-3-7-realtime";

    private static IReadOnlyList<string> All { get; } = [RealtimeAgent, Realtime];

    // Saved before the setting existed: Realtime-Agent, the price Live had.
    internal static string Normalize(string? model) => model is not null && All.Contains(model) ? model : RealtimeAgent;
}

internal static class AssemblyAiModels
{
    internal const string DefaultId = "assemblyai-stt-3-7";
    private const string Universal2Id = "universal-2";
    // AssemblyAI deprecated both in favour of AssemblyAI-STT-3.7; saved selections and API requests move to it.
    internal static IReadOnlyList<string> LegacyDefaultIds { get; } = ["universal-3-5-pro", "universal-3-pro"];

    // AssemblyAI-STT-3.7, its realtime models and the Sync API's Universal-3.6 Pro all take these.
    private static readonly IReadOnlyList<string> s_stt37Languages =
    [
        "en", "es", "de", "fr", "it", "pt", "tr", "nl", "sv", "no", "da", "fi", "hi", "vi", "ar", "he", "ja",
        "ur", "zh", "ko", "ca", "gl", "ru", "ro", "et", "fa", "yue", "af", "mr", "zu", "xh", "nn",
    ];

    // Recorded audio counts each word of a phrase toward the term limit, so KeytermsFor caps total words.
    internal static IReadOnlyList<AssemblyAiModel> All { get; } =
    [
        new(
            DefaultId,
            "AssemblyAI-STT-3.7",
            s_stt37Languages,
            new DictionaryTermsBudget(MaxTerms: 1000, MaxWordsPerTerm: 6),
            [DefaultId, Universal2Id],
            new AssemblyAiSyncLimits(
                "universal-3-6-pro",
                s_stt37Languages,
                TimeSpan.FromMinutes(20),
                MaxBytes: 256L * 1024 * 1024,
                MaxTerms: 100,
                MaxTermCharacters: 8000),
            s_stt37Languages,
            // Async jobs fail over 2672 prompt tokens; dictionaries measured up to 0.62 tokens per character.
            AsyncMaxTermCharacters: 4000
        ),
        // No live sessions: Universal-Streaming retires on 1 February 2027.
        new(
            Universal2Id,
            "Universal-2",
            [
                "en", "es", "fr", "de", "it", "pt", "nl", "hi", "ja", "zh", "fi", "ko", "pl", "ru", "tr", "uk", "vi",
                "af", "sq", "am", "ar", "hy", "as", "az", "ba", "eu", "be", "bn", "bs", "br", "bg", "my", "ca", "hr",
                "cs", "da", "et", "fo", "gl", "ka", "el", "gu", "ht", "ha", "haw", "he", "hu", "is", "id", "jw", "kn",
                "kk", "km", "lo", "la", "lv", "ln", "lt", "lb", "mk", "mg", "ms", "ml", "mt", "mi", "mr", "mn", "ne",
                "no", "nn", "oc", "pa", "ps", "fa", "ro", "sa", "sr", "sn", "sd", "si", "sk", "sl", "so", "su", "sw",
                "sv", "tl", "tg", "ta", "tt", "te", "th", "bo", "tk", "ur", "uz", "cy", "yi", "yo",
            ],
            new DictionaryTermsBudget(MaxTerms: 200, MaxWordsPerTerm: 6),
            [Universal2Id]
        ),
    ];

    internal static AssemblyAiModel? Find(string? id) =>
        All.FirstOrDefault(model => model.Id == (id is not null && LegacyDefaultIds.Contains(id) ? DefaultId : id));

    internal static AssemblyAiModel Resolve(string? id) => Find(id) ?? All[0];

    internal static string? NormalizeLanguage(string? language) =>
        string.IsNullOrWhiteSpace(language) || language.Trim().Equals("auto", StringComparison.OrdinalIgnoreCase)
            ? null
            : language.Trim().ToLowerInvariant();

    internal static string BaseLanguage(string language) => language.Split('-', '_')[0];
}
