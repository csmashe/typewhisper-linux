namespace TypeWhisper.Core.Models;

/// <summary>
///     Compares language tags where translation is decided. Models and targets are plain base codes,
///     while engines report tags such as "en_us" or "cmn-Hans-CN".
/// </summary>
public static class TranslationLanguageCode
{
    /// <summary>Returns the lowercase base code, or "auto" for empty and automatic selections.</summary>
    public static string ToBase(string? languageTag) =>
        SpokenFormattingLanguageNormalizer.Normalize(languageTag) switch
        {
            null => "auto",
            // Google reports Mandarin as "cmn"; the models and targets call it "zh".
            "cmn" => "zh",
            var code => code,
        };

    /// <summary>Whether both tags name the same language, so there is nothing to translate.</summary>
    public static bool IsSame(string? first, string? second) => ToBase(first) == ToBase(second);
}
