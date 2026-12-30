namespace TypeWhisper.Core.Services;

/// <summary>Finds the line breaks in the whitespace at either end of dictated text, where spoken "new line" commands leave them.</summary>
internal static class EdgeLineBreaks
{
    /// <summary>The line breaks before the first visible character, without the spaces around them.</summary>
    public static string Leading(string text) => BreaksIn(text[..^text.TrimStart().Length]);

    /// <summary>The line breaks after the last visible character, without the spaces around them.</summary>
    public static string Trailing(string text) => BreaksIn(text[text.TrimEnd().Length..]);

    /// <summary>
    ///     Drops line breaks that a model or script added at either end of <paramref name="output" />. Kept, they
    ///     would count as spoken ones and could run the line in a terminal.
    /// </summary>
    public static string DropAdded(string input, string output)
    {
        var trailing = Trailing(input);
        if (string.IsNullOrWhiteSpace(output))
        {
            return Count(Trailing(output)) > Count(trailing) ? trailing : output;
        }

        var leading = Leading(input);
        if (Count(Leading(output)) > Count(leading))
        {
            output = leading + output.TrimStart();
        }

        return Count(Trailing(output)) > Count(trailing) ? output.TrimEnd() + trailing : output;
    }

    private static int Count(string breaks) => breaks.Replace("\r\n", "\n").Length;

    private static string BreaksIn(string whitespace) =>
        string.Concat(whitespace.Where(character => character is '\n' or '\r'));
}
