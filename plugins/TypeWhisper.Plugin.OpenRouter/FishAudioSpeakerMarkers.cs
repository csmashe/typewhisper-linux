using System.Text;
using System.Text.RegularExpressions;

namespace TypeWhisper.Plugin.OpenRouter;

/// <summary>
///     Removes Fish Audio's speaker markers and the sound descriptions directly after them, as in
///     <c>&lt;|speaker:0|&gt; [laughing] Hello</c>. Other square brackets can be dictated text and stay.
/// </summary>
internal static partial class FishAudioSpeakerMarkers
{
    private const string Marker = "<|speaker:0|>";

    public static bool AppliesTo(string model) => model.StartsWith("fish-audio/", StringComparison.Ordinal);

    public static string Remove(string text) => MarkerRun().Replace(text, match =>
    {
        var end = match.Index + match.Length;
        if (match.Index == 0 || end == text.Length)
            return "";

        var lineBreaks = string.Concat(match.Groups["gap"].Captures
            .Select(gap => gap.Value.Trim(' ', '\t'))
            .Where(gap => gap.Contains('\n')));
        if (lineBreaks.Length > 0)
            return lineBreaks;

        Rune.DecodeLastFromUtf16(text.AsSpan(0, match.Index), out var before, out _);
        Rune.DecodeFromUtf16(text.AsSpan(end), out var after, out _);
        return IsWrittenWithoutSpaces(before.Value) && IsWrittenWithoutSpaces(after.Value) ? "" : " ";
    });

    /// <summary>
    ///     <see cref="Remove(string)" /> for the next piece of a split text, where a sound description can follow
    ///     a marker that ended the piece before.
    /// </summary>
    public static string Remove(string piece, ref bool afterMarker)
    {
        const string sound = "[x]";
        if (afterMarker && piece.AsSpan().TrimStart().StartsWith("["))
            piece = Marker + piece;
        afterMarker = !Remove((afterMarker ? Marker : "") + piece + sound).EndsWith(sound, StringComparison.Ordinal);
        return Remove(piece);
    }

    /// <summary>Whether a sound description after a marker is still open at the end of the piece, as in "[loud".</summary>
    public static bool EndsInSound(string piece, bool afterMarker) =>
        !Remove((afterMarker ? Marker : "") + piece + "]").EndsWith(']');

    // Korean separates words with spaces, so Hangul is not included.
    private static bool IsWrittenWithoutSpaces(int codePoint) => codePoint is
        >= 0x3000 and <= 0x30FF // CJK punctuation, Hiragana, Katakana
        or >= 0x31F0 and <= 0x31FF // Katakana phonetic extensions
        or >= 0x3400 and <= 0x4DBF // CJK extension A
        or >= 0x4E00 and <= 0x9FFF // CJK ideographs
        or >= 0xF900 and <= 0xFAFF // CJK compatibility ideographs
        or >= 0xFF00 and <= 0xFF9F // Fullwidth forms, halfwidth Katakana
        or >= 0x20000 and <= 0x3347F; // CJK extensions B and later

    // One match spans neighbouring markers, so they leave a single space.
    [GeneratedRegex(@"(?:(?<gap>\s*)<\|speaker:[0-9]+\|>(?:[^\S\r\n]*\[[^\[\]]*\])*)+(?<gap>\s*)")]
    private static partial Regex MarkerRun();
}
