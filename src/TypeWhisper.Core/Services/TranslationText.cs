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
                || Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format)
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
}
