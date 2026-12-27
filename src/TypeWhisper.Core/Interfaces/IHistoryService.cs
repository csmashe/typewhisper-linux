using TypeWhisper.Core.Models;

namespace TypeWhisper.Core.Interfaces;

/// <summary>
///     Stores the transcription history, exposes running totals, and exports records
///     in several formats. Records are lazily loaded from disk on first use.
/// </summary>
public interface IHistoryService
{
    IReadOnlyList<TranscriptionRecord> Records { get; }

    /// <summary>Whether the last history read succeeded.</summary>
    bool RecordsAvailable => true;

    /// <summary>Why earlier entries are missing from <see cref="Records" />, or <c>null</c> when nothing is known to be missing.</summary>
    HistoryFileProblem? FileProblem => null;

    /// <summary>
    ///     Reads the records and reports in the same operation whether that read succeeded, so callers
    ///     that must distinguish "no records" from "could not read" never see the two answers disagree.
    /// </summary>
    /// <param name="records">The records read, or an empty list when the read failed.</param>
    /// <returns><c>true</c> when the records are trustworthy, which a corrupt file reset to empty is not.</returns>
    bool TryGetRecords(out IReadOnlyList<TranscriptionRecord> records)
    {
        records = Records;
        return true;
    }

    // ReSharper disable once UnusedMemberInSuper.Global -- part of the running-totals trio this interface documents; today's callers reach it through HistoryService, but the contract stays complete.
    int TotalRecords { get; }
    int TotalWords { get; }

    /// <summary>Total recorded audio duration across all records, in seconds.</summary>
    // ReSharper disable once UnusedMember.Global
    // ReSharper disable once UnusedMemberInSuper.Global -- part of the running-totals trio this interface documents; today's callers reach it through HistoryService, but the contract stays complete.
    double TotalDuration { get; }

    void AddRecord(TranscriptionRecord record);

    /// <summary>
    ///     Replaces the record carrying the same id with <paramref name="record" />, in place. Never
    ///     inserts: a record whose id is absent leaves the history untouched and returns <c>false</c>.
    /// </summary>
    bool TryReplaceRecord(TranscriptionRecord record) => false;

    /// <summary>Replaces the final text of a record (e.g. after the user edits it inline).</summary>
    void UpdateRecord(string id, string finalText);

    /// <summary>Attaches not-yet-applied correction suggestions to a record for later review.</summary>
    void SetPendingCorrectionSuggestions(
        string id,
        IReadOnlyList<CorrectionSuggestion> suggestions
    );

    void DeleteRecord(string id);

    /// <summary>Atomically deletes only the specified identities, preserving concurrently added records. False leaves history unchanged.</summary>
    bool TryDeleteRecords(IReadOnlyCollection<string> ids) => false;

    void ClearAll();

    /// <summary>
    ///     How often a removal has emptied History since the app started. It rises before that removal's
    ///     <see cref="RecordsChanged" />, so a clear stays visible after records are added right behind it.
    /// </summary>
    long ClearCount => 0;

    /// <summary>Returns case-insensitive matches and the read status of the same history snapshot.</summary>
    (IReadOnlyList<TranscriptionRecord> Records, HistoryFileProblem? Problem) SearchWithStatus(string query);

    /// <summary>Deletes records (and their audio) older than <paramref name="retention" />; a <c>null</c> retention keeps everything.</summary>
    void PurgeOldRecords(TimeSpan? retention);

    /// <summary>Lazily loads history from disk on first use; cheap and safe to call repeatedly.</summary>
    Task EnsureLoadedAsync();

    /// <summary>Distinct app names that appear in the history.</summary>
    IReadOnlyList<string> GetDistinctApps();

    string ExportToText(IReadOnlyList<TranscriptionRecord> records, ExportLabels? labels = null);
    string ExportToCsv(IReadOnlyList<TranscriptionRecord> records, ExportLabels? labels = null);

    string ExportToMarkdown(
        IReadOnlyList<TranscriptionRecord> records,
        ExportLabels? labels = null
    );

    string ExportToJson(IReadOnlyList<TranscriptionRecord> records);
    event Action? RecordsChanged;
}
