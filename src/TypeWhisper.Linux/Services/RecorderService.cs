using System.Diagnostics;
using System.Text.Json.Serialization;
using TypeWhisper.Core;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Linux.Services.Localization;

namespace TypeWhisper.Linux.Services;

public enum RecorderState
{
    Ready,
    Recording,
    Paused,
    Saving,

    /// <summary>The last recording could not be written. It is kept until it is saved or discarded.</summary>
    Unsaved,
}

public enum RecorderSaveFailureKind
{
    NoPermission,
    DiskFull,
    Other,
}

public sealed record RecorderSaveFailure(RecorderSaveFailureKind Kind, string SystemMessage)
{
    private const int NoSpaceLeft = 28;
    private const int QuotaExceeded = 122;

    internal static RecorderSaveFailure From(Exception ex) => new(
        ex switch
        {
            UnauthorizedAccessException => RecorderSaveFailureKind.NoPermission,
            IOException { HResult: NoSpaceLeft or QuotaExceeded } => RecorderSaveFailureKind.DiskFull,
            _ => RecorderSaveFailureKind.Other,
        },
        ex.Message
    );
}

// Distinguishes "another owner holds the recorder" from a capture device fault, so
// callers can absorb the conflict without swallowing real start failures.
public class RecorderBusyException(string message) : InvalidOperationException(message);

/// <summary>The last recording still cannot be saved, and a new one would replace it.</summary>
public sealed class RecorderUnsavedException(RecorderSaveFailure failure)
    : RecorderBusyException("The last recording is not saved yet.")
{
    public RecorderSaveFailure Failure { get; } = failure;
}

public sealed record RecorderStopResult(string SessionId, string FilePath, byte[] Wav, TimeSpan Duration);
public sealed record RecorderSavedEventArgs(RecorderStopResult Result, object? Initiator);

// The local API marks its starts, since a recording another app began needs announcing.
public enum RecorderStartSource
{
    App,
    Api,
}

public sealed record RecorderStartedEventArgs(RecorderStartSource Source);

public sealed record RecorderSessionSnapshot(
    string Id,
    string Status,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? OutputFile,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Error,
    // ReSharper disable once NotAccessedPositionalProperty.Global -- serialized into the API session response.
    double DurationSeconds
);

public sealed class RecorderService : IDisposable
{
    public static readonly TimeSpan MaximumActiveDuration = TimeSpan.FromHours(1);
    private readonly AudioRecordingService _audio;
    private readonly ISettingsService _settings;
    private readonly string _recordingDirectory;
    private readonly TimeProvider _timeProvider;
    private readonly IProcessRunner? _notifications;
    private readonly IErrorLogService? _errorLog;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _snapshotLock = new();
    private readonly List<byte[]> _segments = [];
    private readonly Dictionary<string, RecorderSessionSnapshot> _sessions = new(StringComparer.Ordinal);
    private readonly Queue<string> _sessionOrder = new();
    private AudioRecordingService.CaptureReservation? _reservation;
    private AudioRecordingService.AudioCaptureSession? _capture;
    private RecorderPartialFile? _partialFile;
    private RecorderState _state;
    private string? _activeSessionId;
    private int _samples;
    private long _segmentStarted;
    private TimeSpan _finalizingSegment;
    // The complete WAV of a recording that could not be written, and why.
    private byte[]? _unsaved;
    private RecorderSaveFailure? _saveFailure;
    private bool _whisperMode;
    private MicrophoneLoss? _microphoneLoss;
    private bool _disposed;
    private bool _closing;

    public RecorderService(
        AudioRecordingService audio,
        ISettingsService settings,
        IProcessRunner notifications,
        IErrorLogService errorLog
    )
        : this(audio, settings, TypeWhisperEnvironment.AudioPath, notifications: notifications, errorLog: errorLog)
    {
    }

    internal RecorderService(
        AudioRecordingService audio,
        ISettingsService settings,
        string recordingDirectory,
        TimeProvider? timeProvider = null,
        IProcessRunner? notifications = null,
        IErrorLogService? errorLog = null
    )
    {
        _audio = audio;
        _settings = settings;
        _recordingDirectory = recordingDirectory;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _notifications = notifications;
        _errorLog = errorLog;
    }

    public RecorderState State
    {
        get
        {
            lock (_snapshotLock)
            {
                return _state;
            }
        }
    }

    public string? ActiveSessionId
    {
        get
        {
            lock (_snapshotLock)
            {
                return _activeSessionId;
            }
        }
    }

    /// <summary>Why the paused recording stopped on its own; null after a normal pause.</summary>
    public string? MicrophoneLostMessage
    {
        get
        {
            MicrophoneLoss? loss;
            lock (_snapshotLock)
            {
                loss = _state == RecorderState.Paused ? _microphoneLoss : null;
            }

            return loss is null ? null : Describe(loss);
        }
    }

    private static string Describe(MicrophoneLoss loss) =>
        loss.Replacement is { } replacement
            ? Loc.Instance.GetString("Recorder.StatusMicrophoneSwitched", replacement)
            : Loc.Instance["Recorder.StatusMicrophoneLost"];

    public bool IsSessionActive => State is RecorderState.Recording or RecorderState.Paused;

    public TimeSpan ActiveDuration
    {
        get
        {
            lock (_snapshotLock)
            {
                return DurationLocked();
            }
        }
    }

    /// <summary>Why the last attempt to save failed; null once the recording is saved or discarded.</summary>
    public RecorderSaveFailure? SaveFailure
    {
        get
        {
            lock (_snapshotLock)
            {
                return _saveFailure;
            }
        }
    }

    public event Action? Changed;
    public event Action<RecorderSavedEventArgs>? RecordingSaved;
    public event Action<RecorderStartedEventArgs>? RecordingStarted;
    public event EventHandler<float>? LevelChanged
    {
        add => _audio.LevelChanged += value;
        remove => _audio.LevelChanged -= value;
    }

    public async Task<bool> StartAsync(RecorderStartSource source = RecorderStartSource.App)
    {
        if (!await _gate.WaitAsync(0).ConfigureAwait(false))
        {
            throw new RecorderBusyException("A recorder transition is in progress.");
        }

        try
        {
            if (State == RecorderState.Unsaved && !_closing)
            {
                try
                {
                    await SaveUnsavedLockedAsync(initiator: null).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    throw new RecorderUnsavedException(RecorderSaveFailure.From(ex));
                }
            }

            RequireState(RecorderState.Ready);
            if (_closing)
            {
                throw new RecorderBusyException("TypeWhisper is closing.");
            }

            var reservation = _audio.TryReserveCapture();
            if (reservation is null)
            {
                return false;
            }

            // The reservation is released on every exit that does not hand it to the session.
            var started = false;
            try
            {
                _whisperMode = _settings.Current.WhisperModeEnabled;
                var capture = _audio.TryStartRecording(_whisperMode, reservation);
                if (capture is null)
                {
                    return false;
                }

                lock (_snapshotLock)
                {
                    _reservation = reservation;
                    _capture = capture;
                    _partialFile = new RecorderPartialFile(_audio, _recordingDirectory);
                    _partialFile.BeginSegment(capture);
                    _segments.Clear();
                    _microphoneLoss = null;
                    _samples = 0;
                    _segmentStarted = _timeProvider.GetTimestamp();
                    if (_sessions.Count == 100)
                    {
                        _sessions.Remove(_sessionOrder.Dequeue());
                    }

                    _activeSessionId = Guid.NewGuid().ToString();
                    _sessionOrder.Enqueue(_activeSessionId);
                    _state = RecorderState.Recording;
                    UpdateSessionLocked("recording");
                    started = true;
                }
            }
            finally
            {
                if (!started)
                {
                    reservation.Dispose();
                }
            }

            WatchMicrophone(resumedFrom: null);
            NotifyChanged();
            NotifyStarted(source);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task PauseAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            RequireState(RecorderState.Recording);
            await PauseWhileHoldingGateAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task PauseWhileHoldingGateAsync()
    {
        try
        {
            var capture = await FinishSegmentAsync(RecorderState.Paused, "paused").ConfigureAwait(false);
            _partialFile?.EndSegment();
            _audio.ReleaseCapturedAudio(capture);
        }
        catch (Exception ex)
        {
            // The segment is missing in memory; a resumable session could later save without it.
            FailSave(ex);
            throw;
        }
    }

    private void WatchMicrophone(MicrophoneLoss? resumedFrom)
    {
        var capture = _capture!;
        _audio.WatchMicrophone(
            capture,
            loss =>
            {
                if (loss is not null)
                {
                    _ = PauseAfterMicrophoneLossAsync(capture, loss);
                }
            },
            resumedFrom
        );
    }

    private async Task PauseAfterMicrophoneLossAsync(
        AudioRecordingService.AudioCaptureSession capture,
        MicrophoneLoss loss
    )
    {
        try
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                lock (_snapshotLock)
                {
                    // The user paused or stopped first.
                    if (_state != RecorderState.Recording || !ReferenceEquals(_capture, capture))
                    {
                        return;
                    }

                    _microphoneLoss = loss;
                }

                // Before the pause: writing a long segment can take a while.
                if (_notifications is not null)
                {
                    _ = DesktopNotification.SendAsync(_notifications, "TypeWhisper", Describe(loss), "Recorder");
                }

                await PauseWhileHoldingGateAsync().ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Trace.WriteLine($"[Recorder] Pausing after the microphone was lost failed: {ex.Message}");
        }
    }

    public async Task ResumeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            RequireState(RecorderState.Paused);
            if (_samples >= RecorderWavSegments.MaximumSamples)
            {
                throw new InvalidOperationException("The recording limit was reached.");
            }

            var capture = _audio.TryStartRecording(_whisperMode, _reservation)
                ?? throw new InvalidOperationException("Could not resume recording.");
            MicrophoneLoss? resumedFrom;
            lock (_snapshotLock)
            {
                _capture = capture;
                _segmentStarted = _timeProvider.GetTimestamp();
                resumedFrom = _microphoneLoss;
                _microphoneLoss = null;
            }

            _partialFile?.BeginSegment(capture);
            WatchMicrophone(resumedFrom);
            SetState(RecorderState.Recording, "recording");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<RecorderStopResult?> StopAsync(object? initiator = null)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!IsSessionActive)
            {
                throw new RecorderBusyException("No recorder session is active.");
            }

            return await SaveSessionAsync(StopAndSaveAsync, initiator).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        async Task<(string FilePath, byte[] Wav)?> StopAndSaveAsync()
        {
            // AudioRecordingService releases the capture before it can throw, so a
            // failed finalization must end the session, not stay Recording.
            AudioRecordingService.AudioCaptureSession? capture = null;
            if (State == RecorderState.Recording)
            {
                capture = await FinishSegmentAsync(RecorderState.Saving, "finalizing", buildWav: false)
                    .ConfigureAwait(false);
            }
            else
            {
                SetState(RecorderState.Saving, "finalizing");
            }

            return await Task.Run(() => Save(capture)).ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     Tries again to save a recording that is <see cref="RecorderState.Unsaved" />.
    ///     Throws <see cref="RecorderBusyException" /> when that is no longer the given session.
    /// </summary>
    public async Task<RecorderStopResult?> RetrySaveAsync(string sessionId, object? initiator = null)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            RequireUnsaved(sessionId);
            return await SaveUnsavedLockedAsync(initiator).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    ///     Saves an <see cref="RecorderState.Unsaved" /> recording to a file the user chose, replacing it.
    ///     The session tells a dialog that outlived its recording from one for the current recording.
    /// </summary>
    public async Task SaveUnsavedAsAsync(string sessionId, string filePath)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            RequireUnsaved(sessionId);
            SetState(RecorderState.Saving, "finalizing");
            try
            {
                await Task.Run(() =>
                {
                    try
                    {
                        AtomicFileWrite.WriteAllBytes(filePath, _unsaved!);
                    }
                    catch (AtomicFileWriteIndeterminateCommitException)
                    {
                        // The file is there.
                    }

                    _partialFile?.Delete();
                }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                FailSave(ex);
                throw;
            }

            CompleteSession("completed", filePath);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    ///     Gives up an <see cref="RecorderState.Unsaved" /> recording. Only for an explicit user request.
    ///     Throws and keeps it when the next start would still recover it.
    /// </summary>
    public async Task DiscardUnsavedAsync(string sessionId)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            RequireUnsaved(sessionId);
            _partialFile?.Discard();
            CompleteSession("failed", error: "Could not save recording; discarded");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Saves an active or unsaved recording and refuses new ones, for when the app closes.</summary>
    public async Task CloseAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        _closing = true;
        _gate.Release();

        try
        {
            if (IsSessionActive)
            {
                await StopAsync().ConfigureAwait(false);
            }
            else if (State == RecorderState.Unsaved)
            {
                await RetrySaveAsync(ActiveSessionId!).ConfigureAwait(false);
            }
        }
        catch (RecorderBusyException)
        {
            // Another stop came first, and this one waited until it had saved the recording.
        }
    }

    /// <summary>Saves the recordings an earlier run was closed or crashed in the middle of.</summary>
    internal IReadOnlyList<RecoveredRecording> RecoverInterrupted() =>
        RecorderPartialFile.RecoverAll(_recordingDirectory);

    public bool TryGetSession(string id, out RecorderSessionSnapshot snapshot)
    {
        lock (_snapshotLock)
        {
            if (Guid.TryParse(id, out var guid) && _sessions.TryGetValue(guid.ToString(), out var found))
            {
                snapshot = found.Id == _activeSessionId
                    ? found with { DurationSeconds = DurationLocked().TotalSeconds }
                    : found;
                return true;
            }

            snapshot = null!;
            return false;
        }
    }

    public void Dispose()
    {
        AudioRecordingService.AudioCaptureSession? capture;
        lock (_snapshotLock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            capture = _capture;
            _capture = null;
            _reservation?.Dispose();
            _reservation = null;
        }

        // A recorder disposed mid-capture must not leave the input stream open.
        if (capture is not null)
        {
            try
            {
                _audio.StopRecording(capture, buildWav: false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Trace.WriteLine($"[Recorder] Stopping capture on dispose failed: {ex.Message}");
            }
        }

        _partialFile?.Dispose();
        _gate.Dispose();
    }

    // Null when there is no audio. Memory is only needed when the partial file could not be written.
    private (string FilePath, byte[] Wav)? Save(AudioRecordingService.AudioCaptureSession? unfinishedSegment)
    {
        _partialFile?.EndSegment();
        if (_partialFile?.TrySave() is { } saved)
        {
            lock (_snapshotLock)
            {
                _samples = RecorderWavSegments.SampleCount(saved.Wav);
                _finalizingSegment = TimeSpan.Zero;
            }

            return saved;
        }

        if (unfinishedSegment is not null)
        {
            AddSegment(_audio.BuildCapturedWav(unfinishedSegment));
        }

        var wav = RecorderWavSegments.Combine(_segments);
        if (wav.Length == 0)
        {
            _partialFile?.Delete();
            return null;
        }

        // From here on the only copy in memory, also for later attempts.
        _unsaved = wav;
        if (unfinishedSegment is not null)
        {
            _audio.ReleaseCapturedAudio(unfinishedSegment);
        }

        lock (_snapshotLock)
        {
            _segments.Clear();
        }

        return (SaveFromMemory(wav), wav);
    }

    private string SaveFromMemory(byte[] wav)
    {
        var filePath = _partialFile?.TrySave(wav);
        if (filePath is null)
        {
            try
            {
                filePath = RecorderFileNamer.CommitRecording(_recordingDirectory, DateTime.Now, wav);
            }
            catch (AtomicFileWriteIndeterminateCommitException ex)
            {
                filePath = ex.PublishedPath;
            }
        }

        _partialFile?.Delete();
        return filePath;
    }

    private Task<RecorderStopResult?> SaveUnsavedLockedAsync(object? initiator)
    {
        SetState(RecorderState.Saving, "finalizing");
        var wav = _unsaved!;
        return SaveSessionAsync(
            () => Task.Run<(string FilePath, byte[] Wav)?>(() => (SaveFromMemory(wav), wav)),
            initiator
        );
    }

    private async Task<RecorderStopResult?> SaveSessionAsync(
        Func<Task<(string FilePath, byte[] Wav)?>> save,
        object? initiator
    )
    {
        RecorderStopResult result;
        try
        {
            if (await save().ConfigureAwait(false) is not var (filePath, wav))
            {
                CompleteSession("failed", error: "No audio captured");
                return null;
            }

            result = new RecorderStopResult(ActiveSessionId!, filePath, wav, ActiveDuration);
        }
        catch (Exception ex)
        {
            FailSave(ex);
            throw;
        }

        CompleteSession("completed", result.FilePath);
        if (RecordingSaved is not { } saved)
        {
            return result;
        }

        foreach (var handler in saved.GetInvocationList().Cast<Action<RecorderSavedEventArgs>>())
        {
            try
            {
                handler(new RecorderSavedEventArgs(result, initiator));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Trace.WriteLine($"[Recorder] Save observer failed: {ex}");
            }
        }

        return result;
    }

    // Keeps the recording when all of it is in memory; otherwise the partial file is all there is.
    private void FailSave(Exception ex)
    {
        var failure = RecorderSaveFailure.From(ex);
        if (_unsaved is null)
        {
            CompleteSession("failed", error: "Could not save recording");
        }
        else
        {
            lock (_snapshotLock)
            {
                _reservation?.Dispose();
                _reservation = null;
                _saveFailure = failure;
                _state = RecorderState.Unsaved;
                UpdateSessionLocked("failed", error: "Could not save recording");
            }

            NotifyChanged();
        }

        // No message: it can hold a path the user chose.
        var error = $"Could not save a recording: {failure.Kind} ({ex.GetType().Name}, 0x{ex.HResult:X})";
        Trace.WriteLine($"[Recorder] {error}");
        _errorLog?.AddEntry(error, ErrorCategory.Recording);
    }

    private void AddSegment(byte[] wav)
    {
        lock (_snapshotLock)
        {
            if (wav.Length != 0)
            {
                var segment = RecorderWavSegments.Clamp(wav, RecorderWavSegments.MaximumSamples - _samples);
                _segments.Add(segment);
                _samples += RecorderWavSegments.SampleCount(segment);
            }

            _finalizingSegment = TimeSpan.Zero;
        }
    }

    // With buildWav false, the caller has to save the returned capture before another one starts.
    private async Task<AudioRecordingService.AudioCaptureSession> FinishSegmentAsync(
        RecorderState nextState,
        string status,
        bool buildWav = true
    )
    {
        // Materializing a long segment's WAV can take tens of seconds; publish the transition now,
        // with the elapsed time frozen, so status does not keep reporting a growing recording.
        AudioRecordingService.AudioCaptureSession capture;
        lock (_snapshotLock)
        {
            capture = _capture!;
            _finalizingSegment = _timeProvider.GetElapsedTime(_segmentStarted);
            _state = nextState;
            UpdateSessionLocked(status);
        }

        NotifyChanged();

        byte[] wav;
        try
        {
            wav = await _audio.StopRecordingAsync(capture, buildWav, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            lock (_snapshotLock)
            {
                _capture = null;
                _finalizingSegment = TimeSpan.Zero;
            }

            throw;
        }

        if (!buildWav)
        {
            // The frozen time stays until the length is known.
            lock (_snapshotLock)
            {
                _capture = null;
            }

            return capture;
        }

        AddSegment(wav);
        lock (_snapshotLock)
        {
            _capture = null;
            UpdateSessionLocked(status);
        }

        NotifyChanged();
        return capture;
    }

    private TimeSpan DurationLocked() =>
        TimeSpan.FromSeconds((double)_samples / RecorderWavSegments.SampleRate)
        + (_state == RecorderState.Recording
            ? _timeProvider.GetElapsedTime(_segmentStarted)
            : _finalizingSegment);

    private void RequireState(RecorderState expected)
    {
        lock (_snapshotLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_state != expected)
            {
                throw new RecorderBusyException("Invalid recorder state.");
            }
        }
    }

    private void RequireUnsaved(string sessionId)
    {
        RequireState(RecorderState.Unsaved);
        if (ActiveSessionId != sessionId)
        {
            throw new RecorderBusyException("Another recording is unsaved now.");
        }
    }

    private void SetState(RecorderState state, string status)
    {
        lock (_snapshotLock)
        {
            _state = state;
            UpdateSessionLocked(status);
        }

        NotifyChanged();
    }

    private void CompleteSession(string status, string? outputFile = null, string? error = null)
    {
        // Still there only when stopping the microphone failed; the next start recovers it.
        _partialFile?.EndSegment();
        _partialFile?.Dispose();
        _partialFile = null;
        lock (_snapshotLock)
        {
            _reservation?.Dispose();
            _reservation = null;
            _capture = null;
            _segments.Clear();
            _unsaved = null;
            _saveFailure = null;
            _state = RecorderState.Ready;
            UpdateSessionLocked(status, outputFile, error);
        }

        NotifyChanged();
    }

    private void UpdateSessionLocked(string status, string? outputFile = null, string? error = null)
    {
        _sessions[_activeSessionId!] = new RecorderSessionSnapshot(
            _activeSessionId!, status, outputFile, error, DurationLocked().TotalSeconds
        );
    }

    // The recording runs; an observer that fails must neither report it as failed nor skip the others.
    private void NotifyStarted(RecorderStartSource source)
    {
        if (RecordingStarted is not { } started)
        {
            return;
        }

        var args = new RecorderStartedEventArgs(source);
        foreach (var handler in started.GetInvocationList().Cast<Action<RecorderStartedEventArgs>>())
        {
            try
            {
                handler(args);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Trace.WriteLine($"[Recorder] Start observer failed: {ex}");
            }
        }
    }

    private void NotifyChanged()
    {
        if (Changed is not { } changed)
        {
            return;
        }
        foreach (var handler in changed.GetInvocationList().Cast<Action>())
        {
            try
            {
                handler();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Trace.WriteLine($"[Recorder] State observer failed: {ex}");
            }
        }
    }
}
