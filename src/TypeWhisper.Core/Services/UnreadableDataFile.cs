namespace TypeWhisper.Core.Services;

/// <summary>
///     Names the existing data file behind a failed read. The original exception is kept, because
///     callers, plugins included, depend on its type.
/// </summary>
public static class UnreadableDataFile
{
    private const string PathKey = "TypeWhisper.UnreadableDataFile";

    internal static void SetPath(Exception exception, string path) => exception.Data[PathKey] = path;

    /// <summary>The file that could not be read, or null when the failure was something else.</summary>
    public static string? GetPath(Exception exception) => exception.Data[PathKey] as string;
}
