namespace TypeWhisper.Core.Models;

/// <summary>A file error rejects the whole input before any rows reach the dictionary.</summary>
public enum DictionaryCsvError
{
    NotDictionary,
    InvalidQuotes,
    InvalidHeader,
}

public enum DictionaryCsvSkip
{
    Duplicate,
    Columns,
    EntryType,
    Original,
    Replacement,
    Boolean,
    Metadata,
}

/// <summary>Counts rows, including updates to existing corrections. Blank lines and the header do not count.</summary>
public sealed record DictionaryCsvImportResult(
    int Imported,
    IReadOnlyDictionary<DictionaryCsvSkip, int> SkippedByReason,
    DictionaryCsvError? Error = null,
    int? ColumnNumber = null,
    string? ExpectedColumn = null)
{
    public int Skipped => SkippedByReason.Values.Sum();
}
