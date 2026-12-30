using System.Diagnostics;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;

namespace TypeWhisper.Core.Services.HistorySearch;

/// <summary>Keeps the History search index in line with History, in the background.</summary>
/// <remarks>
///     <para>
///         Every pass compares History as it is with the content hashes the index holds, so it converges whatever
///         changes it missed. Removed records leave the index at once, clearing History deletes the index file and
///         starts an empty one, and added or changed records are written shortly after the last change, in small
///         batches, while no dictation runs. A file that is damaged or has another format is deleted by the index and
///         built again.
///     </para>
///     <para>
///         An index file that cannot be deleted may still hold text the user removed from History. The deletion stays
///         pending and is tried again, each time a little later, until it works.
///     </para>
/// </remarks>
public sealed class HistorySearchIndexer
{
    /// <summary>Records written in one step, so a removal never waits long.</summary>
    private const int BatchSize = 50;

    // How often a batch that could not be written is tried again before the indexer waits for the next change.
    private const int UpsertRetries = 3;

    // How often per launch the index is built again after it was deleted for damage, so a file that keeps breaking
    // does not keep the machine busy.
    private const int RebuildsAfterDamage = 3;

    // The longest wait before a failed deletion is tried again; the wait doubles from the retry delay up to it.
    private static readonly TimeSpan s_longestDeletionRetryDelay = TimeSpan.FromMinutes(5);

    private readonly IHistoryService _history;
    private readonly HistorySearchIndex _index;
    private readonly Action<string, Exception> _report;
    private readonly Func<bool> _isBusy;
    private readonly TimeSpan _upsertDelay;
    private readonly TimeSpan _retryDelay;
    private readonly TimeSpan _startupDelay;
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly CancellationTokenSource _stopping = new();
    private readonly Lock _gate = new();

    // Each waiter with the number of the last pass that started before it: a later pass that finds nothing to do completes it.
    private readonly List<(TaskCompletionSource Waiter, long After)> _waiters = [];
    private long _passes;
    private Task? _worker;
    private Task? _stop;
    private volatile bool _enabled;
    private volatile bool _deletionPending;
    private volatile bool _damaged;
    private volatile bool _stopped;
    private int _flushes;
    private long _lastChange;

    // Worker only: the content hashes the index holds, or null when they must be read again.
    private Dictionary<string, string>? _known;
    private bool _integrityCheckDue;
    private int _failures;
    private int _deletionFailures;
    private int _rebuilds;

    // Worker only: whether the running pass gave up, which its waiters learn. Unlike _stalled, no change clears it.
    private bool _passFailed;

    // Worker only: whether records were written or the index was turned off since Updated was last raised.
    private bool _updated;

    // Worker only: the History clear the index last followed. Starts at none, so a clear before the first pass counts.
    private long _clears;

    // Set by the worker when it gives up until the next change; cleared by that change or a waiter.
    private volatile bool _stalled;

    /// <summary>Creates a History indexer. Call <see cref="Start" /> to begin background indexing.</summary>
    /// <param name="history">The History whose records the index holds.</param>
    /// <param name="index">The index.</param>
    /// <param name="report">Reports a failure with a stage name; never the record text.</param>
    /// <param name="isBusy">True while indexing would compete with a dictation or a recording.</param>
    /// <param name="upsertDelay">How long changed records wait for further changes before they are written.</param>
    /// <param name="retryDelay">How long the indexer waits while busy or after a failure.</param>
    /// <param name="startupDelay">How long <see cref="Start" /> waits before its first pass, unless History changes first.</param>
    public HistorySearchIndexer(
        IHistoryService history,
        HistorySearchIndex index,
        Action<string, Exception> report,
        Func<bool>? isBusy = null,
        TimeSpan? upsertDelay = null,
        TimeSpan? retryDelay = null,
        TimeSpan? startupDelay = null
    )
    {
        _history = history;
        _index = index;
        _report = report;
        _isBusy = isBusy ?? (() => false);
        _upsertDelay = upsertDelay ?? TimeSpan.FromSeconds(2);
        _retryDelay = retryDelay ?? TimeSpan.FromSeconds(2);
        _startupDelay = startupDelay ?? TimeSpan.FromSeconds(30);
        _index.Damaged += () =>
        {
            _damaged = true;
            Wake();
        };
    }

    /// <summary>
    ///     Raised on the worker once it rests after writing added or changed records or turning the index off, so an
    ///     open search can run again. Removals are not announced: a search leaves removed records out by itself.
    /// </summary>
    public event Action? Updated;

    /// <summary>Whether searches may use the index: it is on and holds no text History has dropped.</summary>
    public bool IsEnabled => _enabled && !_stopped && !_deletionPending;

    /// <summary>Whether the index takes nothing up: it was not started, was turned off for this run or has stopped.</summary>
    public bool IsOff => !_enabled || _stopped;

    /// <summary>
    ///     Starts building the index, or keeping an existing one in step, after the startup delay or with the first
    ///     History change. Call once at startup.
    /// </summary>
    public void Start()
    {
        if (_stopped)
        {
            return;
        }

        try
        {
            _integrityCheckDue = _index.Exists;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _report("history-search.start-failed", ex);
            return;
        }

        _enabled = true;
        lock (_gate)
        {
            if (_worker is not null)
            {
                return;
            }

            _history.RecordsChanged += OnRecordsChanged;
            _worker = Task.Run(() => RunAsync(_startupDelay));
        }
    }

    /// <summary>
    ///     Waits until the queued records are written, also those changed a moment ago. Waits longer while a dictation
    ///     runs; returns when the indexer stops or the caller is canceled.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    ///     The index could not catch up with History, or could not be deleted after History was cleared. It tries again
    ///     with the next History change.
    /// </exception>
    public async Task WaitForQueuedWorkAsync(CancellationToken cancellationToken = default)
    {
        var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        (TaskCompletionSource, long) entry;
        lock (_gate)
        {
            // Checked with the lock StopAsync takes, so no waiter joins after its last completion.
            if (_worker is null || _stopped)
            {
                return;
            }

            _stalled = false;
            entry = (waiter, _passes);
            _waiters.Add(entry);
            _flushes++;
        }

        Wake();
        try
        {
            await waiter.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                if (_waiters.Remove(entry))
                {
                    _flushes--;
                }
            }
        }
    }

    /// <summary>
    ///     Ends all index work for good, waits for the running step, removes what History dropped meanwhile and closes
    ///     the index file. A repeated call waits for the first one's work.
    /// </summary>
    public Task StopAsync()
    {
        lock (_gate)
        {
            _stopped = true;
            var worker = _worker;
            // Not on the caller's thread, which can get stuck while a second caller waits.
            return _stop ??= Task.Run(() => StopCoreAsync(worker));
        }
    }

    private async Task StopCoreAsync(Task? worker)
    {
        _history.RecordsChanged -= OnRecordsChanged;
        await _stopping.CancelAsync().ConfigureAwait(false);
        if (worker is not null)
        {
            try
            {
                await worker.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The worker ends through the cancellation StopAsync just requested.
            }
        }

        CompleteWaiters();
        if (worker is not null)
        {
            RemoveDroppedRecords();
        }

        try
        {
            _index.Close();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _report("history-search.close-failed", ex);
        }
    }

    // History cleared or trimmed right before shutdown ("until the app closes") must not leave its text in the file.
    private void RemoveDroppedRecords()
    {
        try
        {
            if (_deletionPending || _history.ClearCount != _clears)
            {
                Destroy();
                return;
            }

            if (!_index.Exists || !_history.TryGetRecords(out var records))
            {
                return;
            }

            if (records.Count == 0)
            {
                Destroy();
                return;
            }

            var kept = records.Where(HistorySearchRecord.Indexes).Select(record => record.Id)
                .ToHashSet(StringComparer.Ordinal);
            _index.Remove(_index.ContentHashes().Keys.Where(id => !kept.Contains(id)).ToArray());
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _report("history-search.remove-failed", ex);
        }

        return;

        void Destroy()
        {
            if (!_index.Destroy())
            {
                _report("history-search.delete-failed", new IOException("The search index could not be deleted."));
            }
        }
    }

    // Raised on the saving thread, possibly in bursts; one pass covers them all.
    private void OnRecordsChanged()
    {
        Interlocked.Exchange(ref _lastChange, Stopwatch.GetTimestamp());
        _stalled = false;
        if (_enabled || _deletionPending)
        {
            Wake();
        }
    }

    private void Wake()
    {
        try
        {
            _wake.Release();
        }
        catch (SemaphoreFullException)
        {
            // A wake is already pending; the next pass covers this one too.
        }
    }

    private async Task SleepAsync(TimeSpan delay)
    {
        if (delay <= TimeSpan.Zero)
        {
            return;
        }

        try
        {
            await _wake.WaitAsync(delay, _stopping.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Stopping ends the wait; the loop then sees that it stopped.
        }
    }

    private async Task RunAsync(TimeSpan firstDelay)
    {
        await SleepAsync(firstDelay).ConfigureAwait(false);
        var again = true;
        while (!_stopped)
        {
            if (!again)
            {
                try
                {
                    // A deletion that failed is tried again after a while; everything else waits for the next wake.
                    if (_deletionPending)
                    {
                        await _wake.WaitAsync(DeletionRetryDelay(), _stopping.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        await _wake.WaitAsync(_stopping.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }

            long pass;
            lock (_gate)
            {
                pass = ++_passes;
            }

            _passFailed = false;
            try
            {
                again = await PassAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Unexpected: wait for the next change instead of spinning.
                _report("history-search.pass-failed", ex);
                again = Stall();
            }

            if (again)
            {
                continue;
            }

            // Idle: nothing due, the index is off, a deletion waits for its next try, or the indexer gave up until the
            // next change. Its waiters learn which.
            RaiseUpdated();
            CompleteWaiters(pass, Failure());
        }

        CompleteWaiters();
    }

    private void RaiseUpdated()
    {
        if (!_updated)
        {
            return;
        }

        _updated = false;
        try
        {
            Updated?.Invoke();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A subscriber's failure must not end the worker.
            _report("history-search.updated-failed", ex);
        }
    }

    // One step towards History as it is. Returns true when more work is due at once.
    private async Task<bool> PassAsync()
    {
        if (_deletionPending)
        {
            _known = null;
            if (!_index.Destroy())
            {
                // Text History no longer has may still be in the folder, so the deletion stays pending until a later
                // try works. Only the first failure is reported.
                if (_deletionFailures++ == 0)
                {
                    _report("history-search.delete-failed", new IOException("The search index could not be deleted."));
                }

                return false;
            }

            _deletionPending = false;
            _deletionFailures = 0;
        }

        if (!_enabled)
        {
            return false;
        }

        if (_damaged)
        {
            _damaged = false;
            _known = null;
            if (++_rebuilds > RebuildsAfterDamage)
            {
                // The index stays off for this run, and no file is left that it would no longer keep in step.
                _enabled = false;
                _updated = true;
                RequestDeletion();
                return true;
            }
        }

        try
        {
            await _history.EnsureLoadedAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Without History the index cannot tell removed records from unread ones, so it waits.
            _report("history-search.history-unavailable", ex);
            return Stall();
        }

        // Taken before History is read: a change after it ends the batches below, so the next pass sees it. A clear
        // after it is left for the next pass, which deletes the index built from the records read here.
        var changedAt = Interlocked.Read(ref _lastChange);
        var clears = _history.ClearCount;
        if (!_history.TryGetRecords(out var records))
        {
            // An unreadable History reads as empty; taking that as "cleared" would throw the index away.
            _report("history-search.history-unavailable", new IOException("History could not be read."));
            return Stall();
        }

        // Clearing History leaves no text of it in the index's file, also when records were added since.
        if (clears != _clears)
        {
            _clears = clears;
            if (_index.Exists)
            {
                RequestDeletion();
                return true;
            }
        }

        if (_known is null)
        {
            // An old index of a cleared History goes even when it cannot be opened.
            if (records.Count == 0 && _index.Exists)
            {
                RequestDeletion();
                return true;
            }

            _index.Create();
            if (_integrityCheckDue)
            {
                _integrityCheckDue = false;
                try
                {
                    _index.CheckIntegrity();
                }
                catch (HistorySearchIndexException ex)
                {
                    _report("history-search.inconsistent", ex);
                    RequestDeletion();
                    return true;
                }
            }

            _known = new Dictionary<string, string>(_index.ContentHashes(), StringComparer.Ordinal);
            if (_damaged)
            {
                return true;
            }
        }

        // Clearing History leaves no text of it in the index's file.
        if (records.Count == 0 && _known.Count > 0)
        {
            RequestDeletion();
            return true;
        }

        var wanted = new Dictionary<string, TranscriptionRecord>(StringComparer.Ordinal);
        foreach (var record in records.Where(HistorySearchRecord.Indexes))
        {
            wanted.TryAdd(record.Id, record);
        }

        var removed = _known.Keys.Where(id => !wanted.ContainsKey(id)).ToArray();
        if (removed.Length > 0)
        {
            try
            {
                _index.Remove(removed);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // A removed record must not stay searchable, so the index is built again without it. A damaged file
                // was already deleted by the index.
                _report("history-search.remove-failed", ex);
                if (ex is not HistorySearchIndexException { IsUnusableFile: true })
                {
                    RequestDeletion();
                }

                return true;
            }

            foreach (var id in removed)
            {
                _known.Remove(id);
            }
        }

        var due = wanted.Values
            .Where(record => !_known.TryGetValue(record.Id, out var hash) || hash != HistorySearchRecord.HashOf(record))
            .ToArray();
        if (due.Length == 0)
        {
            _failures = 0;
            return false;
        }

        // Removals above run even after a failed write; the rest waits for the next change, which clears _stalled.
        if (_stalled)
        {
            _passFailed = true;
            return false;
        }

        // Changed records wait until History has been quiet for a moment, unless someone waits for them.
        var flushing = Volatile.Read(ref _flushes) > 0;
        var quiet = Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastChange));
        if (!flushing && quiet < _upsertDelay)
        {
            await SleepAsync(_upsertDelay - quiet).ConfigureAwait(false);
            return true;
        }

        if (_isBusy())
        {
            await SleepAsync(_retryDelay).ConfigureAwait(false);
            return true;
        }

        // Batch after batch from this comparison, so building a large index does not compare History again for each
        // batch. A History change, a dictation, a damaged file or a request to stop ends the run; the next pass then
        // compares again, removals first.
        for (var start = 0; start < due.Length; start += BatchSize)
        {
            if (start > 0 && (_stopped || _damaged || !_enabled || _isBusy()
                              || Interlocked.Read(ref _lastChange) != changedAt))
            {
                return true;
            }

            var batch = due.Skip(start).Take(BatchSize).Select(HistorySearchRecord.From).OfType<HistorySearchRecord>()
                .ToArray();
            try
            {
                _index.Upsert(batch);
                _failures = 0;
                _updated = true;
                foreach (var record in batch)
                {
                    _known[record.Id] = record.ContentHash;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _report("history-search.update-failed", ex);
                // The index deleted a damaged file and asks for the rebuild itself.
                if (ex is HistorySearchIndexException { IsUnusableFile: true })
                {
                    return true;
                }

                if (++_failures > UpsertRetries)
                {
                    _failures = 0;
                    return Stall();
                }

                await SleepAsync(_retryDelay).ConfigureAwait(false);
                return true;
            }
        }

        return true;
    }

    // Gives up until the next change, and fails the running pass's waiters.
    private bool Stall()
    {
        _stalled = true;
        _passFailed = true;
        return false;
    }

    // Deletes the index file on the next pass, which then starts an empty one that later passes fill from History.
    private void RequestDeletion()
    {
        _known = null;
        _deletionPending = true;
    }

    // What the waiters of a pass after which the indexer rests learn: nothing when the work is done. Only the worker
    // writes what it reads, so a History change during the pass cannot turn its failure into success.
    private InvalidOperationException? Failure() =>
        _deletionPending && _deletionFailures > 0
            ? new InvalidOperationException("The History search index could not be deleted.")
            : _passFailed
                ? new InvalidOperationException("The History search index could not catch up with History.")
                : null;

    // How long a failed deletion waits for its next try: the retry delay, doubled with every further failure.
    private TimeSpan DeletionRetryDelay()
    {
        var delay = _retryDelay;
        for (var failure = 1; failure < _deletionFailures && delay < s_longestDeletionRetryDelay; failure++)
        {
            delay *= 2;
        }

        return delay < s_longestDeletionRetryDelay ? delay : s_longestDeletionRetryDelay;
    }

    // Completes the waiters that registered before `pass` started, or every waiter; with an error, they fail.
    private void CompleteWaiters(long pass = long.MaxValue, Exception? error = null)
    {
        TaskCompletionSource[] waiters;
        lock (_gate)
        {
            waiters = _waiters.Where(entry => entry.After < pass).Select(entry => entry.Waiter).ToArray();
            _waiters.RemoveAll(entry => entry.After < pass);
            _flushes = _waiters.Count;
        }

        foreach (var waiter in waiters)
        {
            if (error is null)
            {
                waiter.TrySetResult();
            }
            else
            {
                waiter.TrySetException(error);
            }
        }
    }
}
