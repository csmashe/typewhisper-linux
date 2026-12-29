using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services.HistorySearch;

namespace TypeWhisper.Core.Services;

/// <summary>
///     File-backed <see cref="IHistoryService" />: persists transcription records as JSON, caches
///     them with running totals, and deletes the associated audio files when records are removed.
/// </summary>
public sealed partial class HistoryService : IHistoryService
{
    private static readonly JsonSerializerOptions s_jsonOptions = new() { WriteIndented = true };

    private readonly string? _audioDirectory;
    private readonly AtomicJsonStore<ImmutableArray<TranscriptionRecord>> _store;
    private long _clearCount;

    private readonly IErrorLogService? _errorLog;
    private bool _damageChecked;
    private bool _unreadableReported;

    public HistoryService(string filePath, string? audioDirectory = null, IErrorLogService? errorLog = null)
    {
        _audioDirectory = audioDirectory;
        _errorLog = errorLog;
        _store = new AtomicJsonStore<ImmutableArray<TranscriptionRecord>>(
            filePath,
            static () => [],
            new AtomicJsonStoreOptions<ImmutableArray<TranscriptionRecord>>
            {
                JsonOptions = s_jsonOptions,
                CorruptFilePolicy = AtomicJsonCorruptFilePolicy.PreserveAndReset,
                Deserialize = json =>
                {
                    var records = JsonSerializer.Deserialize<ImmutableArray<TranscriptionRecord>>(
                        json,
                        s_jsonOptions
                    );
                    return records.IsDefault
                        ? throw new JsonException("History JSON deserialized to null.")
                        : records;
                },
                Diagnostic = diagnostic =>
                    Trace.WriteLine(
                        $"[HistoryService] {diagnostic.Kind} at '{diagnostic.Path}'."
                    ),
            }
        );
    }

    public IReadOnlyList<TranscriptionRecord> Records => ReadRecords().ToArray();

    public bool RecordsAvailable { get; private set; } = true;

    public HistoryFileProblem? FileProblem => ReadRecords(out _, out _)
        ? FindDamagedCopy()
        : new HistoryFileProblem(IsUnreadable: true, _store.FilePath);

    private HistoryFileProblem? FindDamagedCopy()
    {
        var directory = Path.GetDirectoryName(_store.FilePath)!;
        try
        {
            return Directory.Exists(directory)
                ? new DirectoryInfo(directory)
                    .EnumerateFiles(Path.GetFileName(_store.FilePath) + ".broken-*")
                    .OrderByDescending(copy => copy.LastWriteTimeUtc)
                    .Select(copy => new HistoryFileProblem(IsUnreadable: false, copy.FullName, copy.LastWriteTimeUtc))
                    .FirstOrDefault()
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A copy may exist, so this must not pass for "nothing is missing".
            Trace.WriteLine($"[HistoryService] Failed to look for damaged copies: {ex.Message}");
            return new HistoryFileProblem(IsUnreadable: true, directory);
        }
    }

    public bool TryGetRecords(out IReadOnlyList<TranscriptionRecord> records)
    {
        var available = ReadRecords(out var read, out var reset);
        records = read.ToArray();
        return available && !reset;
    }

    public event Action? RecordsChanged;

    public long ClearCount => Interlocked.Read(ref _clearCount);

    public int TotalRecords => ReadRecords().Count(r => r.Status == TranscriptionRecordStatus.Succeeded);
    public int TotalWords => ReadRecords().Where(r => r.Status == TranscriptionRecordStatus.Succeeded).Sum(r => r.WordCount);
    public double TotalDuration => ReadRecords().Where(r => r.Status == TranscriptionRecordStatus.Succeeded).Sum(r => r.DurationSeconds);

    /// <summary>
    ///     A read failure must not stop the app, so it degrades to empty — same contract as
    ///     <c>ErrorLogService.ReadEntries</c> and <c>WatchFolderService.ReadHistory</c>. Writes
    ///     still go through the store, which refuses to overwrite an unreadable primary.
    /// </summary>
    private ImmutableArray<TranscriptionRecord> ReadRecords()
    {
        ReadRecords(out var records, out _);
        return records;
    }

    private bool ReadRecords(out ImmutableArray<TranscriptionRecord> records, out bool resetAfterCorruption)
    {
        resetAfterCorruption = false;
        try
        {
            records = _store.GetCurrent(out resetAfterCorruption);
            RecordsAvailable = true;
            _unreadableReported = false;
            LogDamageOnFirstRead();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            RecordsAvailable = false;
            Trace.WriteLine($"[HistoryService] Failed to load history: {ex.Message}");
            if (!_unreadableReported)
            {
                _unreadableReported = true;
                LogOnce(
                    $"The History file '{_store.FilePath}' could not be read ({ex.GetType().Name}). It was left unchanged, and new dictations cannot be saved to History until it can be read."
                );
            }

            records = [];
            return false;
        }
    }

    private void LogDamageOnFirstRead()
    {
        if (_damageChecked)
        {
            return;
        }

        _damageChecked = true;
        if (FindDamagedCopy() is { IsUnreadable: false } copy)
        {
            LogOnce(
                $"The History file was damaged and its entries could not be loaded. The damaged file was kept as '{copy.Path}'."
            );
        }
    }

    // The log is a bounded list kept across launches, so a file that stays broken must not fill it.
    private void LogOnce(string message)
    {
        if (_errorLog?.Entries.All(entry => entry.Message != message) == true)
        {
            _errorLog.AddEntry(message);
        }
    }

    public Task EnsureLoadedAsync()
    {
        // Keep the completed-synchronously fast path the cached implementation had: reading an
        // already-loaded snapshot costs nothing, and callers that refresh straight after awaiting
        // (HistorySectionViewModel's constructor) must not be pushed onto a later turn.
        if (_store.IsLoaded)
        {
            return Task.CompletedTask;
        }

        return Task.Run(() => _ = ReadRecords());
    }

    public IReadOnlyList<string> GetDistinctApps()
    {
        return ReadRecords()
            .Select(r => r.AppProcessName)
            .Where(a => !string.IsNullOrEmpty(a))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList()!;
    }

    public void AddRecord(TranscriptionRecord record)
    {
        _store.Update(current => current.Insert(0, record));
        RaiseRecordsChanged();
    }

    public bool TryReplaceRecord(TranscriptionRecord record)
    {
        var changed = false;
        _store.Update(current =>
        {
            var index = FindIndex(current, existing => existing.Id == record.Id);
            if (index < 0)
                return current;

            changed = true;
            return current.SetItem(index, record);
        });
        if (changed)
            RaiseRecordsChanged();
        return changed;
    }

    public void UpdateRecord(string id, string finalText)
    {
        var changed = false;
        _store.Update(
            current =>
            {
                var idx = FindIndex(current, r => r.Id == id);
            if (idx < 0)
            {
                    return current;
            }

                changed = true;
                var old = current[idx];
            var updated = old with { FinalText = finalText };
                return current.SetItem(idx, updated);
            }
        );

        if (changed)
        {
            RaiseRecordsChanged();
        }
    }

    public void SetPendingCorrectionSuggestions(
        string id,
        IReadOnlyList<CorrectionSuggestion> suggestions
    )
    {
        var changed = false;
        _store.Update(
            current =>
            {
                var idx = FindIndex(current, r => r.Id == id);
                if (idx < 0)
                {
                    return current;
                }

                changed = true;
                return current.SetItem(
                    idx,
                    current[idx] with { PendingCorrectionSuggestions = suggestions.ToList() }
                );
            }
        );

        if (changed)
        {
            RaiseRecordsChanged();
        }
    }

    public void DeleteRecord(string id) => RemoveMatching(record => record.Id == id);

    public void ClearAll() => RemoveMatching(_ => true);

    public bool TryDeleteRecords(IReadOnlyCollection<string> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var selected = ids.ToHashSet(StringComparer.Ordinal);
        if (selected.Count == 0)
        {
            return true;
        }

        try
        {
            RemoveMatching(record => selected.Contains(record.Id));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Only the bulk caller reports a write failure as a result; DeleteRecord and ClearAll
            // keep throwing so the HTTP API still answers 500 instead of claiming success.
            Trace.WriteLine($"[HistoryService] Failed to delete history: {ex.Message}");
            return false;
        }
    }

    private void RemoveMatching(Func<TranscriptionRecord, bool> remove)
    {
        List<string?> audioFiles = [];
        var changed = false;
        var emptied = false;
        _store.Update(
            current =>
            {
                var removed = current.Where(remove).ToArray();
                if (removed.Length == 0)
                {
                    return current;
                }

                ImmutableArray<TranscriptionRecord> remaining =
                    [.. current.Where(record => !remove(record))];
                var references = remaining
                    .Select(record => record.AudioFileName)
                    .Where(name => !string.IsNullOrWhiteSpace(name))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                audioFiles = removed
                    .Select(record => record.AudioFileName)
                    .Where(name => !string.IsNullOrWhiteSpace(name) && !references.Contains(name))
                    .ToList();
                changed = true;
                emptied = remaining.IsEmpty;
                return remaining;
            }
        );

        if (!changed)
        {
            return;
        }

        if (emptied)
        {
            Interlocked.Increment(ref _clearCount);
        }

        DeleteAudioFiles(audioFiles);
        RaiseRecordsChanged();
    }

    public (IReadOnlyList<TranscriptionRecord> Records, HistoryFileProblem? Problem) SearchWithStatus(string query) =>
        ReadRecords(out var records, out _)
            ? (Filter(records, query), FindDamagedCopy())
            : ([], new HistoryFileProblem(IsUnreadable: true, _store.FilePath));

    private static IReadOnlyList<TranscriptionRecord> Filter(ImmutableArray<TranscriptionRecord> records, string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return records.ToArray();
        }

        return records.Where(r => HistorySearchService.MatchesText(r, query)).ToList();
    }

    public void PurgeOldRecords(TimeSpan? retention)
    {
        if (retention is null)
        {
            return;
        }

        var cutoff = DateTime.UtcNow - retention.Value;
        // Update serializes the whole history to detect a change; skip it when nothing expired,
        // unless a corrupt file was reset and this no-op write is what commits a clean primary.
        var snapshot = _store.GetCurrent(out var resetAfterCorruption);
        if (!resetAfterCorruption && !snapshot.Any(r => r.CreatedAt < cutoff))
        {
            return;
        }

        RemoveMatching(r => r.CreatedAt < cutoff);
    }

    private void RaiseRecordsChanged()
    {
        if (RecordsChanged is not { } handlers)
            return;

        foreach (var handler in handlers.GetInvocationList().Cast<Action>())
        {
            try
            {
                handler();
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[HistoryService] RecordsChanged handler failed: {ex.GetType().Name}");
            }
        }
    }

    private static int FindIndex(
        ImmutableArray<TranscriptionRecord> records,
        Func<TranscriptionRecord, bool> predicate
    )
    {
        for (var index = 0; index < records.Length; index++)
        {
            if (predicate(records[index]))
            {
                return index;
            }
        }

        return -1;
    }

    private void DeleteAudioFile(string? audioFileName)
    {
        if (string.IsNullOrEmpty(audioFileName) || string.IsNullOrEmpty(_audioDirectory))
        {
            return;
        }

        try
        {
            // history.json can be hand-edited, so treat audioFileName as untrusted:
            // strip directory components and confirm the resolved path stays inside
            // _audioDirectory before deleting.
            var safeName = Path.GetFileName(audioFileName);
            if (string.IsNullOrEmpty(safeName) || Path.IsPathRooted(audioFileName))
            {
                return;
            }

            var directoryRoot = Path.GetFullPath(_audioDirectory);
            var separator = Path.DirectorySeparatorChar;
            if (!directoryRoot.EndsWith(separator))
            {
                directoryRoot += separator;
            }

            var candidate = Path.GetFullPath(Path.Join(_audioDirectory, safeName));
            if (!candidate.StartsWith(directoryRoot, StringComparison.Ordinal))
            {
                return;
            }

            if (File.Exists(candidate))
            {
                File.Delete(candidate);
            }
        }
        catch (Exception ex)
        {
            // Best-effort cleanup: a locked file or permission error shouldn't fail the
            // record delete, but log it so a recurring problem (e.g. orphaned audio) is visible.
            Trace.WriteLine(
                $"[HistoryService] Could not delete audio file '{audioFileName}': {ex.Message}"
            );
        }
    }

    private void DeleteAudioFiles(IEnumerable<string?> audioFileNames)
    {
        foreach (var audioFileName in audioFileNames)
        {
            DeleteAudioFile(audioFileName);
        }
    }
}
