using PortAudioSharp;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using TypeWhisper.Linux.Services.Localization;

namespace TypeWhisper.Linux.Services;

/// <summary>The system's audio stack did not answer in time. The message is shown to the user.</summary>
internal sealed class SoundServiceNotRespondingException()
    : Exception(Loc.Instance[MessageKey])
{
    internal const string MessageKey = "Dictation.SoundServiceNotResponding";
}

/// <summary>
///     Runs every Pa_Initialize and Pa_Terminate in the process, one at a time: PortAudio counts
///     those calls natively and is not thread-safe across them. Without a PipeWire server,
///     PipeWire's client library sometimes never returns from them and cannot be cancelled, so each
///     runs on its own thread and callers wait only for a limited time. Once one caller has given
///     up, later ones fail at once until the stuck call finishes.
/// </summary>
internal sealed class PortAudioLifetime(Action initialize, Action terminate, TimeSpan limit)
{
    // Normal calls take well under a second. The limit is generous so that a loaded machine or a slow
    // Bluetooth device passes; a call that finishes even later still raises Recovered.
    public static PortAudioLifetime Shared { get; } =
        new(PortAudio.Initialize, PortAudio.Terminate, TimeSpan.FromSeconds(5));

    private readonly object _sync = new();
    private Operation? _current;
    private bool _notResponding;
    private bool _recoveryPending;

    // Only touched by the current operation or under _sync while there is none.
    private bool _captureInitialized;
    private int _playbackReferences;

    /// <summary>True from the first caller giving up until the stuck call finishes.</summary>
    public bool IsNotResponding
    {
        get
        {
            lock (_sync)
            {
                return _notResponding;
            }
        }
    }

    /// <summary>A call succeeded after callers had given up. Raised on its thread.</summary>
    public event Action? Recovered;

    /// <summary>Idempotent: capture holds at most one PortAudio reference.</summary>
    /// <returns>True when this call initialized PortAudio, so its device table is fresh.</returns>
    public bool InitializeForCapture()
    {
        return Run(
            () => _captureInitialized,
            () =>
            {
                initialize();
                _captureInitialized = true;
            }
        );
    }

    /// <summary>
    ///     Cycles Pa_Terminate and Pa_Initialize to refresh PortAudio's device table. PortAudio only
    ///     rescans once its native count hits zero, so AudioPlaybackService holds no reference while
    ///     idle. The caller must have verified that no stream is live.
    /// </summary>
    public void RefreshForCapture()
    {
        try
        {
            Run(
                // Not initialized yet: the next initialization reads a fresh table anyway.
                () => !_captureInitialized,
                () =>
                {
                    try
                    {
                        terminate();

                        // Must not stay set unless the matching initialize succeeds, or the next
                        // InitializeForCapture would skip it and leave the library terminated.
                        _captureInitialized = false;
                        initialize();
                    }
                    catch (Exception ex)
                    {
                        Trace.WriteLine($"[PortAudioLifetime] Device-table refresh failed: {ex.Message}");
                        initialize();
                    }

                    _captureInitialized = true;
                }
            );
        }
        catch (Exception ex) when (ex is not SoundServiceNotRespondingException)
        {
            // The next InitializeForCapture retries and reports the failure.
            Trace.WriteLine($"[PortAudioLifetime] Initialization after a refresh failed: {ex.Message}");
        }
    }

    /// <summary>Best effort; never throws.</summary>
    public void ReleaseCapture()
    {
        RunRelease(
            () => !_captureInitialized,
            () =>
            {
                _captureInitialized = false;
                terminate();
            }
        );
    }

    /// <summary>Each successful call must be balanced by <see cref="ReleasePlayback" />.</summary>
    public void AcquirePlayback()
    {
        Run(
            static () => false,
            () =>
            {
                if (_playbackReferences == 0)
                {
                    initialize();
                }

                _playbackReferences++;
            },
            DropPlaybackReference
        );
    }

    /// <summary>Best effort; never throws.</summary>
    public void ReleasePlayback()
    {
        RunRelease(() => _playbackReferences == 0, DropPlaybackReference);
    }

    private void DropPlaybackReference()
    {
        if (--_playbackReferences == 0)
        {
            terminate();
        }
    }

    private void RunRelease(Func<bool> alreadyDone, Action native)
    {
        try
        {
            Run(alreadyDone, native);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[PortAudioLifetime] Release failed: {ex.Message}");
        }
    }

    // undoIfAbandoned runs when native finishes after its caller gave up and so will never release it.
    // Returns false when alreadyDone.
    private bool Run(Func<bool> alreadyDone, Action native, Action? undoIfAbandoned = null)
    {
        var operation = new Operation(native, undoIfAbandoned);
        var started = Stopwatch.GetTimestamp();
        lock (_sync)
        {
            // Waiting longer for a call that someone already gave up on would only add up the limits.
            WaitWhileLocked(() => _current is not null, started, giveUpEarly: () => _notResponding);
            if (alreadyDone())
            {
                return false;
            }

            new Thread(() => Execute(operation)) { IsBackground = true, Name = "PortAudio lifetime" }.Start();
            _current = operation;
            try
            {
                WaitWhileLocked(() => ReferenceEquals(_current, operation), started, giveUpEarly: static () => false);
            }
            catch (SoundServiceNotRespondingException)
            {
                operation.Abandoned = true;
                throw;
            }
        }

        operation.Error?.Throw();
        return true;
    }

    private void WaitWhileLocked(Func<bool> condition, long started, Func<bool> giveUpEarly)
    {
        while (condition())
        {
            var remaining = limit - Stopwatch.GetElapsedTime(started);
            if (giveUpEarly() || remaining <= TimeSpan.Zero)
            {
                _notResponding = _recoveryPending = true;
                Monitor.PulseAll(_sync);
                throw new SoundServiceNotRespondingException();
            }

            Monitor.Wait(_sync, remaining);
        }
    }

    private void Execute(Operation operation)
    {
        try
        {
            operation.Native();
        }
        catch (Exception ex)
        {
            operation.Error = ExceptionDispatchInfo.Capture(ex);
        }

        bool undo;
        var recovered = false;
        lock (_sync)
        {
            undo = operation is { Abandoned: true, Error: null, UndoIfAbandoned: not null };
            if (!undo)
            {
                recovered = FinishLocked(operation);
            }
        }

        if (undo)
        {
            try
            {
                operation.UndoIfAbandoned!();
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[PortAudioLifetime] Undoing a late call failed: {ex.Message}");
            }

            lock (_sync)
            {
                recovered = FinishLocked(operation);
            }
        }

        if (recovered)
        {
            Recovered?.Invoke();
        }
    }

    private bool FinishLocked(Operation operation)
    {
        _current = null;
        _notResponding = false;
        Monitor.PulseAll(_sync);
        if (operation.Error is not null || !_recoveryPending)
        {
            return false;
        }

        _recoveryPending = false;
        return true;
    }

    private sealed class Operation(Action native, Action? undoIfAbandoned)
    {
        public Action Native { get; } = native;
        public Action? UndoIfAbandoned { get; } = undoIfAbandoned;
        public bool Abandoned { get; set; }
        public ExceptionDispatchInfo? Error { get; set; }
    }
}
