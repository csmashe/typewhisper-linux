namespace TypeWhisper.Core.Models;

/// <summary>A Dictionary file whose entries could not be loaded. The app never deletes or overwrites such a file.</summary>
/// <param name="IsUnreadable">
///     <c>true</c> when the file could not be read and is still in place; <c>false</c> when it was damaged
///     and a copy was kept.
/// </param>
/// <param name="Path">The unreadable file, or the newest kept copy of a damaged one.</param>
public sealed record DictionaryFileProblem(bool IsUnreadable, string Path);
