using TypeWhisper.Core.Models;

namespace TypeWhisper.Linux.Services.Localization;

/// <summary>
///     The translation-target pickers in the current UI language. Language entries keep their
///     native names; only the "no translation" and "use global setting" choices and
///     the "LLM only" note are translated.
/// </summary>
public static class TranslationTargetLabels
{
    public static IEnumerable<TranslationTargetOption> GlobalOptions() =>
        TranslationModelInfo.GlobalTargetOptions.Select(option =>
            option.Code is null
                ? option with { DisplayName = Loc.Instance["Common.NoTranslation"] }
                : LanguageOption(option)
        );

    // In a profile, null defers to the global setting and "" turns translation off.
    public static IEnumerable<TranslationTargetOption> ProfileOptions() =>
        TranslationModelInfo.ProfileTargetOptions.Select(option => option.Code switch
        {
            null => option with { DisplayName = Loc.Instance["Common.UseGlobalSetting"] },
            "" => option with { DisplayName = Loc.Instance["Common.NoTranslation"] },
            _ => LanguageOption(option),
        });

    private static TranslationTargetOption LanguageOption(TranslationTargetOption option) =>
        TranslationModelInfo.NeedsLlmProvider(option.Code)
            ? option with { DisplayName = Loc.Instance.GetString("Common.LlmOnlyLanguage", option.DisplayName) }
            : option;
}
