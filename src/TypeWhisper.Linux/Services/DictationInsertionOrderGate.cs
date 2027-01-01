namespace TypeWhisper.Linux.Services;

/// <summary>
///     Orders concurrent post-stop dictation pipelines' text insertion so delivery
///     lands in session-start order even when a later session's transcription or
///     post-processing (including a slow prompt action) finishes first. Capture and
///     transcription stay fully concurrent — only the narrow span immediately around
///     the actual insertion call waits (audit §2 H3).
///
///     <see cref="Reserve" /> must run for every stopped session, in session-start
///     order, before that session's toggle-gate release — so a session that hasn't
///     even entered its own post-stop pipeline yet is still known to block a faster
///     successor. <see cref="WaitForTurnAsync" /> must run immediately before the
///     session inserts; <see cref="Release" /> must run immediately after (success or
///     failure) so a waiting successor isn't held up by unrelated post-insertion
///     bookkeeping. Release is idempotent and must also be called, unconditionally,
///     from a terminal safety net for every reserved session — mirroring
///     <see cref="DictationInFlightSessionTracker" />'s <c>RunAsync</c> finally — so a
///     session that fails/cancels/discards before ever reaching insertion can never
///     block a successor forever.
/// </summary>
internal sealed class DictationInsertionOrderGate
{
    private readonly Lock _lock = new();
    private readonly SortedSet<int> _pending = [];
    private readonly Dictionary<int, TaskCompletionSource> _waiters = new();

    internal void Reserve(int sessionId)
    {
        lock (_lock)
        {
            _pending.Add(sessionId);
        }
    }

    /// <summary>
    ///     Waits until every reserved session with a smaller id has released its slot.
    ///     Returns immediately if <paramref name="sessionId" /> is already the oldest
    ///     reservation (or nothing is reserved). There is no time limit: an earlier session
    ///     may legitimately need minutes, and inserting ahead of it would reverse the order.
    ///     The wait ends because every reservation is released from a guaranteed terminal path.
    ///     A cancellation of <paramref name="cancellationToken" />
    ///     completes the wait as canceled, so the caller's existing
    ///     <c>OperationCanceledException</c> handling short-circuits before ever
    ///     attempting the insertion.
    /// </summary>
    internal async Task WaitForTurnAsync(int sessionId, CancellationToken cancellationToken)
    {
        // Before the fast path too: an already-canceled session that happens to be the
        // queue head would otherwise return normally and go on to insert.
        cancellationToken.ThrowIfCancellationRequested();

        TaskCompletionSource tcs;
        lock (_lock)
        {
            // An unreserved (or already-released) session has nothing to wait behind: no
            // predecessor's Release would ever target its waiter, so registering one would
            // stall it forever instead of returning now.
            if (!_pending.Contains(sessionId) || _pending.Min == sessionId)
            {
                return;
            }

            tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters[sessionId] = tcs;
        }

        await using var cancelReg = cancellationToken.Register(() =>
            tcs.TrySetCanceled(cancellationToken)
        );
        await tcs.Task.ConfigureAwait(false);
    }

    /// <summary>Idempotent: releasing a session that is not (or no longer) reserved is a no-op.</summary>
    /// <summary>True while any stopped session has not yet finished (or abandoned) its insertion.</summary>
    internal bool HasPending
    {
        get
        {
            lock (_lock)
            {
                return _pending.Count > 0;
            }
        }
    }

    internal void Release(int sessionId)
    {
        lock (_lock)
        {
            if (!_pending.Remove(sessionId))
            {
                return;
            }

            // Clean up sessionId's own waiter entry too, in case its wait already
            // resolved via the cancel path above instead of being unblocked
            // by a predecessor's Release.
            _waiters.Remove(sessionId);

            if (_pending.Count > 0 && _waiters.Remove(_pending.Min, out var next))
            {
                next.TrySetResult();
            }
        }
    }
}
