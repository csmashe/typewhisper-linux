namespace TypeWhisper.Linux.Services;

/// <summary>What a cancel request stopped.</summary>
internal enum DictationCancelTarget
{
    None,
    Recording,
    Processing,
    HistoryRetry,
}

/// <summary>Work that one Escape can stop: a dictation, a transform or a prompt action.</summary>
internal class CancellableJob
{
    // Never disposed: an engine that ignores the cancel can still hold the token.
    internal CancellationTokenSource Source { get; } = new();

    internal CancellationToken Token => Source.Token;

    /// <summary>Counts up with every start.</summary>
    internal long Order { get; init; }

    /// <summary>True from the start request until the microphone has stopped.</summary>
    internal bool IsRecording { get; set; }

    /// <summary>Until then a start can still find the microphone taken by another job's recording.</summary>
    internal virtual bool IsMicrophoneOpen { get; set; }

    /// <summary>Runs after a cancel, outside the tracker's lock.</summary>
    internal Func<Task>? OnCanceled { get; init; }

    /// <summary>Set once delivery begins. From then on only a running action plugin can be cancelled.</summary>
    internal bool IsCommitted { get; set; }

    /// <summary>
    ///     Set while an action plugin works on the committed text. Its own source, because cancelling the
    ///     action must not turn the delivered dictation into a cancelled one.
    /// </summary>
    internal CancellationTokenSource? RunningAction { get; set; }

    internal bool IsActionRunning => RunningAction is { IsCancellationRequested: false };

    internal virtual bool IsCancellable => IsActionRunning || (!IsCommitted && !Source.IsCancellationRequested);
}

/// <summary>One dictation, from the start request until its text is delivered.</summary>
internal sealed class CancellableDictation : CancellableJob
{
    /// <summary>Set when the microphone opens. Until then the dictation counts as the newest.</summary>
    internal int SessionId { get; set; } = int.MaxValue;

    internal override bool IsMicrophoneOpen => SessionId < int.MaxValue;

    /// <summary>Set once the text is finished but an earlier dictation still has to be inserted first.</summary>
    internal bool IsWaitingForTurn { get; set; }

    /// <summary>Set once the text is delivered or never will be. What follows, such as History, doesn't count as running.</summary>
    internal bool IsDelivered { get; set; }

    internal override bool IsCancellable => !IsDelivered && base.IsCancellable;
}

/// <summary>An action plugin at work, which a cancel can reach until <see cref="End" />.</summary>
internal sealed class CancellableAction(DictationCancellationTracker tracker, CancellableJob job)
{
    internal CancellationToken Token { get; } = tracker.BeginAction(job);

    /// <summary>Returns whether the action was cancelled.</summary>
    internal bool End() => tracker.EndAction(job);
}

/// <summary>
///     Decides which job a cancel hits, and settles the race between a cancel and the start
///     of delivery: exactly one of <see cref="TryCancel" /> and <see cref="TryCommit" /> wins.
/// </summary>
internal sealed class DictationCancellationTracker(Action<bool> setShortcutEnabled)
{
    private readonly Lock _lock = new();

    // In start order.
    private readonly List<CancellableJob> _jobs = [];
    private bool _isRetryRunning;
    private bool _isShortcutEnabled;
    private long _lastCanceledOrder;
    private long _lastOrder;
    private long _retryOrder;

    internal CancellableDictation Begin()
    {
        lock (_lock)
        {
            var dictation = new CancellableDictation { Order = ++_lastOrder, IsRecording = true };
            _jobs.Add(dictation);
            UpdateShortcutLocked();
            return dictation;
        }
    }

    /// <summary>Registers a transform or a prompt action.</summary>
    internal CancellableJob BeginJob(bool isRecording = false, Func<Task>? onCanceled = null)
    {
        lock (_lock)
        {
            var job = new CancellableJob { Order = ++_lastOrder, IsRecording = isRecording, OnCanceled = onCanceled };
            _jobs.Add(job);
            UpdateShortcutLocked();
            return job;
        }
    }

    internal void EndRecording(CancellableJob job)
    {
        lock (_lock)
        {
            job.IsRecording = false;
        }
    }

    internal void End(CancellableJob job)
    {
        lock (_lock)
        {
            if (_jobs.Remove(job))
                UpdateShortcutLocked();
        }
    }

    /// <summary>A History retry has its own cancellation and only shares the shortcut.</summary>
    internal void SetRetryRunning(bool running)
    {
        lock (_lock)
        {
            _isRetryRunning = running;
            if (running)
                _retryOrder = ++_lastOrder;
            UpdateShortcutLocked();
        }
    }

    /// <summary>Whether a cancel hits a job before a running History retry.</summary>
    internal bool IsAnythingBeforeRetry
    {
        get
        {
            lock (_lock)
            {
                return NewestCancellableLocked() is { } newest && (IsLive(newest) || newest.Order > _retryOrder);
            }
        }
    }

    /// <summary>Whether the History retry was started after the last cancelled job.</summary>
    internal bool IsRetryNewerThanLastCanceled
    {
        get
        {
            lock (_lock)
            {
                return _retryOrder > _lastCanceledOrder;
            }
        }
    }

    /// <summary>A retry is cancelled by its owner; what was started before it counts as older from then on.</summary>
    internal void MarkRetryCanceled()
    {
        lock (_lock)
        {
            _lastCanceledOrder = _retryOrder;
        }
    }

    /// <summary>
    ///     Cancels the live recording, otherwise the newest job. Returns null when nothing can be
    ///     cancelled any more, or with <paramref name="onlyNewer" /> nothing that was started after
    ///     the last cancelled job.
    /// </summary>
    internal CancellableJob? TryCancelNewest(out Task callbacks, bool onlyNewer = false)
    {
        CancellableJob? newest;
        lock (_lock)
        {
            newest = NewestCancellableLocked();
            if (newest is null || (onlyNewer && newest.Order < _lastCanceledOrder))
            {
                callbacks = Task.CompletedTask;
                return null;
            }

            callbacks = CancelLocked(newest);
        }

        if (newest.OnCanceled is { } onCanceled)
            callbacks = Task.WhenAll(callbacks, onCanceled());
        return newest;
    }

    /// <summary>Cancels a live recording that belongs to no dictation.</summary>
    internal Task TryCancelOtherRecording()
    {
        CancellableJob? recording;
        Task callbacks;
        lock (_lock)
        {
            recording = _jobs.FindLast(job => job is not CancellableDictation && job is { IsCancellable: true, IsRecording: true });
            if (recording is null)
                return Task.CompletedTask;

            callbacks = CancelLocked(recording);
        }

        return recording.OnCanceled is { } onCanceled ? Task.WhenAll(callbacks, onCanceled()) : callbacks;
    }

    internal Task TryCancel(CancellableDictation dictation)
    {
        lock (_lock)
        {
            return dictation.IsCancellable ? CancelLocked(dictation) : Task.CompletedTask;
        }
    }

    /// <summary>
    ///     Claims the job's outcome before it becomes visible outside the app. False when it
    ///     was cancelled first.
    /// </summary>
    internal bool TryCommit(CancellableJob job)
    {
        lock (_lock)
        {
            if (job.Source.IsCancellationRequested)
                return false;

            job.IsCommitted = true;
            UpdateShortcutLocked();
            return true;
        }
    }

    /// <summary>Lets a cancel reach the action plugin of a committed job until <see cref="EndAction" />.</summary>
    internal CancellationToken BeginAction(CancellableJob job)
    {
        lock (_lock)
        {
            // Never disposed, like the job's own source.
            job.RunningAction = new CancellationTokenSource();
            UpdateShortcutLocked();
            return job.RunningAction.Token;
        }
    }

    /// <summary>Returns whether the action was cancelled.</summary>
    internal bool EndAction(CancellableJob job)
    {
        lock (_lock)
        {
            var canceled = !job.IsActionRunning;
            // A cancelled one stays marked, so the job doesn't count as running while it ends.
            if (!canceled)
                job.RunningAction = null;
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
                return _jobs.Exists(job => job is CancellableDictation { IsCancellable: true, SessionId: < int.MaxValue });
            }
        }
    }

    /// <summary>The newest dictation, cancellable or already delivering, that was not cancelled and is not delivered.</summary>
    internal CancellableDictation? NewestRunning()
    {
        lock (_lock)
        {
            return (CancellableDictation?)_jobs.FindLast(job =>
                job is CancellableDictation { IsDelivered: false, Source.IsCancellationRequested: false }
                && job.RunningAction is not { IsCancellationRequested: true });
        }
    }

    private CancellableJob? NewestCancellableLocked() =>
        _jobs.FindLast(job => job.IsCancellable && IsLive(job)) ?? _jobs.FindLast(job => job.IsCancellable);

    private static bool IsLive(CancellableJob job) => job is { IsRecording: true, IsMicrophoneOpen: true };

    private Task CancelLocked(CancellableJob job)
    {
        _lastCanceledOrder = job.Order;
        // CancelAsync runs the callbacks elsewhere, so a provider that blocks in one can't hold this up.
        var callbacks = (job.RunningAction ?? job.Source).CancelAsync();
        UpdateShortcutLocked();
        return callbacks;
    }

    private void UpdateShortcutLocked()
    {
        var enabled = _isRetryRunning || _jobs.Exists(job => job.IsCancellable);
        if (enabled == _isShortcutEnabled)
            return;

        _isShortcutEnabled = enabled;
        setShortcutEnabled(enabled);
    }
}
