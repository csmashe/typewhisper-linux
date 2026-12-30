using System.Text;

namespace TypeWhisper.Plugin.SupertonicTts;

internal static class SupertonicLanguage
{
    // The hint can be absent, stale after a rewrite, or a language whose script
    // still works (e.g. Norwegian). Only decline a majority of unreadable letters.
    public static string? Resolve(string text, string? hint)
    {
        var language = hint?.Trim().ToLowerInvariant() ?? "";
        var separator = language.IndexOfAny(['-', '_']);
        if (separator > 0)
            language = language[..separator];

        var letters = 0;
        var unsupported = 0;
        var han = 0;
        var kana = 0;
        var hangul = 0;
        var ambiguousHan = 0;
        var runHan = 0;
        var hasKanaOrHangul = false;
        // PreprocessText turns styled letters such as "𝐇" into plain ones.
        foreach (var rune in text.Normalize(NormalizationForm.FormKC).EnumerateRunes())
        {
            if (!Rune.IsLetter(rune))
            {
                ambiguousHan += runHan;
                runHan = 0;
                hasKanaOrHangul = false;
                continue;
            }

            letters++;
            switch (rune.Value)
            {
                case >= 0x3400 and <= 0x4DBF or >= 0x4E00 and <= 0x9FFF or >= 0xF900 and <= 0xFAFF
                    or >= 0x20000 and <= 0x2FA1F or >= 0x30000 and <= 0x323AF:
                    han++;
                    if (!hasKanaOrHangul)
                        runHan++;
                    continue;
                case >= 0x3040 and <= 0x30FF or >= 0x31F0 and <= 0x31FF or >= 0xFF66 and <= 0xFF9D:
                    kana++;
                    runHan = 0;
                    hasKanaOrHangul = true;
                    continue;
                case >= 0x1100 and <= 0x11FF or >= 0x3130 and <= 0x318F or >= 0xAC00 and <= 0xD7AF:
                    hangul++;
                    runHan = 0;
                    hasKanaOrHangul = true;
                    continue;
                case <= 0x024F or >= 0x1E00 and <= 0x1EFF or >= 0xFF21 and <= 0xFF5A: // Latin
                case >= 0x0370 and <= 0x052F or >= 0x1F00 and <= 0x1FFF: // Greek and Cyrillic
                case >= 0x0600 and <= 0x06FF or >= 0x0750 and <= 0x077F or >= 0x08A0 and <= 0x08FF
                    or >= 0xFB50 and <= 0xFDFF or >= 0xFE70 and <= 0xFEFF: // Arabic
                case >= 0x0900 and <= 0x097F: // Devanagari
                    break;
                default:
                    unsupported++;
                    break;
            }
            ambiguousHan += runHan;
            runHan = 0;
            hasKanaOrHangul = false;
        }

        // Without a language hint, Kana or Hangul clarify only the Han letters
        // in the same run. A quoted title cannot change the surrounding text.
        ambiguousHan += runHan;
        if (language is "zh" or "cmn" or "yue")
            unsupported += han;
        else if (language is not ("ja" or "ko"))
            unsupported += ambiguousHan;
        if (unsupported > letters / 2)
            return null;

        if (SupertonicTextProcessor.SupportedLanguages.Contains(language))
            return language;
        if (kana > 0 && kana + han - ambiguousHan > letters / 2)
            return "ja";
        if (hangul > 0 && hangul + han - ambiguousHan > letters / 2)
            return "ko";

        // Keep the existing fallback for readable scripts. Only the 31
        // supported language tags are accepted by the text processor.
        return "en";
    }
}
