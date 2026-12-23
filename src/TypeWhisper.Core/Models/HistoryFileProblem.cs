namespace TypeWhisper.Core.Models;

/// <summary>A History file whose entries could not be loaded. The app never deletes or overwrites such a file.</summary>
/// <param name="IsUnreadable">
///     <c>true</c> when the file could not be read and is still in place; <c>false</c> when it was damaged
///     and set aside.
/// </param>
/// <param name="Path">The unreadable file, or the newest kept copy of a damaged one.</param>
/// <param name="SetAsideUtc">When the damaged file was set aside; recordings made later have their own entries.</param>
public sealed record HistoryFileProblem(bool IsUnreadable, string Path, DateTime? SetAsideUtc = null);
