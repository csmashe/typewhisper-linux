using TypeWhisper.Core.Models;

namespace TypeWhisper.Core.Services.HistorySearch;

/// <summary>
///     Searches History for the History page and the local API: ranked full-text matches from the search index first,
///     then the records that hold the search text as written. The second part keeps every match the plain search
///     found while the index is still being built, and for failed records and app names, which the index leaves out.
/// </summary>
public sealed class HistorySearchService
{
    // Ranked records a search takes from the index; matches past it still show when they hold the text as written.
    private const int RankedLimit = 1000;

    private readonly HistorySearchIndex _index;
    private readonly HistorySearchIndexer _indexer;
    private readonly Action<string, Exception> _report;

    public HistorySearchService(HistorySearchIndex index, HistorySearchIndexer indexer, Action<string, Exception> report)
    {
        _index = index;
        _indexer = indexer;
        _report = report;
    }

    /// <summary>
    ///     Raised off the UI thread when the index has caught up with added or changed records, so the same search can
    ///     find more.
    /// </summary>
    public event Action? IndexUpdated
    {
        add => _indexer.Updated += value;
        remove => _indexer.Updated -= value;
    }

    /// <summary>
    ///     The records of <paramref name="records" /> that match <paramref name="query" />: those the index ranks, best
    ///     first, then the others that hold the query as written, in the order given. All records for a blank query.
    /// </summary>
    public IReadOnlyList<TranscriptionRecord> Search(IReadOnlyList<TranscriptionRecord> records, string query)
    {
        ArgumentNullException.ThrowIfNull(records);
        if (string.IsNullOrWhiteSpace(query))
        {
            return records;
        }

        var found = Ranked(records, query).DistinctBy(record => record.Id).ToList();
        var seen = found.Select(record => record.Id).ToHashSet(StringComparer.Ordinal);
        found.AddRange(records.Where(record => !seen.Contains(record.Id) && MatchesText(record, query)));
        return found;
    }

    /// <summary>
    ///     The IDs of those of <paramref name="records" /> whose current text the index is still to take up: none when
    ///     the index is off, null when the index cannot tell right now.
    /// </summary>
    public IReadOnlyCollection<string>? AwaitingIndex(IEnumerable<TranscriptionRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);
        if (_indexer.IsOff)
        {
            return [];
        }

        if (!_indexer.IsEnabled)
        {
            return null;
        }

        try
        {
            var indexed = _index.ContentHashes();
            return records
                .Where(record => HistorySearchRecord.Indexes(record)
                                 && (!indexed.TryGetValue(record.Id, out var hash)
                                     || hash != HistorySearchRecord.HashOf(record)))
                .Select(record => record.Id)
                .ToArray();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _report("history-search.search-failed", ex);
            return null;
        }
    }

    /// <summary>Whether a record holds the query as written, ignoring case: the search History had before the index.</summary>
    public static bool MatchesText(TranscriptionRecord record, string query) =>
        record.FinalText.Contains(query, StringComparison.OrdinalIgnoreCase)
        || record.RawText.Contains(query, StringComparison.OrdinalIgnoreCase)
        || (record.AppName?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false);

    // Only records whose indexed content still matches History, so text edited away is never what made a record match.
    private List<TranscriptionRecord> Ranked(IReadOnlyList<TranscriptionRecord> records, string query)
    {
        if (!_indexer.IsEnabled)
        {
            return [];
        }

        var current = new Dictionary<string, TranscriptionRecord>(StringComparer.Ordinal);
        foreach (var record in records.Where(HistorySearchRecord.Indexes))
        {
            current.TryAdd(record.Id, record);
        }

        try
        {
            var matches = _index.Search(query, RankedLimit);
            var ranked = Current(matches, current);
            // Records left out of `records`, such as other apps', can fill the limit, so a cut-off search runs again in
            // full, unless every record it can return already matched.
            if (matches.Count == RankedLimit && ranked.Count < RankedLimit && ranked.Count < current.Count)
            {
                ranked = Current(_index.Search(query, int.MaxValue), current).Take(RankedLimit).ToList();
            }

            return ranked;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A locked or unreadable index file falls back to the plain search.
            _report("history-search.search-failed", ex);
            return [];
        }
    }

    private static List<TranscriptionRecord> Current(
        IReadOnlyList<HistorySearchMatch> matches, Dictionary<string, TranscriptionRecord> current) =>
        matches
            .Select(match => current.TryGetValue(match.RecordId, out var record)
                             && HistorySearchRecord.HashOf(record) == match.ContentHash
                ? record
                : null)
            .OfType<TranscriptionRecord>()
            .ToList();
}
