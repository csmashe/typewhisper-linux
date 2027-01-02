using System.Globalization;
using System.Text;

namespace TypeWhisper.Core.Services;

public static class TranslationText
{
    /// <summary>
    ///     Whether the text has nothing to read: no character, only invisible ones such as a
    ///     zero-width space, or the bare pair of quotes some models give as an empty answer.
    /// </summary>
    public static bool IsBlank(string? text)
    {
        var quotes = 0;
        foreach (var rune in (text ?? "").EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune)
                || Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format
                || IsInvisibleMarkOrFiller(rune.Value))
            {
                continue;
            }

            if (rune.Value != '"')
            {
                return false;
            }

            quotes++;
        }

        return quotes is 0 or 2;
    }

    // Unicode's ignorable marks and letters, such as variation selectors, and the blank Braille pattern.
    private static bool IsInvisibleMarkOrFiller(int character) => character is
        0x034F or 0x115F or 0x1160 or 0x17B4 or 0x17B5 or (>= 0x180B and <= 0x180F) or 0x2800 or 0x3164
        or (>= 0xFE00 and <= 0xFE0F) or 0xFFA0 or (>= 0xE0100 and <= 0xE01EF);
}
