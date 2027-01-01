namespace TypeWhisper.Linux.Services;

/// <summary>What a cancel request stopped.</summary>
internal enum DictationCancelTarget
{
    None,
    Recording,
    Processing,
    HistoryRetry,
}

/// <summary>One dictation, from the start request until its text is delivered.</summary>
internal sealed class CancellableDictation
{
    // Never disposed: an engine that ignores the cancel can still hold the token.
    internal CancellationTokenSource Source { get; } = new();

    /// <summary>Set when the microphone opens. Until then the dictation counts as the newest.</summary>
    internal int SessionId { get; set; } = int.MaxValue;

    internal CancellationToken Token => Source.Token;

    /// <summary>Set once delivery begins. From then on only a running action plugin can be cancelled.</summary>
    internal bool IsCommitted { get; set; }

    /// <summary>Set once the text is finished but an earlier dictation still has to be inserted first.</summary>
    internal bool IsWaitingForTurn { get; set; }

    /// <summary>Set once the text is delivered or never will be. What follows, such as History, doesn't count as running.</summary>
    internal bool IsDelivered { get; set; }

    /// <summary>
    ///     Set while an action plugin works on the committed text. Its own source, because cancelling the
    ///     action must not turn the delivered dictation into a cancelled one.
    /// </summary>
    internal CancellationTokenSource? RunningAction { get; set; }

    internal bool IsActionRunning => RunningAction is { IsCancellationRequested: false };

    internal bool IsCancellable =>
        !IsDelivered && (IsActionRunning || (!IsCommitted && !Source.IsCancellationRequested));
}

/// <summary>
///     Decides which dictation a cancel hits, and settles the race between a cancel and the start
///     of delivery: exactly one of <see cref="TryCancel" /> and <see cref="TryCommit" /> wins.
/// </summary>
internal sealed class DictationCancellationTracker(Action<bool> setShortcutEnabled)
{
    private readonly Lock _lock = new();

    // In start order, so the last one is the live recording while there is one.
    private readonly List<CancellableDictation> _dictations = [];
    private bool _isRetryRunning;
    private bool _isShortcutEnabled;

    internal CancellableDictation Begin()
    {
        lock (_lock)
        {
            var dictation = new CancellableDictation();
            _dictations.Add(dictation);
            UpdateShortcutLocked();
            return dictation;
        }
    }

    internal void End(CancellableDictation dictation)
    {
        lock (_lock)
        {
            if (_dictations.Remove(dictation))
                UpdateShortcutLocked();
        }
    }

    /// <summary>A History retry has its own cancellation and only shares the shortcut.</summary>
    internal void SetRetryRunning(bool running)
    {
        lock (_lock)
        {
            _isRetryRunning = running;
            UpdateShortcutLocked();
        }
    }

    /// <summary>Returns null when nothing can be cancelled any more.</summary>
    internal CancellableDictation? TryCancelNewest(out Task callbacks)
    {
        lock (_lock)
        {
            var newest = _dictations.FindLast(dictation => dictation.IsCancellable);
            callbacks = newest is null ? Task.CompletedTask : CancelLocked(newest);
            return newest;
        }
    }

    internal Task TryCancel(CancellableDictation dictation)
    {
        lock (_lock)
        {
            return dictation.IsCancellable ? CancelLocked(dictation) : Task.CompletedTask;
        }
    }

    /// <summary>
    ///     Claims the dictation's outcome before it becomes visible outside the app. False when it
    ///     was cancelled first.
    /// </summary>
    internal bool TryCommit(CancellableDictation dictation)
    {
        lock (_lock)
        {
            if (dictation.Source.IsCancellationRequested)
                return false;

            dictation.IsCommitted = true;
            UpdateShortcutLocked();
            return true;
        }
    }

    /// <summary>Lets a cancel reach the action plugin of a committed dictation until <see cref="EndAction" />.</summary>
    internal CancellationToken BeginAction(CancellableDictation dictation)
    {
        lock (_lock)
        {
            // Never disposed, like the dictation's own source.
            dictation.RunningAction = new CancellationTokenSource();
            UpdateShortcutLocked();
            return dictation.RunningAction.Token;
        }
    }

    /// <summary>Returns whether the action was cancelled.</summary>
    internal bool EndAction(CancellableDictation dictation)
    {
        lock (_lock)
        {
            var canceled = !dictation.IsActionRunning;
            // A cancelled one stays marked, so the dictation doesn't count as running while it ends.
            if (!canceled)
                dictation.RunningAction = null;
            UpdateShortcutLocked();
            return canceled;
        }
    }

    internal void MarkDelivered(CancellableDictation dictation)
    {
        lock (_lock)
        {
            dictation.IsDelivered = true;
            UpdateShortcutLocked();
        }
    }

    /// <summary>True while a stopped dictation still works on its text or waits for its turn.</summary>
    internal bool IsAnyProcessing
    {
        get
        {
            lock (_lock)
            {
                // Without a session it is still starting.
                return _dictations.Exists(dictation => dictation is { IsCancellable: true, SessionId: < int.MaxValue });
            }
        }
    }

    /// <summary>The newest dictation, cancellable or already delivering, that was not cancelled and is not delivered.</summary>
    internal CancellableDictation? NewestRunning()
    {
        lock (_lock)
        {
            return _dictations.FindLast(dictation =>
                dictation is { IsDelivered: false, Source.IsCancellationRequested: false }
                && dictation.RunningAction is not { IsCancellationRequested: true });
        }
    }

    private Task CancelLocked(CancellableDictation dictation)
    {
        // CancelAsync runs the callbacks elsewhere, so a provider that blocks in one can't hold this up.
        var callbacks = (dictation.RunningAction ?? dictation.Source).CancelAsync();
        UpdateShortcutLocked();
        return callbacks;
    }

    private void UpdateShortcutLocked()
    {
        var enabled = _isRetryRunning || _dictations.Exists(dictation => dictation.IsCancellable);
        if (enabled == _isShortcutEnabled)
            return;

        _isShortcutEnabled = enabled;
        setShortcutEnabled(enabled);
    }
}
