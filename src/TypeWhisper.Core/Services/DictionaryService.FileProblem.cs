using System.Diagnostics;
using TypeWhisper.Core.Models;

namespace TypeWhisper.Core.Services;

public sealed partial class DictionaryService
{
    public DictionaryFileProblem? FileProblem => ReadEntries(out _, out _)
        ? FindDamagedCopy()
        : new DictionaryFileProblem(IsUnreadable: true, _store.FilePath);

    private DictionaryFileProblem? FindDamagedCopy()
    {
        var directory = Path.GetDirectoryName(_store.FilePath)!;
        try
        {
            return Directory.Exists(directory)
                ? new DirectoryInfo(directory)
                    .EnumerateFiles(Path.GetFileName(_store.FilePath) + ".broken-*")
                    .OrderByDescending(copy => copy.LastWriteTimeUtc)
                    .Select(copy => new DictionaryFileProblem(IsUnreadable: false, copy.FullName))
                    .FirstOrDefault()
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A copy may exist, so this must not pass for "nothing is missing".
            Trace.WriteLine($"[DictionaryService] Could not look for damaged copies: {ex.Message}");
            return new DictionaryFileProblem(IsUnreadable: true, directory);
        }
    }
}
