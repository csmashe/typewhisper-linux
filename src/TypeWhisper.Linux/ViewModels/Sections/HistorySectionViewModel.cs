using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Core.Services.HistorySearch;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Localization;

// ReSharper disable UnusedParameterInPartialMethod

namespace TypeWhisper.Linux.ViewModels.Sections;

internal static class PresentationDateTime
{
    internal static DateTime ToLocal(DateTime timestamp, TimeZoneInfo timeZone)
    {
        if (timestamp.Kind == DateTimeKind.Local)
        {
            return timestamp;
        }

        var utcTimestamp = timestamp.Kind == DateTimeKind.Utc
            ? timestamp
            : DateTime.SpecifyKind(timestamp, DateTimeKind.Utc);
        return TimeZoneInfo.ConvertTimeFromUtc(utcTimestamp, timeZone);
    }
}

public partial class HistorySectionViewModel : ObservableObject
{
    // Thousands of entries: rows are materialized in pages and appended on scroll.
    private const int PageSize = 40;
    private readonly AudioPlaybackService _audioPlayback;
    private readonly IDictionaryService _dictionary;
    private readonly List<TranscriptionRecord> _filtered = [];
    private readonly IHistoryService _history;
    private readonly Func<string, Action<string>, CancellationToken, Task<TranscriptionRecord>>? _retry;
    private readonly HistorySearchService? _search;
    private readonly Dictionary<string, HistoryRecordRow> _rows = [];

    // Edited while a search showed them: the index can't match their new text yet, so they keep their place until it can.
    private readonly HashSet<string> _editedInSearch = new(StringComparer.Ordinal);
    private readonly HashSet<string> _selectedIds = new(StringComparer.Ordinal);
    private readonly SessionAudioFileService _sessionAudioFiles;
    private readonly Action<Action> _postToUi;
    private readonly ISettingsService _settings;
    private readonly SpeechFeedbackService? _speech;
    private HistoryRecordRow? _readingRow;
    private HistoryRecordRow? _revealedRow;
    private IManualReadback? _readback;
    private readonly TimeZoneInfo _timeZone;
    private readonly Func<DateTime> _utcNow;

    [ObservableProperty]
    private bool _isSelecting;

    [ObservableProperty]
    private string _notice = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFileProblem))]
    private string _fileProblemText = "";

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private string _searchQuery = "";

    [ObservableProperty]
    private string _selectedAppFilter = Loc.Instance["History.AllApps"];

    private int _shownCount;

    [ObservableProperty]
    private string _summary = Loc.Instance.GetString("History.Summary", 0, 0);

    // Suppresses RecordsChanged-triggered refresh while SaveEdit is mid-flight:
    // correction suggestions must be updated before rows are rebuilt.
    private bool _suppressRefresh;

    // The index caught up while an entry was being edited.
    private bool _refreshAfterEdit;

    public HistorySectionViewModel(
        IHistoryService history,
        IDictionaryService dictionary,
        ISettingsService settings,
        SessionAudioFileService sessionAudioFiles,
        AudioPlaybackService audioPlayback,
        SpeechFeedbackService speech,
        DictationOrchestrator? recovery = null,
        HistorySearchService? search = null
    )
        : this(
            history,
            dictionary,
            settings,
            sessionAudioFiles,
            audioPlayback,
            TimeZoneInfo.Local,
            () => DateTime.UtcNow,
            recovery is null ? null : (id, showNotice, ct) => recovery.RetryFromHistoryAsync(id, ct, showNotice),
            speech,
            search: search
        ) { }

    internal HistorySectionViewModel(
        IHistoryService history,
        IDictionaryService dictionary,
        ISettingsService settings,
        SessionAudioFileService sessionAudioFiles,
        AudioPlaybackService audioPlayback,
        TimeZoneInfo timeZone,
        Func<DateTime> utcNow,
        Func<string, Action<string>, CancellationToken, Task<TranscriptionRecord>>? retry = null,
        SpeechFeedbackService? speech = null,
        Action<Action>? postToUi = null,
        HistorySearchService? search = null
    )
    {
        _history = history;
        _search = search;
        _speech = speech;
        _postToUi = postToUi ?? (action => Dispatcher.UIThread.Post(action));
        _retry = retry;
        _dictionary = dictionary;
        _settings = settings;
        _sessionAudioFiles = sessionAudioFiles;
        _audioPlayback = audioPlayback;
        _timeZone = timeZone;
        _utcNow = utcNow;

        _history.RecordsChanged += () =>
        {
            if (!_suppressRefresh)
            {
                Dispatcher.UIThread.Post(Refresh);
            }
        };
        if (_search is not null)
        {
            _search.IndexUpdated += () => _postToUi(OnSearchIndexUpdated);
        }

        _audioPlayback.PlaybackStateChanged += () => Dispatcher.UIThread.Post(RefreshPlaybackState);
        // "All apps" and the date-group headers are computed text; the app filter also compares
        // against "All apps", so a stale label would stop matching after a language change.
        Loc.Instance.LanguageChanged += (_, _) => Dispatcher.UIThread.Post(Refresh);
        _ = LoadAsync();
    }

    /// <summary>An entry was opened from the Dashboard; see <see cref="TakeRevealedRecord" />.</summary>
    public event Action? RecordRevealed;

    public ObservableCollection<HistoryGroupViewModel> Groups { get; } = [];
    public ObservableCollection<string> AvailableApps { get; } = [Loc.Instance["History.AllApps"]];

    public bool ShowTimeline => !IsLoading && HasVisibleRecords;
    public bool ShowEmptyState => !IsLoading && !HasVisibleRecords;

    // The search or app filter can hide every record, which is not the same as having none.
    public string EmptyStateText =>
        Loc.Instance[_history.Records.Count > 0 ? "History.NoMatches"
            : HasFileProblem ? "History.EntriesNotLoaded" : "History.EmptyState"];

    public bool HasFileProblem => FileProblemText.Length > 0;

    // Exposed to entry rows so the Inspect panel can explain an empty prompt list as
    // "capture is off" (and point at the setting) rather than implying the LLM simply
    // wasn't used.
    public bool CaptureLlmProvenanceEnabled => _settings.Current.CaptureLlmProvenance;
    public bool HasVisibleRecords => Groups.Any(group => group.Entries.Count > 0);
    public bool HasMore => _shownCount < _filtered.Count;

    public int SelectedCount => _selectedIds.Count;
    public bool HasSelection => SelectedCount > 0;
    public string SelectionButtonText =>
        Loc.Instance[IsSelecting ? "History.DoneSelecting" : "History.SelectEntries"];
    public string SelectionSummary => Loc.Instance.GetString("History.SelectedCount", SelectedCount);
    public bool HasNotice => !string.IsNullOrEmpty(Notice);

    partial void OnNoticeChanged(string value) => OnPropertyChanged(nameof(HasNotice));

    partial void OnIsSelectingChanged(bool value)
    {
        if (!value)
        {
            _selectedIds.Clear();
        }

        NotifySelectionChanged();
    }

    [RelayCommand]
    private void ToggleSelecting() => IsSelecting = !IsSelecting;

    [RelayCommand]
    private void SelectAllShown()
    {
        _selectedIds.UnionWith(_filtered.Select(record => record.Id));
        NotifySelectionChanged();
    }

    public void ClearSelection()
    {
        _selectedIds.Clear();
        NotifySelectionChanged();
    }

    internal bool IsSelected(HistoryRecordRow row) => _selectedIds.Contains(row.Record.Id);

    internal void SetSelected(HistoryRecordRow row, bool selected)
    {
        if (selected)
        {
            _selectedIds.Add(row.Record.Id);
        }
        else
        {
            _selectedIds.Remove(row.Record.Id);
        }

        NotifySelectionChanged();
    }

    /// <summary>
    ///     Snapshots the whole selection, not just the rows the current filter shows, so that
    ///     delete and export act on exactly the entries the selection count promises.
    /// </summary>
    public IReadOnlyList<string> SnapshotSelectedIds() => _history.Records
        .Where(record => _selectedIds.Contains(record.Id))
        .OrderByDescending(record => record.Timestamp)
        .Select(record => record.Id)
        .Distinct(StringComparer.Ordinal)
        .ToArray();

    private void NotifySelectionChanged()
    {
        foreach (var row in _rows.Values)
        {
            row.NotifySelectionChanged();
        }

        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(SelectionButtonText));
        OnPropertyChanged(nameof(SelectionSummary));
    }

    public async Task<bool> DeleteSelectedAsync(IReadOnlyCollection<string> ids)
    {
        foreach (var id in ids)
        {
            if (_rows.TryGetValue(id, out var row) && ReferenceEquals(_readingRow, row))
            {
                StopReadAloud(row);
            }
        }

        // Another path (single delete, retention, the API) may have removed part of the
        // snapshot while the dialog was open; the notice counts what this delete removed.
        var present = _history.Records.Count(record => ids.Contains(record.Id));
        var deleted = await Task.Run(() => _history.TryDeleteRecords(ids));
        if (deleted)
        {
            _selectedIds.ExceptWith(ids);
            NotifySelectionChanged();
            Notice = Loc.Instance.GetString("History.DeletedSelected", present);
        }
        else
        {
            Notice = Loc.Instance["History.DeleteSelectedFailed"];
        }

        return deleted;
    }

    public void ClearAll()
    {
        if (_readingRow is { } reading)
        {
            StopReadAloud(reading);
        }

        _history.ClearAll();
    }

    public string BuildExportContent(
        string extension,
        IReadOnlyCollection<string>? selectedIds = null
    ) => BuildExportContent(extension, selectedIds, out _);

    public string BuildExportContent(
        string extension,
        IReadOnlyCollection<string>? selectedIds,
        out int exportedCount
    )
    {
        List<TranscriptionRecord> visibleRecords;
        if (selectedIds is { Count: > 0 })
        {
            var selected = selectedIds.ToHashSet(StringComparer.Ordinal);
            var records = _history.Records;
            if (!selected.IsSubsetOf(records.Select(record => record.Id)))
            {
                throw new InvalidOperationException(Loc.Instance["History.ExportSelectionMissing"]);
            }

            visibleRecords = records
                .Where(record => selected.Contains(record.Id))
                .OrderByDescending(record => record.Timestamp)
                .ToList();
        }
        else
        {
            visibleRecords = GetVisibleRecords().ToList();
        }

        // Exports carry only successful transcriptions, so the caller's notice must not
        // count selected failures that never reach the file.
        exportedCount = visibleRecords.Count(record =>
            record.Status == TranscriptionRecordStatus.Succeeded
        );

        return extension.ToLowerInvariant() switch
        {
            ".csv" => _history.ExportToCsv(visibleRecords),
            ".md" => _history.ExportToMarkdown(visibleRecords),
            ".json" => _history.ExportToJson(visibleRecords),
            _ => _history.ExportToText(visibleRecords),
        };
    }

    /// <summary>
    ///     Materializes the next page of rows. Called on initial load and as the
    ///     user scrolls toward the bottom of the timeline.
    /// </summary>
    public void LoadMore()
    {
        if (!HasMore)
        {
            return;
        }

        AppendNextPage();
        OnPropertyChanged(nameof(HasMore));
    }

    /// <summary>
    ///     Opens one entry for the Dashboard: clears only the search or app filter that hides it,
    ///     loads pages down to it and expands it. An entry that is already open keeps its unsaved edit.
    /// </summary>
    internal bool RevealRecord(string id)
    {
        if (_history.Records.FirstOrDefault(candidate => candidate.Id == id) is not { } record)
        {
            return false;
        }

        if (!MatchesAppFilter(record))
        {
            SelectedAppFilter = Loc.Instance["History.AllApps"];
        }

        // A search ranks a limited number of entries, so one that matches on its own can still be missing.
        if (IsSearching && GetVisibleRecords().All(candidate => candidate.Id != id))
        {
            SearchQuery = "";
        }

        var index = _filtered.FindIndex(candidate => candidate.Id == id);
        if (index < 0)
        {
            // The record arrived after the last refresh, whose posted rebuild hasn't run yet.
            Refresh();
            index = _filtered.FindIndex(candidate => candidate.Id == id);
            if (index < 0)
            {
                return false;
            }
        }

        while (_shownCount <= index)
        {
            AppendNextPage();
        }

        OnPropertyChanged(nameof(HasMore));
        var row = _rows[id];
        row.IsExpanded = true;
        _revealedRow = row;
        RecordRevealed?.Invoke();
        return true;
    }

    /// <summary>Hands the row from the last <see cref="RevealRecord" /> to the view once.</summary>
    public HistoryRecordRow? TakeRevealedRecord()
    {
        var row = _revealedRow;
        _revealedRow = null;
        return row;
    }

    internal void SaveEdit(HistoryRecordRow record, string newText)
    {
        var originalText = record.Record.FinalText;

        if (_search is not null && IsSearching && HistorySearchRecord.Indexes(record.Record))
        {
            _editedInSearch.Add(record.Record.Id);
        }

        _suppressRefresh = true;
        try
        {
            _history.UpdateRecord(record.Record.Id, newText);
            ReleaseIndexedEdits();

            var suggestions = CorrectionSuggestionService.GenerateSuggestions(originalText, newText);
            if (_settings.Current.AutoAddDictionaryCorrections)
            {
                LearnCorrections(
                    suggestions.Select(suggestion => new CorrectionSuggestionRow(suggestion))
                );
                if (SetPendingCorrectionSuggestions(record, []))
                {
                    record.SetCorrectionSuggestions([]);
                }
            }
            else
            {
                if (SetPendingCorrectionSuggestions(record, suggestions))
                {
                    record.SetCorrectionSuggestions(suggestions);
                }
            }

            UpdateSummary();
        }
        finally
        {
            _suppressRefresh = false;
        }

        Refresh();
    }

    internal void LearnCorrections(IEnumerable<CorrectionSuggestionRow> suggestions)
    {
        foreach (var suggestion in suggestions.Where(suggestion => suggestion.IsApproved))
        {
            if (
                string.IsNullOrWhiteSpace(suggestion.Original)
                || string.IsNullOrWhiteSpace(suggestion.Replacement)
            )
            {
                continue;
            }

            _dictionary.LearnCorrection(suggestion.Original.Trim(), suggestion.Replacement.Trim());
        }
    }

    internal void AddTermFromHistory(HistoryRecordRow record)
    {
        var term = record.Record.FinalText.Trim();
        if (string.IsNullOrWhiteSpace(term))
        {
            return;
        }

        var exists = _dictionary.Entries.Any(entry =>
            entry.EntryType == DictionaryEntryType.Term
            && string.Equals(entry.Original.Trim(), term, StringComparison.OrdinalIgnoreCase)
        );
        if (exists)
        {
            return;
        }

        _dictionary.AddEntry(
            new DictionaryEntry
            {
                Id = Guid.NewGuid().ToString(),
                EntryType = DictionaryEntryType.Term,
                Original = term,
                Source = DictionaryEntrySource.Manual,
            }
        );
    }

    internal bool SetPendingCorrectionSuggestions(
        HistoryRecordRow record,
        IReadOnlyList<CorrectionSuggestion> suggestions
    )
    {
        try
        {
            _history.SetPendingCorrectionSuggestions(record.Record.Id, suggestions);
            record.Record = record.Record with { PendingCorrectionSuggestions = suggestions };
            return true;
        }
        catch (Exception ex)
        {
            Trace.WriteLine(
                $"[HistorySectionViewModel] Failed to persist correction suggestions: {ex}"
            );
            return false;
        }
    }

    internal void CollapseAllExcept(HistoryRecordRow keep)
    {
        foreach (var group in Groups)
        foreach (var entry in group.Entries)
        {
            if (entry == keep)
            {
                continue;
            }

            if (!entry.IsExpanded)
            {
                continue;
            }

            entry.IsEditing = false;
            entry.IsExpanded = false;
        }
    }

    // False when no orchestrator was injected (design-time, tests); rows then hide the button
    // rather than offering a retry that cannot run.
    internal bool CanRetry => _retry is not null;

    internal Task<TranscriptionRecord> RetryAsync(string id, Action<string> showNotice) =>
        _retry is null
            ? throw new InvalidOperationException("No recovery service is available.")
            : _retry(id, showNotice, CancellationToken.None);

    internal bool HasSessionAudio(TranscriptionRecord record)
    {
        return _sessionAudioFiles.HasAudio(record.AudioFileName);
    }

    internal bool IsPlaying(TranscriptionRecord record)
    {
        return _audioPlayback.IsPlaying
               && !string.IsNullOrWhiteSpace(_audioPlayback.CurrentFile)
               && string.Equals(
                   _audioPlayback.CurrentFile,
                   record.AudioFileName,
                   StringComparison.OrdinalIgnoreCase
               );
    }

    internal DateTime ToLocalPresentationTime(DateTime timestamp)
    {
        return PresentationDateTime.ToLocal(timestamp, _timeZone);
    }

    private async Task LoadAsync()
    {
        IsLoading = true;
        try
        {
            await _history.EnsureLoadedAsync();
            Refresh();
        }
        finally
        {
            IsLoading = false;
            OnPropertyChanged(nameof(ShowTimeline));
            OnPropertyChanged(nameof(ShowEmptyState));
        }
    }

    partial void OnSearchQueryChanged(string value)
    {
        _editedInSearch.Clear();
        Refresh();
    }

    partial void OnSelectedAppFilterChanged(string value)
    {
        Refresh();
    }

    [RelayCommand]
    private void DeleteRecord(HistoryRecordRow record)
    {
        StopReadAloud(record);
        _history.DeleteRecord(record.Record.Id);
    }

    [RelayCommand]
    private void TogglePlayback(HistoryRecordRow record)
    {
        if (!record.HasSessionAudio || string.IsNullOrWhiteSpace(record.Record.AudioFileName))
        {
            return;
        }

        if (record.IsPlaying)
        {
            _audioPlayback.Stop();
        }
        else
        {
            _audioPlayback.Play(record.Record.AudioFileName);
        }
    }

    internal bool IsReadingAloud(HistoryRecordRow row)
    {
        return ReferenceEquals(_readingRow, row) && _readback?.IsActive == true;
    }

    [RelayCommand]
    private void ToggleReadAloud(HistoryRecordRow row)
    {
        if (IsReadingAloud(row))
        {
            StopReadAloud(row);
            return;
        }

        row.ReadAloudError = "";
        // The row's record can be replaced mid-readback; redact the text that was actually sent.
        var record = row.Record;
        var handle = _speech?.StartReadBack(record.FinalText, record.Language);
        if (handle is null)
        {
            return;
        }

        _readingRow = row;
        _readback = handle;
        RefreshReadAloudState();
        _ = ObserveReadbackCompletionAsync(handle, row, record.RawText, record.FinalText);
    }

    internal void StopReadAloud(HistoryRecordRow row)
    {
        if (!ReferenceEquals(_readingRow, row))
        {
            return;
        }

        _readback?.Stop();
        _readback = null;
        _readingRow = null;
        RefreshReadAloudState();
    }

    private async Task ObserveReadbackCompletionAsync(
        IManualReadback handle,
        HistoryRecordRow row,
        string rawText,
        string finalText
    )
    {
        await handle.Completion.ConfigureAwait(false);
        _postToUi(() =>
        {
            // A stopped readback is detached first, so only the row's own live request reports.
            if (ReferenceEquals(_readback, handle))
            {
                _readback = null;
                _readingRow = null;
                if (handle.FailureMessage is { } failure)
                {
                    row.ReadAloudError = Loc.Instance.GetString(
                        "History.ReadAloudFailed",
                        FailureMessageSanitizer.Sanitize(failure, rawText, finalText)
                        ?? Loc.Instance["Common.UnknownError"]
                    );
                }
            }

            RefreshReadAloudState();
        });
    }

    private void RefreshReadAloudState()
    {
        foreach (var row in _rows.Values)
        {
            row.NotifyReadAloudStateChanged();
        }
    }

    /// <summary>A search lists its matches best first, in one group, instead of newest first by date.</summary>
    internal bool IsSearching => !string.IsNullOrWhiteSpace(SearchQuery);

    private IEnumerable<TranscriptionRecord> GetVisibleRecords()
    {
        var records = _history.Records
            .Where(MatchesAppFilter)
            .OrderByDescending(record => record.Timestamp)
            .ToList();
        return IsSearching ? KeepEdited(Search(records), records) : records;
    }

    private IEnumerable<TranscriptionRecord> KeepEdited(
        IReadOnlyList<TranscriptionRecord> found, List<TranscriptionRecord> records)
    {
        if (_editedInSearch.Count == 0)
        {
            return found;
        }

        // An edited entry the plain search still finds comes after the ranked ones, so it moves back too.
        var moved = _filtered.Select(record => record.Id).Where(_editedInSearch.Contains).ToHashSet(StringComparer.Ordinal);
        var kept = found.Where(record => !moved.Contains(record.Id)).ToList();
        for (var i = 0; i < _filtered.Count; i++)
        {
            var id = _filtered[i].Id;
            if (moved.Remove(id)
                && records.Find(record => record.Id == id) is { } edited)
            {
                kept.Insert(Math.Min(i, kept.Count), edited);
            }
        }

        return kept;
    }

    private void OnSearchIndexUpdated()
    {
        ReleaseIndexedEdits();
        RefreshSearchResults();
    }

    // An index update from before an edit was saved doesn't cover it, so that entry keeps its place, as do all while
    // the index can't tell.
    private void ReleaseIndexedEdits()
    {
        if (_editedInSearch.Count > 0
            && _search?.AwaitingIndex(_history.Records.Where(record => _editedInSearch.Contains(record.Id))) is { } waiting)
        {
            _editedInSearch.IntersectWith(waiting);
        }
    }

    // Rebuilding the list takes the focus from an entry, so it only happens when entries came, went or changed
    // order, and not during an edit, whose end runs this again.
    private void RefreshSearchResults()
    {
        _refreshAfterEdit = false;
        if (!IsSearching)
        {
            return;
        }

        if (Groups.Any(group => group.Entries.Any(row => row.IsEditing)))
        {
            _refreshAfterEdit = true;
            return;
        }

        if (GetVisibleRecords().Select(record => record.Id).SequenceEqual(_filtered.Select(record => record.Id)))
        {
            return;
        }

        var shown = _shownCount;
        Refresh();
        while (_shownCount < shown && HasMore)
        {
            AppendNextPage();
        }

        OnPropertyChanged(nameof(HasMore));
    }

    // Posted, because an edit also ends while the entries are walked to collapse them.
    internal void OnEditEnded()
    {
        if (!_refreshAfterEdit)
        {
            return;
        }

        _refreshAfterEdit = false;
        _postToUi(RefreshSearchResults);
    }

    private IReadOnlyList<TranscriptionRecord> Search(IReadOnlyList<TranscriptionRecord> records) =>
        _search?.Search(records, SearchQuery)
        ?? records.Where(record => HistorySearchService.MatchesText(record, SearchQuery)).ToList();

    private bool MatchesAppFilter(TranscriptionRecord record) =>
        string.IsNullOrWhiteSpace(SelectedAppFilter)
        || string.Equals(SelectedAppFilter, Loc.Instance["History.AllApps"], StringComparison.Ordinal)
        || string.Equals(record.AppProcessName, SelectedAppFilter, StringComparison.OrdinalIgnoreCase);

    private void Refresh()
    {
        // Checked before the records: a read that succeeds is cached, so they cannot fail after it.
        FileProblemText = _history.FileProblem is { } problem
            ? Loc.Instance.GetString(problem.IsUnreadable ? "History.FileUnreadable" : "History.FileDamaged", problem.Path)
            : "";
        RebuildAppFilter();

        var visible = GetVisibleRecords().ToList();
        _filtered.Clear();
        _filtered.AddRange(visible);
        var ids = _history.Records.Select(record => record.Id).ToHashSet(StringComparer.Ordinal);
        _selectedIds.IntersectWith(ids);
        foreach (var id in _rows.Keys.Where(id => !ids.Contains(id)).ToList())
            _rows.Remove(id);

        // Clear-all and retention pruning drop the row along with its stop button,
        // so its readback must not keep playing with no way to stop it.
        if (_readingRow is not null && !_rows.ContainsKey(_readingRow.Record.Id))
        {
            StopReadAloud(_readingRow);
        }

        _shownCount = 0;

        Groups.Clear();
        AppendNextPage();
        NotifySelectionChanged();

        UpdateSummary();
        OnPropertyChanged(nameof(HasVisibleRecords));
        OnPropertyChanged(nameof(ShowTimeline));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(EmptyStateText));
        OnPropertyChanged(nameof(HasMore));
    }

    /// <summary>
    ///     The timeline deliberately lists failed records so they can be retried, so the entry
    ///     count covers every record; words stay the succeeded-only total.
    /// </summary>
    private void UpdateSummary()
    {
        Summary = Loc.Instance.GetString(
            "History.Summary",
            _history.Records.Count,
            _history.TotalWords
        );
    }

    private void AppendNextPage()
    {
        var end = Math.Min(_shownCount + PageSize, _filtered.Count);
        var today = ToLocalPresentationTime(_utcNow()).Date;
        for (var i = _shownCount; i < end; i++)
        {
            var record = _filtered[i];
            if (!_rows.TryGetValue(record.Id, out var row))
            {
                row = new HistoryRecordRow(record, this);
                _rows.Add(record.Id, row);
            }
            else
            {
                row.Record = record;
            }

            row.NotifyTimeLabelChanged();
            var groupName = IsSearching
                ? Loc.Instance["History.GroupSearchResults"]
                : ComputeDateGroup(row.LocalTimestamp, today);

            // Records are newest-first, or a search's single group; each record either extends the last group or starts a new one.
            var group =
                Groups.Count > 0 && Groups[^1].Name == groupName ? Groups[^1] : null;
            if (group is null)
            {
                group = new HistoryGroupViewModel(groupName);
                Groups.Add(group);
            }

            group.Entries.Add(row);
        }

        _shownCount = end;
    }

    private void RefreshPlaybackState()
    {
        foreach (var group in Groups)
        foreach (var record in group.Entries)
        {
            record.NotifyPlaybackStateChanged();
        }
    }

    private void RebuildAppFilter()
    {
        var current = SelectedAppFilter;
        var allApps = Loc.Instance["History.AllApps"];
        AvailableApps.Clear();
        AvailableApps.Add(allApps);
        foreach (var app in _history.GetDistinctApps())
        {
            AvailableApps.Add(app);
        }

        SelectedAppFilter = AvailableApps.Contains(current) ? current : allApps;
    }

    private static string ComputeDateGroup(DateTime timestamp, DateTime today)
    {
        var date = timestamp.Date;

        if (date == today)
        {
            return Loc.Instance["History.GroupToday"];
        }

        if (date == today.AddDays(-1))
        {
            return Loc.Instance["History.GroupYesterday"];
        }

        var daysSinceMonday = ((int)today.DayOfWeek + 6) % 7;
        var thisMonday = today.AddDays(-daysSinceMonday);
        if (date >= thisMonday)
        {
            return Loc.Instance["History.GroupThisWeek"];
        }

        var lastMonday = thisMonday.AddDays(-7);
        return date >= lastMonday ? Loc.Instance["History.GroupLastWeek"] 
            : timestamp.ToString("MMMM yyyy", CultureInfo.CurrentCulture);
    }
}

public sealed class HistoryGroupViewModel
{
    public HistoryGroupViewModel(string name)
    {
        Name = name;
    }

    public string Name { get; }
    public ObservableCollection<HistoryRecordRow> Entries { get; } = [];
}

public partial class HistoryRecordRow : ObservableObject
{
    private readonly HistorySectionViewModel _owner;

    [ObservableProperty]
    private string _editText = "";

    [ObservableProperty]
    private bool _isEditing;

    [ObservableProperty]
    private bool _isExpanded;

    [ObservableProperty]
    private bool _isInspectorVisible;

    [ObservableProperty]
    private TranscriptionRecord _record;

    public HistoryRecordRow(TranscriptionRecord record, HistorySectionViewModel owner)
    {
        _record = record;
        _owner = owner;
        LocalTimestamp = owner.ToLocalPresentationTime(record.Timestamp);
        SetCorrectionSuggestions(record.PendingCorrectionSuggestions);
    }

    [ObservableProperty]
    private bool _isRetrying;

    [ObservableProperty]
    private string _retryResult = "";

    [ObservableProperty]
    private string _readAloudError = "";

    public bool ShowReadAloudError => ShowExpandedActions && !string.IsNullOrEmpty(ReadAloudError);

    public bool HasRetryResult => !string.IsNullOrEmpty(RetryResult);
    public bool HasFailure => Record.Status != TranscriptionRecordStatus.Succeeded;

    /// <summary>True while the row has anything to show below the entry; keeps the panel — and its
    /// margin — out of the layout of every ordinary row.</summary>
    public bool ShowRetryPanel => HasFailure || ShowRetry || IsRetrying || HasRetryResult;

    public string? FailureMessage => HasFailure
        ? FailureMessageSanitizer.Sanitize(Record.FailureMessage, Record.RawText, Record.FinalText)
          ?? Loc.Instance["Common.UnknownError"]
        : null;
    public string StatusBadge => Record.Status switch
    {
        TranscriptionRecordStatus.TranscriptionFailed => Loc.Instance["History.StatusTranscriptionFailed"],
        TranscriptionRecordStatus.ProcessingFailed => Loc.Instance["History.StatusProcessingFailed"],
        _ => "",
    };
    public bool ShowRetry => _owner.CanRetry && HasSessionAudio && (HasFailure || Record.InsertionStatus is
        TextInsertionStatus.Failed or TextInsertionStatus.ActionFailed or TextInsertionStatus.ActionUnavailable
        or TextInsertionStatus.MissingClipboardTool or TextInsertionStatus.MissingPasteTool);

    partial void OnRetryResultChanged(string value)
    {
        OnPropertyChanged(nameof(HasRetryResult));
        OnPropertyChanged(nameof(ShowRetryPanel));
    }

    partial void OnIsRetryingChanged(bool value) => OnPropertyChanged(nameof(ShowRetryPanel));

    partial void OnReadAloudErrorChanged(string value) => OnPropertyChanged(nameof(ShowReadAloudError));

    [RelayCommand]
    private async Task RetryAsync()
    {
        IsRetrying = true;
        RetryResult = "";
        try
        {
            string? notice = null;
            Record = await _owner.RetryAsync(Record.Id, message => notice = message);
            var copied = Loc.Instance["History.RetryCopied"];
            RetryResult = notice is null ? copied : $"{copied} {notice}";
        }
        catch (FileNotFoundException)
        {
            RetryResult = Loc.Instance["History.RetryAudioMissing"];
        }
        catch (OperationCanceledException)
        {
            RetryResult = Loc.Instance["History.RetryCanceled"];
        }
        catch (Exception ex)
        {
            RetryResult = Loc.Instance.GetString("History.RetryFailed",
                FailureMessageSanitizer.Sanitize(ex.Message, Record.RawText, Record.FinalText)
                ?? Loc.Instance["Common.UnknownError"]);
        }
        finally
        {
            IsRetrying = false;
            OnPropertyChanged(nameof(ShowRetry));
            OnPropertyChanged(nameof(ShowRetryPanel));
        }
    }

    public ObservableCollection<CorrectionSuggestionRow> CorrectionSuggestions { get; } = [];

    public DateTime LocalTimestamp { get; private set; }
    // Search results are not grouped by date, so they carry the date as well.
    public string TimeLabel => _owner.IsSearching
        ? $"{LocalTimestamp:d} {LocalTimestamp:HH:mm}"
        : LocalTimestamp.ToString("HH:mm", CultureInfo.CurrentCulture);
    public string DurationLabel => $"{Record.DurationSeconds:F1}s";
    public bool HasProfileName => !string.IsNullOrWhiteSpace(Record.ProfileName);
    public bool HasAppProcessName => !string.IsNullOrWhiteSpace(Record.AppProcessName);
    public bool IsSpokenCommand => Record.IsSpokenCommand;
    public bool HasLanguage => !string.IsNullOrWhiteSpace(Record.Language);
    public bool HasSessionAudio => _owner.HasSessionAudio(Record);
    public bool IsPlaying => _owner.IsPlaying(Record);
    public bool IsReadingAloud => _owner.IsReadingAloud(this);
    public bool HasTranscript => !string.IsNullOrWhiteSpace(Record.FinalText);
    public string ReadAloudButtonText =>
        IsReadingAloud ? Loc.Instance["History.StopReading"] : Loc.Instance["History.ReadAloud"];
    public string PlaybackButtonText =>
        IsPlaying ? Loc.Instance["History.Stop"] : Loc.Instance["History.Play"];
    public bool ShowReadOnlyText => IsExpanded && !IsEditing;
    public bool ShowEditPanel => IsExpanded && IsEditing;
    public bool ShowExpandedMeta => IsExpanded && !IsEditing;

    public IReadOnlyList<HistoryDetailRow> ProcessingDetails => BuildProcessingDetails(Record);
    public bool ShowExpandedActions => IsExpanded && !IsEditing;

    public bool HasCorrectionSuggestions =>
        IsExpanded && !IsEditing && CorrectionSuggestions.Count > 0;

    public bool HasLlmCalls => Record.LlmCalls.Count > 0;

    // Distinguishes "capture is off" (guide the user to the setting) from "capture is
    // on but this entry genuinely made no LLM call" (e.g. a raw dictation).
    public string NoLlmCallsMessage =>
        _owner.CaptureLlmProvenanceEnabled
            ? Loc.Instance["History.Inspect.NoLlmCalls"]
            : Loc.Instance["History.Inspect.CaptureOff"];

    public bool ShowRawVsFinal =>
        !string.Equals(Record.RawText, Record.FinalText, StringComparison.Ordinal);

    public bool HasInspectorContent => HasLlmCalls || ShowRawVsFinal;
    public bool ShowInspectorToggle => IsExpanded && !IsEditing && HasInspectorContent;
    public bool ShowInspector =>
        IsExpanded && !IsEditing && IsInspectorVisible && HasInspectorContent;

    // Cached: a virtualized list recycles containers and re-evaluates these
    // bindings whenever a row scrolls back into view, so recomputing the LCS diff
    // and projection every access would be wasteful. Invalidated in
    // OnRecordChanged when the underlying record is reassigned (e.g. after edit).
    private IReadOnlyList<DiffSegment>? _rawVsFinalDiffCache;
    private IReadOnlyList<LlmCallDisplay>? _inspectorCallsCache;

    public IReadOnlyList<DiffSegment> RawVsFinalDiff =>
        _rawVsFinalDiffCache ??= WordDiff.Compute(Record.RawText, Record.FinalText);

    public IReadOnlyList<LlmCallDisplay> InspectorCalls =>
        _inspectorCallsCache ??= Record.LlmCalls.Select(call => new LlmCallDisplay(call)).ToList();

    partial void OnRecordChanged(TranscriptionRecord value)
    {
        OnPropertyChanged(nameof(HasTranscript));
        OnPropertyChanged(nameof(HasFailure));
        OnPropertyChanged(nameof(FailureMessage));
        OnPropertyChanged(nameof(StatusBadge));
        OnPropertyChanged(nameof(ShowRetry));
        OnPropertyChanged(nameof(ShowRetryPanel));
        OnPropertyChanged(nameof(DurationLabel));
        OnPropertyChanged(nameof(ProcessingDetails));
        LocalTimestamp = _owner.ToLocalPresentationTime(value.Timestamp);
        _rawVsFinalDiffCache = null;
        _inspectorCallsCache = null;
        OnPropertyChanged(nameof(LocalTimestamp));
        OnPropertyChanged(nameof(TimeLabel));
        OnPropertyChanged(nameof(RawVsFinalDiff));
        OnPropertyChanged(nameof(InspectorCalls));
        // A retry can add the first captured prompt to an already expanded row.
        OnPropertyChanged(nameof(HasLlmCalls));
        OnPropertyChanged(nameof(ShowRawVsFinal));
        OnPropertyChanged(nameof(HasInspectorContent));
        OnPropertyChanged(nameof(ShowInspectorToggle));
        OnPropertyChanged(nameof(ShowInspector));
    }

    // Older entries have no timings or LLM details, so those rows are left out.
    internal static IReadOnlyList<HistoryDetailRow> BuildProcessingDetails(TranscriptionRecord record)
    {
        var rows = new List<HistoryDetailRow>
        {
            new(Loc.Instance["Dictation.Engine"], JoinLabel(record.EngineUsed, record.ModelUsed)),
        };
        if (FormatProcessingTime(record.TranscriptionSeconds) is { } transcriptionTime)
            rows.Add(new HistoryDetailRow(Loc.Instance["History.Details.TranscriptionTime"], transcriptionTime));
        if (JoinLabel(record.LlmProvider, record.LlmModel) is { Length: > 0 } llm)
            rows.Add(new HistoryDetailRow(Loc.Instance["History.Details.Llm"], llm));
        if (FormatProcessingTime(record.LlmSeconds) is { } llmTime)
            rows.Add(new HistoryDetailRow(Loc.Instance["History.Details.LlmTime"], llmTime));
        return rows;
    }

    /// <summary>"1.4 s" under a minute, "2 min 5 s" above; null when the time wasn't recorded.</summary>
    internal static string? FormatProcessingTime(double? seconds)
    {
        if (seconds is not { } value || !double.IsFinite(value) || value < 0)
            return null;
        // 59.95 s and up would round to "60.0 s".
        if (value < 59.95)
            return Loc.Instance.GetString("History.Details.Seconds", value);
        var whole = (long)Math.Round(value);
        return Loc.Instance.GetString("History.Details.MinutesSeconds", whole / 60, whole % 60);
    }

    private static string JoinLabel(string? first, string? second) =>
        string.Join(" · ", new[] { first, second }.Where(part => !string.IsNullOrWhiteSpace(part)));

    internal void SetCorrectionSuggestions(IEnumerable<CorrectionSuggestion> suggestions)
    {
        CorrectionSuggestions.Clear();
        foreach (var suggestion in suggestions)
        {
            CorrectionSuggestions.Add(new CorrectionSuggestionRow(suggestion));
        }

        OnPropertyChanged(nameof(HasCorrectionSuggestions));
    }

    public bool IsSelected
    {
        get => _owner.IsSelected(this);
        set
        {
            _owner.SetSelected(this, value);
            OnPropertyChanged();
        }
    }

    public bool IsSelecting => _owner.IsSelecting;

    internal void NotifyTimeLabelChanged() => OnPropertyChanged(nameof(TimeLabel));

    internal void NotifySelectionChanged()
    {
        OnPropertyChanged(nameof(IsSelected));
        OnPropertyChanged(nameof(IsSelecting));
    }

    internal void NotifyPlaybackStateChanged()
    {
        OnPropertyChanged(nameof(HasSessionAudio));
        OnPropertyChanged(nameof(IsPlaying));
        OnPropertyChanged(nameof(PlaybackButtonText));
    }

    internal void NotifyReadAloudStateChanged()
    {
        OnPropertyChanged(nameof(IsReadingAloud));
        OnPropertyChanged(nameof(ReadAloudButtonText));
    }

    partial void OnIsExpandedChanged(bool value)
    {
        if (value)
        {
            _owner.CollapseAllExcept(this);
            SetCorrectionSuggestions(Record.PendingCorrectionSuggestions);
        }
        else
        {
            _owner.StopReadAloud(this);
            ReadAloudError = "";
            IsEditing = false;
            IsInspectorVisible = false;
            CorrectionSuggestions.Clear();
        }

        NotifyExpansionStateChanged();
    }

    partial void OnIsEditingChanged(bool value)
    {
        NotifyExpansionStateChanged();
        if (!value)
        {
            _owner.OnEditEnded();
        }
    }

    partial void OnIsInspectorVisibleChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowInspector));
    }

    [RelayCommand]
    private void ToggleExpand()
    {
        IsExpanded = !IsExpanded;
    }

    [RelayCommand]
    private void ToggleInspector()
    {
        IsInspectorVisible = !IsInspectorVisible;
    }

    [RelayCommand]
    private void StartEdit()
    {
        _owner.StopReadAloud(this);
        EditText = Record.FinalText;
        IsEditing = true;
    }

    [RelayCommand]
    private void SaveEdit()
    {
        _owner.SaveEdit(this, EditText);
        Record = Record with { FinalText = EditText };
        IsEditing = false;
        OnPropertyChanged(nameof(HasLanguage));
        OnPropertyChanged(nameof(HasProfileName));
        OnPropertyChanged(nameof(HasAppProcessName));
        OnPropertyChanged(nameof(HasCorrectionSuggestions));
    }

    [RelayCommand]
    private void CancelEdit()
    {
        IsEditing = false;
    }

    [RelayCommand]
    private void Delete()
    {
        _owner.DeleteRecordCommand.Execute(this);
    }

    [RelayCommand]
    private void TogglePlayback()
    {
        _owner.TogglePlaybackCommand.Execute(this);
    }

    [RelayCommand]
    private void ToggleReadAloud()
    {
        _owner.ToggleReadAloudCommand.Execute(this);
    }

    [RelayCommand]
    private void SaveApprovedCorrections()
    {
        _owner.LearnCorrections(CorrectionSuggestions);
        if (!_owner.SetPendingCorrectionSuggestions(this, []))
        {
            return;
        }

        CorrectionSuggestions.Clear();
        OnPropertyChanged(nameof(HasCorrectionSuggestions));
    }

    [RelayCommand]
    private void DismissCorrectionSuggestions()
    {
        if (!_owner.SetPendingCorrectionSuggestions(this, []))
        {
            return;
        }

        CorrectionSuggestions.Clear();
        OnPropertyChanged(nameof(HasCorrectionSuggestions));
    }

    [RelayCommand]
    private void AddToDictionary()
    {
        _owner.AddTermFromHistory(this);
    }

    private void NotifyExpansionStateChanged()
    {
        OnPropertyChanged(nameof(ShowReadOnlyText));
        OnPropertyChanged(nameof(ShowEditPanel));
        OnPropertyChanged(nameof(ShowExpandedMeta));
        OnPropertyChanged(nameof(ShowExpandedActions));
        OnPropertyChanged(nameof(ShowReadAloudError));
        OnPropertyChanged(nameof(HasCorrectionSuggestions));
        OnPropertyChanged(nameof(ShowInspectorToggle));
        OnPropertyChanged(nameof(ShowInspector));
    }
}

public sealed record HistoryDetailRow(string Label, string Value);

public partial class CorrectionSuggestionRow : ObservableObject
{
    [ObservableProperty]
    private bool _isApproved = true;

    [ObservableProperty]
    private string _original;

    [ObservableProperty]
    private string _replacement;

    public CorrectionSuggestionRow(CorrectionSuggestion suggestion)
    {
        _original = suggestion.Original;
        _replacement = suggestion.Replacement;
        Confidence = suggestion.Confidence;
    }

    private double Confidence { get; }
    public string ConfidenceLabel => Confidence > 0 ? $"{Confidence:P0}" : "";
}

/// <summary>
///     Read-only display projection of one <see cref="LlmCallProvenance" /> entry
///     for the history Inspect panel: localized stage/badge labels plus the raw
///     prompt text and per-block visibility flags.
/// </summary>
public sealed class LlmCallDisplay
{
    private readonly LlmCallProvenance _call;

    public LlmCallDisplay(LlmCallProvenance call)
    {
        _call = call;
    }

    public string StageLabel =>
        _call.Stage switch
        {
            "Cleanup" => Loc.Instance["History.Inspect.StageCleanup"],
            "Translation" => Loc.Instance["History.Inspect.StageTranslation"],
            "Memory" => Loc.Instance["History.Inspect.StageMemory"],
            _ => Loc.Instance["History.Inspect.StagePromptAction"],
        };

    public string ProviderModelLabel => $"{_call.ProviderName} · {_call.ModelId}";

    public bool RanLocally => _call.RanLocally;

    public string NetworkBadgeText =>
        _call.RanLocally
            ? Loc.Instance["History.Inspect.StayedLocal"]
            : Loc.Instance.GetString("History.Inspect.SentToProvider", _call.ProviderName);

    public string SystemPromptSent => _call.SystemPromptSent;
    public string UserPromptSent => _call.UserPromptSent;
    public string? InjectedMemoryContext => _call.InjectedMemoryContext;
    public string? ResponseReceived => _call.ResponseReceived;

    public bool HasSystemPrompt => !string.IsNullOrWhiteSpace(_call.SystemPromptSent);
    public bool HasUserPrompt => !string.IsNullOrWhiteSpace(_call.UserPromptSent);
    public bool HasInjectedContext => !string.IsNullOrWhiteSpace(_call.InjectedMemoryContext);
    public bool HasResponse => !string.IsNullOrWhiteSpace(_call.ResponseReceived);
}
