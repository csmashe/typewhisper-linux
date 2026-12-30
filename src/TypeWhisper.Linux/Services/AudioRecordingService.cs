using Avalonia.Threading;
using PortAudioSharp;
using System.Diagnostics;
using System.Runtime.InteropServices;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using PaStream = PortAudioSharp.Stream;

namespace TypeWhisper.Linux.Services;

/// <summary>
///     Linux audio capture via PortAudioSharp2: 16kHz mono PCM16 for
///     whisper.cpp / SherpaOnnx. Richer Windows features (VAD, device polling)
///     are deferred — this covers the voice→text→paste pipeline.
/// </summary>
public sealed partial class AudioRecordingService : IDisposable
{
    internal sealed class AudioCaptureSession
    {
        private const long NoFrameYet = long.MinValue;
        private long _firstFrameTimestamp = NoFrameYet;

        internal AudioCaptureSession(
            long diagnosticId,
            long startRequestedTimestamp = 0,
            long streamReadyTimestamp = 0
        )
        {
            DiagnosticId = diagnosticId;
            StartRequestedTimestamp = startRequestedTimestamp;
            StreamReadyTimestamp = streamReadyTimestamp;
        }

        internal long DiagnosticId { get; }

        internal long StartRequestedTimestamp { get; }

        internal long StreamReadyTimestamp { get; }

        internal int CaptureSampleRate { get; init; }

        internal long? FirstFrameTimestamp =>
            Volatile.Read(ref _firstFrameTimestamp) is var timestamp && timestamp != NoFrameYet
                ? timestamp
                : null;

        internal void MarkFirstFrame(long timestamp)
        {
            Interlocked.CompareExchange(ref _firstFrameTimestamp, timestamp, NoFrameYet);
        }

        public override string ToString() => $"AudioCaptureSession({DiagnosticId})";
    }

    private sealed record LiveFrameSubscription(
        AudioCaptureSession Session,
        Action<float[]> Sink
    );

    private sealed record RecordedAudioSnapshot(
        float[][] Chunks,
        int SampleCount,
        int CaptureSampleRate
    );

    private sealed class LevelDeliveryGeneration(
        long diagnosticId,
        bool acceptsFrameUpdates,
        AudioCaptureSession? captureSession
    )
    {
        // ReSharper disable once UnusedMember.Local -- mirrors AudioCaptureSession.DiagnosticId
        // for debugger identification; deliberately unread by production code.
        internal long DiagnosticId { get; } = diagnosticId;
        internal bool AcceptsFrameUpdates { get; } = acceptsFrameUpdates;
        internal AudioCaptureSession? CaptureSession { get; } = captureSession;

        // Fields rather than properties: both are mutated in place through
        // Volatile/Interlocked, which need a `ref` to the storage location.
        internal float _currentRmsLevel;
        internal long _lastAdmittedTimestamp = long.MinValue;
    }

    private readonly record struct CaptureCallbackContext(
        AudioCaptureSession? CaptureSession,
        LevelDeliveryGeneration LevelGeneration
    );

    private const int SampleRate = 16000;
    private const int Channels = 1;
    private const uint FramesPerBuffer = 512;

    // PipeWire delivers up to 8192 frames (171 ms at 48 kHz) at once; whatever doesn't fit is lost.
    private const double CaptureBufferSeconds = 0.2;

    // PortAudio splits the buffer into 4 periods by default, so audio would arrive in 50 ms bursts.
    // This many keeps each period at FramesPerBuffer.
    private const int CapturePeriods = 64;
    private const int PortAudioDefaultPeriods = 4;
    private const float AgcTargetRms = 0.1f;
    private const float AgcMaxGain = 20f;
    private const float AgcMinGain = 1f;
    private const float SpeechEnergyThreshold = 0.01f;
    private static readonly TimeSpan s_levelPostInterval = TimeSpan.FromMilliseconds(66);
    private static readonly TimeSpan s_stopDrainDuration = TimeSpan.FromMilliseconds(120);

    private static string? s_nativeAudioUnavailable;

    private readonly Lock _captureLock = new();
    private readonly Func<int> _defaultInputDeviceIndexProvider;
    private readonly IErrorLogService? _errorLog;
    private readonly Func<IReadOnlyList<AudioInputDevice>> _inputDeviceListProvider;

    // Reactive trigger for CheckForDefaultDeviceChange: detects OS default capture
    // changes at runtime (pactl subscribe) and, debounced, calls back here. Optional
    // so the buffer/selection paths unit-test without it; when null (or when pactl is
    // absent) the service degrades to lazy re-resolve at the next recording start.
    // Started/stopped as FollowSystemDefault toggles; see StartOrStopDeviceWatcher.
    private readonly IDefaultDeviceChangeWatcher? _deviceWatcher;
    private int _watcherStarted;

    // The stable id of the device the live/last-opened capture stream is bound to.
    // Migration compares this against the freshly-resolved OS default to decide
    // whether a default change requires a swap. Guarded by _captureLock.
    private string? _activeDeviceId;

    // Set when a default-device migration was requested while a recording was in
    // flight; the swap is deferred (never tear down the live buffer) and applied
    // from StopRecording once the WAV has been materialized. Guarded by _captureLock.
    private bool _preferredDeviceMigrationPending;
    private bool _followSystemDefault;
    private readonly Action<int> _openInputStream;
    private readonly Action<Action> _postToUiThread;
    private readonly List<float[]> _sampleChunks = [];
    private readonly Lock _sampleLock = new();
    // Whose audio _sampleChunks holds, also after that capture stopped. Guarded by _sampleLock.
    private AudioCaptureSession? _sampleChunksOwner;
    private readonly Action _stopAndDisposeInputStreamCore;
    // Null in tests that replace the PortAudio streams and never load the native library.
    private readonly PortAudioLifetime? _portAudio;
    private readonly TimeProvider _timeProvider;
    private readonly Action<bool>? _wavMaterializationObserver;
    private AudioCaptureSession? _activeCaptureSession;
    private long _captureSessionGeneration;
    private int _disposed;
    private int _isPreviewing;
    private int _isRecording;
    private LevelDeliveryGeneration _levelDeliveryGeneration;
    private long _levelDeliveryGenerationId;

    // Per-frame tap fired from the PortAudio realtime thread during an owned capture.
    // Must be allocation-free and non-blocking; sink borrows processedBuffer (no copy).
    // A throw detaches the sink via CAS so the same exception can't kill every frame.
    private LiveFrameSubscription? _liveFrameSink;

    // Fed only by preview frames; written under _captureLock, read lock-free by the callback.
    private MicrophoneTest? _microphoneTest;
    private int? _openStreamDeviceIndex;
    private int _sampleCount;
    private int? _selectedDeviceIndex;
    private PaStream? _stream;
    private int _whisperModeEnabled;
    internal int CaptureSampleRate { get; private set; } = SampleRate;

    // PortAudio is initialized lazily via PortAudioLifetime, so
    // constructing this service doesn't load the native library and the
    // buffer-processing path can be unit-tested without portaudio.

    // errorLog is optional so the buffer-processing path can still be unit-tested
    // with a bare `new AudioRecordingService()`; DI supplies the real instance.
    // deviceEnumerator is optional so production/DI reads the PortAudio device table
    // while tests can inject a fake one; deviceWatcher is optional so the migration
    // state machine is exercised without a real pactl process.
    public AudioRecordingService(
        IErrorLogService? errorLog = null,
        IAudioDeviceEnumerator? deviceEnumerator = null,
        IDefaultDeviceChangeWatcher? deviceWatcher = null
    )
    {
        _errorLog = errorLog;
        _deviceWatcher = deviceWatcher;
        _defaultInputDeviceIndexProvider = static () => PortAudio.DefaultInputDevice;
        _inputDeviceListProvider =
            deviceEnumerator is null ? GetInputDevices : deviceEnumerator.GetDevices;
        _openInputStream = OpenInputStream;
        _postToUiThread = static action => Dispatcher.UIThread.Post(action);
        _stopAndDisposeInputStreamCore = StopAndDisposeInputStreamCore;
        _portAudio = PortAudioLifetime.Shared;
        _portAudio.Recovered += OnPortAudioRecovered;
        _timeProvider = TimeProvider.System;
        _wavMaterializationObserver = null;
        _levelDeliveryGeneration = new LevelDeliveryGeneration(
            ++_levelDeliveryGenerationId,
            acceptsFrameUpdates: false,
            captureSession: null
        );
    }

    // Test seam: exercises the production device-selection and ownership state machines
    // while replacing only PortAudio initialization and stream operations.
    internal AudioRecordingService(
        Action<int> openInputStream,
        Func<int> defaultInputDeviceIndexProvider,
        Action stopAndDisposeInputStream,
        IErrorLogService? errorLog = null,
        Action<bool>? wavMaterializationObserver = null,
        TimeProvider? timeProvider = null,
        Action<Action>? postToUiThread = null
    )
        : this(
            static () => [],
            openInputStream,
            defaultInputDeviceIndexProvider,
            stopAndDisposeInputStream,
            errorLog,
            wavMaterializationObserver,
            timeProvider,
            postToUiThread
        )
    {
    }

    // Test seam for configured-device resolution. The provider supplies descriptors only;
    // matching and fallback decisions remain in ResolveConfiguredDevice.
    internal AudioRecordingService(
        Func<IReadOnlyList<AudioInputDevice>> inputDeviceListProvider,
        Action<int> openInputStream,
        Func<int> defaultInputDeviceIndexProvider,
        Action stopAndDisposeInputStream,
        IErrorLogService? errorLog = null,
        Action<bool>? wavMaterializationObserver = null,
        TimeProvider? timeProvider = null,
        Action<Action>? postToUiThread = null,
        PortAudioLifetime? portAudio = null
    )
    {
        _errorLog = errorLog;
        _defaultInputDeviceIndexProvider = defaultInputDeviceIndexProvider;
        _inputDeviceListProvider = inputDeviceListProvider;
        _openInputStream = openInputStream;
        _postToUiThread =
            postToUiThread ?? (static action => Dispatcher.UIThread.Post(action));
        _stopAndDisposeInputStreamCore = stopAndDisposeInputStream;
        _portAudio = portAudio;
        _portAudio?.Recovered += OnPortAudioRecovered;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _wavMaterializationObserver = wavMaterializationObserver;
        _levelDeliveryGeneration = new LevelDeliveryGeneration(
            ++_levelDeliveryGenerationId,
            acceptsFrameUpdates: false,
            captureSession: null
        );
    }

    internal ICaptureSourceProbe? SourceProbe { get; init; }
    internal TimeSpan MicrophoneCheckInterval { get; init; } = TimeSpan.FromSeconds(1);
    private MicrophoneWatch? _microphoneWatch;

    public bool IsRecording => Volatile.Read(ref _isRecording) == 1;
    internal bool IsPreviewing => Volatile.Read(ref _isPreviewing) == 1;
    public float CurrentRmsLevel
    {
        get
        {
            var generation = Volatile.Read(ref _levelDeliveryGeneration);
            return Volatile.Read(ref generation._currentRmsLevel);
        }
    }
    public bool HasSpeechEnergy => CurrentRmsLevel >= SpeechEnergyThreshold;

    public int? SelectedDeviceIndex
    {
        get
        {
            lock (_captureLock)
            {
                return _selectedDeviceIndex;
            }
        }
        set
        {
            lock (_captureLock)
            {
                _selectedDeviceIndex = value;
            }
        }
    }

    /// <summary>
    ///     When true the service captures from the current OS default input device
    ///     and migrates to a new default when it changes (deferred while recording).
    ///     When false the pinned <see cref="SelectedDeviceIndex" /> is used verbatim.
    ///     App/ViewModel set this from the persisted "follow system default" sentinel.
    ///     <para>
    ///         Toggling this also starts/stops the runtime default-device watcher so the
    ///         reactive migration trigger is only live while it is meaningful. The
    ///         watcher gracefully no-ops when unavailable (e.g. pactl missing).
    ///     </para>
    /// </summary>
    public bool FollowSystemDefault
    {
        get
        {
            lock (_captureLock)
            {
                return _followSystemDefault;
            }
        }
        set
        {
            lock (_captureLock)
            {
                _followSystemDefault = value;
            }

            StartOrStopDeviceWatcher(value);
        }
    }

    public void Dispose()
    {
        LevelDeliveryGeneration disposedLevelGeneration;

        _portAudio?.Recovered -= OnPortAudioRecovered;

        // Stop the reactive watcher before taking the capture lock so no debounced
        // callback can be mid-CheckForDefaultDeviceChange against a disposing service.
        try
        {
            _deviceWatcher?.Stop();
        }
        catch (Exception ex)
        {
            Trace.WriteLine(
                $"[AudioRecordingService] Default-device watcher stop failed on dispose: {ex.Message}"
            );
        }

        Interlocked.Exchange(ref _microphoneWatch, null)?.Dispose();

        lock (_captureLock)
        {
            if (Volatile.Read(ref _disposed) == 1)
            {
                return;
            }

            Volatile.Write(ref _disposed, 1);
            EndMicrophoneTestLocked(MicrophoneTestEnd.PreviewStopped);
            Volatile.Write(ref _activeCaptureSession, null);
            Volatile.Write(ref _liveFrameSink, null);
            Volatile.Write(ref _isPreviewing, 0);
            Volatile.Write(ref _isRecording, 0);
            StopAndDisposeInputStream();
            disposedLevelGeneration = PublishLevelGenerationLocked(
                acceptsFrameUpdates: false,
                captureSession: null
            );
        }

        UpdateLevel(disposedLevelGeneration, 0f, allowClosingGeneration: true);

        _portAudio?.ReleaseCapture();
    }

    /// <summary>
    ///     Why the native audio stack could not be loaded, or null while it is fine.
    ///     Set the first time <see cref="GetInputDevices" /> fails to initialize PortAudio.
    /// </summary>
    public static string? NativeAudioUnavailableReason => Volatile.Read(ref s_nativeAudioUnavailable);

    /// <summary>True while the system's audio stack is stuck, so an empty device list means nothing.</summary>
    internal bool IsSoundServiceNotResponding => _portAudio?.IsNotResponding == true;

    /// <summary>
    ///     The audio stack answered after all, once callers had been told it did not respond:
    ///     devices can be listed again. Raised on a background thread.
    /// </summary>
    internal event Action? InputDevicesRecovered;

    private void OnPortAudioRecovered() => InputDevicesRecovered?.Invoke();

    public IReadOnlyList<AudioInputDevice> ListInputDevices() => _inputDeviceListProvider();

    public static IReadOnlyList<AudioInputDevice> GetInputDevices() =>
        GetInputDevices(PortAudioLifetime.Shared, ReadDeviceTable);

    internal static IReadOnlyList<AudioInputDevice> GetInputDevices(
        PortAudioLifetime portAudio,
        Func<IReadOnlyList<AudioInputDevice>> readDeviceTable
    )
    {
        // PortAudio is a native library resolved on first use, so this throws when the
        // audio stack is missing — no libportaudio, or its libjack/libasound dependencies
        // absent. Enumeration is a query, and its callers run from constructors and UI
        // commands where an escaping exception unwinds straight out of the app; hand back
        // an empty table instead. Capture still fails loudly through the recording paths.
        try
        {
            portAudio.InitializeForCapture();
        }
        catch (Exception ex) when (
            ex is DllNotFoundException or EntryPointNotFoundException or PortAudioException
                or SoundServiceNotRespondingException
        )
        {
            Volatile.Write(ref s_nativeAudioUnavailable, ex.Message);
            Trace.WriteLine($"[AudioRecordingService] PortAudio unavailable: {ex.Message}");
            return [];
        }

        // Any reason recorded by an earlier failure is now stale; leaving it set would make
        // the UI report audio as unavailable for the rest of the session.
        Volatile.Write(ref s_nativeAudioUnavailable, null);
        return readDeviceTable();
    }

    private static List<AudioInputDevice> ReadDeviceTable()
    {
        var result = new List<AudioInputDevice>();
        for (var i = 0; i < PortAudio.DeviceCount; i++)
        {
            try
            {
                var info = PortAudio.GetDeviceInfo(i);
                if (info.maxInputChannels > 0)
                {
                    result.Add(
                        new AudioInputDevice(
                            i,
                            info.name,
                            info.maxInputChannels,
                            i == PortAudio.DefaultInputDevice,
                            GetStableDeviceId(info.name, info.maxInputChannels)
                        )
                    );
                }
            }
            catch
            {
                /* ignore broken devices */
            }
        }

        return result;
    }

    internal sealed class CaptureReservation(AudioRecordingService owner) : IDisposable
    {
        public void Dispose()
        {
            bool migrationPending;
            lock (owner._captureLock)
            {
                if (!ReferenceEquals(owner._captureReservation, this))
                {
                    return;
                }

                owner._captureReservation = null;
                migrationPending = owner is
                {
                    _preferredDeviceMigrationPending: true, _activeCaptureSession: null,
                };
            }

            // A stop inside the reservation couldn't free the preview stream to recheck;
            // finish the deferred default-device move now that it's released.
            if (migrationPending)
            {
                owner.CheckForDefaultDeviceChange();
            }
        }
    }

    private CaptureReservation? _captureReservation;

    public bool IsCaptureReserved
    {
        get
        {
            lock (_captureLock)
            {
                return _captureReservation is not null;
            }
        }
    }

    internal CaptureReservation? TryReserveCapture()
    {
        lock (_captureLock)
        {
            if (_captureReservation is not null || _activeCaptureSession is not null
                || Volatile.Read(ref _disposed) == 1)
            {
                return null;
            }

            EndMicrophoneTestLocked(MicrophoneTestEnd.DictationStarted);
            return _captureReservation = new CaptureReservation(this);
        }
    }

    internal AudioCaptureSession? TryStartRecording(
        bool whisperModeEnabled,
        CaptureReservation? reservation = null
    )
    {
        var startRequestedTimestamp = _timeProvider.GetTimestamp();
        lock (_captureLock)
        {
            if (_activeCaptureSession is not null || Volatile.Read(ref _disposed) == 1
                || (_captureReservation is not null && !ReferenceEquals(_captureReservation, reservation))
                || (reservation is not null && !ReferenceEquals(_captureReservation, reservation)))
            {
                return null;
            }

            EndMicrophoneTestLocked(MicrophoneTestEnd.DictationStarted);
            long streamReadyTimestamp;
            try
            {
                if (!EnsureInputStreamStarted())
                {
                    _errorLog?.AddEntry(
                        "Recording could not start: no usable microphone was found. "
                        + "Check that an input device is connected and selected in Recorder settings.",
                        ErrorCategory.Recording
                    );
                    return null;
                }

                streamReadyTimestamp = _timeProvider.GetTimestamp();
            }
            catch (Exception ex)
            {
                // Surface a stuck-at-silent dictation: the user pressed the hotkey but no
                // input stream could be opened (device busy, all sample rates rejected, …).
                _errorLog?.AddEntry(
                    $"Recording could not start: the microphone could not be opened ({ex.Message}).",
                    ErrorCategory.Recording
                );
                throw;
            }

            var session = new AudioCaptureSession(
                ++_captureSessionGeneration,
                startRequestedTimestamp,
                streamReadyTimestamp
            )
            {
                CaptureSampleRate = CaptureSampleRate,
            };
            lock (_sampleLock)
            {
                _sampleChunks.Clear();
                _sampleCount = 0;
                _sampleChunksOwner = session;
                // Do NOT reset CaptureSampleRate: the input seam may reuse a preview
                // stream, whose negotiated rate was assigned when that stream opened.
            }

            Volatile.Write(ref _whisperModeEnabled, whisperModeEnabled ? 1 : 0);
            Volatile.Write(ref _liveFrameSink, null);
            Volatile.Write(ref _activeCaptureSession, session);
            Volatile.Write(ref _isRecording, 1);
            PublishLevelGenerationLocked(acceptsFrameUpdates: true, session);

            Trace.WriteLine(
                $"[AudioRecordingService] Recording started: session={session.DiagnosticId}, "
                + $"captureSampleRate={CaptureSampleRate} Hz, target={SampleRate} Hz."
            );
            return session;
        }
    }

    internal bool IsRecordingOwnedBy(AudioCaptureSession? session)
    {
        lock (_captureLock)
        {
            return session is not null && ReferenceEquals(_activeCaptureSession, session);
        }
    }

    /// <summary>
    ///     Reports on a background thread when the capture's microphone is lost, and null once it is
    ///     back, until the capture ends. <paramref name="resumedFrom" /> is the loss that paused the
    ///     recording this capture continues.
    /// </summary>
    internal void WatchMicrophone(
        AudioCaptureSession session,
        Action<MicrophoneLoss?> onChanged,
        MicrophoneLoss? resumedFrom = null
    )
    {
        var watch = new MicrophoneWatch(
            () => CapturedSamples(session),
            SourceProbe,
            resumedFrom,
            onChanged,
            MicrophoneCheckInterval
        );
        Interlocked.Exchange(ref _microphoneWatch, watch)?.Dispose();
    }

    private long? CapturedSamples(AudioCaptureSession session) =>
        ReferenceEquals(Volatile.Read(ref _activeCaptureSession), session)
            ? Volatile.Read(ref _sampleCount)
            : null;

    internal bool TrySetWhisperMode(AudioCaptureSession session, bool enabled)
    {
        lock (_captureLock)
        {
            if (!ReferenceEquals(_activeCaptureSession, session))
            {
                return false;
            }

            Volatile.Write(ref _whisperModeEnabled, enabled ? 1 : 0);
            return true;
        }
    }

    internal bool TrySetLiveFrameSink(AudioCaptureSession session, Action<float[]>? sink)
    {
        lock (_captureLock)
        {
            if (!ReferenceEquals(_activeCaptureSession, session))
            {
                return false;
            }

            Volatile.Write(
                ref _liveFrameSink,
                sink is null ? null : new LiveFrameSubscription(session, sink)
            );
            return true;
        }
    }

    /// <param name="session">The capture to stop.</param>
    /// <param name="buildWav">
    ///     False returns an empty array at once instead of the WAV, which takes long for a long
    ///     capture. The audio stays available to <see cref="ReadCapturedChunks" /> and
    ///     <see cref="BuildCapturedWav" /> until the next capture starts.
    /// </param>
    internal byte[] StopRecording(AudioCaptureSession session, bool buildWav = true)
    {
        byte[] wav;
        bool migrationPending;
        lock (_captureLock)
        {
            if (!ReferenceEquals(_activeCaptureSession, session))
            {
                return [];
            }

            Volatile.Write(ref _activeCaptureSession, null);
            Volatile.Write(ref _liveFrameSink, null);
            Volatile.Write(ref _isRecording, 0);
            PublishLevelGenerationLocked(
                acceptsFrameUpdates: IsPreviewing,
                captureSession: null
            );

            if (!IsPreviewing)
            {
                StopAndDisposeInputStream();
            }

            // Keep the capture lock through materialization. A new owner cannot
            // clear or reuse the sample list until this WAV is complete.
            var snapshot = SnapshotRecordedAudio();
            TraceStartLatency(session, snapshot);
            wav = buildWav ? BuildWavFromRecordedAudio(snapshot) : [];
            migrationPending = _preferredDeviceMigrationPending;
        }

        // A default-device change may have been deferred while this recording was in
        // flight (see CheckForDefaultDeviceChange). The buffer is now finalized and the
        // lock released, so it is safe to complete the swap.
        if (migrationPending)
        {
            CheckForDefaultDeviceChange();
        }

        return wav;
    }

    internal async Task<byte[]> StopRecordingAsync(
        AudioCaptureSession session,
        bool buildWav = true,
        CancellationToken cancellationToken = default
    )
    {
        lock (_captureLock)
        {
            if (!ReferenceEquals(_activeCaptureSession, session))
            {
                return [];
            }

            // Accept the stop synchronously so frames captured during the deliberate
            // drain continue filling the owned sample buffer without updating the meter.
            PublishLevelGenerationLocked(acceptsFrameUpdates: false, session);
        }

        try
        {
            await Task.Delay(s_stopDrainDuration, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // Still stop and return the samples captured so far.
        }

        // StopRecording validates again so a stale delayed stop cannot affect a
        // newer capture that started while this method was draining.
        return StopRecording(session, buildWav);
    }

    /// <summary>
    ///     The audio a running or just stopped capture has collected from <paramref name="firstChunk" />
    ///     on, at its own sample rate. Only copies references, so the audio callback barely waits.
    /// </summary>
    internal IReadOnlyList<float[]> ReadCapturedChunks(AudioCaptureSession session, int firstChunk)
    {
        lock (_sampleLock)
        {
            return ReferenceEquals(_sampleChunksOwner, session)
                ? _sampleChunks.GetRange(firstChunk, _sampleChunks.Count - firstChunk)
                : [];
        }
    }

    /// <summary>The WAV of a capture that was stopped without building one.</summary>
    internal byte[] BuildCapturedWav(AudioCaptureSession session)
    {
        var chunks = ReadCapturedChunks(session, firstChunk: 0);
        return BuildWavFromRecordedAudio(
            new RecordedAudioSnapshot([.. chunks], chunks.Sum(chunk => chunk.Length), session.CaptureSampleRate)
        );
    }

    /// <summary>Frees the audio of a stopped capture, unless a newer one already replaced it.</summary>
    internal void ReleaseCapturedAudio(AudioCaptureSession session)
    {
        lock (_sampleLock)
        {
            if (!ReferenceEquals(_sampleChunksOwner, session))
            {
                return;
            }

            _sampleChunks.Clear();
            _sampleCount = 0;
            _sampleChunksOwner = null;
        }
    }

    internal byte[]? GetCurrentBuffer(AudioCaptureSession session)
    {
        lock (_captureLock)
        {
            if (!ReferenceEquals(_activeCaptureSession, session))
            {
                return null;
            }

            var snapshot = SnapshotRecordedAudio();
            return snapshot.SampleCount == 0 ? null : BuildWavFromRecordedAudio(snapshot);
        }
    }

    /// <summary>Starts the microphone level preview; false when it could not start.</summary>
    /// <param name="deviceTableIsFresh">
    ///     Skips the device-table refresh that follow-default mode does first, when PortAudio has just
    ///     been initialized.
    /// </param>
    public bool StartPreview(bool deviceTableIsFresh = false)
    {
        lock (_captureLock)
        {
            return StartPreviewLocked(deviceTableIsFresh) == PreviewStartResult.Started;
        }
    }

    private enum PreviewStartResult
    {
        Started,
        Unavailable,
        NoDevice,
        Failed,
    }

    private PreviewStartResult StartPreviewLocked(bool deviceTableIsFresh = false)
    {
        if (
            Volatile.Read(ref _disposed) == 1
            || _activeCaptureSession is not null
            || IsPreviewing
        )
        {
            return PreviewStartResult.Unavailable;
        }

        try
        {
            if (!EnsureInputStreamStarted(deviceTableIsFresh))
            {
                return PreviewStartResult.NoDevice;
            }

            Volatile.Write(ref _isPreviewing, 1);
            PublishLevelGenerationLocked(
                acceptsFrameUpdates: true,
                captureSession: null
            );
            return PreviewStartResult.Started;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[AudioRecordingService] Failed to start preview: {ex.Message}");
            _errorLog?.AddEntry(
                $"Microphone preview could not start: {ex.Message}",
                ErrorCategory.Recording
            );
            Volatile.Write(ref _isPreviewing, 0);
            if (_activeCaptureSession is null)
            {
                StopAndDisposeInputStream();
            }

            return PreviewStartResult.Failed;
        }
    }

    /// <summary>
    ///     Starts a microphone test over the preview stream, opening the preview first when
    ///     it is not running. Refused while dictation owns or has reserved the capture.
    /// </summary>
    internal MicrophoneTest? TryStartMicrophoneTest(out MicrophoneTestStartFailure failure)
    {
        LevelDeliveryGeneration? closedPreview = null;
        try
        {
            lock (_captureLock)
            {
                if (_activeCaptureSession is not null || _captureReservation is not null)
                {
                    failure = MicrophoneTestStartFailure.Busy;
                    return null;
                }

                EndMicrophoneTestLocked(MicrophoneTestEnd.StoppedByUser);

                // Always reopen: a stream stalled by an unplug or suspend reports no failure,
                // and the follow-default device table refreshes only while no stream is open.
                if (IsPreviewing)
                {
                    Volatile.Write(ref _isPreviewing, 0);
                    StopAndDisposeInputStream();
                    closedPreview = PublishLevelGenerationLocked(
                        acceptsFrameUpdates: false,
                        captureSession: null
                    );
                }

                var started = StartPreviewLocked();
                if (started != PreviewStartResult.Started)
                {
                    failure = started == PreviewStartResult.NoDevice
                        ? MicrophoneTestStartFailure.NoDevice
                        : MicrophoneTestStartFailure.OpenFailed;
                    return null;
                }

                closedPreview = null;
                var test = new MicrophoneTest(
                    TryGetOpenDeviceName(),
                    SpeechEnergyThreshold,
                    _timeProvider
                );
                Volatile.Write(ref _microphoneTest, test);
                failure = MicrophoneTestStartFailure.None;
                return test;
            }
        }
        finally
        {
            // A failed reopen leaves the meter on the closed preview; zero it like StopPreview.
            if (closedPreview is not null)
            {
                UpdateLevel(closedPreview, 0f, allowClosingGeneration: true);
            }
        }
    }

    internal void StopMicrophoneTest(MicrophoneTest test, MicrophoneTestEnd reason)
    {
        lock (_captureLock)
        {
            test.Stop(reason);
            if (ReferenceEquals(_microphoneTest, test))
            {
                Volatile.Write(ref _microphoneTest, null);
            }
        }
    }

    private void EndMicrophoneTestLocked(MicrophoneTestEnd reason)
    {
        var test = _microphoneTest;
        if (test is null)
        {
            return;
        }

        Volatile.Write(ref _microphoneTest, null);
        test.Stop(reason);
    }

    private string? TryGetOpenDeviceName()
    {
        try
        {
            var index = _openStreamDeviceIndex;
            return index is null
                ? null
                : _inputDeviceListProvider().FirstOrDefault(device => device.Index == index)?.Name;
        }
        catch
        {
            return null;
        }
    }

    public void StopPreview()
    {
        LevelDeliveryGeneration stoppedPreviewGeneration;

        lock (_captureLock)
        {
            EndMicrophoneTestLocked(MicrophoneTestEnd.PreviewStopped);
            if (!IsPreviewing)
            {
                return;
            }

            Volatile.Write(ref _isPreviewing, 0);
            if (_activeCaptureSession is null)
            {
                StopAndDisposeInputStream();
            }

            var activeCaptureSession = _activeCaptureSession;
            var currentLevelGeneration = Volatile.Read(ref _levelDeliveryGeneration);
            stoppedPreviewGeneration = PublishLevelGenerationLocked(
                acceptsFrameUpdates: activeCaptureSession is not null
                    && currentLevelGeneration.AcceptsFrameUpdates
                    && ReferenceEquals(
                        currentLevelGeneration.CaptureSession,
                        activeCaptureSession
                    ),
                activeCaptureSession
            );
        }

        // Only zero the meter when nothing is still feeding it. A recording that outlives the
        // preview keeps publishing its own levels, and a 0 here would blank the meter mid-take.
        if (!stoppedPreviewGeneration.AcceptsFrameUpdates)
        {
            UpdateLevel(stoppedPreviewGeneration, 0f, allowClosingGeneration: true);
        }
    }

    public AudioInputDevice? ResolveConfiguredDevice(int? preferredIndex, string? preferredDeviceId) =>
        ResolveConfiguredDevice(_inputDeviceListProvider(), preferredIndex, preferredDeviceId);

    internal static AudioInputDevice? ResolveConfiguredDevice(
        IReadOnlyList<AudioInputDevice> devices,
        int? preferredIndex,
        string? preferredDeviceId
    )
    {
        // Follow-default sentinel: ignore any pinned index/id and take the current
        // default, so a user who once pinned a device can opt back into auto-follow.
        if (IsFollowSystemDefault(preferredDeviceId))
        {
            return ResolveSystemDefault(devices);
        }

        // ReSharper disable once InvertIf -- keeps the ladder ordered most-specific-first
        // (sentinel, then pinned id, then fallback); inverting would strand the fallback mid-method.
        if (!string.IsNullOrWhiteSpace(preferredDeviceId))
        {
            var matches = devices
                .Where(d => string.Equals(d.PersistentId, preferredDeviceId, StringComparison.Ordinal))
                .Take(2)
                .ToArray();
            return matches.Length == 1 ? matches[0] : null;
        }

        // A pinned index that survived the id lookup above is a device that no longer exists;
        // fall back to the system default only when nothing was pinned at all.
        return preferredIndex.HasValue ? null : ResolveSystemDefault(devices);
    }

    internal static bool IsFollowSystemDefault(string? deviceId) =>
        string.Equals(
            deviceId,
            AppSettings.FollowSystemDefaultMicrophoneId,
            StringComparison.Ordinal
        );

    /// <summary>
    ///     Synthetic "Automatic (follow system default)" entry for the device
    ///     dropdown. Its <see cref="AudioInputDevice.PersistentId" /> is the
    ///     follow-default sentinel and its <see cref="AudioInputDevice.Index" /> is
    ///     -1 (never a real PortAudio index). Selecting it persists the sentinel;
    ///     capture then follows the current OS default.
    /// </summary>
    public static AudioInputDevice CreateFollowSystemDefaultOption(string displayName) =>
        new(-1, displayName, 0, false, AppSettings.FollowSystemDefaultMicrophoneId);

    private static AudioInputDevice? ResolveSystemDefault(IReadOnlyList<AudioInputDevice> devices)
    {
        return devices.FirstOrDefault(d => d.IsDefault) ?? (devices.Count > 0 ? devices[0] : null);
    }

    // Per-chunk AGC for "whisper mode": boosts quiet speech for noise-gated
    // models. Gain capped at 20× to avoid amplifying silence; samples clamped
    // to [-1, 1] to prevent clipping.
    internal static float[] ApplyWhisperModeGain(float[] samples, bool whisperModeEnabled)
    {
        if (!whisperModeEnabled || samples.Length == 0)
        {
            return samples;
        }

        var rms = ComputeRmsLevel(samples);
        if (rms <= 0.0001f)
        {
            return samples;
        }

        var gain = Math.Clamp(AgcTargetRms / rms, AgcMinGain, AgcMaxGain);
        if (gain <= 1f)
        {
            return samples;
        }

        var adjusted = new float[samples.Length];
        for (var i = 0; i < samples.Length; i++)
        {
            adjusted[i] = Math.Clamp(samples[i] * gain, -1f, 1f);
        }

        return adjusted;
    }

    internal static float ComputeRmsLevel(float[] samples)
    {
        if (samples.Length == 0)
        {
            return 0f;
        }

        double sumSquares = 0;
        // ReSharper disable once LoopCanBeConvertedToQuery -- hot RMS path; the explicit loop avoids LINQ iterator/delegate overhead per audio frame.
        // ReSharper disable once ForCanBeConvertedToForeach -- hot RMS path; keep the explicit indexed loop deliberately, consistent with the query suppression above.
        for (var i = 0; i < samples.Length; i++)
        {
            sumSquares += samples[i] * samples[i];
        }

        return (float)Math.Sqrt(sumSquares / samples.Length);
    }

    // The snapshot path deliberately uses the streaming implementation too, so
    // frame boundaries cannot change its filtering, phase, or rounded output length.
    internal static float[] ResampleToSampleRate(
        float[] samples,
        int sourceSampleRate,
        int targetSampleRate
    )
    {
        if (samples.Length == 0 || sourceSampleRate <= 0 || sourceSampleRate == targetSampleRate)
        {
            return samples;
        }

        // Feed the snapshot through the shared converter in bounded blocks so its
        // internal history is trimmed as it goes instead of holding a second copy of
        // the whole recording (this path runs on every 3-second preview poll). The
        // output is identical to a one-shot append by the converter's
        // streaming==batch contract, which the equivalence tests pin.
        const int blockSize = 8192;
        var expectedLength = (int)Math.Max(
            1L,
            (long)Math.Round(samples.Length * (double)targetSampleRate / sourceSampleRate)
        );
        var output = new List<float>(expectedLength);
        var converter = new StreamingSampleRateConverter(targetSampleRate);
        for (var offset = 0; offset < samples.Length; offset += blockSize)
        {
            var length = Math.Min(blockSize, samples.Length - offset);
            var block = new float[length];
            Array.Copy(samples, offset, block, 0, length);
            output.AddRange(converter.Append(block, sourceSampleRate));
        }

        output.AddRange(converter.Complete());
        return [.. output];
    }

    internal StreamCallbackResult ProcessAudioBufferForTest(
        float[] frame,
        Action? afterCallbackContextCaptured = null
    )
    {
        var handle = GCHandle.Alloc(frame, GCHandleType.Pinned);
        try
        {
            var callbackContext = CaptureCurrentCallbackContext();
            afterCallbackContextCaptured?.Invoke();
            return ProcessAudioBuffer(
                handle.AddrOfPinnedObject(),
                (uint)frame.Length,
                callbackContext
            );
        }
        finally
        {
            handle.Free();
        }
    }

    internal static short ToPcm16(float sample)
    {
        var clamped = Math.Clamp(sample, -1f, 1f);
        return (short)(clamped * short.MaxValue);
    }

    public event EventHandler<float>? LevelChanged;

    private StreamCallbackResult InputAudioCallback(
        IntPtr input,
        IntPtr output,
        uint frameCount,
        ref StreamCallbackTimeInfo timeInfo,
        StreamCallbackFlags statusFlags,
        IntPtr userData
    )
    {
        return ProcessAudioBuffer(input, frameCount, CaptureCurrentCallbackContext());
    }

    private StreamCallbackResult ProcessAudioBuffer(
        IntPtr input,
        uint frameCount,
        CaptureCallbackContext callbackContext
    )
    {
        if (input == IntPtr.Zero || frameCount == 0)
        {
            return StreamCallbackResult.Continue;
        }

        var buffer = new float[frameCount];
        Marshal.Copy(input, buffer, 0, (int)frameCount);

        var processedBuffer = ApplyWhisperModeGain(
            buffer,
            callbackContext.CaptureSession is not null
                && Volatile.Read(ref _whisperModeEnabled) == 1
        );
        var rms = ComputeRmsLevel(processedBuffer);
        UpdateLevel(callbackContext.LevelGeneration, rms, allowClosingGeneration: false);

        if (callbackContext.CaptureSession is not { } captureSession)
        {
            // A generation that stopped accepting frames belongs to a stream being replaced.
            if (
                callbackContext.LevelGeneration.AcceptsFrameUpdates
                && Volatile.Read(ref _microphoneTest) is { } test
            )
            {
                test.Observe(buffer, rms);
            }

            return StreamCallbackResult.Continue;
        }

        lock (_sampleLock)
        {
            // Re-check the token here: a callback from a stopped preview-backed
            // recording can still land after a later owner reset the buffer.
            if (!ReferenceEquals(Volatile.Read(ref _activeCaptureSession), captureSession))
            {
                return StreamCallbackResult.Continue;
            }

            if (_sampleCount == 0)
            {
                captureSession.MarkFirstFrame(_timeProvider.GetTimestamp());
            }

            _sampleChunks.Add(processedBuffer);
            _sampleCount += processedBuffer.Length;
        }

        var subscription = Volatile.Read(ref _liveFrameSink);
        if (
            subscription is null
            || !ReferenceEquals(subscription.Session, captureSession)
        )
        {
            return StreamCallbackResult.Continue;
        }

        try
        {
            subscription.Sink(processedBuffer);
        }
        catch (Exception ex)
        {
            // Deliberate catch-all: crashing the PortAudio realtime thread
            // is worse. CAS detach avoids clobbering a newer sink installed
            // by a concurrent stop/start.
            Trace.WriteLine(
                $"[AudioRecordingService] LiveFrameSink threw, detaching: {ex.Message}"
            );
            Interlocked.CompareExchange(ref _liveFrameSink, null, subscription);
        }

        return StreamCallbackResult.Continue;
    }

    // Seqlock-style read: re-reading _levelDeliveryGeneration after the session proves the two
    // came from the same publication under _captureLock, rather than straddling one. This holds
    // only because every session change publishes a matching generation — keep that invariant.
    private CaptureCallbackContext CaptureCurrentCallbackContext()
    {
        while (true)
        {
            var levelGeneration = Volatile.Read(ref _levelDeliveryGeneration);
            var captureSession = Volatile.Read(ref _activeCaptureSession);
            if (ReferenceEquals(levelGeneration, Volatile.Read(ref _levelDeliveryGeneration)))
            {
                return new CaptureCallbackContext(captureSession, levelGeneration);
            }
        }
    }

    private void UpdateLevel(
        LevelDeliveryGeneration generation,
        float level,
        bool allowClosingGeneration
    )
    {
        if (
            (!generation.AcceptsFrameUpdates && !allowClosingGeneration)
            || !ReferenceEquals(Volatile.Read(ref _levelDeliveryGeneration), generation)
        )
        {
            return;
        }

        Volatile.Write(ref generation._currentRmsLevel, level);

        var nowTimestamp = _timeProvider.GetTimestamp();
        if (!ShouldPostLevelUpdate(generation, nowTimestamp))
        {
            return;
        }

        _postToUiThread(() =>
        {
            if (!ReferenceEquals(Volatile.Read(ref _levelDeliveryGeneration), generation))
            {
                return;
            }

            try
            {
                LevelChanged?.Invoke(this, level);
            }
            catch
            {
                /* ignore */
            }
        });
    }

    private bool ShouldPostLevelUpdate(
        LevelDeliveryGeneration generation,
        long nowTimestamp
    )
    {
        // All levels share the same ~15 Hz (66 ms) admission window. Keeping the
        // timestamp on the generation makes its first update eligible and prevents
        // an old preview/recording from throttling its replacement.
        while (true)
        {
            var lastTimestamp = Interlocked.Read(ref generation._lastAdmittedTimestamp);
            if (
                lastTimestamp != long.MinValue
                && _timeProvider.GetElapsedTime(lastTimestamp, nowTimestamp)
                    < s_levelPostInterval
            )
            {
                return false;
            }

            if (
                Interlocked.CompareExchange(
                    ref generation._lastAdmittedTimestamp,
                    nowTimestamp,
                    lastTimestamp
                ) == lastTimestamp
            )
            {
                return true;
            }
        }
    }

    private LevelDeliveryGeneration PublishLevelGenerationLocked(
        bool acceptsFrameUpdates,
        AudioCaptureSession? captureSession
    )
    {
        var generation = new LevelDeliveryGeneration(
            ++_levelDeliveryGenerationId,
            acceptsFrameUpdates,
            captureSession
        );
        Volatile.Write(ref _levelDeliveryGeneration, generation);
        return generation;
    }

    private int? ResolveSelectedDeviceIndex()
    {
        // Called with _captureLock held. Read the selected index once so
        // resolve/compare/rebuild sees one consistent device snapshot.

        // In follow-default mode re-resolve the current OS default from the device
        // list and remember its stable id, so a later default change is detectable.
        // NOTE: the provider reads PortAudio's CACHED table, so callers needing the
        // freshest default refresh it first (EnsureInputStreamStarted and
        // CheckForDefaultDeviceChange both call RefreshPortAudioDeviceTable ahead of this).
        if (_followSystemDefault)
        {
            var preferred = ResolveSystemDefault(_inputDeviceListProvider());
            if (preferred is not null)
            {
                _activeDeviceId = preferred.PersistentId;
                return preferred.Index;
            }
        }

        var deviceIndex = _selectedDeviceIndex ?? _defaultInputDeviceIndexProvider();
        if (deviceIndex != PortAudio.NoDevice)
        {
            _activeDeviceId ??= TryGetStableDeviceId(deviceIndex);
            return deviceIndex;
        }

        Trace.WriteLine("[AudioRecordingService] No default input device.");
        return null;
    }

    private bool EnsureInputStreamStarted(bool deviceTableIsFresh = false)
    {
        deviceTableIsFresh |= _portAudio?.InitializeForCapture() == true;

        // In follow-default mode, cycle PortAudio's cached device table BEFORE resolving
        // so recording starts on the CURRENT OS default rather than whatever default was
        // captured at the last Pa_Initialize. Without this a default change that happened
        // while the app was idle (no watcher event, or pactl unavailable) would leave a new
        // recording bound to the STALE default. Safe here: _captureLock is held and the
        // refresh no-ops while any stream is open or a recording is live.
        if (_followSystemDefault && !deviceTableIsFresh)
        {
            RefreshPortAudioDeviceTable();
        }

        // Resolve before considering reuse: a preview stream is reusable only
        // when it was opened for this exact requested/default device index.
        var deviceIndex = ResolveSelectedDeviceIndex();
        if (deviceIndex is not null && _openStreamDeviceIndex == deviceIndex)
        {
            return true;
        }

        var replacingPreviewStream = IsPreviewing && _openStreamDeviceIndex is not null;
        try
        {
            StopAndDisposeInputStream();

            if (deviceIndex is null)
            {
                if (replacingPreviewStream)
                {
                    Volatile.Write(ref _isPreviewing, 0);
                }

                return false;
            }

            // CaptureSampleRate is committed only after Start() succeeds; publish
            // the owning device only after the opener returns successfully.
            _openInputStream(deviceIndex.Value);
            _openStreamDeviceIndex = deviceIndex.Value;
            return true;
        }
        catch
        {
            // The old preview no longer owns a live stream. Do not let a failed
            // replacement leave the service logically previewing disposed input.
            if (replacingPreviewStream)
            {
                Volatile.Write(ref _isPreviewing, 0);
            }

            throw;
        }
    }

    private void StopAndDisposeInputStream()
    {
        if (_openStreamDeviceIndex is null && _stream is null)
        {
            return;
        }

        try
        {
            _stopAndDisposeInputStreamCore();
        }
        finally
        {
            // Keep the physical stream and its concrete device owner synchronized,
            // even when best-effort native teardown throws.
            _stream = null;
            _openStreamDeviceIndex = null;
        }
    }

    private void StopAndDisposeInputStreamCore()
    {
        try
        {
            // Abort, not Stop: Pa_StopStream can block forever under _captureLock once the
            // device is gone. StopRecordingAsync already drained the tail.
            _stream?.Abort();
        }
        catch
        {
            /* best effort */
        }

        _stream?.Dispose();
    }

    private void OpenInputStream(int deviceIndex)
    {
        // The constructor can accept rates that the device rejects at Start(),
        // so assign the physical stream only after CreateInputStream has started it.
        _stream = CreateInputStream(deviceIndex, InputAudioCallback);
    }

    private static string GetStableDeviceId(string deviceName, int maxInputChannels)
    {
        return $"{deviceName}|{maxInputChannels}";
    }

    private static string? TryGetStableDeviceId(int deviceIndex)
    {
        try
        {
            if (deviceIndex < 0 || deviceIndex >= PortAudio.DeviceCount)
            {
                return null;
            }

            var info = PortAudio.GetDeviceInfo(deviceIndex);
            return GetStableDeviceId(info.name, info.maxInputChannels);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    ///     Re-resolve the current OS default input device and, in follow-default mode,
    ///     migrate the capture to it when it has changed. IN-FLIGHT-SAFE: the live capture
    ///     stream is NEVER torn down while a recording is in progress — the migration is
    ///     deferred and replayed from <see cref="StopRecording" /> once the WAV has been
    ///     materialized.
    /// </summary>
    /// <remarks>
    ///     Decisions are made on the stable <c>PersistentId</c> ("name|channels"), not the
    ///     PortAudio index, because PipeWire/PulseAudio reorder and re-index devices freely.
    ///     At runtime this is triggered from a background thread by the injected
    ///     <see cref="IDefaultDeviceChangeWatcher" />; with no watcher (or no pactl) nothing
    ///     calls it and behavior falls back to lazy re-resolve at the next capture start.
    ///     The whole refresh→resolve→migrate sequence runs under <c>_captureLock</c>, so it
    ///     can never race a start/stop that is opening or disposing the stream.
    /// </remarks>
    public void CheckForDefaultDeviceChange()
    {
        lock (_captureLock)
        {
            if (Volatile.Read(ref _disposed) == 1 || !_followSystemDefault)
            {
                return;
            }

            // A live preview pins PortAudio's stale table, so close it for the refresh and
            // reopen it afterwards on whatever device is the default now.
            var previewClosed = TryClosePreviewForDeviceTableRefresh();
            try
            {
                CheckForDefaultDeviceChangeLocked();
            }
            finally
            {
                if (previewClosed && IsPreviewing && _openStreamDeviceIndex is null)
                {
                    ReopenPreviewLocked();
                }
            }
        }
    }

    private void CheckForDefaultDeviceChangeLocked()
    {
        // Refresh PortAudio's cached table so the provider reports the NEW default.
        // Returns false while a stream is live / recording — the reading is then STALE
        // and must not be treated as authoritative when clearing a pending migration.
        bool deviceTableFresh;
        try
        {
            deviceTableFresh = RefreshPortAudioDeviceTable();
        }
        catch (SoundServiceNotRespondingException ex)
        {
            Trace.WriteLine($"[AudioRecordingService] Default-device check skipped: {ex.Message}");
            return;
        }

        AudioInputDevice? preferred;
        try
        {
            preferred = ResolveSystemDefault(_inputDeviceListProvider());
        }
        catch (Exception ex)
        {
            Trace.WriteLine(
                $"[AudioRecordingService] Default-device re-resolve failed, keeping current: {ex.Message}"
            );
            return;
        }

        if (preferred is null)
        {
            // No devices right now (all unplugged); keep what we have and retry on the
            // next check rather than tearing down a possibly-live stream.
            return;
        }

        if (string.Equals(_activeDeviceId, preferred.PersistentId, StringComparison.Ordinal))
        {
            // Only clear a pending defer when this reading is TRUSTWORTHY. If the refresh
            // was skipped, the table still reports the OLD default — which of course equals
            // the device we are recording on — so "already on default" is an artifact of the
            // stale table, not proof the pending migration is moot. Clearing it would drop a
            // real deferred migration that StopRecording is relying on replaying.
            if (deviceTableFresh)
            {
                _preferredDeviceMigrationPending = false;
            }
            else if (Volatile.Read(ref _isRecording) == 1 || _activeCaptureSession is not null)
            {
                // The change may be hidden by the stale table; StopRecording rechecks once
                // the stream can be released.
                _preferredDeviceMigrationPending = true;
            }

            return;
        }

        // Never tear down an in-flight recording to migrate. Defer and let StopRecording
        // re-invoke this once the buffer is finalized.
        if (Volatile.Read(ref _isRecording) == 1 || _activeCaptureSession is not null)
        {
            _preferredDeviceMigrationPending = true;
            Trace.WriteLine(
                "[AudioRecordingService] Default device changed while recording; migration deferred."
            );
            return;
        }

        _preferredDeviceMigrationPending = false;
        MigrateActiveCaptureToDevice(preferred);
    }

    // Swap the capture to the preferred device. Called with _captureLock held and with a
    // recording guaranteed not to be in flight, so only an idle service or a live preview
    // is affected. A no-op when no stream is open — the next EnsureInputStreamStarted picks
    // up the new default via ResolveSelectedDeviceIndex.
    private void MigrateActiveCaptureToDevice(AudioInputDevice preferred)
    {
        var wasPreviewing = IsPreviewing;
        _selectedDeviceIndex = preferred.Index;
        _activeDeviceId = preferred.PersistentId;

        // A preview closed for the device-table refresh still needs reopening here.
        if (!wasPreviewing && _openStreamDeviceIndex is null && _stream is null)
        {
            // Idle: the new default is applied lazily on the next capture start.
            return;
        }

        EndMicrophoneTestLocked(MicrophoneTestEnd.DeviceChanged);

        PublishLevelGenerationLocked(
            acceptsFrameUpdates: false,
            captureSession: null
        );
        StopAndDisposeInputStream();

        if (wasPreviewing)
        {
            ReopenPreviewLocked();
        }
    }

    // Frees a preview-only stream so RefreshPortAudioDeviceTable can cycle PortAudio.
    private bool TryClosePreviewForDeviceTableRefresh()
    {
        if (
            !IsPreviewing
            || IsRecording
            || _activeCaptureSession is not null
            || _captureReservation is not null
            || (_openStreamDeviceIndex is null && _stream is null)
        )
        {
            return false;
        }

        PublishLevelGenerationLocked(
            acceptsFrameUpdates: false,
            captureSession: null
        );
        StopAndDisposeInputStream();
        return true;
    }

    private void ReopenPreviewLocked()
    {
        try
        {
            if (EnsureInputStreamStarted())
            {
                PublishLevelGenerationLocked(
                    acceptsFrameUpdates: true,
                    captureSession: null
                );
                return;
            }

            Trace.WriteLine(
                "[AudioRecordingService] Preview stream could not reopen on the default device."
            );
        }
        catch (Exception ex)
        {
            Trace.WriteLine(
                $"[AudioRecordingService] Failed to reopen preview on the default device: {ex.Message}"
            );
            StopAndDisposeInputStream();
        }

        // Callers publish the closing generation first; zero the meter through it like StopPreview.
        UpdateLevel(Volatile.Read(ref _levelDeliveryGeneration), 0f, allowClosingGeneration: true);
        EndMicrophoneTestLocked(MicrophoneTestEnd.PreviewStopped);
        Volatile.Write(ref _isPreviewing, 0);
    }

    // Refresh PortAudio's device table (snapshotted at Pa_Initialize; it does NOT observe
    // OS default changes until re-initialized) by cycling Terminate()+Initialize(). CRITICAL:
    // a no-op while any stream is live — re-initializing would invalidate the native handle
    // and could crash the realtime callback.
    //
    // Returns TRUE when the caller can trust the table afterward (cycled, or PortAudio was
    // never initialized so the next enumeration reads a fresh table). Returns FALSE ONLY when
    // the refresh was SKIPPED for a live stream, leaving the table stale.
    private bool RefreshPortAudioDeviceTable()
    {
        // Called with _captureLock held, so the stream state cannot change underneath.
        if (_stream is not null || _openStreamDeviceIndex is not null || IsRecording)
        {
            return false;
        }

        _portAudio?.RefreshForCapture();
        return true;
    }

    // Start/stop is idempotent via _watcherStarted so repeated FollowSystemDefault
    // assignments (App bootstrap + ViewModel selection) don't spawn duplicate processes.
    // Never throws: a watcher that cannot start degrades to lazy re-resolve.
    private void StartOrStopDeviceWatcher(bool follow)
    {
        if (_deviceWatcher is null || Volatile.Read(ref _disposed) == 1)
        {
            return;
        }

        if (follow)
        {
            if (Interlocked.Exchange(ref _watcherStarted, 1) == 1)
            {
                return;
            }

            try
            {
                _deviceWatcher.Start(CheckForDefaultDeviceChange);
            }
            catch (Exception ex)
            {
                Volatile.Write(ref _watcherStarted, 0);
                Trace.WriteLine(
                    $"[AudioRecordingService] Default-device watcher start failed: {ex.Message}"
                );
            }

            return;
        }

        if (Interlocked.Exchange(ref _watcherStarted, 0) == 0)
        {
            return;
        }

        try
        {
            _deviceWatcher.Stop();
        }
        catch (Exception ex)
        {
            Trace.WriteLine(
                $"[AudioRecordingService] Default-device watcher stop failed: {ex.Message}"
            );
        }
    }

    // ---- Test seams for the migration and level-delivery state machines ---
    // Exercised through the injected device enumerator with no real PortAudio stream:
    // _stream stays null (so MigrateActiveCaptureToDevice only updates the target
    // index/id) and RefreshPortAudioDeviceTable no-ops (PortAudio uninitialized).

    internal string? ActiveDeviceIdForTest
    {
        get
        {
            lock (_captureLock)
            {
                return _activeDeviceId;
            }
        }
    }

    internal bool MigrationPendingForTest
    {
        get
        {
            lock (_captureLock)
            {
                return _preferredDeviceMigrationPending;
            }
        }
    }

    internal bool CurrentLevelGenerationHasAdmittedUpdateForTest
    {
        get
        {
            var generation = Volatile.Read(ref _levelDeliveryGeneration);
            return Interlocked.Read(ref generation._lastAdmittedTimestamp) != long.MinValue;
        }
    }

    // Seed the device the (notional) capture is bound to, as if a stream had been opened.
    internal void SetActiveDeviceIdForTest(string? deviceId, int? deviceIndex)
    {
        lock (_captureLock)
        {
            _activeDeviceId = deviceId;
            _selectedDeviceIndex = deviceIndex;
        }
    }

    // Simulate an in-flight recording without a native stream, so the deferral path
    // in CheckForDefaultDeviceChange can be exercised.
    internal void SetRecordingForTest(bool recording)
    {
        Volatile.Write(ref _isRecording, recording ? 1 : 0);
    }

    // Seed the deferred-migration flag so the "pending survives a stale/skipped device-table
    // refresh" path can be exercised without reconstructing a full defer→recheck sequence.
    internal void SetMigrationPendingForTest(bool pending)
    {
        lock (_captureLock)
        {
            _preferredDeviceMigrationPending = pending;
        }
    }

    private PaStream CreateInputStream(int deviceIndex, PaStream.Callback callback)
    {
        var inputInfo = PortAudio.GetDeviceInfo(deviceIndex);
        var candidateRates = CandidateSampleRates(inputInfo.defaultSampleRate);
        Exception? lastError = null;

        foreach (var sampleRate in candidateRates)
        {
            PaStream? stream = null;
            try
            {
                stream = CreateInputStream(deviceIndex, inputInfo, sampleRate, callback);
                stream.Start();
                CaptureSampleRate = sampleRate;
                Trace.WriteLine(
                    $"[AudioRecordingService] Opened input stream: device={deviceIndex} ('{inputInfo.name}'), "
                    + $"negotiatedRate={sampleRate} Hz, deviceDefaultRate={inputInfo.defaultSampleRate} Hz, "
                    + $"resampleToTarget={(sampleRate != SampleRate ? "yes" : "no")}."
                );

                return stream;
            }
            catch (Exception ex)
            {
                lastError = ex;
                Trace.WriteLine(
                    $"[AudioRecordingService] Failed to open input stream at {sampleRate} Hz: {ex.Message}"
                );
                try { stream?.Dispose(); }
                catch
                {
                    /* best effort */
                }
            }
        }

        throw lastError
              ?? new InvalidOperationException(
                  "No compatible input sample rate was accepted by PortAudio."
              );
    }

    private static PaStream CreateInputStream(
        int deviceIndex,
        DeviceInfo inputInfo,
        int sampleRate,
        PaStream.Callback callback
    )
    {
        // Process-wide and read while a stream opens, so restore it for playback.
        SetAlsaPeriodCount(CapturePeriods);
        try
        {
            return new PaStream(
                BuildInputParameters(deviceIndex, inputInfo),
                null,
                sampleRate,
                FramesPerBuffer,
                StreamFlags.ClipOff,
                callback,
                IntPtr.Zero
            );
        }
        finally
        {
            SetAlsaPeriodCount(PortAudioDefaultPeriods);
        }
    }

    private static void SetAlsaPeriodCount(int periods)
    {
        try
        {
            _ = PaAlsa_SetNumPeriods(periods);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // Only affects how often audio arrives; opening the stream reports a real problem.
        }
    }

    [LibraryImport("portaudio")]
    private static partial int PaAlsa_SetNumPeriods(int numPeriods);

    internal static StreamParameters BuildInputParameters(int deviceIndex, DeviceInfo inputInfo)
    {
        return new StreamParameters
        {
            device = deviceIndex,
            channelCount = Channels,
            sampleFormat = SampleFormat.Float32,
            suggestedLatency = Math.Max(CaptureBufferSeconds, inputInfo.defaultLowInputLatency),
            hostApiSpecificStreamInfo = IntPtr.Zero,
        };
    }

    private static List<int> CandidateSampleRates(double defaultSampleRate)
    {
        // Try the device's native rate first to avoid PortAudio internal resampling;
        // fall through common rates in descending order. Captured audio is always
        // resampled to 16 kHz in software before transcription.
        var rates = new List<int>();
        AddRate((int)Math.Round(defaultSampleRate));
        AddRate(48000);
        AddRate(44100);
        AddRate(32000);
        AddRate(24000);
        AddRate(SampleRate);
        return rates;

        void AddRate(int rate)
        {
            if (rate > 0 && !rates.Contains(rate))
            {
                rates.Add(rate);
            }
        }
    }

    private static byte[] FloatSamplesToWav(float[] samples, int sampleRate)
    {
        return WriteWav(
            sampleRate,
            samples.Length,
            writer =>
            {
                foreach (var sample in samples)
                {
                    writer.Write(ToPcm16(sample));
                }
            }
        );
    }

    private RecordedAudioSnapshot SnapshotRecordedAudio()
    {
        lock (_sampleLock)
        {
            return new RecordedAudioSnapshot(
                _sampleChunks.ToArray(),
                _sampleCount,
                CaptureSampleRate
            );
        }
    }

    // Speech is clipped when the stream opens slowly, the first frame arrives late,
    // or the device delivers silence while it wakes (a Bluetooth profile switch).
    private void TraceStartLatency(AudioCaptureSession session, RecordedAudioSnapshot snapshot)
    {
        var streamReadyMs = _timeProvider
            .GetElapsedTime(session.StartRequestedTimestamp, session.StreamReadyTimestamp)
            .TotalMilliseconds;
        var firstFrame = session.FirstFrameTimestamp is { } firstFrameTimestamp
            ? $"{_timeProvider.GetElapsedTime(session.StartRequestedTimestamp, firstFrameTimestamp).TotalMilliseconds:F0} ms"
            : "none";

        var leadingSilentSamples = 0;
        foreach (var chunk in snapshot.Chunks)
        {
            var firstSound = Array.FindIndex(chunk, static sample => sample != 0f);
            if (firstSound >= 0)
            {
                leadingSilentSamples += firstSound;
                break;
            }

            leadingSilentSamples += chunk.Length;
        }

        var leadingSilenceMs = snapshot.CaptureSampleRate > 0
            ? leadingSilentSamples * 1000.0 / snapshot.CaptureSampleRate
            : 0;
        Trace.WriteLine(
            $"[AudioRecordingService] Capture start latency: session={session.DiagnosticId}, "
            + $"streamReady={streamReadyMs:F0} ms, firstFrame={firstFrame}, "
            + $"leadingSilence={leadingSilenceMs:F0} ms."
        );
    }

    private byte[] BuildWavFromRecordedAudio(RecordedAudioSnapshot snapshot)
    {
        _wavMaterializationObserver?.Invoke(_sampleLock.IsHeldByCurrentThread);

        var samples = new float[snapshot.SampleCount];
        var offset = 0;
        foreach (var chunk in snapshot.Chunks)
        {
            Array.Copy(chunk, 0, samples, offset, chunk.Length);
            offset += chunk.Length;
        }

        var outputSamples = ResampleToSampleRate(
            samples,
            snapshot.CaptureSampleRate,
            SampleRate
        );
        Trace.WriteLine(
            $"[AudioRecordingService] Finalized WAV: capturedSamples={samples.Length} @ {snapshot.CaptureSampleRate} Hz "
            + $"({samples.Length / (double)snapshot.CaptureSampleRate:F2}s real-time), "
            + $"outputSamples={outputSamples.Length} @ {SampleRate} Hz "
            + $"({outputSamples.Length / (double)SampleRate:F2}s tagged)."
        );
        return FloatSamplesToWav(outputSamples, SampleRate);
    }

    private static byte[] WriteWav(
        int sampleRate,
        int sampleCount,
        Action<BinaryWriter> writeSamples
    )
    {
        const short bitsPerSample = 16;
        const short channels = 1;
        var byteRate = sampleRate * channels * bitsPerSample / 8;
        const int blockAlign = channels * bitsPerSample / 8;
        var dataSize = sampleCount * 2;

        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write("RIFF"u8);
        w.Write(36 + dataSize);
        w.Write("WAVE"u8);
        w.Write("fmt "u8);
        w.Write(16); // fmt chunk size
        w.Write((short)1); // PCM
        w.Write(channels);
        w.Write(sampleRate);
        w.Write(byteRate);
        w.Write((short)blockAlign);
        w.Write(bitsPerSample);
        w.Write("data"u8);
        w.Write(dataSize);

        writeSamples(w);

        return ms.ToArray();
    }
}

public enum MicrophoneTestStartFailure
{
    None,
    Busy,
    NoDevice,
    OpenFailed,
}

/// <summary>Minimal descriptor for an audio input device the user can pick from.</summary>
public sealed record AudioInputDevice(
    int Index,
    string Name,
    int MaxInputChannels,
    bool IsDefault,
    string PersistentId
)
{
    // A collapsed ComboBox announces its selected item through ToString().
    public override string ToString() => Name;
}

/// <summary>
///     Device-enumeration seam for <see cref="AudioRecordingService" />. Abstracts the
///     PortAudio device table so the follow-default selection policy and the
///     migration-deferral state machine can be unit-tested without real hardware.
///     <see cref="GetDevices" /> must report which device is the current OS default
///     (via <see cref="AudioInputDevice.IsDefault" />).
///     <para>
///         PortAudio snapshots its device list at <c>Pa_Initialize</c> and does NOT observe
///         OS default changes until re-initialized, so a production implementation only
///         reflects a changed default after <see cref="AudioRecordingService" /> has cycled
///         the native library — which it does at the start of
///         <see cref="AudioRecordingService.CheckForDefaultDeviceChange" /> and only when no
///         stream is live.
///     </para>
/// </summary>
public interface IAudioDeviceEnumerator
{
    IReadOnlyList<AudioInputDevice> GetDevices();
}
