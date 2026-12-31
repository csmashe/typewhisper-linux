namespace TypeWhisper.Core.Services;

/// <summary>Recognizes Chinese and Japanese text.</summary>
internal static class CjkText
{
    // Han, Hiragana and Katakana words are not separated by spaces. Korean separates words with spaces, so unlike
    // macOS Hangul is left out. Like macOS, this uses the base character's Script_Extensions, so shared marks such
    // as the prolonged sound mark ー count, while a combining mark after a Latin letter does not.
    internal static bool IsCjk(string element)
    {
        var enumerator = element.EnumerateRunes();
        if (!enumerator.MoveNext()) return false;
        var value = enumerator.Current.Value;
        int low = 0, high = s_cjkRanges.Length - 1;
        while (low <= high)
        {
            var middle = (low + high) / 2;
            if (value < s_cjkRanges[middle].First) high = middle - 1;
            else if (value > s_cjkRanges[middle].Last) low = middle + 1;
            else return true;
        }
        return false;
    }

    // Code points whose Script_Extensions include Han, Hiragana or Katakana (Unicode 18.0 Scripts.txt and
    // ScriptExtensions.txt), without the Hangul-only blocks.
    private static readonly (int First, int Last)[] s_cjkRanges =
    [
        (0xB7, 0xB7), (0x305, 0x305), (0x323, 0x323), (0x2E80, 0x2E99), (0x2E9B, 0x2EF3), (0x2F00, 0x2FD5),
        (0x2FF0, 0x2FFF), (0x3001, 0x3003), (0x3005, 0x3011), (0x3013, 0x301F), (0x3021, 0x3035), (0x3037, 0x303F),
        (0x3041, 0x3096), (0x3099, 0x30FF), (0x3190, 0x319F), (0x31C0, 0x31E5), (0x31EF, 0x321E), (0x3220, 0x3247),
        (0x3260, 0x327E), (0x3280, 0x32B0), (0x32C0, 0x32CB), (0x32D0, 0x3370), (0x337B, 0x337F), (0x33E0, 0x33FE),
        (0x3400, 0x4DBF), (0x4E00, 0x9FFF), (0xA700, 0xA707), (0xF900, 0xFA6D), (0xFA70, 0xFAD9), (0xFE45, 0xFE46),
        (0xFF61, 0xFF9F), (0x16FE2, 0x16FE3), (0x16FF0, 0x16FF6), (0x1AFF0, 0x1AFF3), (0x1AFF5, 0x1AFFB), (0x1AFFD, 0x1AFFE),
        (0x1B000, 0x1B128), (0x1B132, 0x1B132), (0x1B150, 0x1B152), (0x1B155, 0x1B155), (0x1B164, 0x1B168), (0x1D360, 0x1D371),
        (0x1F200, 0x1F200), (0x1F250, 0x1F251), (0x20000, 0x2A6DF), (0x2A700, 0x2B81E), (0x2B820, 0x2CEAD), (0x2CEB0, 0x2EBE0),
        (0x2EBF0, 0x2EE5D), (0x2F800, 0x2FA1D), (0x30000, 0x3134A), (0x31350, 0x33479),
    ];
}
