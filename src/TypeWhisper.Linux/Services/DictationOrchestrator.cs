using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services.ActiveWindow;
using TypeWhisper.Core.Services.SpokenFormatting;
using TypeWhisper.Core.Services;
using TypeWhisper.Linux.Models;
using TypeWhisper.Linux.Services.Hotkey.DeSetup;
using TypeWhisper.Linux.Services.Hotkey.Evdev;
using TypeWhisper.Linux.Services.SpokenCommand;
using TypeWhisper.Linux.Services.Telemetry;
using TypeWhisper.Linux.Services.Vocabulary;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Linux.Services;

/// <summary>
///     Immutable snapshot of the per-recording context captured at stop time.
///     Passed to the post-stop pipeline so it reads a stable view even if a new
///     dictation has already started and overwritten the instance-level fields.
/// </summary>
internal sealed record RecordingContext(
    int SessionId,
    DateTime RecordingStart,
    string? AppProcess,
    string? AppTitle,
    string? AppUrl,
    string? WindowId,
    Profile? Profile,
    string RecoveredPartialPreview,
    string? StreamingFinalText,
    bool StreamingFaulted,
    string? StreamingProviderId,
    string? StreamingModelId,
    LanguageSelection StreamingLanguageSelection,
    IReadOnlyList<string> StreamingLanguageHints,
    CancellationToken CancelToken
)
{
    // Only the final dictionary pass of this recording can supply learning evidence.
    public DictionaryCorrectionTrace? CorrectionTrace { get; set; }
    public string? ScreenContext { get; init; }
    public string? ClipboardContext { get; init; }

    /// <summary>Shared across <c>with</c> copies, so cleanup can mark the references as sent.</summary>
    public ReferenceContextUse ReferenceContextUse { get; } = new();

    /// <summary>Shared across <c>with</c> copies, so cleanup can report a fallback to Light.</summary>
    public CleanupFallback CleanupFallback { get; } = new();

    /// <summary>Shared across <c>with</c> copies: what plugins said through <see cref="PostProcessingContext.ReportFailure" />.</summary>
    public ConcurrentQueue<string> ReportedFailures { get; } = new();
    public LockedFocusTarget? LockedFocusField { get; init; }

    /// <summary>The window focused at recording start, used to catch a focus move when there is no xdotool <see cref="WindowId" />.</summary>
    public ActiveWindowSnapshot? TargetWindow { get; init; }

    /// <summary>Wayland can't activate an XWayland <see cref="WindowId" />, so focus is checked through <see cref="TargetWindow" /> there.</summary>
    public bool IsWaylandSession { get; init; }

    /// <summary>The AT-SPI field focused at recording start, used to catch a focus move to another field of the same window.</summary>
    public AtSpiElementRef? TargetField { get; init; }

    /// <summary>What a cancel hits. Null for runs that are not a live dictation.</summary>
    public CancellableDictation? Dictation { get; init; }

    public OverlayPresentationToken? OverlayToken { get; init; }
    public string? TranscriptionTaskUsed { get; init; }
    public string? StreamingDetectedLanguage { get; init; }

    /// <summary>The engine chose between several languages and did not report which one it heard.</summary>
    public bool SpokenLanguageUnknown { get; init; }

    /// <summary>
    ///     Per-run sink for the LLM calls, which History summarizes into the provider, model and
    ///     LLM time. Null when history saving is off, so the pipeline records nothing.
    /// </summary>
    public LlmCallCapture? Capture { get; init; }

    /// <summary>Whether the prompts and replies in <see cref="Capture" /> are saved with the entry (the provenance setting).</summary>
    public bool PersistLlmCalls { get; init; }

    /// <summary>The <see cref="Stopwatch" /> timestamp of the recording's end, which the transcription time counts from.</summary>
    public long RecordingEndedTimestamp { get; init; }

    /// <summary>How long speech-to-text took after the recording stopped, set once transcription succeeds.</summary>
    public double? TranscriptionSeconds { get; init; }
    public LiveCleanupDraft? LiveCleanup { get; init; }

    /// <summary>Keeps a run that is not a live dictation (text API) out of the Dictation status.</summary>
    public bool SuppressStatus { get; init; }
}

internal enum ToggleGateCloseOutcome
{
    Unknown,
    Idle,
    TimedOut,
}

public sealed partial class DictationOrchestrator : IDisposable
{
    // Treat a second toggle within this gap as spurious, not intentional: covers
    // (1) key autorepeat and (2) in-app hook + desktop gsettings shortcut both
    // firing for the same press (~0.1s apart). 350ms is above both but below a
    // deliberate tap-tap.
    private static readonly TimeSpan s_toggleDebounce = TimeSpan.FromMilliseconds(350);

    // Bound the wait for the toggle gate during session-loss teardown so a stuck start/stop can't
    // hang the lock handler; long enough to outlast a normal StartAsync's synchronous setup.
    private static readonly TimeSpan s_sessionLossGateTimeout = TimeSpan.FromSeconds(5);

    // Shutdown's wait for the one pactl/playerctl command an in-flight duck or pause is still
    // running. The runner kills it at 1.5 s and reaps it within 0.5 s more. Waited once per service.
    internal static readonly TimeSpan s_systemAudioSettleTimeout = TimeSpan.FromSeconds(2.5);

    // Hard cap on each captured reference-context source (screen / clipboard). Keeps token
    // cost small; the injection-safe framing re-caps at the same size in PromptProcessingService.
    private const int ReferenceContextMaxChars = 2500;

    // Budget for the clipboard read so a slow/hung clipboard owner can't stall the capture
    // (the read is killed on timeout). Mirrors the screen harvest's ~1 s wall-clock budget.
    private static readonly TimeSpan s_clipboardContextBudget = TimeSpan.FromMilliseconds(1000);

    // A slow accessibility provider must not hold up the paste; past this the plain trailing space is used.
    private static readonly TimeSpan s_insertionContextReadLimit = TimeSpan.FromMilliseconds(500);

    private static readonly TimeSpan s_focusTrackingPollInterval = TimeSpan.FromMilliseconds(20);

    private readonly ActiveWindowService _activeWindow;
    private readonly TargetAppSwitcher _targetApps;
    private readonly ActionPluginExecutionHost _actionPluginExecutionHost;
    private readonly AudioRecordingService _audio;
    private readonly IAudioDuckingService _audioDucking;
    private readonly LlmCleanupService _cleanup;
    private readonly Lock _liveCleanupLock = new();
    private LiveCleanupDraft? _liveCleanupDraft;
    private int _liveCleanupSessionVersion;
    private readonly SystemCommandAvailabilityService _commands;
    private readonly IDictionaryService _dictionary;
    private readonly IErrorLogService _errorLog;
    private readonly IDetectionFailureTracker _failureTracker;
    private readonly IHistoryService _history;
    private readonly IUsageStatisticsService? _usageStatistics;
    private readonly IDiagnosticsReporter? _diagnostics;
    private readonly DictationTelemetryTracker _telemetry;
    private readonly HotkeyService _hotkey;
    private readonly IdeFileReferenceService _ideFileReferences;
    private readonly DictationInFlightSessionTracker _inFlightTracker = new();
    private readonly DictationInsertionOrderGate _insertionOrder = new();
    private readonly IMediaPauseService _mediaPause;
    private readonly MemoryService _memory;
    private readonly ModelManagerService _models;
    private readonly OverlayCoordinator _overlayCoordinator;
    private readonly Lock _overlayStateLock = new();
    private readonly StreamingTranscriptState _partialTranscriptState = new();
    private readonly IPostProcessingPipeline _pipeline;
    private readonly SpokenFormattingStrategyResolver _spokenFormattingResolver;
    private readonly SpokenFormattingService _spokenFormatting;
    private readonly IProfileService _profiles;
    private readonly IPromptActionService _promptActions;
    private readonly PromptProcessingService _promptProcessing;
    private readonly RecentTranscriptionsService _recentTranscriptions;
    private readonly Lock _recordingSessionLock = new();
    private readonly ISessionActivityMonitor _sessionActivityMonitor;
    private readonly SessionAudioFileService _sessionAudioFiles;
    private readonly ISettingsService _settings;
    private readonly ISnippetService _snippets;
    private readonly SoundFeedbackService _soundFeedback;
    private readonly SpeechFeedbackService _speechFeedback;
    private readonly TargetAppCorrectionLearningService _targetAppLearning;
    private readonly TextInsertionService _textInsertion;

    // The debounce check-and-write must be atomic: two threads (hook + IPC) can
    // both read the stale timestamp and both pass the gap check. DateTime can't
    // be volatile, so a lock is required.
    private readonly Lock _toggleDebounceLock = new();
    private readonly DictationToggleGate _toggleGate = new();
    private readonly ITranslationService _translation;
    private readonly IVocabularyBoostingService _vocabularyBoosting;
    private readonly IVocabularyRescoringService _vocabularyRescoring;
    private AudioRecordingService.AudioCaptureSession? _audioCaptureSession;
    private readonly DictationCancellationTracker _cancellation;

    // The dictation being recorded; null once its stop has taken it over.
    private volatile CancellableDictation? _recordingDictation;

    // Guarded by itself. Two dictations stopped in quick succession can reach spoken-command
    // processing concurrently; a session-loss discard must cancel all of them so an older command
    // can never keep synthesizing selection-copy or streamed typing behind the lock screen.
    private readonly HashSet<CancellationTokenSource> _activeCommandCtsSet = [];
    private EventHandler? _cancelHandler;
    private EventHandler? _sessionActivityHandler;

    private volatile bool _disposed;
    private int _disposeStarted;
    private EventHandler<string>? _hookFailedHandler;
    private bool _initialized;
    private string? _lastPublishedPartialText;
    private DateTime _lastSpeechDetectedAtUtc;
    private DateTime _lastToggleUtc = DateTime.MinValue;
    private DictationOverlayState _overlayState = DictationOverlayState.Hidden;
    private OverlayPresentationToken _overlayToken;
    private CancellationTokenSource? _partialTranscriptionCts;
    private Task? _partialTranscriptionTask;
    private string? _recordingAppProcess;
    private string? _recordingAppTitle;
    private string? _recordingAppUrl;
    private string? _recordingClipboardContext;
    private string? _recordingScreenContext;
    private Profile? _recordingProfile;

    // Monotonically incremented when a start reserves ownership, when a stop
    // relinquishes it, and when session-loss rollback invalidates startup. The
    // active-window snapshot task captures this at start and guards every write
    // behind it; a late snapshot (after AwaitRecordingSnapshotAsync timed out)
    // drops its writes rather than corrupting the next dictation's context.
    private int _recordingSession;
    private Task? _recordingSnapshotTask;
    private DateTime _recordingStart;
    private string? _recordingWindowId;
    private bool _silenceStopRequested;
    private volatile AudioRecordingService.AudioCaptureSession? _captureWithoutMicrophone;
    private EventHandler? _startHandler;
    private EventHandler? _stopHandler;
    private EventHandler? _discardHandler;
    private StreamingTranscriptionCoordinator? _streamingCoordinator;
    private IReadOnlyList<string> _streamingLanguageHints = [];
    private LanguageSelection _streamingLanguageSelection = LanguageSelection.Automatic;
    private string? _streamingModelId;
    private string? _streamingProviderId;
    private CancellationTokenSource? _streamingStartupCts;
    // The current recording's, null once it stopped. Guarded by _recordingSessionLock.
    private DictationLiveTarget? _liveTarget;

    private readonly IAtSpiEventClient? _atSpiClient;
    private LockedFocusTarget? _recordingLockedField;
    private ActiveWindowSnapshot? _recordingTargetWindow;
    private AtSpiElementRef? _recordingTargetField;

    private EventHandler? _toggleHandler;
    private int _toggleGateCloseOutcome;

    public DictationOrchestrator(
        HotkeyService hotkey,
        AudioRecordingService audio,
        SessionAudioFileService sessionAudioFiles,
        SoundFeedbackService soundFeedback,
        SpeechFeedbackService speechFeedback,
        TextInsertionService textInsertion,
        IAudioDuckingService audioDucking,
        IMediaPauseService mediaPause,
        ModelManagerService models,
        IHistoryService history,
        ISettingsService settings,
        ActiveWindowService activeWindow,
        IProfileService profiles,
        IPromptActionService promptActions,
        IDictionaryService dictionary,
        ISnippetService snippets,
        IVocabularyBoostingService vocabularyBoosting,
        IVocabularyRescoringService vocabularyRescoring,
        LlmCleanupService cleanup,
        IPostProcessingPipeline pipeline,
        ITranslationService translation,
        PromptProcessingService promptProcessing,
        MemoryService memory,
        RecentTranscriptionsService recentTranscriptions,
        IdeFileReferenceService ideFileReferences,
        SystemCommandAvailabilityService commands,
        TargetAppCorrectionLearningService targetAppLearning,
        IDetectionFailureTracker failureTracker,
        IErrorLogService errorLog,
        ISessionActivityMonitor sessionActivityMonitor,
        ActionPluginExecutionHost actionPluginExecutionHost,
        OverlayCoordinator overlayCoordinator,
        IAtSpiEventClient? atSpiClient = null,
        IUsageStatisticsService? usageStatistics = null,
        SpokenFormattingStrategyResolver? spokenFormattingResolver = null,
        SpokenFormattingService? spokenFormatting = null,
        IDiagnosticsReporter? diagnostics = null,
        IFocusedFieldProbe? focusedField = null
    )
    {
        _diagnostics = diagnostics;
        _telemetry = new DictationTelemetryTracker(diagnostics);
        _atSpiClient = atSpiClient;
        _hotkey = hotkey;
        _cancellation = new DictationCancellationTracker(enabled => hotkey.IsCancelShortcutEnabled = enabled);
        _audio = audio;
        _sessionAudioFiles = sessionAudioFiles;
        _soundFeedback = soundFeedback;
        _speechFeedback = speechFeedback;
        _textInsertion = textInsertion;
        _audioDucking = audioDucking;
        _mediaPause = mediaPause;
        _models = models;
        _history = history;
        _usageStatistics = usageStatistics;
        _settings = settings;
        _activeWindow = activeWindow;
        _targetApps = new TargetAppSwitcher(
            activeWindow.GetTargetAppBackend,
            () => _atSpiClient,
            () => audio.IsRecording,
            recordingSession: () =>
            {
                lock (_recordingSessionLock)
                {
                    return _recordingSession;
                }
            },
            focusedField: focusedField
        );
        _profiles = profiles;
        _promptActions = promptActions;
        _dictionary = dictionary;
        _snippets = snippets;
        _vocabularyBoosting = vocabularyBoosting;
        _vocabularyRescoring = vocabularyRescoring;
        _cleanup = cleanup;
        _pipeline = pipeline;
        var rulesLoader = new SpokenFormattingRulesLoader();
        _spokenFormattingResolver = spokenFormattingResolver
            ?? new SpokenFormattingStrategyResolver(new SpokenFormattingProfileStore(settings), rulesLoader);
        _spokenFormatting = spokenFormatting ?? new SpokenFormattingService(rulesLoader);
        _translation = translation;
        _promptProcessing = promptProcessing;
        _memory = memory;
        _recentTranscriptions = recentTranscriptions;
        _ideFileReferences = ideFileReferences;
        _commands = commands;
        _targetAppLearning = targetAppLearning;
        _failureTracker = failureTracker;
        _errorLog = errorLog;
        _sessionActivityMonitor = sessionActivityMonitor;
        _actionPluginExecutionHost = actionPluginExecutionHost;
        _overlayCoordinator = overlayCoordinator;
        _overlayToken = _overlayCoordinator.Acquire(OverlayRequester.Dictation);
    }

    public bool IsRecording => _audio.IsRecordingOwnedBy(_audioCaptureSession);

    /// <summary>
    ///     Current pipeline phase for <c>typewhisper status</c>. The audio
    ///     recorder is source of truth for <c>recording</c>; once stopped, the
    ///     overlay phase drives transcribing / injecting / idle.
    /// </summary>
    public string CurrentStateLabel
    {
        get
        {
            if (IsRecording)
            {
                return "recording";
            }

            DictationOverlayState snapshot;
            lock (_overlayStateLock)
            {
                snapshot = _overlayState;
            }

            // The result of a newer dictation can be on screen while an older one still runs.
            return snapshot.Phase is DictationOverlayPhase.Idle && _cancellation.IsAnyProcessing
                ? "transcribing"
                : MapOverlayPhaseToStateLabel(snapshot.Phase);
        }
    }

    internal static Func<string, string>? CreateSpokenFormatter(
        SpokenFormattingService service, ResolvedSpokenFormattingStrategy? strategy) =>
        strategy is { Strategy: SpokenFormattingStrategy.FallbackOnly, RulesAvailable: true, LanguageCode: { } language }
            ? text => service.Normalize(text, language)
            : null;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
        {
            return;
        }

        var toggleGateIdle = CloseToggleGateForDispose(
            (ToggleGateCloseOutcome)Volatile.Read(ref _toggleGateCloseOutcome),
            // ReSharper disable once AccessToDisposedClosure -- invoked synchronously here,
            // strictly before the unconditional gate dispose at the end of this method.
            () => MarkDisposedThenCloseToggleGate(
                _toggleGate,
                s_sessionLossGateTimeout,
                () => _disposed = true
            )
        );
        Volatile.Write(
            ref _toggleGateCloseOutcome,
            toggleGateIdle
                ? (int)ToggleGateCloseOutcome.Idle
                : (int)ToggleGateCloseOutcome.TimedOut
        );
        if (!toggleGateIdle)
        {
            Trace.WriteLine(
                "[Dictation] Dispose timed out waiting for the toggle gate; proceeding with cleanup and leaving the live gate undisposed."
            );
        }

        if (_toggleHandler is not null)
        {
            _hotkey.DictationToggleRequested -= _toggleHandler;
        }

        if (_startHandler is not null)
        {
            _hotkey.DictationStartRequested -= _startHandler;
        }

        if (_stopHandler is not null)
        {
            _hotkey.DictationStopRequested -= _stopHandler;
        }

        if (_discardHandler is not null)
        {
            _hotkey.DictationDiscardRequested -= _discardHandler;
        }

        if (_cancelHandler is not null)
        {
            _hotkey.CancelRequested -= _cancelHandler;
        }

        if (_hookFailedHandler is not null)
        {
            _hotkey.HookFailed -= _hookFailedHandler;
        }

        if (_sessionActivityHandler is not null)
        {
            _sessionActivityMonitor.InputAllowedChanged -= _sessionActivityHandler;
        }

        var captureSession = _audioCaptureSession;
        StopCaptureAndRestoreSystemAudio(
            _audio,
            captureSession,
            _audioDucking,
            _mediaPause
        );
        Interlocked.CompareExchange(ref _audioCaptureSession, null, captureSession);

        ShutdownPartialTranscriptionSession();

        // Null the audio tap and snapshot the coordinator before awaiting close
        // so no stray frames or shared-field reads can race teardown.
        RevokeLiveStream();
        var (disposingCoordinator, disposingStartupCts) = DetachLiveStream();
        var streamingTeardown = TeardownStreamingSessionAsync(
            disposingCoordinator,
            disposingStartupCts,
            false,
            CancellationToken.None
        );
        try
        {
            streamingTeardown.Wait(TimeSpan.FromMilliseconds(500));
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[Dictation] Streaming teardown on dispose failed: {ex.GetType().Name}: {FailureMessageSanitizer.Sanitize(ex.Message)}");
        }

        try
        {
            _recordingSnapshotTask?.Wait(TimeSpan.FromMilliseconds(300));
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[Dictation] Snapshot shutdown failed: {ex.GetType().Name}: {FailureMessageSanitizer.Sanitize(ex.Message)}");
        }

        // The gate's Dispose is self-guarding (idempotent, no-ops while busy), so calling it
        // unconditionally also covers a gate that went idle during the teardown waits above
        // after the bounded close had already timed out.
        lock (_liveCleanupLock)
        {
            _liveCleanupDraft?.Dispose();
            _liveCleanupDraft = null;
        }

        _toggleGate.Dispose();
    }

    internal async Task<bool> CloseToggleGateAsync()
    {
        return await CloseToggleGateAsync(
                s_sessionLossGateTimeout,
                () => _disposed = true,
                _toggleGate.CloseAsync,
                outcome => Volatile.Write(ref _toggleGateCloseOutcome, (int)outcome)
            )
            .ConfigureAwait(false);
    }

    internal static async Task<bool> CloseToggleGateAsync(
        TimeSpan budget,
        Action markDisposed,
        Func<TimeSpan, Task<bool>> closeToggleGateAsync,
        Action<ToggleGateCloseOutcome> recordOutcome
    )
    {
        // This mark must precede the asynchronous wait: the current gate owner may still be in
        // startup feedback and will revalidate this state before opening the microphone.
        markDisposed();
        var idle = await closeToggleGateAsync(budget).ConfigureAwait(false);
        recordOutcome(idle ? ToggleGateCloseOutcome.Idle : ToggleGateCloseOutcome.TimedOut);
        return idle;
    }

    internal static bool CloseToggleGateForDispose(
        ToggleGateCloseOutcome recordedOutcome,
        Func<bool> closeWhenUnrecorded
    )
    {
        return recordedOutcome switch
        {
            ToggleGateCloseOutcome.Idle => true,
            ToggleGateCloseOutcome.TimedOut => false,
            _ => closeWhenUnrecorded(),
        };
    }

    internal static void StopCaptureAndRestoreSystemAudio(
        AudioRecordingService audio,
        AudioRecordingService.AudioCaptureSession? captureSession,
        IAudioDuckingService audioDucking,
        IMediaPauseService mediaPause
    )
    {
        if (captureSession is not null)
        {
            try
            {
                audio.StopRecording(captureSession);
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[Dictation] StopRecording during dispose failed: {ex.GetType().Name}: {FailureMessageSanitizer.Sanitize(ex.Message)}");
            }
        }

        try
        {
            // A start that outlived the toggle-gate close may still be ducking or pausing.
            audioDucking.RestoreAudioForShutdown(s_systemAudioSettleTimeout);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[Dictation] RestoreAudio during dispose failed: {ex.GetType().Name}: {FailureMessageSanitizer.Sanitize(ex.Message)}");
        }

        try
        {
            mediaPause.ResumeMediaForShutdown(s_systemAudioSettleTimeout);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[Dictation] ResumeMedia during dispose failed: {ex.GetType().Name}: {FailureMessageSanitizer.Sanitize(ex.Message)}");
        }
    }

    private static bool MarkDisposedThenCloseToggleGate(
        DictationToggleGate toggleGate,
        TimeSpan budget,
        Action markDisposed
    )
    {
        // This mark must precede the bounded wait: the current gate owner may still be in
        // startup feedback and will revalidate this state before opening the microphone.
        markDisposed();
        return toggleGate.CloseAsync(budget).GetAwaiter().GetResult();
    }

    internal static bool IsCaptureStartAllowed(bool disposed, bool inputAllowed)
    {
        return !disposed && inputAllowed;
    }

    public void Initialize()
    {
        if (_initialized || _disposed)
        {
            return;
        }

        // Lambdas (not method groups): StartAsync/ToggleAsync have optional parameters
        // that prevent zero-arg method-group conversion.
        // Start the AT-SPI focus listener now (when enabled) so it has captured the
        // target field's focus before the user dictates into it.
        _targetAppLearning.Initialize();

        // Arm the session-activity monitor so the StartAsync/insertion lock guards observe real
        // lock state on every backend. The evdev backend also initializes it (idempotent), but on
        // X11/SharpHook or Wayland-without-evdev nothing else would, leaving IsInputAllowed stuck
        // at its default-true and the guards inert. Fire-and-forget: a slow/absent system bus must
        // not block startup, and an absent logind just leaves the legacy input-allowed fallback.
        FireAndLog(
            () => _sessionActivityMonitor.InitializeAsync(CancellationToken.None),
            nameof(ISessionActivityMonitor.InitializeAsync)
        );

        // Subscribe directly so a lock aborts an active recording on EVERY backend. The evdev
        // backend raises DictationDiscardRequested on lock, but SharpHook (all X11 sessions and the
        // Wayland fallback) does not; without this, a toggle recording started before the lock would
        // keep capturing behind the lock screen because the start/insertion guards only block new work.
        _sessionActivityHandler = (_, _) =>
        {
            if (!_sessionActivityMonitor.IsInputAllowed)
            {
                FireAndLog(AbortForSessionLossAsync, nameof(AbortForSessionLossAsync));
            }
        };
        _sessionActivityMonitor.InputAllowedChanged += _sessionActivityHandler;

        _toggleHandler = (_, _) => FireAndLog(() => ToggleAsync(), nameof(ToggleAsync));
        _startHandler = (_, _) => FireAndLog(() => StartAsync(), nameof(StartAsync));
        _stopHandler = (_, _) => FireAndLog(StopAsync, nameof(StopAsync));
        _discardHandler = (_, _) =>
            FireAndLog(AbortForSessionLossAsync, nameof(AbortForSessionLossAsync));
        _cancelHandler = (_, _) => FireAndLog(CancelByKeyAsync, nameof(CancelByKeyAsync));
        _hookFailedHandler = (_, message) =>
        {
            Trace.WriteLine($"[Dictation] Hotkey hook unavailable: {message}");
            ReportStatus(Localization.Loc.Instance["Overlay.HotkeyDisabled"]);
            ShowFeedback(
                Localization.Loc.Instance["Overlay.HotkeyDisabledDetail"],
                true
            );
        };
        _hotkey.DictationToggleRequested += _toggleHandler;
        _hotkey.DictationStartRequested += _startHandler;
        _hotkey.DictationStopRequested += _stopHandler;
        _hotkey.DictationDiscardRequested += _discardHandler;
        _hotkey.CancelRequested += _cancelHandler;
        _hotkey.HookFailed += _hookFailedHandler;
        try
        {
            _hotkey.Initialize();
        }
        catch
        {
            _hotkey.DictationToggleRequested -= _toggleHandler;
            _hotkey.DictationStartRequested -= _startHandler;
            _hotkey.DictationStopRequested -= _stopHandler;
            _hotkey.DictationDiscardRequested -= _discardHandler;
            _hotkey.CancelRequested -= _cancelHandler;
            _hotkey.HookFailed -= _hookFailedHandler;
            if (_sessionActivityHandler is not null)
            {
                _sessionActivityMonitor.InputAllowedChanged -= _sessionActivityHandler;
            }

            _toggleHandler = null;
            _startHandler = null;
            _stopHandler = null;
            _discardHandler = null;
            _cancelHandler = null;
            _hookFailedHandler = null;
            _sessionActivityHandler = null;
            throw;
        }

        _initialized = true;
    }

    public async Task ToggleAsync(string? forcedProfileId = null)
    {
        lock (_toggleDebounceLock)
        {
            var now = DateTime.UtcNow;
            if (now - _lastToggleUtc < s_toggleDebounce)
            {
                return;
            }

            _lastToggleUtc = now;
        }

        if (IsRecording)
        {
            await StopAsync();
        }
        else
        {
            // Only the start branch honors the forced profile — a profile
            // hotkey pressed while recording just stops, like the main key.
            await StartAsync(forcedProfileId);
        }
    }

    /// <summary>
    ///     Cancels one dictation: the live recording if there is one, otherwise the newest dictation
    ///     that is still being transcribed or post-processed. A cancelled dictation leaves no text,
    ///     History entry or event; only one that was already finished and waited for an earlier
    ///     dictation keeps its text in History. Once its text is being delivered only an action
    ///     plugin that is still working on it can be cancelled.
    /// </summary>
    /// <remarks>
    ///     Also the one place that routes Escape and <c>typewhisper record cancel</c> to a transform
    ///     or a prompt action, which register in <see cref="Cancellation" />.
    /// </remarks>
    public Task CancelAsync()
    {
        return RequestCancel(out _);
    }

    private static readonly TimeSpan s_doublePressWindow = TimeSpan.FromMilliseconds(300);
    private long _lastKeyCancel;

    /// <summary>The second press of a quick double press must not stop an older job as well.</summary>
    internal Task CancelByKeyAsync()
    {
        var last = Volatile.Read(ref _lastKeyCancel);
        var canceling = RequestCancel(
            out var target, onlyNewer: last != 0 && Stopwatch.GetElapsedTime(last) < s_doublePressWindow);
        if (target is not DictationCancelTarget.None)
        {
            Volatile.Write(ref _lastKeyCancel, Stopwatch.GetTimestamp());
        }

        return canceling;
    }

    /// <summary>Every job that Escape can stop registers here.</summary>
    internal DictationCancellationTracker Cancellation => _cancellation;

    /// <summary>
    ///     Decides at once what is cancelled; the returned task completes when the cancelled
    ///     recording or History retry has been torn down.
    /// </summary>
    internal Task RequestCancel(out DictationCancelTarget target, bool onlyNewer = false)
    {
        lock (_recoveryLock)
        {
            if (_recoveryCts is { IsCancellationRequested: false } && !_cancellation.IsAnythingBeforeRetry)
            {
                if (onlyNewer && !_cancellation.IsRetryNewerThanLastCanceled)
                {
                    target = DictationCancelTarget.None;
                    return Task.CompletedTask;
                }

                _cancellation.MarkRetryCanceled();
                target = DictationCancelTarget.HistoryRetry;
                return CancelRecoveryAndDrainAsync();
            }
        }

        var job = _cancellation.TryCancelNewest(out var callbacks, onlyNewer);
        if (job is null)
        {
            target = DictationCancelTarget.None;
            return Task.CompletedTask;
        }

        if (job is not CancellableDictation dictation)
        {
            target = job.IsRecording ? DictationCancelTarget.Recording : DictationCancelTarget.Processing;
            return callbacks;
        }

        if (!ReferenceEquals(dictation, _recordingDictation))
        {
            target = DictationCancelTarget.Processing;
            return callbacks;
        }

        // A start or stop that holds the gate now sees the cancelled token once it is done.
        target = DictationCancelTarget.Recording;
        return Task.WhenAll(callbacks, Task.Run(() => StopIfCurrentAsync(dictation)));
    }

    /// <summary>What <c>typewhisper status</c> will report once the last cancel has taken effect.</summary>
    internal string StateLabelAfterCancel => _cancellation.NewestRunning() switch
    {
        null => "idle",
        { IsCommitted: true, IsActionRunning: false } => "injecting",
        _ => "transcribing",
    };

    /// <summary>
    ///     Orders optional startup feedback ahead of capture. Feedback is best
    ///     effort; the permission check and capture result remain exact.
    /// </summary>
    internal static async Task<TCapture?> StartCaptureAfterFeedbackAsync<TCapture>(
        bool soundFeedbackEnabled,
        Func<IStartupFeedbackReservation> reserveStartupFeedback,
        Func<Task> playStartSoundAsync,
        Func<IStartupFeedbackReservation, Task> announceRecordingStartedAsync,
        Func<bool> isInputAllowed,
        Func<TCapture?> startCapture,
        Action<TCapture> onCaptureOpened
    )
        where TCapture : class
    {
        var startupFeedback = reserveStartupFeedback();
        try
        {
            try
            {
                await startupFeedback.StopPriorPlaybackAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[Dictation] Could not finish prior speech before capture: {ex.GetType().Name}: {FailureMessageSanitizer.Sanitize(ex.Message)}");
            }

            try
            {
                if (soundFeedbackEnabled)
                {
                    // start.wav is already ordered by this startup lane and is
                    // the non-TTS bypass of the ordinary-feedback reservation.
                    await playStartSoundAsync().ConfigureAwait(false);
                }
                else
                {
                    await announceRecordingStartedAsync(startupFeedback).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[Dictation] Optional recording-start feedback failed: {ex.GetType().Name}: {FailureMessageSanitizer.Sanitize(ex.Message)}");
            }

            // The cue adds bounded work while the startup gate is held. Revalidate
            // immediately before opening capture so a lock during feedback wins.
            if (!isInputAllowed())
            {
                return null;
            }

            var capture = startCapture();
            if (capture is not null)
            {
                // Claim the generation before releasing the reservation. Otherwise
                // a prior session can pass its ownership check in the release-to-claim gap.
                onCaptureOpened(capture);
            }

            return capture;
        }
        finally
        {
            startupFeedback.Dispose();
        }
    }

    public async Task<int> StartAsync(string? forcedProfileId = null)
    {
        var wasRecording = false;
        CancellableDictation? dictation = null;
        // Registered as the gate is taken, so a cancel reaches this start from its first moment.
        if (!_toggleGate.TryBeginStartup(() =>
            {
                wasRecording = IsRecording;
                if (!wasRecording)
                    _recordingDictation = _cancellation.Begin();
                dictation = _recordingDictation;
            }))
        {
            return 0;
        }

        var startupReserved = false;
        var startedSessionId = 0;
        var telemetryStartedSessionId = 0;
        bool hasPendingStop;
        try
        {
            startupReserved = _inFlightTracker.TryBeginStartup();
            if (!startupReserved)
            {
                // A history retry can hold the tracker for many seconds; say so instead of
                // dropping the hotkey press on the floor.
                Trace.WriteLine("[Dictation] Start rejected: another dictation or retry is in flight.");
                var busyMessage = Localization.Loc.Instance["History.RetryBusy"];
                ReportStatus(busyMessage);
                ShowFeedback(busyMessage, true);
                goto StartupComplete;
            }

            if (IsRecording)
            {
                goto StartupComplete;
            }

            // Reject starts while the session is locked/inactive: the HTTP API and control socket
            // call StartAsync directly, bypassing the hotkey path, and the discard event only
            // aborts work already in flight. Checked under the gate so a concurrent session-loss
            // discard (which holds the gate across its stop) can't slip its transition between
            // this check and opening the microphone.
            if (!_sessionActivityMonitor.IsInputAllowed)
            {
                Trace.WriteLine("[Dictation] Start rejected: session locked or inactive.");
                goto StartupComplete;
            }

            // A profile hotkey forces a specific profile; resolve it synchronously (exactly once —
            // matching twice could let the startup decisions and the recorded match disagree if the
            // profile set changes mid-start) so the guard below and the streaming/language
            // decisions don't use the stale _recordingProfile from the previous session. The
            // background snapshot task still runs for the context-match path.
            MatchResult? startupForcedMatch = null;
            var startupProfile = _recordingProfile;
            if (forcedProfileId is not null)
            {
                var forcedMatch = _profiles.MatchProfile(null, null, forcedProfileId);
                if (forcedMatch.Kind == MatchKind.ManualOverride)
                {
                    startupForcedMatch = forcedMatch;
                    startupProfile = forcedMatch.Profile;
                }
            }

            // Forced-profile (profile hotkey) starts only: an ordinary start matches its profile in
            // the background snapshot, after the microphone is already open, so startupProfile is
            // null here and this guard is a no-op. Where the profile IS known up front, a prompt
            // action is required post-processing (RequireLlmSuccess) and a provider that cannot
            // serve it costs the whole dictation, so refuse before the microphone runs. A provider
            // problem found after a context match still surfaces the same specific message (see
            // RunPromptActionAsync and the transcription-failure handler) and, once the recovery
            // branch merges, is kept as a failed dictation holding its raw text.
            var promptActionProblem = DescribeProfilePromptActionProviderProblem(
                startupProfile,
                _promptActions.EnabledActions,
                _promptProcessing
            );
            if (promptActionProblem is not null)
            {
                ReportStatus(promptActionProblem);
                ShowFeedback(promptActionProblem, true);
                goto StartupComplete;
            }

            // An app or website match can still override the default after capture starts.
            // A forced profile, on the other hand, already determines the effective model.
            var startupModel = startupForcedMatch?.Profile?.TranscriptionModelOverride ?? _settings.Current.SelectedModelId;
            if (_models.GetDisabledSpeechPlugin(startupModel) is { } disabled
                && (startupForcedMatch is not null || !HasAutomaticModelOverride()))
            {
                var message = disabled.Message;
                ReportStatus(message);
                ShowFeedback(message, true);
                goto StartupComplete;
            }

            // Same for a translate task the forced profile's model cannot run; an ordinary
            // start is checked once its profile settles.
            var startupTranslationRejection = startupForcedMatch is null
                ? null
                : DescribeTranslationRejection(startupProfile, _settings.Current, _models);
            if (startupTranslationRejection is not null)
            {
                ReportStatus(startupTranslationRejection);
                ShowFeedback(startupTranslationRejection, true);
                goto StartupComplete;
            }

            var liveTarget = startupForcedMatch is null
                ? DictationLiveTarget.ForActiveWindow(
                    () => _profiles.Profiles, () => _settings.Current, dictation!.Token)
                : DictationLiveTarget.ForProfile(
                    startupForcedMatch.Profile, () => _settings.Current, dictation!.Token);
            lock (_recordingSessionLock)
            {
                _liveTarget = liveTarget;
            }

            // Cuts the live audio off as soon as this dictation is cancelled, also during the rest of the startup.
            _ = dictation.Token.Register(() => RevokeLiveStream(liveTarget));

            // One immutable view controls cue arbitration and the initial capture
            // mode even if settings change while the bounded cue is playing.
            var startupSettings = _settings.Current;
            var inputRejectedAfterCue = false;
            int? claimedSessionId = null;
            AudioRecordingService.AudioCaptureSession? captureSession;
            try
            {
                captureSession = await StartCaptureAfterFeedbackAsync(
                    startupSettings.SoundFeedbackEnabled,
                    _speechFeedback.ReserveStartupFeedback,
                    () => _soundFeedback.PlayRecordingStartedAsync(),
                    startupFeedback => _speechFeedback.AnnounceRecordingStartedAsync(
                        startupSettings.SpokenFeedbackEnabled,
                        startupFeedback
                    ),
                    () =>
                    {
                        // Disposal can restore system audio and stop capture while the
                        // bounded cue is still pending; never open a new capture session
                        // once shutdown has begun.
                        var allowed = IsCaptureStartAllowed(
                            _disposed,
                            _sessionActivityMonitor.IsInputAllowed
                        ) && !dictation!.Token.IsCancellationRequested;
                        inputRejectedAfterCue = !allowed;
                        return allowed;
                    },
                    () => _audio.TryStartRecording(startupSettings.WhisperModeEnabled),
                    _ =>
                    {
                        // Must not throw: the capture is already open and the helper
                        // would surface the exception before rollback could run.
                        lock (_recordingSessionLock)
                        {
                            claimedSessionId = ++_recordingSession;
                        }
                    }
                );
            }
            catch when (dictation!.Token.IsCancellationRequested)
            {
                goto StartupComplete;
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[Dictation] Failed to start recording: {ex.GetType().Name}: {FailureMessageSanitizer.Sanitize(ex.Message)}\n{ex.StackTrace}");
                var message = BuildRecordingStartFailureMessage(ex);
                ReportStatus(message);
                ShowFeedback(message, true);
                goto StartupComplete;
            }

            if (captureSession is null)
            {
                if (inputRejectedAfterCue || dictation!.Token.IsCancellationRequested)
                {
                    Trace.WriteLine(
                        "[Dictation] Start rejected: canceled, or session locked or inactive during feedback."
                    );
                    goto StartupComplete;
                }

                var message = _audio.IsCaptureReserved
                    ? Localization.Loc.Instance["Overlay.RecordStartFailedRecorderActive"]
                    : BuildRecordingStartFailureMessage(null);
                ReportStatus(message);
                ShowFeedback(message, true);
                goto StartupComplete;
            }

            // The claim callback runs for every non-null capture, so a missing id
            // here is a helper-contract break — fail loudly rather than running the
            // session as id 0.
            var sessionId =
                claimedSessionId
                ?? throw new InvalidOperationException(
                    "Capture opened without a claimed recording session id."
                );

            var overlayToken = _overlayCoordinator.Acquire(OverlayRequester.Dictation);
            lock (_overlayStateLock)
            {
                _overlayToken = overlayToken;
            }

            dictation!.SessionId = sessionId;
            _audioCaptureSession = captureSession;
            _recordingStart = DateTime.UtcNow;
            telemetryStartedSessionId = sessionId;
            _telemetry.Begin(sessionId);
            _telemetry.Tag(sessionId, "mode", startupSettings.Mode.ToString());
            _telemetry.Tag(sessionId, "cleanup.level", startupSettings.CleanupLevel.ToString());
            _telemetry.Tag(sessionId, "profile.used", "false");
            _lastSpeechDetectedAtUtc = _recordingStart;
            _silenceStopRequested = false;

            // AT-SPI only runs with correction-learning consent; the focused field also guards delivery
            // against a focus move within the same window.
            var focusTracking = startupSettings is
                { TargetAppCorrectionLearningEnabled: true, AutoPaste: true, LockPasteToFocusedField: true }
                ? _atSpiClient?.FocusTracking ?? AtSpiFocusTracking.Unavailable
                : AtSpiFocusTracking.Unavailable;
            var trackFocusedField = startupSettings.TargetAppCorrectionLearningEnabled && _atSpiClient?.IsRunning == true;
            if (focusTracking == AtSpiFocusTracking.Ready && !trackFocusedField)
            {
                focusTracking = AtSpiFocusTracking.Lost;
            }

            AtSpiElementRef? initialFocusedElement;
            // Read before the element, so that a reconnect in between can only make the lock refuse.
            var accessibilityConnection = _atSpiClient?.ConnectionId ?? 0;
            lock (_recordingSessionLock)
            {
                _recordingWindowId = _activeWindow.GetActiveWindowId();
                initialFocusedElement = trackFocusedField ? _atSpiClient!.CurrentFocusedElement : null;
                _recordingLockedField = focusTracking switch
                {
                    AtSpiFocusTracking.Unavailable => null,
                    AtSpiFocusTracking.Ready => LockedFocusTarget.Refused,
                    _ => LockedFocusTarget.ServiceUnavailable,
                };
            }

            // Set overlay to "Recording…" after the stream is confirmed open but
            // before slow startup work (playerctl). On Wayland the earlier
            // ordering made the stale feedback bubble linger until after PauseMedia.
            SetOverlayState(state =>
                // ReSharper disable once WithExpressionModifiesAllMembers -- `with` preserves any future-added state members; intentional even though all current members are set.
                state with
                {
                    IsOverlayVisible = true,
                    ShowFeedback = false,
                    FeedbackIsError = false,
                    FeedbackText = null,
                    ActionResultUrl = null,
                    NotificationIconName = null,
                    FeedbackDurationMilliseconds = null,
                    PartialText = null,
                    LlmResponseText = null,
                    IsRecording = true,
                    StatusText = Localization.Loc.Instance["Dictation.StatusRecording"],
                    Phase = DictationOverlayPhase.Idle,
                    ActiveProfileName = null,
                    ActiveAppName = null,
                    SessionStartedAtUtc = DateTime.UtcNow,
                    MicrophoneWarning = null,
                }
            );
            _audio.WatchMicrophone(
                captureSession,
                loss => OnMicrophoneLossChanged(captureSession, overlayToken, loss)
            );

            try
            {
                if (startupSettings.AudioDuckingEnabled)
                {
                    _audioDucking.DuckAudio(startupSettings.AudioDuckingLevel);
                }

                if (startupSettings.PauseMediaDuringRecording)
                {
                    _mediaPause.PauseMedia();
                }

                RecordingStateChanged?.Invoke(this, true);
                // Bump the session version once per recording; both the polling loop
                // and the streaming coordinator share this version. Bumping twice
                // would immediately invalidate the streaming session.
                var sessionVersion = _partialTranscriptState.StartSession();
                lock (_liveCleanupLock)
                {
                    _liveCleanupDraft?.Dispose();
                    _liveCleanupDraft = null;
                    _liveCleanupSessionVersion = sessionVersion;
                }

                // An unusable language setting stops the dictation here, not after the user has spoken.
                _ = LanguageSelectionResolver.ResolvePrimary(
                    LanguageSelectionResolver.ResolveHints(startupProfile, startupSettings)
                );

                // Always start the partial loop — it drives silence-auto-stop.
                // When streaming is active, the in-loop policy short-circuits
                // PollPartialTranscriptOnceAsync so polling stays a no-op.
                StartPartialTranscriptionSession(sessionVersion, captureSession, liveTarget);
                StartLiveStream(liveTarget, sessionId, sessionVersion, captureSession, startupSettings);
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[Dictation] Post-start setup failed: {ex.GetType().Name}: {FailureMessageSanitizer.Sanitize(ex.Message)}\n{ex.StackTrace}");
                RollBackStartedRecording(captureSession);
                _ = await StopPartialTranscriptionSessionAsync();
                RevokeLiveStream();
                var (faultedCoordinator, faultedStartupCts) = DetachLiveStream();
                _ = await TeardownStreamingSessionAsync(
                    faultedCoordinator,
                    faultedStartupCts,
                    false,
                    CancellationToken.None
                );
                throw;
            }

            // Publish the snapshot task before releasing the gate so a
            // near-immediate StopAsync can observe and await it. The Task.Run
            // only commits results if the session is still active — protecting
            // the next dictation from late writes after the 500ms timeout.
            // Begin stays late so a post-capture setup exception cannot leave a phantom in-flight
            // session. That failure still consumes the generation reserved above: ids stay
            // monotonic (all the gate needs), and a predecessor's overlay feedback stays rejected
            // past the rollback's hide — matching session-loss rollback, which double-increments.
            lock (_recordingSessionLock)
            {
                _inFlightTracker.Begin(sessionId);
                _recordingAppProcess = null;
                _recordingAppTitle = null;
                _recordingAppUrl = null;
                _recordingTargetWindow = null;
                _recordingTargetField = null;
                _recordingScreenContext = null;
                _recordingClipboardContext = null;
                _recordingProfile = null;
            }

            startedSessionId = sessionId;

            var recordingSnapshotTask = Task.Run(async () =>
            {
                ActiveWindowSnapshot? initialSnap = null;
                string? appProcess = null;
                string? appTitle = null;
                var initialMatch = MatchResult.NoMatch;
                Profile? matchedProfile = null;
                // Applied before the snapshot attempt: a manual override bypasses window/URL
                // context entirely, so it must survive a snapshot timeout or provider failure.
                if (startupForcedMatch is not null)
                {
                    initialMatch = startupForcedMatch;
                    matchedProfile = startupForcedMatch.Profile;
                }

                using var initialCts = new CancellationTokenSource(
                    TimeSpan.FromMilliseconds(500)
                );
                var lockedFieldTask = CaptureLockedFieldAsync(
                    focusTracking,
                    initialFocusedElement,
                    accessibilityConnection,
                    initialCts.Token
                );

                try
                {
                    // 50ms was too tight: xdotool's chain (window-id + title +
                    // pid → ProcessName) is three sequential subprocesses that
                    // can exceed 500ms. Runs in the background so it doesn't
                    // add user-visible latency.
                    initialSnap = await _activeWindow
                        .GetActiveWindowSnapshotAsync(initialCts.Token)
                        .ConfigureAwait(false);
                    if (initialCts.IsCancellationRequested)
                        initialSnap = null;
                    appProcess = initialSnap?.ProcessName;
                    appTitle = initialSnap?.Title;
                    if (matchedProfile is null)
                    {
                        initialMatch = _profiles.MatchProfile(appProcess, null, forcedProfileId);
                        matchedProfile = initialMatch.Profile;
                    }

                    if (initialSnap is null)
                    {
                        _failureTracker.RecordFailure(
                            DesktopDetector.DetectId() switch
                            {
                                "gnome" => "gnome-shell",
                                "kde" => "kwin",
                                "hyprland" => "hyprland",
                                "sway" => "sway",
                                _ => "xdotool",
                            },
                            "No active-window provider returned a snapshot"
                        );
                    }
                    else
                    {
                        _failureTracker.RecordSuccess();
                    }
                }
                catch (Exception ex)
                {
                    Trace.WriteLine(
                        $"[Dictation] Initial active-window snapshot failed: {ex.GetType().Name}: {FailureMessageSanitizer.Sanitize(ex.Message)}"
                    );
                }

                var lockedField = await lockedFieldTask.ConfigureAwait(false);

                bool committed;
                lock (_recordingSessionLock)
                {
                    committed = _recordingSession == sessionId;
                    if (committed)
                    {
                        _recordingLockedField = lockedField;
                        _recordingAppProcess = appProcess;
                        _recordingAppTitle = appTitle;
                        _recordingTargetWindow = initialSnap;
                        _recordingTargetField = initialFocusedElement;
                        _recordingProfile = matchedProfile;
                    }
                }

                if (!committed)
                {
                    Trace.WriteLine(
                        $"[Dictation] Snapshot for session {sessionId} discarded — session no longer active."
                    );
                    return;
                }

                _audio.TrySetWhisperMode(
                    captureSession,
                    matchedProfile?.WhisperModeOverride
                    ?? _settings.Current.WhisperModeEnabled
                );
                SetOverlayState(overlayToken, state =>
                    state with { ActiveProfileName = matchedProfile?.Name, ActiveAppName = appTitle }
                );
                _models.PluginManager.EventBus.Publish(
                    new RecordingStartedEvent { AppName = appTitle, AppProcessName = appProcess }
                );

                // Only a browser can change profiles after the address-bar walk. An extension
                // report without an address still identifies a browser, including unlisted ones.
                var report = _activeWindow.GetBrowserExtensionReport(initialSnap);
                var browser = ActiveWindowService.IsSupportedBrowserWindow(initialSnap) || report is not null;
                var captureProfile = matchedProfile;
                var websiteUnknown = browser || IsUnidentifiedWindow(initialSnap);
                // Only a browser window can show a website, and a report without an address decides alone.
                var appKnown = !string.IsNullOrWhiteSpace(appProcess);
                var profileFinal = appKnown
                    && (!browser || (report is not null && string.IsNullOrWhiteSpace(report.Url)));
                liveTarget.WindowMatched(matchedProfile, appProcess, initialMatch.Kind != MatchKind.ManualOverride);
                if (browser && initialSnap is not null)
                {
                    try
                    {
                        using var deferredCts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                        var (url, uncertain) = await ReadVerifiedBrowserUrlAsync(initialSnap, report, deferredCts.Token)
                            .ConfigureAwait(false);
                        if (url is not null)
                        {
                            var rematch = initialMatch.Kind == MatchKind.ManualOverride
                                ? null : _profiles.MatchProfile(appProcess, url);
                            var upgrade = rematch is not null && (int)rematch.Kind < (int)initialMatch.Kind
                                ? rematch.Profile : null;
                            lock (_recordingSessionLock)
                            {
                                if (_recordingSession != sessionId)
                                    return;
                                _recordingAppUrl = url;
                                if (upgrade is not null)
                                    _recordingProfile = captureProfile = upgrade;
                            }

                            if (upgrade is not null)
                            {
                                SetOverlayState(overlayToken, state =>
                                    state with { ActiveProfileName = upgrade.Name }
                                );
                                _audio.TrySetWhisperMode(
                                    captureSession,
                                    upgrade.WhisperModeOverride ?? _settings.Current.WhisperModeEnabled
                                );
                            }

                            profileFinal = appKnown;
                            websiteUnknown = uncertain || IsUnidentifiedWindow(initialSnap)
                                || !Uri.TryCreate(url, UriKind.Absolute, out var address)
                                || address.Scheme is not ("http" or "https");
                        }
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex)
                    {
                        Trace.WriteLine($"[Dictation] Deferred URL re-match failed: {ex.GetType().Name}: {FailureMessageSanitizer.Sanitize(ex.Message)}");
                    }
                }

                lock (_recordingSessionLock)
                {
                    if (_recordingSession != sessionId)
                        return;
                }

                if (profileFinal)
                {
                    liveTarget.WebsiteMatched(captureProfile);
                }

                var needs = EvaluateReferenceCaptureNeeds(captureProfile, websiteUnknown);
                if (needs.Screen || needs.Clipboard)
                {
                    await AwaitContextCaptureAsync(CaptureReferenceContextAsync(
                        sessionId,
                        needs.Screen,
                        needs.Clipboard,
                        appProcess,
                        appTitle,
                        initialSnap?.ProcessId,
                        initialSnap?.ProcessIdUnresolved == true
                    )).ConfigureAwait(false);
                }
            });
            _recordingSnapshotTask = recordingSnapshotTask;
            // However the matching ended, held live audio must not wait for it any longer.
            _ = recordingSnapshotTask.ContinueWith(
                _ => liveTarget.MatchingEnded(),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default
            );

            // Final in-gate re-check: a lock can land during the slow synchronous setup above, and
            // while StartAsync holds the gate a concurrent session-loss discard times out and bails
            // without stopping audio — so tear the just-started recording down here. Mirrors the
            // full post-start-failure teardown so no streaming coordinator, live-frame sink,
            // partial loop or late snapshot survives to send buffered audio or repopulate state.
            if (!_sessionActivityMonitor.IsInputAllowed)
            {
                Trace.WriteLine("[Dictation] Session locked during start; rolling back recording.");

                // Every step is isolated (as in Dispose): a throw from one must not skip the rest.
                // Clearing the session id with a coordinator still attached would report the
                // dictation finished while buffered audio kept flowing behind the lock screen.
                try
                {
                    RollBackStartedRecording(captureSession);
                }
                catch (Exception ex)
                {
                    Trace.WriteLine($"[Dictation] Recording rollback on lock failed: {ex.GetType().Name}: {FailureMessageSanitizer.Sanitize(ex.Message)}");
                }

                try
                {
                    _ = await StopPartialTranscriptionSessionAsync();
                }
                catch (Exception ex)
                {
                    Trace.WriteLine($"[Dictation] Partial-loop stop on lock failed: {ex.GetType().Name}: {FailureMessageSanitizer.Sanitize(ex.Message)}");
                }

                RevokeLiveStream();
                StreamingTranscriptionCoordinator? rolledBackCoordinator;
                CancellationTokenSource? rolledBackStartupCts;
                lock (_recordingSessionLock)
                {
                    // Advance the generation so the background snapshot task drops its writes and
                    // never publishes RecordingStartedEvent or restores stale profile fields.
                    _recordingSession++;
                    rolledBackCoordinator = _streamingCoordinator;
                    rolledBackStartupCts = _streamingStartupCts;
                    _streamingCoordinator = null;
                    _streamingStartupCts = null;
                    _streamingProviderId = null;
                    _streamingModelId = null;
                    _streamingLanguageSelection = LanguageSelection.Automatic;
                    _streamingLanguageHints = [];
                }

                // No explicit live-frame-sink detach here: the sink is session-scoped and
                // StopRecording above already cleared it during the rollback.
                try
                {
                    _ = await TeardownStreamingSessionAsync(
                        rolledBackCoordinator,
                        rolledBackStartupCts,
                        false,
                        CancellationToken.None
                    );
                }
                catch (Exception ex)
                {
                    Trace.WriteLine($"[Dictation] Streaming teardown on lock failed: {ex.GetType().Name}: {FailureMessageSanitizer.Sanitize(ex.Message)}");
                }

                _telemetry.Finish(startedSessionId, "canceled");
                ClearSessionInFlight(startedSessionId);
                startedSessionId = 0;
            }

            // ReSharper disable once BadControlBracesIndent -- the `goto StartupComplete` label is deliberately deindented; the brace-indent nit is a byproduct of that layout.
        StartupComplete:;
        }
        catch
        {
            _telemetry.Finish(telemetryStartedSessionId, "failed");
            throw;
        }
        finally
        {
            if (startupReserved)
                _inFlightTracker.EndStartup();
            if (!wasRecording && startedSessionId == 0)
            {
                _recordingDictation = null;
                _cancellation.End(dictation!);
            }

            hasPendingStop = _toggleGate.CompleteStartupAndRelease();
        }

        // Checked after the release: a cancel that found the gate taken leaves the stop to this start.
        if (dictation is not null && (hasPendingStop || dictation.Token.IsCancellationRequested))
        {
            await StopIfCurrentAsync(dictation);
        }

        return startedSessionId;
    }

    internal CancellableDictation? RecordingDictation => _recordingDictation;

    /// <summary>Stops <paramref name="dictation" />, but never a recording started after it.</summary>
    internal async Task StopIfCurrentAsync(CancellableDictation dictation)
    {
        if (_toggleGate.TryAcquireForStopOf(() => ReferenceEquals(dictation, _recordingDictation)))
        {
            await StopWhileHoldingGateAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     Discards any active recording because the login session became inactive/locked. Unlike
    ///     <see cref="StopAsync" /> it forces the cancel/discard path so audio is dropped without
    ///     transcription or text insertion — synthesized paste/type must not reach the lock screen.
    /// </summary>
    public async Task AbortForSessionLossAsync()
    {
        // First, because what follows can wait for seconds while a transform keeps the microphone open.
        await _cancellation.TryCancelOtherRecording().ConfigureAwait(false);

        // Cancel spoken commands first: the session can lock after StopAsync already stopped capture
        // and released its gate, in which case the stop below is a no-op but a command could still
        // type into the lock screen. Other text is held back by the lock check before insertion.
        await CancelForSessionLossAsync().ConfigureAwait(false);

        // Unlike StopAsync's non-blocking probe, block (bounded) for the gate so a discard isn't
        // silently dropped while a start/stop is mid-flight. Keep the gate across the stop (rather
        // than release/reacquire) so a concurrent start can't slip in and record behind the lock.
        if (!await _toggleGate.WaitAsync(s_sessionLossGateTimeout).ConfigureAwait(false))
        {
            Trace.WriteLine(_toggleGate.IsClosed
                ? "[Dictation] Session-loss discard refused because the toggle gate is closed."
                : "[Dictation] Session-loss discard timed out waiting for the current toggle-gate owner.");
            return;
        }

        // The cancelled token makes the stop discard the audio without transcription or insertion.
        if (_recordingDictation is { } recording)
        {
            await _cancellation.TryCancel(recording);
        }

        await StopWhileHoldingGateAsync().ConfigureAwait(false);
    }

    private async Task CancelForSessionLossAsync()
    {
        if (!await CancelRecoveryAndDrainAsync().ConfigureAwait(false))
            Trace.WriteLine("[Dictation] Recovery did not drain; continuing cancellation of in-flight work.");

        CancellationTokenSource[] commandSources;
        lock (_activeCommandCtsSet)
        {
            commandSources = [.. _activeCommandCtsSet];
        }

        foreach (var commandCts in commandSources)
        {
            try
            {
                await commandCts.CancelAsync();
            }
            catch (ObjectDisposedException)
            {
                /* command already finished and disposed it */
            }
        }

        if (_recordingDictation is { } recording)
        {
            await _cancellation.TryCancel(recording);
        }
    }

    public async Task StopAsync()
    {
        if (_toggleGate.TryAcquireForStop() == DictationStopGateResult.Acquired)
        {
            await StopWhileHoldingGateAsync().ConfigureAwait(false);
        }
    }

    internal static void ReportShortSpeechDiscardOutcome(
        LinuxShortSpeechDecision discardReason,
        RecordingContext recordingContext,
        Action<RecordingContext, string> reportStatus,
        Action<RecordingContext, string, bool, bool> showFeedback
    )
    {
        // ReSharper disable once SwitchExpressionHandlesSomeKnownEnumValuesWithExceptionInDefault -- only discard outcomes are reportable; the default arm rejects the rest by design.
        var messageKey = discardReason switch
        {
            LinuxShortSpeechDecision.DiscardTooShort => "Overlay.TooShort",
            LinuxShortSpeechDecision.DiscardNoSpeech => "Overlay.NoSpeech",
            _ => throw new ArgumentOutOfRangeException(
                nameof(discardReason),
                discardReason,
                "Only discard outcomes can be reported."
            ),
        };
        var message = Localization.Loc.Instance[messageKey];

        reportStatus(recordingContext, message);
        showFeedback(recordingContext, message, true, false);
    }

    // Runs the stop teardown assuming the caller already owns _toggleGate; the finally releases it.
    private async Task StopWhileHoldingGateAsync()
    {
        var earlyCleanupDone = false;
        var wasRecording = false;
        var gateReleased = false;
        CancellableDictation? dictation = null;
        LiveCleanupDraft? stoppedLiveCleanup = null;
        int? insertionOrderSessionId = null;
        RecordingContext? endedContext = null;
        int? telemetrySessionId = null;
        try
        {
            var captureSession = _audioCaptureSession;
            if (!_audio.IsRecordingOwnedBy(captureSession))
            {
                return;
            }

            wasRecording = true;
            telemetrySessionId = _recordingSession;

            if (_recordingDictation is { Token.IsCancellationRequested: true })
            {
                RevokeLiveStream();
            }

            byte[] wav;
            Exception? captureStopFault = null;
            try
            {
                // ReSharper disable once MethodSupportsCancellation -- stop path must run teardown to completion; recording stop is intentionally non-cancellable.
                wav = await _audio.StopRecordingAsync(captureSession!);
            }
            catch (Exception ex)
            {
                // Finish the normal teardown first; the post-stop pipeline then fails the session.
                wav = [];
                captureStopFault = ex;
            }
            finally
            {
                Interlocked.CompareExchange(ref _audioCaptureSession, null, captureSession);
                if (_recordingDictation is { } stopped)
                {
                    _cancellation.EndRecording(stopped);
                }
            }

            var recordingEnded = Stopwatch.GetTimestamp();

            // Capture ends with the microphone; streaming finalization below is measured on its own.
            if (telemetrySessionId is { } capturedSessionId)
            {
                _telemetry.EndCapture(capturedSessionId);
            }

            var recoveredPartialPreview = await StopPartialTranscriptionSessionAsync();
            lock (_liveCleanupLock)
            {
                stoppedLiveCleanup = _liveCleanupDraft;
                _liveCleanupDraft = null;
                stoppedLiveCleanup?.StopScheduling();
            }

            // Restore ducking/media BEFORE awaiting the background snapshot: that wait can now
            // run up to 5 s (browser URL + deferred reference-context capture), and the user has
            // already stopped speaking — leaving their audio ducked / media paused for that whole
            // window is a jarring regression. The snapshot wait doesn't depend on audio state.
            _audioDucking.RestoreAudio();
            _mediaPause.ResumeMedia();
            earlyCleanupDone = true;
            await AwaitRecordingSnapshotAsync();
            if (_settings.Current.SoundFeedbackEnabled)
            {
                _soundFeedback.PlayRecordingStopped();
            }

            RecordingStateChanged?.Invoke(this, false);

            // Snapshot context into locals so transcription reads a stable view
            // even if a new StartAsync overwrites instance fields. The dictation
            // stays registered, so a cancel still reaches it, but only after any
            // newer recording.
            dictation = _recordingDictation;
            _recordingDictation = null;

            // Advance the session counter so any late active-window snapshot
            // drops its writes rather than clobbering the next dictation's
            // fields. Snapshot the streaming coordinator before releasing the
            // gate — a new StartAsync could install a fresh coordinator on the
            // shared field before we tear down ours.
            StreamingTranscriptionCoordinator? stoppedStreamingCoordinator;
            CancellationTokenSource? stoppedStreamingStartupCts;
            RecordingContext recordingContext;
            var learningConsent = _settings.Current.TargetAppCorrectionLearningEnabled;
            lock (_recordingSessionLock)
            {
                var stoppedSessionId = _recordingSession;
                _recordingSession++;
                _liveTarget = null;
                stoppedStreamingCoordinator = _streamingCoordinator;
                stoppedStreamingStartupCts = _streamingStartupCts;
                var stoppedStreamingProviderId = _streamingProviderId;
                var stoppedStreamingModelId = _streamingModelId;
                var stoppedLanguageSelection = _streamingLanguageSelection;
                var stoppedLanguageHints = _streamingLanguageHints;
                _streamingCoordinator = null;
                _streamingStartupCts = null;
                _streamingProviderId = null;
                _streamingModelId = null;
                _streamingLanguageSelection = LanguageSelection.Automatic;
                _streamingLanguageHints = [];

                // Re-gate the captured context on the final (possibly URL-rematched) profile's
                // toggles so a rematch to a profile that disables a source drops that source.
                var finalScreenContext = ResolveScreenContextEnabled(_recordingProfile)
                    ? _recordingScreenContext
                    : null;
                var finalClipboardContext = ResolveClipboardContextEnabled(_recordingProfile)
                    ? _recordingClipboardContext
                    : null;

                recordingContext = new RecordingContext(
                    stoppedSessionId,
                    _recordingStart,
                    _recordingAppProcess,
                    _recordingAppTitle,
                    _recordingAppUrl,
                    _recordingWindowId,
                    _recordingProfile,
                    recoveredPartialPreview,
                    null,
                    false,
                    stoppedStreamingProviderId,
                    stoppedStreamingModelId,
                    stoppedLanguageSelection,
                    stoppedLanguageHints,
                    dictation?.Token ?? CancellationToken.None
                )
                {
                    Dictation = dictation,
                    ScreenContext = finalScreenContext,
                    ClipboardContext = finalClipboardContext,
                    // Read WITHOUT _overlayStateLock on purpose: this runs under
                    // _recordingSessionLock, and taking _overlayStateLock here would invert
                    // the _overlayStateLock -> _recordingSessionLock order the transient
                    // feedback gate takes (a real deadlock). The toggle gate's fences
                    // already order this read against the acquire.
                    OverlayToken = _overlayToken,
                    LiveCleanup = stoppedLiveCleanup,
                    // Consent withdrawn mid-recording means the captured element must not be touched again.
                    // TextInsertionService re-checks consent right before it touches the element.
                    LockedFocusField = learningConsent ? _recordingLockedField : null,
                    TargetWindow = _recordingTargetWindow,
                    IsWaylandSession = _commands.IsWaylandSession,
                    TargetField = learningConsent ? _recordingTargetField : null,
                    RecordingEndedTimestamp = recordingEnded,
                };

                _recordingAppProcess = null;
                _recordingAppTitle = null;
                _recordingAppUrl = null;
                _recordingScreenContext = null;
                _recordingClipboardContext = null;
                _recordingWindowId = null;
                _recordingLockedField = null;
                _recordingTargetWindow = null;
                _recordingTargetField = null;
                _recordingProfile = null;
                _recordingStart = default;
            }

            recordingContext = recordingContext with
            {
                LockedFocusField = ResolveLockedFocusForDelivery(recordingContext),
            };

            _telemetry.Tag(recordingContext.SessionId, "profile.used",
                recordingContext.Profile is not null ? "true" : "false");

            // Release the gate now that capture is torn down and context is
            // snapshotted. A new StartAsync can record while transcription runs.
            // Reserve this session's insertion-order slot before releasing the
            // gate so reservations happen in strict session-start order — a new
            // StartAsync's own future stop cannot reach this point until this one
            // has passed it (audit §2 H3).
            _insertionOrder.Reserve(recordingContext.SessionId);
            var orderedSessionId = recordingContext.SessionId;
            insertionOrderSessionId = orderedSessionId;
            // A cancelled dictation inserts nothing, so a teardown that hangs must not hold up the next one.
            await using var releaseOnCancel = recordingContext.CancelToken.Register(() =>
                _insertionOrder.Release(orderedSessionId));

            _toggleGate.Release();
            gateReleased = true;

            // Single terminal guard (audit §2 H1): every post-stop step below
            // can throw, and the session id must leave `_inFlightTracker` no
            // matter which step fails — `RunAsync`'s finally is the chokepoint
            // that guarantees that. The catch below additionally turns an
            // otherwise-silent failure (e.g. disk-full saving the WAV, a
            // throwing RecordingCaptured subscriber) into a published "failed"
            // terminal and visible overlay feedback instead of leaving
            // IsSessionInFlight stuck true and the overlay on "Processing…"
            // forever.
            try
            {
                await _inFlightTracker.RunAsync(recordingContext.SessionId, async () =>
                {
                    if (recordingContext.CancelToken.IsCancellationRequested)
                    {
                        // User hit Escape while still recording: clean up audio/media
                        // (already done above) and surface "Canceled" without saving
                        // the WAV or running transcription.
                        if (!TryReturnOverlayToOlderDictation(recordingContext))
                        {
                            SetOverlayState(recordingContext, state =>
                                state with
                                {
                                    IsOverlayVisible = true,
                                    ShowFeedback = true,
                                    FeedbackText = Localization.Loc.Instance["Overlay.Canceled"],
                                    FeedbackIsError = false,
                                    ActionResultUrl = null,
                                    NotificationIconName = null,
                                    FeedbackDurationMilliseconds = null,
                                    IsRecording = false,
                                    StatusText = Localization.Loc.Instance["Overlay.Canceled"],
                                    Phase = DictationOverlayPhase.Idle,
                                    PartialText = null,
                                    SessionStartedAtUtc = null,
                                }
                            );
                        }

                        StatusMessage?.Invoke(this, Localization.Loc.Instance["Overlay.Canceled"]);
                        RestoreRunningStatus();
                        _models.PluginManager.EventBus.Publish(
                            new RecordingStoppedEvent
                            {
                                DurationSeconds = LinuxDictationShortSpeechPolicy.ComputeDurationSeconds(
                                    wav
                                ),
                            }
                        );
                        _ = await TeardownStreamingSessionAsync(
                            stoppedStreamingCoordinator,
                            stoppedStreamingStartupCts,
                            false,
                            CancellationToken.None
                        );
                        FinalizeSession(recordingContext.SessionId, "canceled", "Canceled");
                        return;
                    }

                    if (captureStopFault is not null)
                    {
                        FinishInsertion(recordingContext);
                        _models.PluginManager.EventBus.Publish(
                            new RecordingStoppedEvent { DurationSeconds = 0 }
                        );
                        _ = await TeardownStreamingSessionAsync(
                            stoppedStreamingCoordinator,
                            stoppedStreamingStartupCts,
                            false,
                            CancellationToken.None
                        );
                        ExceptionDispatchInfo.Throw(captureStopFault);
                    }

                    SetOverlayState(recordingContext, state =>
                        state with
                        {
                            IsOverlayVisible = true,
                            ShowFeedback = false,
                            FeedbackText = null,
                            FeedbackIsError = false,
                            ActionResultUrl = null,
                            NotificationIconName = null,
                            FeedbackDurationMilliseconds = null,
                            IsRecording = false,
                            StatusText = Localization.Loc.Instance["Overlay.Processing"],
                            Phase = DictationOverlayPhase.Transcribing,
                            SessionStartedAtUtc = null,
                        }
                    );
                    var duration = LinuxDictationShortSpeechPolicy.ComputeDurationSeconds(wav);
                    _telemetry.Measure(recordingContext.SessionId, "audio.duration_s", duration, "second");
                    _models.PluginManager.EventBus.Publish(
                        new RecordingStoppedEvent { DurationSeconds = duration }
                    );

                    var shortSpeechDecision = LinuxDictationShortSpeechPolicy.Classify(
                        duration,
                        LinuxDictationShortSpeechPolicy.ComputePeakLevel(wav),
                        _settings.Current.TranscribeShortQuietClipsAggressively
                    );

                    if (shortSpeechDecision != LinuxShortSpeechDecision.Transcribe
                        && !TryCommitOutcome(recordingContext))
                    {
                        // Not awaited, so a slow provider can't hold up the cancel.
                        _ = TeardownStreamingSessionAsync(
                            stoppedStreamingCoordinator,
                            stoppedStreamingStartupCts,
                            false,
                            CancellationToken.None
                        );
                        throw new OperationCanceledException(recordingContext.CancelToken);
                    }

                    if (shortSpeechDecision != LinuxShortSpeechDecision.Transcribe)
                    {
                        // Nothing to insert, and nothing below waits for the provider to close its stream.
                        FinishInsertion(recordingContext);
                    }

                    // Transcribe intentionally falls through to the normal transcription path below.
                    // ReSharper disable once SwitchStatementMissingSomeEnumCasesNoDefault
                    switch (shortSpeechDecision)
                    {
                        case LinuxShortSpeechDecision.DiscardTooShort:
                            ReportShortSpeechDiscardOutcome(
                                LinuxShortSpeechDecision.DiscardTooShort,
                                recordingContext,
                                ReportStatus,
                                ShowFeedback
                            );
                            _ = Task.Run(() => TeardownStreamingSessionAsync(
                                stoppedStreamingCoordinator,
                                stoppedStreamingStartupCts,
                                false,
                                CancellationToken.None
                            ));
                            FinalizeSession(recordingContext.SessionId, "discarded", "Too short");
                            return;
                        case LinuxShortSpeechDecision.DiscardNoSpeech:
                            ReportShortSpeechDiscardOutcome(
                                LinuxShortSpeechDecision.DiscardNoSpeech,
                                recordingContext,
                                ReportStatus,
                                ShowFeedback
                            );
                            _ = Task.Run(() => TeardownStreamingSessionAsync(
                                stoppedStreamingCoordinator,
                                stoppedStreamingStartupCts,
                                false,
                                CancellationToken.None
                            ));
                            FinalizeSession(
                                recordingContext.SessionId,
                                "discarded",
                                "No speech detected"
                            );
                            return;
                    }

                    // Streaming finalize must run BEFORE pad/save so the EOF grace-window
                    // flush captures any trailing partials. Read fault state from the
                    // just-torn-down coordinator, never from a shared field a racing
                    // StartAsync could have reset.
                    if (stoppedStreamingCoordinator is { IsPreviewOnly: true })
                    {
                        // The preview ran without the dictionary; the recording is transcribed with it below.
                        _telemetry.Tag(recordingContext.SessionId, "streaming.preview_only", "true");
                        _ = await TeardownStreamingSessionAsync(
                            stoppedStreamingCoordinator,
                            stoppedStreamingStartupCts,
                            false,
                            CancellationToken.None
                        );
                    }
                    else if (stoppedStreamingCoordinator is not null)
                    {
                        var streamingFinalizeOperation =
                            _telemetry.Child(recordingContext.SessionId, "streaming.finalize");
                        var (streamingFinalText, streamingFaulted, streamingDetectedLanguage) =
                            await FinalizeStreamingUnlessCanceledAsync(
                                stoppedStreamingCoordinator,
                                stoppedStreamingStartupCts,
                                recordingContext.CancelToken
                            );
                        streamingFinalizeOperation?.Finish(
                            streamingFaulted ? DiagnosticsOutcome.Failed : DiagnosticsOutcome.Ok
                        );
                        recordingContext = recordingContext with
                        {
                            StreamingFinalText = streamingFinalText,
                            StreamingFaulted = streamingFaulted,
                            StreamingDetectedLanguage = streamingDetectedLanguage,
                        };
                    }

                    recordingContext.CancelToken.ThrowIfCancellationRequested();

                    // Keep the recorded (pre-padding) length: PadWavForFinalTranscription adds ~0.3s of
                    // silence, which would push a borderline-short silent clip past the hallucination filter's
                    // duration cutoff and let a stock "Thank you." artifact through.
                    var recordedDuration = duration;
                    wav = LinuxDictationShortSpeechPolicy.PadWavForFinalTranscription(
                        wav,
                        duration
                    );
                    duration = LinuxDictationShortSpeechPolicy.ComputeDurationSeconds(wav);

                    // The text matters more than the recording: when the capture cannot be written,
                    // transcription continues from memory.
                    var path = _sessionAudioFiles.NewCapturePath();
                    // Turns into a failed History entry at the next start if the app stops before this ends.
                    using var pendingEntry = KeepPendingEntry(recordingContext, path, duration);
                    if (!_sessionAudioFiles.TrySaveDictationCapture(path, wav, out var saveFailure))
                    {
                        path = null;
                        _errorLog.AddEntry(
                            $"Dictation audio could not be saved ({saveFailure?.GetType().Name}); transcription continues without a recording to retry from.",
                            ErrorCategory.Recording
                        );
                    }

                    try
                    {
                        if (path is not null)
                        {
                            RecordingCaptured?.Invoke(this, path);
                            Trace.WriteLine($"[Dictation] Captured → {path} ({wav.Length} bytes)");
                        }

                        await TranscribeAndInsertAsync(
                            wav,
                            path,
                            duration,
                            recordedDuration,
                            recordingContext
                        );
                    }
                    finally
                    {
                        if (path is not null && recordingContext.CancelToken.IsCancellationRequested)
                        {
                            SessionAudioFileService.DeleteCapture(path);
                        }
                    }
                });
            }
            catch (Exception ex) when (
                ClassifyPostStopTerminal(ex, recordingContext.CancelToken) == "canceled"
                || !TryCommitOutcome(recordingContext)
            )
            {
                Trace.WriteLine("[Dictation] Post-stop pipeline canceled before completion.");
                ReportCanceled(recordingContext);
                PublishSessionTerminal(recordingContext.SessionId, "canceled", "Canceled");
            }
            catch (Exception ex)
            {
                // Reached only for a step BEFORE TranscribeAndInsertAsync's own
                // try/catch chain (a failed capture stop, streaming teardown, WAV
                // padding, capture persistence, the RecordingCaptured event), or a
                // rethrow from its `await using` lease disposal. Either way the session must
                // not stay "in_progress" forever (audit §2 H1).
                FinishInsertion(recordingContext);
                CaptureDiagnostic(ex, "dictation.post-stop",
                    recordingContext.StreamingProviderId, recordingContext.StreamingModelId);
                var safeMessage = SanitizeForDisplay(ex.Message, recordingContext.StreamingFinalText, recordingContext.RecoveredPartialPreview);
                Trace.WriteLine($"[Dictation] Post-stop pipeline failed before completion: {ex.GetType().Name}: {safeMessage}\n{ex.StackTrace}");
                // Publish the terminal result FIRST: RunAsync's finally has
                // already dropped the id from the in-flight set, so a throw from
                // any log/UI callback below must not stop the "failed" result
                // from being recorded — otherwise the session would poll as
                // not_found forever, defeating audit §2 H1.
                PublishSessionTerminal(recordingContext.SessionId, "failed", safeMessage);
                _errorLog.AddEntry(
                    $"Dictation capture could not be saved or transcribed ({safeMessage}).",
                    ErrorCategory.Recording
                );
                ReportStatus(
                    recordingContext,
                    Localization.Loc.Instance["Overlay.CaptureSaveFailed"]
                );
                ShowFeedback(
                    recordingContext,
                    Localization.Loc.Instance["Overlay.CaptureSaveFailed"],
                    true
                );
            }

            endedContext = recordingContext;
        }
        finally
        {
            if (telemetrySessionId is { } terminalSessionId)
            {
                _telemetry.Finish(terminalSessionId, DiagnosticsOutcome.Aborted);
            }

            // Safety net: every early-discard branch above and every early return
            // in TranscribeAndInsertAsync that never reaches the insertion call
            // must still release this session's insertion-order slot, or a
            // successor blocked in WaitForTurnAsync would wait forever. Release is
            // idempotent, so this is a no-op on the common path, which already
            // released around the insertion call.
            if (insertionOrderSessionId is { } reservedSessionId)
            {
                _insertionOrder.Release(reservedSessionId);
            }

            // Restore ducking/media only when there was an active recording and
            // the normal cleanup path didn't already run (earlyCleanupDone).
            if (wasRecording && !earlyCleanupDone)
            {
                _audioDucking.RestoreAudio();
                _mediaPause.ResumeMedia();
            }

            if (dictation is null)
            {
                dictation = _recordingDictation;
                _recordingDictation = null;
            }

            if (dictation is not null)
            {
                EndCancellation(dictation);
            }

            if (endedContext is not null)
            {
                _ = ReturnOverlayAfterFeedbackAsync(endedContext);
            }

            stoppedLiveCleanup?.Dispose();

            if (!gateReleased)
            {
                _toggleGate.Release();
            }
        }
    }

    /// <summary>
    ///     True while <paramref name="sessionId" /> is recording or in its
    ///     post-stop transcription pipeline. Backed by an explicit in-flight set
    ///     removed at every terminal point (success, cancel, failure, discard).
    ///     Unknown/completed ids return false — callers should fall back to
    ///     <see cref="DictationSessionResultStore" /> to distinguish completed
    ///     states from "not_found".
    /// </summary>
    public bool IsSessionInFlight(int sessionId)
    {
        return _inFlightTracker.Contains(sessionId);
    }

    /// <summary>
    ///     True while any dictation is starting, recording or still delivering its text, so
    ///     another insertion could race its clipboard snapshot and restore.
    /// </summary>
    // The in-flight set clears when the result is published, before the text is inserted;
    // the insertion-order slot is held until insertion finishes.
    public bool HasDictationInFlight => _inFlightTracker.HasActivity || _insertionOrder.HasPending;

    /// <summary>
    ///     Maps an overlay phase to one of the <c>typewhisper status</c>
    ///     labels (transcribing / injecting / idle). The <c>recording</c> label
    ///     comes from the audio recorder, not the overlay, so it is not produced here.
    /// </summary>
    internal static string MapOverlayPhaseToStateLabel(DictationOverlayPhase phase)
    {
        return phase switch
        {
            DictationOverlayPhase.Transcribing => "transcribing",
            // Overlay shows "Inserting…"; the documented CLI state is "injecting".
            DictationOverlayPhase.Injecting => "injecting",
            _ => "idle",
        };
    }

    /// <summary>
    ///     Returns the enabled, non-manual-only action matching
    ///     <paramref name="promptActionId" />. Manual-only actions are excluded
    ///     so they only fire from the palette or per-action hotkey, not a Profile
    ///     binding. Exposed internally for unit testing.
    /// </summary>
    internal static PromptAction? ResolveAutoPromptAction(
        string? promptActionId,
        IReadOnlyList<PromptAction> enabledActions
    )
    {
        if (string.IsNullOrWhiteSpace(promptActionId))
        {
            return null;
        }

        return enabledActions.FirstOrDefault(action =>
            action.Id == promptActionId && !action.IsManualOnly
        );
    }

    /// <summary>
    ///     The localized reason the profile's prompt action cannot run, or null when it can (or when
    ///     the profile binds no prompt action). Exposed internally for unit testing.
    /// </summary>
    internal static string? DescribeProfilePromptActionProviderProblem(
        Profile? profile,
        IReadOnlyList<PromptAction> enabledActions,
        PromptProcessingService promptProcessing
    )
    {
        var action = ResolveAutoPromptAction(profile?.PromptActionId, enabledActions);
        return action is null
            ? null
            : promptProcessing.TryDescribeSelectedProviderProblem(action.ProviderOverride);
    }

    private bool HasAutomaticModelOverride()
    {
        // MatchProfile excludes hotkey-only profiles from the global fallback.
        return _profiles.Profiles.Any(profile =>
            profile is { IsEnabled: true, TranscriptionModelOverride: { Length: > 0 } choice }
            && (profile is { ProcessNames.Count: > 0 } or { UrlPatterns.Count: > 0 }
                || string.IsNullOrWhiteSpace(profile.HotkeyData))
            && _models.GetDisabledSpeechPlugin(choice) is null);
    }

    /// <summary>
    ///     The localized refusal for a translate task (the profile's, else the global one) on
    ///     the effective model, or null when the task is transcribe or the model can run it.
    /// </summary>
    internal static string? DescribeTranslationRejection(
        Profile? profile,
        AppSettings settings,
        ModelManagerService models
    ) =>
        string.Equals(profile?.SelectedTask ?? settings.TranscriptionTask, "translate",
            StringComparison.OrdinalIgnoreCase)
            ? models.GetTranslationRejection(DictationLiveTarget.ResolveModelId(profile, settings))
            : null;

    /// <summary>
    ///     Selects the raw text for post-processing, falling back to the
    ///     streaming live preview when batch transcription returned nothing.
    ///     A no-speech probability of exactly 1 means the engine checked and
    ///     discarded its own text, so the preview must not bring it back.
    ///     Exposed internally for unit testing.
    /// </summary>
    internal static string SelectRawTextWithPreviewFallback(
        string? batchText,
        string recoveredPreview,
        out bool usedPreviewFallback,
        float? noSpeechProbability = null
    )
    {
        var rawText = LinuxDictationFinalTextPolicy.SelectRawText(batchText);
        if (!string.IsNullOrEmpty(rawText))
        {
            usedPreviewFallback = false;
            return rawText;
        }

        var preview = LinuxDictationFinalTextPolicy.SelectRawText(recoveredPreview);
        if (!string.IsNullOrEmpty(preview) && noSpeechProbability is not 1f)
        {
            usedPreviewFallback = true;
            return preview;
        }

        usedPreviewFallback = false;
        return "";
    }

    /// <summary>
    ///     Null when <paramref name="usedPreviewFallback" /> is true: that text came from
    ///     the live preview, which already ran the side-effect-free PreviewCorrections on
    ///     every tick — re-running ApplyCorrections here would re-persist usage stats and,
    ///     since corrections aren't guaranteed idempotent, transform the text a second
    ///     time (audit §2 M3).
    ///     Exposed internally for unit testing.
    /// </summary>
    internal static Func<string, string>? SelectFinalDictionaryCorrector(
        bool usedPreviewFallback,
        Func<string, string> applyCorrections
    )
    {
        return usedPreviewFallback ? null : applyCorrections;
    }

    // Only an engine with native hints streams over several languages; any other engine received
    // just the primary.
    internal static bool StreamedSeveralLanguages(bool engineSupportsLanguageHints, int hintCount) =>
        engineSupportsLanguageHints && hintCount > 1;

    internal static string? ResolveStreamingResultLanguage(
        string? streamingDetectedLanguage,
        bool streamedSeveralLanguages,
        string? configuredLanguage
    ) => streamingDetectedLanguage ?? (streamedSeveralLanguages ? null : configuredLanguage);

    // Streaming text stands in for the batch call only when it was produced for this engine,
    // language selection and hint list, no translation task is requested and — since a stream
    // over several languages may report no language, which the translation step needs to decide
    // whether the text already is the target — no translation target is set for such a stream.
    internal static bool CanReuseStreamingText(
        string? streamingFinalText,
        bool streamingFaulted,
        bool engineMatches,
        LanguageSelection streamingSelection,
        IReadOnlyList<string> streamingHints,
        LanguageSelection selection,
        IReadOnlyList<string> hints,
        bool translate,
        bool engineSupportsLanguageHints,
        string? translationTarget
    ) =>
        !string.IsNullOrWhiteSpace(streamingFinalText)
        && !streamingFaulted
        && engineMatches
        && streamingSelection == selection
        && streamingHints.SequenceEqual(hints, StringComparer.OrdinalIgnoreCase)
        && !translate
        && (
            !StreamedSeveralLanguages(engineSupportsLanguageHints, hints.Count)
            || string.IsNullOrWhiteSpace(translationTarget)
        );

    // Some plugins report an unrecognized language as an empty string.
    private static PluginTranscriptionResult WithoutBlankLanguage(PluginTranscriptionResult result) =>
        result.DetectedLanguage is not null && string.IsNullOrWhiteSpace(result.DetectedLanguage)
            ? result with { DetectedLanguage = null }
            : result;

    // The chosen language, for a result that names none; null under Auto and when it is unknown.
    private string? ChosenSpokenLanguage(RecordingContext context) =>
        context.SpokenLanguageUnknown
            ? null
            : LanguageSelectionResolver
                .ResolveOrAutomatic(context.Profile?.InputLanguage, _settings.Current.Language)
                .LanguageTag;

    // Whether a second transcription, made only to learn the language, may replace the live text.
    private static bool SuppliesMissingLanguage(
        PluginTranscriptionResult? result,
        double recordedDuration,
        bool transcribeQuietClips
    )
    {
        if (result is null || string.IsNullOrWhiteSpace(result.DetectedLanguage))
        {
            return false;
        }

        var text = LinuxDictationFinalTextPolicy.SelectRawText(result.Text);
        return !string.IsNullOrEmpty(text)
            && (transcribeQuietClips
                || (!ReportsNoSpeech(result) && !IsSilenceArtifact(result, text, recordedDuration)));
    }

    private static bool ReportsNoSpeech(PluginTranscriptionResult? result) =>
        result?.NoSpeechProbability is > 0.8f;

    // Whisper's stock silence artifacts ("Thank you.") slip past ReportsNoSpeech.
    // Scope this to engines that report a no-speech probability — it's a Whisper-family
    // signal, and applying it when the engine returns null (as many non-Whisper plugins do)
    // would discard short real dictations like "you" or "bye" as hallucinations.
    private static bool IsSilenceArtifact(
        PluginTranscriptionResult? result, string text, double recordedDuration) =>
        result?.NoSpeechProbability is { } noSpeech
        && WhisperHallucinationFilter.IsLikelyHallucination(text, recordedDuration, noSpeech);

    /// <summary>
    ///     Resolves the language post-processing should treat the transcript as.
    ///     "en" only when a translate task was requested AND the engine supports
    ///     translation — engines with <c>SupportsTranslation=false</c> ignore the
    ///     translate task and return source-language text; otherwise the detected
    ///     (else configured) source language (audit §2 M1).
    ///     Exposed internally for unit testing.
    /// </summary>
    internal static string? ResolvePostProcessingSourceLanguage(
        string? detectedLanguage,
        string? configuredLanguage,
        bool translateRequested,
        bool engineSupportsTranslation
    )
    {
        var engineTranslatedToEnglish = translateRequested && engineSupportsTranslation;
        return engineTranslatedToEnglish ? "en" : detectedLanguage ?? configuredLanguage;
    }

    internal static ResolvedSpokenFormattingStrategy ResolveSpokenFormattingStrategy(
        SpokenFormattingStrategyResolver resolver,
        string? engineId,
        string? modelId,
        IReadOnlyList<string> languageHints,
        string? postProcessingLanguage,
        bool engineTranslated,
        SpokenFormattingStrategy globalDefault)
    {
        // Engine translation makes the transcript language authoritative over source-language hints.
        return resolver.Resolve(engineId, modelId,
            engineTranslated && postProcessingLanguage is not null ? [postProcessingLanguage] : languageHints,
            postProcessingLanguage, globalDefault);
    }

    /// <summary>
    ///     True when a prompt action explicitly names a target action plugin but
    ///     no loaded plugin matches (disabled, removed, or renamed) — unlike "no
    ///     action plugin configured", which still falls through to plain text
    ///     insertion. An explicit-but-missing destination must fail with a routing
    ///     error, not silently substitute another destination (audit §2 M2).
    ///     Exposed internally for unit testing.
    /// </summary>
    internal static bool IsActionPluginTargetUnavailable(
        string? targetActionPluginId,
        bool actionPluginResolved
    )
    {
        return !string.IsNullOrWhiteSpace(targetActionPluginId) && !actionPluginResolved;
    }

    /// <summary>
    ///     True when a profile explicitly names a prompt action but no automatic action
    ///     resolves (disabled, removed, or manual-only). An unavailable action must fail
    ///     with a routing error rather than silently insert unprocessed text.
    ///     Exposed internally for unit testing.
    /// </summary>
    internal static bool IsPromptActionUnavailable(string? promptActionId, bool promptActionResolved)
    {
        return !string.IsNullOrWhiteSpace(promptActionId) && !promptActionResolved;
    }

    /// <summary>
    ///     Classifies a thrown insertion/action exception into the InsertionResult that
    ///     should be recorded in Recents/History instead of silently dropping the
    ///     transcription (audit §2 M6). Exposed internally for unit testing.
    /// </summary>
    internal static InsertionResult ClassifyThrownInsertionFailure(bool viaActionPlugin)
    {
        return viaActionPlugin ? InsertionResult.ActionFailed : InsertionResult.Failed;
    }

    internal static bool IsInsertionFailure(InsertionResult insertion, bool threw)
    {
        return threw || insertion is InsertionResult.Failed or InsertionResult.ActionFailed
            or InsertionResult.ActionUnavailable or InsertionResult.MissingClipboardTool
            or InsertionResult.MissingPasteTool;
    }

    public event EventHandler<string>? RecordingCaptured; // arg = WAV file path
    public event EventHandler<bool>? RecordingStateChanged;
    public event EventHandler<string>? TranscriptionCompleted;
    public event EventHandler<string>? StatusMessage;
    public event EventHandler<DictationOverlayState>? OverlayStateChanged;

    /// <summary>
    ///     Fires once per dictation immediately after the publish of
    ///     <see cref="TranscriptionCompletedEvent" /> with the just-completed
    ///     session's metadata. Used by <see cref="DictationSessionResultStore" />
    ///     to back the <c>GET /v1/dictation/transcription</c> poll endpoint.
    /// </summary>
    public event Action<DictationSessionResult>? SessionCompleted;

    private async Task TranscribeAndInsertAsync(
        byte[] wav,
        string? wavPath,
        double duration,
        double recordedDuration,
        RecordingContext context
    )
    {
        context = context with { TranscriptionTaskUsed = ResolveTranscriptionTask(context) };
        var cancelToken = context.CancelToken;
        string? rawText = null;
        string? finalText = null;
        string? failurePrompt = null;

        // The calls feed the History entry's LLM details, so they are only recorded when
        // history is saved; their prompts and replies are kept only with the provenance setting.
        if (_settings.Current.SaveToHistoryEnabled)
        {
            context = context with
            {
                Capture = new LlmCallCapture(),
                PersistLlmCalls = _settings.Current.CaptureLlmProvenance,
            };
        }

        var effectiveModelId = _models.ResolveCurrentModelId(
            DictationLiveTarget.ResolveModelId(context.Profile, _settings.Current));

        // Recheck after the profile settles and keep the recording for retry.
        var disabled = _models.GetDisabledSpeechPlugin(effectiveModelId);
        var rejection = disabled?.Message
            ?? (context.TranscriptionTaskUsed == "translate" ? _models.GetTranslationRejection(effectiveModelId) : null);
        if (rejection is not null)
        {
            CommitOutcome(context);
            ReportStatus(context, rejection);
            FinishInsertion(context);
            Trace.WriteLine($"[Dictation] Transcription refused for model '{effectiveModelId}': {rejection}");
            ShowFeedback(context, rejection, true);
            var savedToHistory = AddFailedHistoryRecord(context, wavPath, duration, "", TranscriptionRecordStatus.TranscriptionFailed,
                rejection, disabled?.Name ?? _models.GetTranscriptionPlugin(effectiveModelId)?.ProviderId ?? "unknown",
                disabled?.Model ?? effectiveModelId);
            if (!savedToHistory)
            {
                ShowHistorySaveFailure(context);
            }
            PublishSessionTerminal(context.SessionId, "failed", rejection);
            return;
        }

        // Exclusive lease serializes model-load + transcribe so a concurrent
        // dictation cannot swap the plugin's native model mid-flight. Held for
        // the whole method; `await using` releases on every early return.
        ModelManagerService.TranscriptionLease lease;
        _telemetry.Tag(context.SessionId, "engine.model", TelemetryNames.SanitizeModelId(effectiveModelId));
        var modelLoadOperation = _telemetry.Child(context.SessionId, "model.load");
        try
        {
            lease = await WaitUnlessCanceledAsync(
                ct => _models.AcquireTranscriptionAsync(effectiveModelId, cancellationToken: ct),
                cancelToken,
                static late => late.DisposeAsync()
            );
            modelLoadOperation?.Finish(DiagnosticsOutcome.Ok);
        }
        catch (Exception) when (!TryCommitOutcome(context))
        {
            Trace.WriteLine($"[Dictation] Model load canceled by user ('{effectiveModelId}').");
            ReportCanceled(context);
            PublishSessionTerminal(context.SessionId, "canceled", "Canceled");
            return;
        }
        catch (Exception ex)
        {
            var safeMessage = SanitizeForDisplay(ex.Message, rawText, finalText, failurePrompt,
                context.StreamingFinalText, context.RecoveredPartialPreview);
            // Before the slot is free, so it can't replace the status of the next dictation.
            ReportStatus(context, Localization.Loc.Instance.GetString("Overlay.ModelLoadFailedWithReason", safeMessage));
            FinishInsertion(context);
            CaptureDiagnostic(ex, "dictation.model-load", modelId: effectiveModelId);
            Trace.WriteLine(
                $"[Dictation] Failed to load effective model '{effectiveModelId}': {ex.GetType().Name}: {safeMessage}\n{ex.StackTrace}"
            );
            ShowFeedback(context, Localization.Loc.Instance["Overlay.ModelLoadFailed"], true);
            _errorLog.AddEntry(
                $"Transcription model '{effectiveModelId}' failed to load: {safeMessage}",
                ErrorCategory.Transcription
            );
            var savedToHistory = AddFailedHistoryRecord(context, wavPath, duration, "", TranscriptionRecordStatus.TranscriptionFailed,
                ex.Message, _models.ActiveTranscriptionPlugin?.ProviderId ?? "unknown", effectiveModelId);
            if (!savedToHistory)
            {
                ShowHistorySaveFailure(context);
            }
            PublishSessionTerminal(context.SessionId, "failed", safeMessage);
            return;
        }

        await using var leaseScope = new TranscriptionLeaseScope(lease);
        var plugin = lease.Plugin;

        // Capture engine metadata while the lease is held; the lease releases
        // after TranscribeAsync, so reading these during post-processing would
        // race a concurrent dictation's model swap.
        var engineProviderId = plugin.ProviderId;
        var engineModelId = plugin.SelectedModelId;
        _telemetry.Tag(context.SessionId, "engine.provider", engineProviderId);
        _telemetry.Tag(context.SessionId, "engine.model", TelemetryNames.SanitizeModelId(engineModelId));
        var engineSupportsTranslation = plugin.SupportsTranslation;

        ReportStatus(
            context,
            Localization.Loc.Instance.GetString("Overlay.TranscribingVia", plugin.ProviderDisplayName),
            DictationOverlayPhase.Transcribing
        );

        var transcriptionCompletedPublished = false;
        try
        {
            // Resolve here, not at startup: the active-window snapshot settles
            // context.Profile asynchronously, so a matched profile's
            // InputLanguage is only known once the recording has stopped.
            var resolvedHints = LanguageSelectionResolver.ResolveHints(context.Profile, _settings.Current);
            var (languageSelection, languageHints) = plugin.ResolveEffectiveLanguage(
                LanguageSelectionResolver.ResolvePrimary(resolvedHints),
                resolvedHints
            );
            var configuredLanguage = languageSelection.LanguageTag;
            var translate = string.Equals(
                ResolveTranscriptionTask(context),
                "translate",
                StringComparison.OrdinalIgnoreCase
            );

            PluginTranscriptionResult? result;
            bool severalLanguagesSent;
            var transcribeOperation = _telemetry.Child(context.SessionId, "transcribe");
            try
            {
                // Reject streaming if the engine or language changed mid-session
                // (profile override resolved post-start, or global vs. profile
                // InputLanguage mismatch). Also reject when translate is
                // requested — streaming doesn't support it.
                var streamingEngineMatches =
                    context.StreamingProviderId is not null
                    && string.Equals(
                        context.StreamingProviderId,
                        plugin.ProviderId,
                        StringComparison.Ordinal
                    )
                    && string.Equals(
                        context.StreamingModelId,
                        plugin.SelectedModelId,
                        StringComparison.Ordinal
                    );
                severalLanguagesSent = plugin.SendsSeveralLanguages(languageSelection, languageHints);
                var streamedSeveralLanguages = StreamedSeveralLanguages(
                    plugin.SupportsLanguageHints,
                    languageHints.Count
                );
                var liveTranslationTarget =
                    context.Profile?.TranslationTarget ?? _settings.Current.TranslationTargetLanguage;
                var liveResult =
                    CanReuseStreamingText(
                        context.StreamingFinalText,
                        context.StreamingFaulted,
                        streamingEngineMatches,
                        context.StreamingLanguageSelection,
                        context.StreamingLanguageHints,
                        languageSelection,
                        languageHints,
                        translate,
                        plugin.SupportsLanguageHints,
                        liveTranslationTarget
                    )
                        ? new PluginTranscriptionResult(
                            context.StreamingFinalText!,
                            ResolveStreamingResultLanguage(
                                context.StreamingDetectedLanguage,
                                streamedSeveralLanguages,
                                configuredLanguage
                            ),
                            DurationSeconds: duration
                        )
                        : null;
                var liveTextLacksLanguage =
                    liveResult is { DetectedLanguage: null }
                    && !string.IsNullOrWhiteSpace(liveTranslationTarget)
                    && _translation.NeedsSourceLanguage(liveTranslationTarget);
                if (liveResult is not null && !liveTextLacksLanguage)
                {
                    // Streaming finalized cleanly within its deadlines — skip
                    // the redundant batch call.
                    result = liveResult;
                    if (streamedSeveralLanguages)
                    {
                        // The stream could be any hinted language, so post-processing and
                        // readback get no configured language either; the hints stay
                        // available to them as candidates.
                        configuredLanguage = null;
                    }
                }
                else
                {
                    // Streaming faulted, timed out, produced nothing, or lacks the
                    // language translation needs — fall back to batch on the
                    // captured WAV. The audio tap is
                    // non-destructive so the WAV is complete regardless of
                    // streaming state.
                    try
                    {
                        using (TranscriptionRequestContext.Begin(TranscriptionPurpose.Dictation))
                        {
                            result = await WaitUnlessCanceledAsync(
                                ct =>
                                {
                                    var transcription = plugin.TranscribeAsync(
                                        wav,
                                        languageSelection,
                                        languageHints,
                                        translate,
                                        TranscriptionPromptComposer.ForDictation(plugin, _dictionary.GetEnabledTerms()),
                                        ct
                                    );
                                    leaseScope.Transcription = transcription;
                                    return transcription;
                                },
                                cancelToken
                            );
                        }
                    }
                    catch (Exception ex) when (liveTextLacksLanguage && !cancelToken.IsCancellationRequested)
                    {
                        CaptureDiagnostic(ex, "dictation.transcribe", engineProviderId, engineModelId);
                        _errorLog.AddEntry(
                            $"Transcription failed via {plugin.ProviderDisplayName} ({engineModelId}): "
                            + TraceTranscriptionFailure(ex, context, rawText, finalText, failurePrompt),
                            ErrorCategory.Transcription
                        );
                        result = null;
                    }
                    // Trim before the preview fallback and gates so they see the remaining text.
                    // Honor the aggressive short-clip setting like the two gates below.
                    if (!_settings.Current.TranscribeShortQuietClipsAggressively)
                    {
                        var trimmedResult = TerminalHallucinationTrimmer.Trim(result);
                        if (!ReferenceEquals(result, trimmedResult))
                        {
                            Trace.WriteLine("[Dictation] Stripped trailing Whisper hallucination segment.");
                        }
                        result = trimmedResult;
                    }

                    if (liveTextLacksLanguage
                        && !SuppliesMissingLanguage(
                            result, recordedDuration, _settings.Current.TranscribeShortQuietClipsAggressively))
                    {
                        Trace.WriteLine("[Dictation] The second transcription gave no usable text with a language; keeping the live text.");
                        result = liveResult;
                    }
                }
            }
            catch (Exception) when (!TryCommitOutcome(context))
            {
                transcribeOperation?.Finish(DiagnosticsOutcome.Cancelled);
                Trace.WriteLine("[Dictation] Transcription canceled by user.");
                ReportCanceled(context);
                PublishSessionTerminal(context.SessionId, "canceled", "Canceled");
                return;
            }
            catch (Exception ex)
            {
                var diagnosticMessage = TraceTranscriptionFailure(ex, context, rawText, finalText, failurePrompt);
                var userMessage = SanitizeForDisplay(LanguageSelectionUiMessage.From(ex), rawText, finalText, failurePrompt, context.StreamingFinalText, context.RecoveredPartialPreview);
                var failureMessage = Localization.Loc.Instance.GetString("Overlay.TranscriptionFailedWithReason", userMessage);
                // Both before the slot is free, so the next dictation's status and events come after them.
                ReportStatus(context, failureMessage);
                _models.PluginManager.EventBus.Publish(
                    new TranscriptionFailedEvent
                    {
                        ErrorMessage = diagnosticMessage, ModelId = engineModelId, AppName = context.AppTitle,
                    }
                );
                FinishInsertion(context);
                // The next dictation needs the engine, and History can be slow.
                await leaseScope.DisposeAsync();
                transcribeOperation?.Finish(DiagnosticsOutcome.Failed);
                CaptureDiagnostic(ex, "dictation.transcribe", engineProviderId, engineModelId);
                TryPublishSessionSpeechFeedback(
                    context,
                    () => _speechFeedback.BeginAnnounceError(userMessage)
                );
                ShowFeedback(context, failureMessage, true);
                _errorLog.AddEntry(
                    $"Transcription failed via {plugin.ProviderDisplayName} ({engineModelId}): {diagnosticMessage}",
                    ErrorCategory.Transcription
                );
                var savedToHistory = AddFailedHistoryRecord(context, wavPath, duration, "", TranscriptionRecordStatus.TranscriptionFailed,
                    LanguageSelectionUiMessage.From(ex), engineProviderId, engineModelId);
                if (!savedToHistory)
                {
                    ShowHistorySaveFailure(context);
                }
                PublishSessionTerminal(context.SessionId, "failed", userMessage);
                return;
            }
            finally
            {
                transcribeOperation?.Finish(DiagnosticsOutcome.Ok);
                // Release the model lock now so a concurrent dictation isn't
                // blocked by post-processing, insertion, and history below.
                // ReSharper disable once DisposeOnUsingVariable -- intentional early dispose to release the lock; the using re-dispose at scope end is idempotent.
                await leaseScope.DisposeAsync();
            }

            // Formatting still trusts the first chosen language; only translation and History need a known one.
            var formattingLanguage = ResolvePostProcessingSourceLanguage(
                result?.DetectedLanguage,
                configuredLanguage,
                translate,
                engineSupportsTranslation
            );
            result = result is null ? null : WithoutBlankLanguage(result);
            var spokenLanguageUnknown = severalLanguagesSent && result?.DetectedLanguage is null;
            var translationSourceLanguage = ResolvePostProcessingSourceLanguage(
                result?.DetectedLanguage,
                spokenLanguageUnknown ? null : configuredLanguage,
                translate,
                engineSupportsTranslation
            );

            // From the recording's end, so every wait before the transcript counts.
            context = context with
            {
                SpokenLanguageUnknown = spokenLanguageUnknown,
                TranscriptionSeconds = Stopwatch.GetElapsedTime(context.RecordingEndedTimestamp).TotalSeconds,
            };

            // ReSharper disable once ConditionalAccessQualifierIsNonNullableAccordingToAPIContract -- result comes from a plugin transcription call whose non-null annotation may not hold.
            _telemetry.Tag(context.SessionId, "language", result?.DetectedLanguage
                ?? ChosenSpokenLanguage(context)
                ?? "auto");

            // ReSharper disable once ConditionalAccessQualifierIsNonNullableAccordingToAPIContract -- result comes from a plugin transcription call whose non-null annotation may not hold.
            rawText = SelectRawTextWithPreviewFallback(
                result?.Text,
                context.RecoveredPartialPreview,
                out var usedPreviewFallback,
                result?.NoSpeechProbability
            );
            if (usedPreviewFallback)
            {
                Trace.WriteLine(
                    "[Dictation] Batch transcription returned empty; "
                    + $"substituting live-preview fallback ({rawText.Length} chars)."
                );
            }

            if (string.IsNullOrEmpty(rawText))
            {
                CommitWithoutInsertion(context);
                ReportStatus(context, Localization.Loc.Instance["Overlay.TranscriptionEmpty"]);
                ShowFeedback(context, Localization.Loc.Instance["Overlay.TranscriptionEmpty"], true);
                PublishSessionTerminal(
                    context.SessionId,
                    "discarded",
                    "Transcription returned no text."
                );
                return;
            }

            // Skip the no-speech guard when the preview fallback fired: the
            // streaming session captured real words, so the engine's no-speech
            // verdict on the empty batch pass is exactly what the fallback recovers.
            // A compound boolean guard reads clearer as an if than as a switch.
            // ReSharper disable once ConvertIfStatementToSwitchStatement
            if (
                !usedPreviewFallback
                && ReportsNoSpeech(result)
                && !_settings.Current.TranscribeShortQuietClipsAggressively
            )
            {
                CommitWithoutInsertion(context);
                ReportStatus(context, Localization.Loc.Instance["Overlay.NoSpeech"]);
                ShowFeedback(context, Localization.Loc.Instance["Overlay.NoSpeech"], true);
                PublishSessionTerminal(context.SessionId, "discarded", "No speech detected.");
                return;
            }

            if (!usedPreviewFallback
                && !_settings.Current.TranscribeShortQuietClipsAggressively
                && IsSilenceArtifact(result, rawText, recordedDuration))
            {
                Trace.WriteLine(
                    $"[Dictation] Discarded likely Whisper hallucination ('{rawText}', {recordedDuration:0.00}s)."
                );
                CommitWithoutInsertion(context);
                ReportStatus(context, Localization.Loc.Instance["Overlay.NoSpeech"]);
                ShowFeedback(context, Localization.Loc.Instance["Overlay.NoSpeech"], true);
                PublishSessionTerminal(context.SessionId, "discarded", "No speech detected.");
                return;
            }

            // Spoken command mode: a dictation that opens with the keyphrase is an
            // instruction, not text to type. Route it to the LLM before cleanup so the
            // command is neither mangled by post-processing nor typed literally.
            if (
                _settings.Current.CommandModeEnabled
                && SpokenCommandKeyphrase.TryStrip(
                    rawText,
                    _settings.Current.CommandKeyphrase,
                    out var spokenCommand
                )
            )
            {
                // Spoken commands insert through their own path (one-shot or
                // streamed-while-typing), not the InsertTextAsync/
                // ExecuteActionPluginAsync boundary this gate orders — their
                // delivery is out of scope for audit §2 H3. Release now rather
                // than hold a waiting successor for the whole LLM+typing round
                // trip.
                _insertionOrder.Release(context.SessionId);
                var outcome = await RunSpokenCommandAsync(spokenCommand, context, cancelToken);
                FinishInsertion(context);
                // A spoken command is still a dictation the user issued: always record
                // statistics, and add a history entry only when history saving is enabled
                // (with the LLM request/response captured on context.Capture) so it appears
                // in the History list and Inspect panel like any other.
                // RawText is the source the command acted on (selected text for an
                // edit, the command itself for a create), so the raw→final diff reads
                // "source → result".
                if (outcome is not null)
                {
                    AddSpokenCommandHistoryRecord(
                        context,
                        outcome.SourceText,
                        outcome.Result,
                        duration,
                        result,
                        wavPath,
                        engineProviderId,
                        engineModelId,
                        outcome.InsertionStatus
                    );
                    _telemetry.Measure(context.SessionId, "transcript.chars", outcome.Result.Length, "none");
                    _telemetry.Finish(context.SessionId, "ok");
                }
                else
                {
                    // A null outcome is a delivery failure; command failures already published a
                    // terminal state, which makes this a no-op for them.
                    _telemetry.Finish(context.SessionId, "insertion_failed");
                }

                return;
            }

            var promptAction = ResolvePromptAction(context);
            var promptActionId = context.Profile?.PromptActionId;
            var promptActionUnavailable = IsPromptActionUnavailable(promptActionId, promptAction is not null);
            if (promptActionUnavailable)
            {
                Trace.WriteLine(
                    $"[Dictation] Configured prompt action '{promptActionId}' is unavailable "
                    + "(disabled, removed, or manual-only) — routing as a failure instead of falling back to ordinary text insertion."
                );
            }
            failurePrompt = promptAction?.SystemPrompt;
            var translationTarget = context.Profile?.TranslationTarget ?? _settings.Current.TranslationTargetLanguage;
            var cleanupLevel = ResolveCleanupLevel(context, promptAction);
            _telemetry.Tag(context.SessionId, "cleanup.level", cleanupLevel.ToString());
            var recordingId = Guid.NewGuid();
            var timings = usedPreviewFallback ? [] : result?.TokenTimings ?? [];
            var rescoreEligible = _vocabularyRescoring.IsEligible(
                timings, translate, engineProviderId, engineModelId
            );
            var pipelineText = rawText;
            if (rescoreEligible)
            {
                var rescoreOperation = _telemetry.Child(context.SessionId, "vocabulary_rescore");
                try
                {
                    // Timings align against the engine text, so artifact cleanup re-runs afterwards.
                    var refined = await WaitUnlessCanceledAsync(
                        ct => _vocabularyRescoring.RefineAsync(
                            new VocabularyRescoringInput(
                                recordingId,
                                result?.Text ?? rawText,
                                wav,
                                timings,
                                translate,
                                engineProviderId,
                                engineModelId
                            ),
                            ct
                        ),
                        cancelToken
                    );
                    rescoreOperation?.Finish(
                        refined.Error is null ? DiagnosticsOutcome.Ok : DiagnosticsOutcome.Failed
                    );
                    if (refined.Error is not null)
                        Trace.WriteLine("[VocabularyRescoring] " + refined.Error);
                    if (refined.Applied)
                        pipelineText = LinuxDictationFinalTextPolicy.SelectRawText(refined.Text);
                    // The service re-checks eligibility; a model or settings change in between
                    // must not leave the text booster disabled as well.
                    rescoreEligible = refined.Eligible;
                }
                catch (OperationCanceledException) when (cancelToken.IsCancellationRequested)
                {
                    rescoreOperation?.Finish(DiagnosticsOutcome.Cancelled);
                    ReportCanceled(context);
                    PublishSessionTerminal(context.SessionId, "canceled", "Canceled");
                    return;
                }
            }

            var postProcessOperation = _telemetry.Child(context.SessionId, "post_process");
            var stepTimings = new List<(string Name, TimeSpan Elapsed)>();
            var usageOnDelivery = new List<Action>();
            var pipelineResult = await WaitUnlessCanceledAsync(
                ct => _pipeline.ProcessAsync(
                    pipelineText,
                    BuildPipelineOptions(
                        context, duration, formattingLanguage, translationSourceLanguage, configuredLanguage,
                        languageHints, translate, engineSupportsTranslation, usedPreviewFallback,
                        rescoreEligible, engineProviderId, engineModelId, stepTimings,
                        usageOnDelivery: usageOnDelivery
                    ),
                    ct
                ),
                cancelToken
            );

            postProcessOperation?.Finish(DiagnosticsOutcome.Ok);
            foreach (var (stepName, elapsed) in stepTimings)
            {
                _telemetry.Measure(
                    context.SessionId,
                    $"post_process.{TelemetryNames.MeasurementSegment(stepName)}_ms",
                    elapsed.TotalMilliseconds,
                    "millisecond"
                );
            }
            var commandResult = ReadVoiceCommands(pipelineResult);
            finalText = ApplyProfileStyleFormatting(context, commandResult.Text);
            var autoEnterMode = context.Profile?.AutoEnterMode ?? ProfileAutoEnterMode.SpokenCommand;
            var pressEnter = ProfileAutoEnterPolicy.ShouldPressEnter(
                autoEnterMode,
                commandResult.AutoEnter,
                finalText,
                pipelineResult.Steps.Any(step => !step.Succeeded) || context.CleanupFallback.Occurred
            );
            var enterHeldBack = !pressEnter
                && ProfileAutoEnterPolicy.ShouldPressEnter(autoEnterMode, commandResult.AutoEnter, finalText, false);
            _telemetry.Measure(context.SessionId, "transcript.chars", finalText.Length, "none");

            // Wait for every earlier-started session to finish inserting first
            // (audit §2 H3) — but only around the delivery itself, not the
            // transcription/post-processing above, which stays concurrent. Ahead of the
            // completion events and the status/focus handoff below, so a queued session
            // can still be cancelled before anything outside the app sees it and doesn't announce
            // "Inserting…" minutes before it can deliver. Cancellation here flows to the pipeline's
            // own handler, and the terminal safety net still releases this session's slot.
            // The text is finished, so History keeps it when it can't be inserted any more.
            void KeepUndeliveredText(string? recording) => AddHistoryRecord(
                context,
                Guid.NewGuid().ToString(),
                context.RecordingStart == default ? DateTime.UtcNow : context.RecordingStart,
                rawText,
                finalText,
                duration,
                result,
                recording,
                InsertionResult.NoText,
                pipelineResult,
                cleanupLevel,
                engineProviderId,
                engineModelId,
                promptActionUnavailable
            );

            var insertionTurn = _insertionOrder.WaitForTurnAsync(context.SessionId, cancelToken);
            var queued = !insertionTurn.IsCompleted;
            try
            {
                await ReportLongInsertionWaitAsync(context, insertionTurn).ConfigureAwait(false);
                await insertionTurn.ConfigureAwait(false);

                // The point of no return: webhooks, plugins and the target app get the text next.
                CommitOutcome(context);
            }
            catch (OperationCanceledException) when (queued)
            {
                // The recording is deleted with the cancel.
                KeepUndeliveredText(recording: null);
                throw;
            }

            TranscriptionCompleted?.Invoke(this, finalText);
            // The orchestrator has the effective language entering post-processing,
            // the capability-gated translate task, and the actual step outcomes,
            // so it resolves the readback language itself and opts out of
            // SpeechFeedbackService's configured-language fallback.
            TryPublishSessionSpeechFeedback(
                context,
                () => _speechFeedback.BeginAnnounceTranscriptionComplete(
                    finalText,
                    LinuxDictationReadbackLanguagePolicy.Resolve(
                        formattingLanguage,
                        configuredLanguage,
                        translate && engineSupportsTranslation,
                        translationTarget,
                        pipelineResult.Steps
                    ),
                    false
                )
            );
            var pasteLanguage = LinuxDictationReadbackLanguagePolicy.Resolve(
                formattingLanguage,
                configuredLanguage,
                translate && engineSupportsTranslation,
                translationTarget,
                pipelineResult.Steps,
                rewritesKeepLanguage: true
            );
            _models.PluginManager.EventBus.Publish(
                new TranscriptionCompletedEvent
                {
                    RawText = rawText,
                    Text = finalText,
                    DetectedLanguage = result?.DetectedLanguage,
                    DurationSeconds = duration,
                    EngineUsed = engineProviderId,
                    ModelId = engineModelId,
                    ProfileName = context.Profile?.Name,
                    AppName = context.AppTitle,
                    AppProcessName = context.AppProcess,
                    Url = context.AppUrl,
                }
            );
            PublishSessionResult(
                new DictationSessionResult(
                    context.SessionId,
                    "ready",
                    finalText,
                    rawText,
                    result?.DetectedLanguage,
                    duration,
                    engineProviderId,
                    engineModelId
                )
            );
            transcriptionCompletedPublished = true;

            var actionPlugin = ResolveActionPlugin(promptAction);
            var actionPluginUnavailable = IsActionPluginTargetUnavailable(
                promptAction?.TargetActionPluginId,
                actionPlugin is not null
            );
            if (actionPluginUnavailable)
            {
                Trace.WriteLine(
                    $"[Dictation] Configured action plugin target "
                    + $"'{promptAction?.TargetActionPluginId}' is unavailable (disabled, removed, "
                    + "or renamed) — routing as a failure instead of falling back to ordinary text "
                    + "insertion (audit §2 M2)."
                );
            }

            // Yield focus before any synthesized keystroke: on Wayland a
            // visible overlay can still hold keyboard focus, and ydotool's
            // virtual keyboard fires Ctrl+V to whatever has focus. wtype on
            // GNOME/KDE was always compositor-rejected, so this was latent
            // until the ydotool backend was added.
            if (
                actionPlugin is null
                && !actionPluginUnavailable
                && !promptActionUnavailable
                && !commandResult.CancelInsertion
            )
            {
                // Surface the inject phase so `typewhisper status` reports
                // `injecting` while a long transcript is still being typed.
                ReportStatus(context, Localization.Loc.Instance["Overlay.Inserting"], DictationOverlayPhase.Injecting);
                await YieldFocusForInsertionAsync().ConfigureAwait(false);
            }

            // Pad with a trailing space so back-to-back dictations don't run together (an auto
            // paste below may fit the text to the cursor instead). Only the insertion and
            // TextInsertedEvent use this; history and completion events keep finalText.
            var insertionText = DictationInsertionTextFormatter.TextForInsertion(finalText);

            var insertionOperation = _telemetry.Child(context.SessionId, "insert");
            var insertionStrategy = ResolveInsertionStrategy(context.AppProcess);
            insertionOperation?.SetTag("insertion.strategy", insertionStrategy.ToString());
            InsertionResult insertion;
            ActionPluginExecutionResult? actionExecutionResult = null;
            var insertionThrew = false;
            var enterSuppressed = false;
            var targetApp = ProfileTargetApp.Of(context.Profile);
            string? targetAppNotice = null;
            try
            {
                // Final lock check before synthesizing any keystroke, re-evaluated
                // AFTER the insertion-order wait above. A lock only cancels the live
                // recording and spoken commands, not a dictation that is being
                // transcribed or queued — this authoritative check keeps
                // synthesized paste/type off the lock screen.
                if (!_sessionActivityMonitor.IsInputAllowed)
                {
                    _telemetry.Finish(context.SessionId, "canceled");
                    Trace.WriteLine("[Dictation] Insertion suppressed: session locked or inactive.");
                    ReportCanceled(context);
                    FinishInsertion(context);
                    KeepUndeliveredText(wavPath);
                    RecordUsage(usageOnDelivery);
                    return;
                }

                if (commandResult.CancelInsertion)
                {
                    insertion = InsertionResult.NoText;
                }
                else if (actionPluginUnavailable || promptActionUnavailable)
                {
                    insertion = InsertionResult.ActionUnavailable;
                }
                else if (actionPlugin is not null
                    && pipelineResult.VoiceCommands is { } spokenCommands
                    && string.IsNullOrWhiteSpace(spokenCommands.Text))
                {
                    // Only a command was said, so the action has nothing to work on.
                    insertion = InsertionResult.NoText;
                }
                else if (actionPlugin is not null)
                {
                    insertionOperation?.SetTag("insertion.kind", "action");
                    if (queued)
                    {
                        // Nothing else replaces the waiting message while the action runs.
                        ReportStatus(context, Localization.Loc.Instance["Overlay.ProcessingPromptAction"],
                            DictationOverlayPhase.Transcribing);
                    }

                    actionExecutionResult = await ExecuteActionPluginAsync(
                        actionPlugin,
                        context,
                        finalText,
                        rawText,
                        result?.DetectedLanguage
                    ).ConfigureAwait(false);
                    insertion = actionExecutionResult.Success
                        ? InsertionResult.ActionHandled
                        : InsertionResult.ActionFailed;
                }
                else if (targetApp is not null)
                {
                    insertionOperation?.SetTag("insertion.kind", "target_app");
                    (insertion, targetAppNotice, enterSuppressed) = await DeliverToTargetAppAsync(
                        context, targetApp, insertionText, pressEnter, cancelToken
                    ).ConfigureAwait(false);
                }
                else
                {
                    var autoPaste = _settings.Current.AutoPaste;
                    var autoEnter = pressEnter;
                    if ((autoPaste || autoEnter) && !await IsDeliveryTargetStillFocusedAsync(context))
                    {
                        enterSuppressed = autoEnter;
                        autoPaste = false;
                        autoEnter = false;
                    }

                    // A locked field is refocused (which can change its selection) only inside the
                    // insertion, and Copy Only never pastes, so both keep the plain trailing space.
                    if (autoPaste
                        && insertionText.Length > 0
                        && context.LockedFocusField is null
                        && insertionStrategy is not TextInsertionStrategy.CopyOnly
                        && CanReadInsertionContext(context, out var field))
                    {
                        var insertionContext = await ReadInsertionContextAsync(field, cancelToken)
                            .ConfigureAwait(false);
                        // After a focus move or client stop during the read, the keystrokes could land elsewhere.
                        if (!await IsDeliveryTargetStillFocusedAsync(context)
                            || _atSpiClient?.IsRunning != true
                            || _atSpiClient.CurrentFocusedElement != field)
                        {
                            enterSuppressed = autoEnter;
                            autoPaste = false;
                            autoEnter = false;
                        }
                        else
                        {
                            // Consent withdrawn since the read: the field's text must not be used.
                            insertionText = DictationInsertionTextFormatter.TextForInsertion(
                                finalText,
                                IsInsertionContextAllowed() ? insertionContext : null,
                                _settings.Current.StripFinalPeriodFromStandaloneValues,
                                pasteLanguage
                            );
                        }
                    }

                    insertion = await _textInsertion.InsertTextAsync(
                        new TextInsertionRequest(
                            insertionText,
                            autoPaste,
                            context.WindowId,
                            context.AppProcess,
                            context.AppTitle,
                            autoEnter,
                            insertionStrategy,
                            context.LockedFocusField,
                            TargetStillFocusedCheck(context)
                        )
                    );
                }

                // Both before the slot is free, so they follow the order of the insertions. Neither waits for anything.
                if (
                    insertion
                    is InsertionResult.Pasted
                    or InsertionResult.Typed
                    or InsertionResult.CopiedToClipboard
                )
                {
                    _models.PluginManager.EventBus.Publish(
                        new TextInsertedEvent { Text = insertionText, AppName = targetApp ?? context.AppTitle }
                    );
                }

                if (targetApp is null && ShouldArmTargetAppLearning(insertion, actionPlugin, insertionText))
                {
                    // Fire-and-forget: arm a bounded tracking window on the field that just
                    // received the text, so a follow-up type-over is learned silently. Mirrors
                    // the memory-extraction hook below — never blocks the dictation path.
                    // ReSharper disable once MethodSupportsCancellation -- background arm; not tied to the dictation token.
                    FireAndLog(
                        () => _targetAppLearning.ArmAsync(insertionText, context.CorrectionTrace),
                        "target-app correction learning"
                    );
                }
                else if (insertion is InsertionResult.Pasted or InsertionResult.Typed)
                {
                    // Nothing to learn from this text, and the one before it is no longer the last.
                    FireAndLog(_targetAppLearning.StopWatchingAsync, "target-app correction learning");
                }
            }
            catch (OperationCanceledException) when (cancelToken.IsCancellationRequested)
            {
                _telemetry.Finish(context.SessionId, "canceled");
                Trace.WriteLine(
                    $"[Dictation] Action canceled by user "
                    + $"(action='{actionPlugin?.ActionId ?? "<none>"}')."
                );
                ReportCanceled(context);
                FinishInsertion(context);
                return;
            }
            catch (Exception ex)
            {
                // Insertion/action failures must NOT republish the dictation
                // as a transcription failure — TranscriptionCompletedEvent has
                // already fired. Surface a separate insertion-failure status.
                var safeMessage = SanitizeForDisplay(ex.Message, rawText, finalText, failurePrompt,
                    context.StreamingFinalText, context.RecoveredPartialPreview);
                Trace.WriteLine(
                    $"[Dictation] Text insertion/action failed (target='{context.AppProcess}', "
                    + $"action='{actionPlugin?.ActionId ?? "<none>"}'): {ex.GetType().Name}: {safeMessage}\n{ex.StackTrace}"
                );
                ReportStatus(context, Localization.Loc.Instance.GetString("Overlay.InsertionFailedWithReason", safeMessage));
                FinishInsertion(context);
                CaptureDiagnostic(ex, "dictation.insert", engineProviderId, engineModelId);
                ShowFeedback(context, Localization.Loc.Instance["Overlay.InsertionFailed"], true);
                insertion = ClassifyThrownInsertionFailure(actionPlugin is not null);
                insertionThrew = true;
            }

            insertionOperation?.SetTag("insertion.result", insertion.ToString());
            var insertionFailed = IsInsertionFailure(insertion, insertionThrew);
            insertionOperation?.Finish(insertionFailed ? DiagnosticsOutcome.Failed : DiagnosticsOutcome.Ok);

            var extractMemory = false;
            if (!insertionThrew)
            {
                var completionMessage = actionExecutionResult?.Message ?? insertion switch
                {
                    InsertionResult.Pasted when commandResult.AutoEnter && finalText.Length == 0 =>
                        Localization.Loc.Instance["Overlay.PressedEnter"],
                    InsertionResult.Pasted or InsertionResult.Typed when targetApp is not null && enterSuppressed =>
                        Localization.Loc.Instance.GetString("Overlay.TargetAppEnterSkipped", targetApp),
                    InsertionResult.Pasted or InsertionResult.Typed =>
                        Localization.Loc.Instance.GetString("Overlay.TypedChars", finalText.Length),
                    InsertionResult.CopiedToClipboard when targetAppNotice is not null => targetAppNotice,
                    InsertionResult.CopiedToClipboard =>
                        ClipboardFallbackMessage(
                            targetApp ?? context.AppProcess, targetApp is null ? context.LockedFocusField : null),
                    InsertionResult.ActionHandled => Localization.Loc.Instance["ActionResult.Completed"],
                    InsertionResult.ActionFailed => Localization.Loc.Instance["ActionResult.Failed"],
                    InsertionResult.ActionUnavailable => Localization.Loc.Instance[promptActionUnavailable
                        ? "Overlay.PromptActionUnavailable" : "Overlay.ActionDestinationUnavailable"],
                    InsertionResult.MissingClipboardTool => ClipboardToolMissingMessage(),
                    InsertionResult.MissingPasteTool => Localization.Loc.Instance.GetString(
                        "TextInsertion.FailedWithHint", _commands.GetSnapshot().PasteToolInstallHint),
                    InsertionResult.Failed when _textInsertion.LastTypingDeliveredPartialText =>
                        Localization.Loc.Instance["TextInsertion.FailedPartway"],
                    InsertionResult.Failed
                        when _textInsertion.LastFailureReason is InsertionFailureReason.WtypeXWaylandTarget =>
                        Localization.Loc.Instance["TextInsertion.WtypeXWaylandFailed"],
                    InsertionResult.Failed =>
                        Localization.Loc.Instance["TextInsertion.FailedNoClipboard"],
                    InsertionResult.NoText when commandResult.CancelInsertion =>
                        Localization.Loc.Instance["Overlay.DictationCanceled"],
                    InsertionResult.NoText when enterSuppressed =>
                        Localization.Loc.Instance["Overlay.EnterSuppressed"],
                    _ => Localization.Loc.Instance["Overlay.Done"],
                };
                var isError =
                    insertion
                        is InsertionResult.Failed
                        or InsertionResult.ActionFailed
                        or InsertionResult.ActionUnavailable
                        or InsertionResult.MissingClipboardTool
                        or InsertionResult.MissingPasteTool
                    || (insertion is InsertionResult.CopiedToClipboard && targetAppNotice is not null);
                var isCanceled =
                    insertion is InsertionResult.NoText && commandResult.CancelInsertion;
                if (!isCanceled && ReportedFailureNotice(context, rawText, finalText) is { } failureNotice)
                {
                    // Other insertion results never press Enter, so there the failure isn't the reason.
                    if (enterHeldBack && insertion is InsertionResult.Pasted or InsertionResult.Typed)
                    {
                        failureNotice = Localization.Loc.Instance.GetString("Overlay.EnterNotPressed", failureNotice);
                    }
                    completionMessage = $"{completionMessage} {failureNotice}";
                    actionExecutionResult = actionExecutionResult is null
                        ? null
                        : actionExecutionResult with { Message = completionMessage };
                }
                ReportStatus(context, completionMessage);
                extractMemory = _settings.Current.MemoryEnabled && _memory.TryClaimExtraction(finalText);
                // Only now: the next insertion resets the failure details read above, and its status comes next.
                FinishInsertion(context);
                if (actionExecutionResult is not null)
                {
                    ShowActionFeedback(context, actionExecutionResult);
                }
                else
                {
                    ShowFeedback(context, completionMessage, isError, isCanceled);
                }
            }

            var transcriptionId = Guid.NewGuid().ToString();
            var timestamp =
                context.RecordingStart == default ? DateTime.UtcNow : context.RecordingStart;
            _recentTranscriptions.RecordTranscription(
                transcriptionId,
                finalText,
                timestamp,
                context.AppTitle,
                context.AppProcess
            );

            // Memory extraction is itself an LLM call. When provenance capture is
            // active, run it (awaited) before writing history so its request is
            // recorded on the entry; otherwise keep it fire-and-forget so the
            // common path isn't delayed by the extraction round-trip.
            Task? memoryBeforeHistory = null;
            if (extractMemory
                && _promptProcessing.TryResolveDefaultProvider() is var (memoryLlm, memoryModel))
            {
                if (context is { Capture: not null, PersistLlmCalls: true })
                {
                    // ReSharper disable once MethodSupportsCancellation -- best-effort memory extraction; awaited only to record its provenance before history, deliberately not tied to the recording's cancellation token (mirrors the fire-and-forget sibling below).
                    memoryBeforeHistory = _memory.ExtractAndStoreAsync(finalText, memoryLlm, memoryModel, context.Capture);
                }
                else
                {
                    // ReSharper disable once MethodSupportsCancellation -- fire-and-forget background memory extraction; intentionally not tied to a cancellation token.
                    FireAndLog(() => _memory.ExtractAndStoreAsync(finalText, memoryLlm, memoryModel), "memory extraction");
                }
            }

            // Writes to disk, so after everything whose order a slow write could turn round.
            RecordUsage(usageOnDelivery);

            if (memoryBeforeHistory is not null)
            {
                try
                {
                    await memoryBeforeHistory;
                }
                catch (Exception ex)
                {
                    // Extraction is best-effort; never let it fail the dictation.
                    Trace.WriteLine($"[Dictation] memory extraction failed: {ex.GetType().Name}: {FailureMessageSanitizer.Sanitize(ex.Message, rawText, finalText, failurePrompt, context.StreamingFinalText, context.RecoveredPartialPreview)}");
                }
            }

            // Always record statistics and add a history entry only when history saving
            // is enabled, last so stats reflect the just-completed capture
            // (and any memory-extraction provenance recorded above).
            AddHistoryRecord(
                context,
                transcriptionId,
                timestamp,
                rawText,
                finalText,
                duration,
                result,
                wavPath,
                insertion,
                pipelineResult,
                cleanupLevel,
                engineProviderId,
                engineModelId,
                promptActionUnavailable,
                actionExecutionResult?.AbandonReason
            );
            _telemetry.Finish(context.SessionId, insertionFailed ? "insertion_failed" : "ok");
        }
        catch (Exception) when (!TryCommitOutcome(context))
        {
            _telemetry.Finish(context.SessionId, "canceled");
            // User pressed Escape while the post-processing pipeline (LLM
            // cleanup, translation, plugin processors) was running. Surface
            // "Canceled" rather than a transcription failure regardless of
            // whether TranscriptionCompletedEvent had fired.
            Trace.WriteLine("[Dictation] Pipeline canceled by user.");
            ReportCanceled(context);
            if (!transcriptionCompletedPublished)
            {
                PublishSessionTerminal(context.SessionId, "canceled", "Canceled");
            }
        }
        catch (Exception ex) when (!transcriptionCompletedPublished)
        {
            // Failures before TranscriptionCompletedEvent fires (post-processing,
            // voice-command parsing) surface as transcription failures.
            var safeMessage = SanitizeForDisplay(ex.Message, rawText, finalText, failurePrompt,
                context.StreamingFinalText, context.RecoveredPartialPreview);
            // Both before the slot is free, so the next dictation's status and events come after them.
            ReportStatus(context, Localization.Loc.Instance.GetString("Overlay.TranscriptionFailedWithReason", safeMessage));
            _models.PluginManager.EventBus.Publish(
                new TranscriptionFailedEvent
                {
                    ErrorMessage = safeMessage, ModelId = engineModelId, AppName = context.AppTitle,
                }
            );
            FinishInsertion(context);
            CaptureDiagnostic(ex, "dictation.post-process", engineProviderId, engineModelId);
            _telemetry.Finish(context.SessionId, "failed");
            Trace.WriteLine($"[Dictation] Post-transcription processing failed: {ex.GetType().Name}: {safeMessage}\n{ex.StackTrace}");
            TryPublishSessionSpeechFeedback(
                context,
                () => _speechFeedback.BeginAnnounceError(safeMessage)
            );
            var feedbackText = ex is InvalidOperationException
                ? safeMessage
                : Localization.Loc.Instance["Overlay.TranscriptionFailed"];
            ShowFeedback(context, feedbackText, true);
            var savedToHistory = AddFailedHistoryRecord(context, wavPath, duration, rawText ?? "", TranscriptionRecordStatus.ProcessingFailed,
                ex.Message, engineProviderId, engineModelId, failurePrompt);
            if (!savedToHistory)
            {
                ShowHistorySaveFailure(context);
            }
            PublishSessionTerminal(context.SessionId, "failed", safeMessage);
        }
        catch (Exception ex)
        {
            FinishInsertion(context);
            CaptureDiagnostic(ex, "dictation.bookkeeping", engineProviderId, engineModelId);
            _telemetry.Finish(context.SessionId, "failed");
            // Something after TranscriptionCompletedEvent threw (e.g. history
            // persistence). Don't republish a Failed event for an already-announced
            // dictation.
            Trace.WriteLine($"[Dictation] Post-completion bookkeeping failed: {ex.GetType().Name}: {FailureMessageSanitizer.Sanitize(ex.Message, rawText, finalText, failurePrompt)}\n{ex.StackTrace}");
        }
    }

    private void CaptureDiagnostic(
        Exception exception, string operation, string? providerId = null, string? modelId = null)
    {
        if (exception is OperationCanceledException)
        {
            return;
        }
        var tags = new Dictionary<string, string>();
        if (providerId is not null)
        {
            tags["engine.provider"] = providerId;
        }
        if (modelId is not null)
        {
            tags["engine.model"] = TelemetryNames.SanitizeModelId(modelId);
        }
        try
        {
            _diagnostics?.CaptureException(exception, operation, tags);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[Telemetry] Error capture failed: {ex.Message}");
        }
    }

    internal static string TraceTranscriptionFailure(
        Exception exception, RecordingContext context, string? rawText, string? finalText, string? prompt)
    {
        var message = SanitizeForDisplay(exception.Message,
            rawText, finalText, prompt, context.StreamingFinalText, context.RecoveredPartialPreview);
        Trace.WriteLine($"[Dictation] Transcription failed: {exception.GetType().Name}: {message}\n{exception.StackTrace}");
        return message;
    }

    internal static string ClassifyPostStopTerminal(
        Exception _,
        CancellationToken callerToken
    )
    {
        return callerToken.IsCancellationRequested ? "canceled" : "failed";
    }

    private PromptAction? ResolvePromptAction(RecordingContext context)
    {
        return ResolveAutoPromptAction(context.Profile?.PromptActionId, _promptActions.EnabledActions);
    }

    private async Task<string> RunPromptActionAsync(
        RecordingContext context,
        PromptAction promptAction,
        string text,
        CancellationToken token
    )
    {
        try
        {
            Trace.WriteLine($"[Dictation] Running prompt action '{promptAction.Name}'...");
            ReportStatus(
                context,
                Localization.Loc.Instance.GetString("Overlay.RunningPromptAction", promptAction.Name),
                DictationOverlayPhase.Transcribing
            );

            var retryBudget = new LlmRequestRetryBudget();
            var (result, streamFaulted) = await RunPromptActionStreamWithFallbackAsync(
                _promptProcessing.ProcessStreamingAsync(promptAction, text, context.Capture, token,
                    retryBudget: retryBudget, memorySourceId: context.Profile?.MemorySourceId),
                () => _promptProcessing.ProcessAsync(
                    promptAction,
                    text,
                    context.Capture,
                    token,
                    retryBudget: retryBudget,
                    memorySourceId: context.Profile?.MemorySourceId
                ),
                accumulated =>
                {
                    if (IsCanceled())
                    {
                        return;
                    }

                    // Match ReportStatus(context,...)/ShowFeedback(context,...): a
                    // newer session that has taken over the overlay must not have its
                    // LlmResponseText clobbered by an older session's still-running
                    // prompt action (audit §2 H3). The event still publishes
                    // unconditionally for non-overlay observers.
                    if (IsContextStillOwningOverlay(context))
                    {
                        SetOverlayState(
                            context,
                            state => state with { LlmResponseText = accumulated }
                        );
                    }

                    if (IsCanceled())
                    {
                        return;
                    }

                    _models.PluginManager.EventBus.Publish(
                        new LlmResponseTokenEvent
                        {
                            AccumulatedText = accumulated,
                            StepName = PostProcessingStepNames.Llm,
                        }
                    );
                },
                token,
                retryBudget
            );
            // A provider that ignores the cancel gets here after the dictation is gone.
            context.CancelToken.ThrowIfCancellationRequested();
            token.ThrowIfCancellationRequested();
            _models.PluginManager.EventBus.Publish(
                new LlmResponseTokenEvent
                {
                    AccumulatedText = result,
                    IsFinal = true,
                    Faulted = streamFaulted,
                    StepName = PostProcessingStepNames.Llm,
                });

            return result;
        }
        // Whatever a cancelled request ends with is not a failed prompt action.
        catch (Exception) when (IsCanceled())
        {
            throw;
        }
        catch (Exception ex)
        {
            var sanitized = SanitizeForDisplay(ex.Message, text, promptAction.SystemPrompt);
            Trace.WriteLine($"[Dictation] {ex.GetType().Name}: Prompt action '{promptAction.Name}' failed: {sanitized}");
            ReportStatus(context, Localization.Loc.Instance.GetString("Overlay.PromptActionFailed", promptAction.Name, sanitized));
            throw ex is PluginRequestException failure
                ? new PluginRequestException(sanitized,
                    failure.FailureKind, failure.HttpStatusCode, failure.RetryAfter, failure.IsTransient)
                : new InvalidOperationException(sanitized);
        }

        // The provider's token follows the dictation's with a delay.
        bool IsCanceled() => context.CancelToken.IsCancellationRequested || token.IsCancellationRequested;
    }

    internal static async Task<PromptActionStreamOutcome> RunPromptActionStreamWithFallbackAsync(
        IAsyncEnumerable<string> source,
        Func<Task<string>> runBatch,
        Action<string> onAccumulated,
        CancellationToken token,
        LlmRequestRetryBudget? retryBudget = null
    )
    {
        var pump = new LlmStreamPump(onAccumulated);
        var streamed = await pump.RunAsync(source, token);
        if (retryBudget is { RequestStreamed: false })
        {
            pump.ThrowIfFaulted();
            return new PromptActionStreamOutcome(streamed, false);
        }

        pump.ThrowIfNonRetryableFault();

        // Once output has started, restarting as batch could duplicate work. Before the
        // first token, only request-shape or unclassified failures may use compatibility
        // fallback despite being non-transient; authentication and explicit no-retry
        // failures must retain the provider's decision.
        if (pump.Failure is { } failure
            && (pump.ReceivedAnyChunk || failure is PluginRequestException
            {
                IsTransient: false,
                FailureKind: not (PluginRequestFailureKind.InvalidRequest or PluginRequestFailureKind.Unknown),
            }))
            ExceptionDispatchInfo.Capture(failure).Throw();

        var result = pump.Faulted || !pump.ReceivedAnyChunk
            ? await runBatch()
            : streamed;
        return new PromptActionStreamOutcome(result, pump.Faulted);
    }

    internal sealed record PromptActionStreamOutcome(string Text, bool StreamFaulted);

    // A weak model handed a non-generative command sometimes echoes an empty container instead of
    // refusing; never type that into the app.
    private static bool IsTrivialCommandResult(string result)
    {
        var trimmed = result.Trim();
        return trimmed is "{}" or "[]" or "\"\"" or "''" or "``" or "null";
    }

    private static string BuildCreateSystemPrompt()
    {
        return """
               You carry out a spoken instruction and produce text to insert at the user's cursor.
               The user's message is that instruction. Follow it directly and concisely, and produce
               ONLY the resulting text — no preamble, no surrounding quotes, no explanation, and no
               markdown code fences.
               """;
    }

    /// <summary>
    ///     Handles a keyphrase-prefixed spoken command: routes edit-vs-create by whether text is
    ///     selected, then transforms the selection or generates new text, streaming the result
    ///     straight onto the page. Escape aborts mid-flight through the dictation's own token.
    /// </summary>
    private async Task<SpokenCommandOutcome?> RunSpokenCommandAsync(
        string command,
        RecordingContext context,
        CancellationToken cancelToken
    )
    {
        // Linked so Escape reaches the command through the dictation, and registered in the set so a
        // session-loss discard cancels it as well.
        using var commandCts = CancellationTokenSource.CreateLinkedTokenSource(cancelToken);
        lock (_activeCommandCtsSet)
        {
            _activeCommandCtsSet.Add(commandCts);
        }

        var commandToken = commandCts.Token;
        string? failureInput = null;
        string? failureOutput = null;
        string? failurePrompt = null;

        try
        {
            // Reject a spoken command born after the session locked, WITHOUT synthesizing any
            // keystroke into the lock screen. Registering commandCts before this check makes it
            // atomic against a concurrent session-loss discard: a discard landing after
            // registration cancels commandCts (caught here), one landing before is caught by this
            // IsInputAllowed read. Inside the try so the ownership-aware finally (set removal +
            // conditional Escape disarm) still runs.
            if (!_sessionActivityMonitor.IsInputAllowed
                || cancelToken.IsCancellationRequested || commandToken.IsCancellationRequested)
            {
                // A user cancel goes to the handler below, which also takes the progress overlay down.
                cancelToken.ThrowIfCancellationRequested();
                Trace.WriteLine("[Dictation] Spoken command suppressed: session locked or inactive.");
                PublishSessionTerminal(context.SessionId, "canceled", "Canceled");
                return null;
            }

            if (_promptProcessing.HasNoProviderForRequest(_settings.Current.SpokenCommandLlmProvider))
            {
                var noProvider = Localization.Loc.Instance["Command.NoProvider"];
                CommitOutcome(context);
                ReportStatus(context, noProvider);
                ShowFeedback(context, noProvider, true);
                PublishSessionTerminal(context.SessionId, "failed", noProvider);
                return null;
            }

            ReportStatus(context, Localization.Loc.Instance["Command.Thinking"]);

            // Match a saved transform action by name first — pure, no side effects, safe before any
            // clipboard probe. A matched action IS an in-place transform, so it needs a selection to
            // operate on just as an explicit "fix this" would — UNLESS the command opens with a
            // creation verb ("write an email to Bob" incidentally shares words with a "Write Email"
            // prompt). That's a from-scratch request, so let it create rather than forcing a selection
            // probe and failing with "Nothing highlighted". An explicit selection cue still wins.
            var matchedAction = SpokenCommandActionMatcher.Match(command, CommandTransformActions());
            var wantsSelection =
                (matchedAction is not null && !SpokenCommandIntent.OpensWithCreationVerb(command))
                || SpokenCommandIntent.RefersToSelection(command);

            // The guard above ran before the match, on the spoken-command selection; a matched
            // saved action brings its own override. Re-check with the selection that will actually
            // serve the request, before the clipboard probe and the provider call.
            var commandProviderProblem = _promptProcessing.TryDescribeSelectedProviderProblem(
                wantsSelection && matchedAction is not null
                    ? matchedAction.ProviderOverride
                    : _settings.Current.SpokenCommandLlmProvider
            );
            if (commandProviderProblem is not null)
            {
                CommitOutcome(context);
                ReportStatus(context, commandProviderProblem);
                ShowFeedback(context, commandProviderProblem, true);
                PublishSessionTerminal(context.SessionId, "failed", commandProviderProblem);
                return null;
            }

            PromptAction action;
            string input;
            bool wrapInput;
            Func<Task<bool>>? selectionStillTargeted = null;
            if (wantsSelection)
            {
                // Only an edit/transform needs the selection. Capturing it synthesizes a copy, so
                // probe here and nowhere else — a pure create command must never fire a copy keystroke
                // at the focused app. Terminals map plain Ctrl+C to SIGINT, so the probe uses
                // Ctrl+Shift+C there (and still can't read a TUI editor's internal selection).
                var targetIsTerminal = TextInsertionService.IsTerminalApp(context.AppProcess);
                // Focus may have moved during transcription: a copy chord sent now would read another
                // app's selection and hand it to the provider. Unverifiable targets keep the old probe;
                // their result still only reaches the clipboard.
                if (CanVerifyTargetWindow(context) && !await IsVerifiedTargetFocusedAsync(context))
                {
                    var moved = Localization.Loc.Instance["Command.FocusMoved"];
                    CommitOutcome(context);
                    ReportStatus(context, moved);
                    ShowFeedback(context, moved, false);
                    PublishSessionTerminal(context.SessionId, "discarded", moved);
                    return null;
                }

                var selectedText = await _textInsertion.CaptureSelectedTextAsync(targetIsTerminal, cancelToken);
                if (string.IsNullOrWhiteSpace(selectedText))
                {
                    // Transform intent with nothing selected has nowhere to land — hint and stop. A
                    // matched saved action lands here too: with no selection it has nothing to work on.
                    // Terminal TUI editors (Neovim, less, …) keep the selection internal, so the copy
                    // probe legitimately comes back empty — say that instead of "Nothing highlighted".
                    var nothing = targetIsTerminal
                        ? Localization.Loc.Instance["Command.NoTerminalSelection"]
                        : Localization.Loc.Instance["Command.NothingHighlighted"];
                    CommitOutcome(context);
                    ReportStatus(context, nothing);
                    ShowFeedback(context, nothing, false);
                    PublishSessionTerminal(context.SessionId, "discarded", nothing);
                    return null;
                }

                // Matched saved action, else an ad-hoc transform of the selection. Edit wraps the
                // selection as untrusted data.
                action = matchedAction
                         ?? BuildTransientCommandAction(
                             "spoken-command-edit",
                             TransformSelectionService.BuildTransformPrompt(selectedText, command)
                         );
                input = selectedText;
                wrapInput = true;
                // Re-probe before replacing: another field no longer copies the same text. Only probe
                // a confirmed window — the copy chord would interrupt a terminal.
                selectionStillTargeted = async () =>
                    CanVerifyTargetWindow(context)
                    && await IsVerifiedTargetFocusedAsync(context).ConfigureAwait(false)
                    && string.Equals(
                        await _textInsertion.CaptureSelectedTextAsync(targetIsTerminal, cancelToken).ConfigureAwait(false),
                        selectedText,
                        StringComparison.Ordinal
                    );
            }
            else
            {
                // Create sends the command unwrapped as an instruction and never touches the
                // clipboard, so it fires no Ctrl+C (SIGINT) at the focused app.
                action = BuildTransientCommandAction(
                    "spoken-command-create",
                    BuildCreateSystemPrompt()
                );
                input = command;
                wrapInput = false;
            }

            Trace.WriteLine(
                $"[Command] routing wantsSelection={wantsSelection} "
                + $"matchedSaved={matchedAction is not null} action={action.Id}"
            );

            var applyingStatus = matchedAction is not null
                ? Localization.Loc.Instance.GetString("Command.ApplyingPrompt", matchedAction.Name)
                : Localization.Loc.Instance["Command.ApplyingOneOff"];
            ReportStatus(context, applyingStatus);

            // Streaming types each chunk directly, so it may only run where that matches what the
            // one-shot insert would do: auto-paste on, a non-terminal target, and either the user
            // forced DirectTyping or an Auto target the app policy already types into (browsers,
            // Codex). A terminal result must be generated in one pass because a later stream chunk
            // can introduce a newline; the one-shot insertion can then safely paste multiline text
            // with Ctrl+Shift+V while preserving direct typing for a single-line result. Everything
            // else (copy-only, or an Auto GUI/unknown target the one-shot would paste) also routes
            // through that one-shot insert. Locked fields also need its exact-focus gate. Both
            // strategies also need a chain that types non-ASCII (not ydotool or X11's xdotool):
            // a later chunk may hold it after earlier ASCII chunks were typed, leaving a truncated
            // prefix. The one-shot types an ASCII result and pastes or copies a non-ASCII one.
            failureInput = input;
            failurePrompt = action.SystemPrompt;
            var strategy = ResolveInsertionStrategy(context.AppProcess);
            var canStreamDirectly = _settings.Current.AutoPaste
                && context.LockedFocusField is null
                && !TextInsertionService.IsTerminalApp(context.AppProcess)
                && _textInsertion.CanTypeNonAscii
                && (strategy is TextInsertionStrategy.DirectTyping
                    || (strategy is TextInsertionStrategy.Auto
                        && TextInsertionService.AppPrefersDirectTyping(context.AppProcess, context.AppTitle)));

            if (!canStreamDirectly)
            {
                var oneShot = await WaitUnlessCanceledAsync(
                    ct => _promptProcessing.ProcessAsync(action, input, context.Capture, ct, wrapInput,
                        memorySourceId: context.Profile?.MemorySourceId),
                    commandToken
                ).ConfigureAwait(false);
                failureOutput = oneShot;
                if (string.IsNullOrWhiteSpace(oneShot) || IsTrivialCommandResult(oneShot))
                {
                    CommitOutcome(context);
                    var empty = Localization.Loc.Instance["Command.NoResult"];
                    ReportStatus(context, empty);
                    ShowFeedback(context, empty, true);
                    PublishSessionTerminal(context.SessionId, "failed", empty);
                    return null;
                }

                var oneShotInsertion = await CompleteViaOneShotInsertionAsync(context, oneShot, selectionStillTargeted);
                return SpokenCommandOutcomeFor(input, oneShot, oneShotInsertion);
            }

            // Keep the named StreamCommandResult: `stream.Text/TypingFailed/TypedAnything` read
            // clearer than three loose locals and let the state test below use a property pattern.
            // ReSharper disable once UseDeconstruction
            var stream = await StreamCommandOntoPageAsync(
                action,
                input,
                wrapInput,
                context.Profile?.MemorySourceId,
                context.Capture,
                context.AppProcess,
                async () =>
                {
                    SetOverlayState(context, state =>
                        state with
                        {
                            IsOverlayVisible = false,
                            ShowFeedback = false,
                            FeedbackText = null,
                            ActionResultUrl = null,
                            NotificationIconName = null,
                            FeedbackDurationMilliseconds = null,
                            LlmResponseText = null,
                            PartialText = null,
                        }
                    );
                    // Re-activate the window the command was issued from before typing the first
                    // chunk: a focus change during the LLM round-trip would otherwise send output
                    // into whatever app is now active. Mirrors the one-shot insert's focus step and
                    // covers the pre-type yield too (it delays as well). A false result means focus
                    // couldn't be confirmed, so streaming aborts to the safe one-shot fallback.
                    if (selectionStillTargeted is not null)
                    {
                        return await selectionStillTargeted().ConfigureAwait(false);
                    }

                    return await _textInsertion.FocusWindowAsync(context.WindowId).ConfigureAwait(false)
                           && await IsDeliveryTargetStillFocusedAsync(context).ConfigureAwait(false);
                },
                () =>
                {
                    // The linked token follows a cancel with a delay, long enough to type one more chunk.
                    if (cancelToken.IsCancellationRequested)
                    {
                        // ReSharper disable once AccessToDisposedClosure -- only runs while the stream is awaited here.
                        commandCts.Cancel();
                    }

                    commandToken.ThrowIfCancellationRequested();
                },
                commandToken
            );

            var result = stream.Text;
            failureOutput = result;
            // The one-shot fallback at the end still checks the target, so it commits by itself.
            var needsOneShot = stream is { Faulted: false, TypingFailed: true, TypedAnything: false }
                               && !IsWhitespaceOrTrivialResult(result);
            if (!needsOneShot)
            {
                CommitOutcome(context);
            }

            if (string.IsNullOrWhiteSpace(result) || IsTrivialCommandResult(result))
            {
                var empty = Localization.Loc.Instance["Command.NoResult"];
                ReportStatus(context, empty);
                ShowFeedback(context, empty, true);
                PublishSessionTerminal(context.SessionId, "failed", empty);
                return null;
            }

            if (stream.Faulted)
            {
                // The provider stream broke mid-way and any output already on the page is truncated.
                // Report failure instead of a false success and don't publish a ready result.
                var failed = Localization.Loc.Instance["Command.Failed"];
                ReportStatus(context, failed);
                ShowFeedback(context, failed, true);
                PublishSessionTerminal(context.SessionId, "failed", failed);
                return null;
            }

            if (needsOneShot)
            {
                // No chunk ever landed (e.g. no working injection backend): fall back to a single
                // paste/insert of the whole result and report that outcome instead of a false success.
                var fallbackInsertion = await CompleteViaOneShotInsertionAsync(context, result, selectionStillTargeted);
                return SpokenCommandOutcomeFor(input, result, fallbackInsertion);
            }

            if (stream.TypingFailed)
            {
                // Some text landed, then typing broke mid-stream. A one-shot re-insert would
                // duplicate what's already on the page, so surface the failure rather than retry.
                var failed = Localization.Loc.Instance["Command.Failed"];
                ReportStatus(context, failed);
                ShowFeedback(context, failed, true);
                PublishSessionTerminal(context.SessionId, "failed", failed);
                return null;
            }

            var done = Localization.Loc.Instance["Command.Done"];
            ReportStatus(context, done);
            ShowFeedback(context, done, false);

            // Terminal session record so a polling API client resolves instead of looping.
            PublishSessionResult(
                new DictationSessionResult(
                    context.SessionId,
                    "ready",
                    result,
                    null,
                    null,
                    0,
                    null,
                    null,
                    done
                )
            );
            _models.PluginManager.EventBus.Publish(
                new TextInsertedEvent { Text = result, AppName = context.AppTitle }
            );

            // Streamed directly onto the page, chunk by chunk — a genuine typed insertion.
            return new SpokenCommandOutcome(input, result, TextInsertionStatus.Typed);
        }
        catch (Exception) when (commandToken.IsCancellationRequested || !TryCommitOutcome(context))
        {
            Trace.WriteLine("[Command] Spoken command canceled by user.");
            ReportCanceled(context);
            PublishSessionTerminal(context.SessionId, "canceled", "Canceled");
        }
        catch (Exception ex)
        {
            var safeMessage = SanitizeForDisplay(ex.Message, command, failureInput, failureOutput, failurePrompt);
            Trace.WriteLine($"[Command] Spoken command failed: {ex.GetType().Name}: {safeMessage}\n{ex.StackTrace}");
            ReportStatus(context, Localization.Loc.Instance.GetString("Command.FailedWithReason", safeMessage));
            ShowFeedback(context, DescribeSpokenCommandFailure(ex, safeMessage), true);
            PublishSessionTerminal(context.SessionId, "failed", safeMessage);
        }
        finally
        {
            lock (_activeCommandCtsSet)
            {
                _activeCommandCtsSet.Remove(commandCts);
            }
        }

        // Reached only via a catch (cancel/fail) — no savable result was produced.
        return null;
    }

    internal static string DescribeSpokenCommandFailure(Exception ex, string? safeMessage = null) =>
        ex is PluginRequestException { FailureKind: PluginRequestFailureKind.Configuration }
            ? safeMessage ?? ex.Message
            : Localization.Loc.Instance["Command.Failed"];

    // Result of a completed spoken command, for the history entry. SourceText is what the LLM
    // operated on — the selected text for an edit/transform, or the command itself for a create —
    // so it maps to the entry's RawText and the raw→final diff reads "source → result". Result is
    // the generated/transformed text that was produced. InsertionStatus is how that result actually
    // reached the page (typed/pasted/copied), so history records the real label instead of assuming
    // "Typed".
    private sealed record SpokenCommandOutcome(
        string SourceText,
        string Result,
        TextInsertionStatus InsertionStatus
    );

    // Maps a one-shot / fallback insertion to a savable outcome. Only the states where the text
    // actually reached the user (typed, pasted, or copied to the clipboard) produce a record; a
    // failed insert (missing tool, Failed, …) returns null so a command that never landed isn't
    // persisted as a success.
    private static SpokenCommandOutcome? SpokenCommandOutcomeFor(
        string source,
        string result,
        InsertionResult insertion
    )
    {
        return insertion is InsertionResult.Pasted
            or InsertionResult.Typed
            or InsertionResult.CopiedToClipboard
            ? new SpokenCommandOutcome(source, result, ToTextInsertionStatus(insertion))
            : null;
    }

    // Outcome of streaming a spoken-command result onto the page. Text is the full accumulated LLM
    // output (useful even when typing failed); TypingFailed marks a chunk-injection failure and
    // TypedAnything whether a successful chunk or part of a failed chunk landed; Faulted marks the
    // provider stream breaking mid-way after partial output already landed, so the accumulated text
    // is incomplete.
    private sealed record StreamCommandResult(
        string Text,
        bool TypingFailed,
        bool TypedAnything,
        bool Faulted
    );

    // Types each delta of a spoken-command result onto the page as it streams. Buffers into modest
    // chunks to limit ydotool invocations; onFirstType runs once, just before the first characters,
    // and returns whether the target window is focused — a false result aborts typing so the caller
    // re-inserts via the focus-and-fallback one-shot path instead of typing into the wrong window.
    private async Task<StreamCommandResult> StreamCommandOntoPageAsync(
        PromptAction action,
        string input,
        bool wrapInput,
        string? memorySourceId,
        LlmCallCapture? capture,
        string? targetProcessName,
        Func<Task<bool>> onFirstType,
        Action throwIfCanceled,
        CancellationToken token
    )
    {
        var accumulated = new StringBuilder();
        var buffer = new StringBuilder();
        var firstTypeDone = false;
        var typingFailed = false;
        var typedAnything = false;
        var streamFaulted = false;
        var retryBudget = new LlmRequestRetryBudget();

        try
        {
            await foreach (var delta in ReadUnlessCanceledAsync(
                               ct => _promptProcessing.ProcessStreamingAsync(action, input, capture, ct, wrapInput,
                                   retryBudget, memorySourceId),
                               token))
            {
                if (string.IsNullOrEmpty(delta))
                {
                    continue;
                }

                accumulated.Append(delta);
                buffer.Append(delta);
                // Keep accumulating the full result after a typing failure (the caller reuses it for
                // a one-shot fallback), but stop flushing chunks that can no longer land.
                if (buffer.Length >= 20 && !typingFailed)
                {
                    await FlushAsync();
                }
            }

            // Skip the final flush when nothing has been typed yet and the whole result is empty or a
            // trivial container ("{}"/"null") — the caller reports NoResult, so typing it is worse
            // than nothing.
            if (!typingFailed && !(!firstTypeDone && IsWhitespaceOrTrivialResult(accumulated.ToString())))
            {
                await FlushAsync();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // User hit Escape: drop the buffered tail rather than typing it, and never trigger
            // onFirstType post-cancel (it hides the overlay and refocuses the target window).
            throw;
        }
        catch (Exception) when (!retryBudget.RequestStreamed && !token.IsCancellationRequested)
        {
            // The batch retry would send the same request again.
            throw;
        }
        catch (Exception ex)
        {
            // Key recovery off whether anything was actually TYPED, not merely accumulated: a short
            // first delta can still be sitting unflushed in the buffer, so the page is clean and a
            // full batch retry recovers the whole result. Flushing that buffer first would type a
            // truncated prefix the retry can't cleanly replace. Once a chunk has landed, the visible
            // text is a truncated prefix a retry would duplicate, so just mark the stream faulted.
            streamFaulted = await RecoverSpokenCommandStreamFaultAsync(
                ex,
                typedAnything,
                TryBatchFallbackAsync,
                token
            );
        }

        // Streaming completed but yielded nothing (proxy EOF / empty 200) — the batch endpoint may
        // still return the result, mirroring the prompt-action path's !ReceivedAnyChunk fallback. An
        // empty batch here is a genuine NoResult, not a fault, so don't mark the stream faulted.
        if (!typedAnything && !streamFaulted && accumulated.Length == 0 && retryBudget.RequestStreamed)
        {
            await TryBatchFallbackAsync();
        }

        return new StreamCommandResult(accumulated.ToString(), typingFailed, typedAnything, streamFaulted);

        async Task TypeAsync(string text)
        {
            // Once injection has failed, stop typing but let the stream keep accumulating.
            if (typingFailed)
            {
                return;
            }

            if (!firstTypeDone)
            {
                firstTypeDone = true;
                if (!await onFirstType().ConfigureAwait(false))
                {
                    // Target window couldn't be confirmed focused; typing now would land in the wrong
                    // app. Bail so the caller re-inserts via the focus-and-fallback one-shot path.
                    typingFailed = true;
                    return;
                }
            }

            var chunk = await _textInsertion
                .TypeStreamChunkAsync(text, targetProcessName, throwIfCanceled)
                .ConfigureAwait(false);
            (typingFailed, typedAnything) = ApplyStreamChunkTypingOutcome(
                typedAnything,
                chunk.Succeeded,
                chunk.DeliveredPartialText
            );
        }

        async Task FlushAsync()
        {
            if (buffer.Length == 0)
            {
                return;
            }

            await TypeAsync(buffer.ToString());
            buffer.Clear();
        }

        // Runs the non-streaming endpoint and types its result. Returns whether it produced anything;
        // callers replace the (empty or truncated) accumulated text with the batch result.
        async Task<bool> TryBatchFallbackAsync()
        {
            // Pass the capture: this batch retry is a distinct LLM call whose response is
            // what actually reaches the page and is saved as FinalText, so it must be
            // recorded too. On this degraded path the Inspect panel then shows both the
            // faulted/empty streaming attempt and the batch retry that produced the result,
            // instead of a history entry whose recorded response doesn't match the inserted
            // text (mirrors the prompt-action streaming→batch fallback).
            var batch = await WaitUnlessCanceledAsync(
                ct => _promptProcessing.ProcessAsync(action, input, capture, ct, wrapInput, memorySourceId: memorySourceId),
                token
            ).ConfigureAwait(false);
            if (string.IsNullOrEmpty(batch))
            {
                return false;
            }

            accumulated.Clear();
            accumulated.Append(batch);
            // Same guard as the streaming path: never type an empty/trivial container.
            if (!IsWhitespaceOrTrivialResult(batch))
            {
                await TypeAsync(batch);
            }

            return true;
        }
    }

    // TypingFailed is assigned, not OR'd: the flush guards early-return once it is set, so this only
    // ever runs while no chunk has failed and the write cannot clear a sticky failure. Callers must
    // not invoke it after a failed chunk.
    internal static (bool TypingFailed, bool TypedAnything) ApplyStreamChunkTypingOutcome(
        bool typedAnythingSoFar,
        bool chunkSucceeded,
        bool chunkDeliveredPartialText
    )
    {
        return (
            !chunkSucceeded,
            typedAnythingSoFar || chunkSucceeded || chunkDeliveredPartialText
        );
    }

    internal static async Task<bool> RecoverSpokenCommandStreamFaultAsync(
        Exception exception,
        bool typedAnything,
        Func<Task<bool>> tryBatchFallback,
        CancellationToken commandToken
    )
    {
        // Caller cancellation wins a race with a provider timeout/fault and must
        // never start a duplicate batch request.
        commandToken.ThrowIfCancellationRequested();
        Trace.WriteLine($"[Command] Streaming insertion faulted: {exception.Message}");

        // A configuration fault (signed-out or uninstalled provider) resolves the same selection
        // again in the batch path and fails identically, as does a non-transient rate limit such as a
        // monthly cap, and a silent service could bill twice; surface them instead of retrying. Other
        // kinds keep the fallback, which exists for stream-specific failures.
        if (exception is TimeoutException
            or PluginRequestException { FailureKind: PluginRequestFailureKind.Configuration }
            or PluginRequestException
            {
                FailureKind: PluginRequestFailureKind.Timeout or PluginRequestFailureKind.RateLimit, IsTransient: false,
            })
        {
            ExceptionDispatchInfo.Capture(exception).Throw();
        }

        return typedAnything || !await tryBatchFallback();
    }

    private static bool IsWhitespaceOrTrivialResult(string text)
    {
        return string.IsNullOrWhiteSpace(text) || IsTrivialCommandResult(text);
    }

    // Fallback when streaming typing never landed a single chunk (e.g. no injection backend):
    // insert the whole result in one shot and map the outcome to the same completion messaging the
    // normal insertion path uses, so a genuine failure is never reported as success.
    private async Task<InsertionResult> CompleteViaOneShotInsertionAsync(
        RecordingContext context,
        string result,
        Func<Task<bool>>? selectionStillTargeted
    )
    {
        var strategy = ResolveInsertionStrategy(context.AppProcess);
        var autoPaste = _settings.Current.AutoPaste
                        && strategy is not TextInsertionStrategy.CopyOnly
                        && (selectionStillTargeted is null
                            ? await IsDeliveryTargetStillFocusedAsync(context)
                            : await selectionStillTargeted());
        CommitOutcome(context);
        var insertion = await _textInsertion.InsertTextAsync(
            new TextInsertionRequest(
                result,
                autoPaste,
                context.WindowId,
                context.AppProcess,
                context.AppTitle,
                false,
                strategy,
                context.LockedFocusField,
                TargetStillFocusedCheck(context)
            )
        );

        var completionMessage = insertion switch
        {
            InsertionResult.Pasted or InsertionResult.Typed =>
                Localization.Loc.Instance["Command.Done"],
            InsertionResult.CopiedToClipboard =>
                ClipboardFallbackMessage(context.AppProcess, context.LockedFocusField),
            InsertionResult.MissingClipboardTool => ClipboardToolMissingMessage(),
            InsertionResult.MissingPasteTool => Localization.Loc.Instance.GetString(
                "TextInsertion.FailedWithHint", _commands.GetSnapshot().PasteToolInstallHint),
            _ => Localization.Loc.Instance["Command.InsertFailed"],
        };
        var isError =
            insertion
                is not InsertionResult.Pasted
                and not InsertionResult.Typed
                and not InsertionResult.CopiedToClipboard;
        ReportStatus(context, completionMessage);
        ShowFeedback(context, completionMessage, isError);

        // Terminal session record so a polling API client resolves instead of looping.
        PublishSessionResult(
            new DictationSessionResult(
                context.SessionId,
                isError ? "failed" : "ready",
                isError ? string.Empty : result,
                null,
                null,
                0,
                null,
                null,
                completionMessage
            )
        );

        if (
            insertion
            is InsertionResult.Pasted
            or InsertionResult.Typed
            or InsertionResult.CopiedToClipboard
        )
        {
            _models.PluginManager.EventBus.Publish(
                new TextInsertedEvent { Text = result, AppName = context.AppTitle }
            );
        }

        return insertion;
    }

    // Saved prompt actions eligible for name matching. Action-plugin-backed actions are excluded —
    // they route output to a plugin, not the in-place transform this flow performs.
    private List<PromptAction> CommandTransformActions()
    {
        return _promptActions
            .EnabledActions.Where(candidate =>
                string.IsNullOrWhiteSpace(candidate.TargetActionPluginId)
            )
            .ToList();
    }

    // Transient prompt action for an ad-hoc spoken command, carrying the spoken-command model
    // override (null falls through to the global default).
    private PromptAction BuildTransientCommandAction(string id, string systemPrompt)
    {
        return new PromptAction
        {
            Id = id,
            Name = "Spoken command",
            SystemPrompt = systemPrompt,
            ProviderOverride = _settings.Current.SpokenCommandLlmProvider,
        };
    }

    private CleanupLevel ResolveCleanupLevel(RecordingContext context, PromptAction? promptAction)
    {
        var cleanupLevel = ResolveBaseCleanupLevel(context.Profile);

        // Profile prompt actions are LLM transforms; don't run a separate cleanup
        // pass first — the action should receive the raw dictated text.
        return promptAction is not null && cleanupLevel > CleanupLevel.Light
            ? CleanupLevel.Light
            : cleanupLevel;
    }

    // Cleanup level before the prompt-action downgrade — the profile/style-preset choice
    // on its own. Shared by ResolveCleanupLevel and the capture-time gate.
    private CleanupLevel ResolveBaseCleanupLevel(Profile? profile)
    {
        if (profile is null)
        {
            return _settings.Current.CleanupLevel;
        }

        var style = ProfileStylePresetService.Resolve(profile.StylePreset);
        return profile.CleanupLevelOverride ?? style.CleanupLevel;
    }

    private bool ResolveScreenContextEnabled(Profile? profile)
    {
        return profile?.ScreenContextOverride ?? _settings.Current.ScreenContextEnabled;
    }

    private bool ResolveClipboardContextEnabled(Profile? profile)
    {
        return profile?.ClipboardContextOverride ?? _settings.Current.ClipboardContextEnabled;
    }

    /// <summary>
    ///     True when a Medium/High LLM cleanup pass will actually run for this profile, i.e.
    ///     the only consumer of reference context. A profile prompt action forces cleanup down
    ///     to Light (the action receives raw text), so it is excluded. Used to gate capture so
    ///     no screen/clipboard read happens when the context could never be used.
    /// </summary>
    private bool WillLlmCleanupRun(Profile? profile)
    {
        if (profile is not null && !string.IsNullOrWhiteSpace(profile.PromptActionId))
        {
            return false;
        }

        if (ResolveBaseCleanupLevel(profile) is not (CleanupLevel.Medium or CleanupLevel.High))
        {
            return false;
        }

        try
        {
            return _promptProcessing.GetCleanupProviderSelection() is not null;
        }
        catch (PluginRequestException)
        {
            return false;
        }
    }

    private (bool Screen, bool Clipboard) EvaluateReferenceCaptureNeeds(Profile? profile, bool websiteUnknown)
    {
        if (!_sessionActivityMonitor.IsInputAllowed || !WillLlmCleanupRun(profile))
            return (false, false);

        var screen = ResolveScreenContextEnabled(profile);
        var clipboard = ResolveClipboardContextEnabled(profile);
        if (!websiteUnknown || !(screen || clipboard))
            return (screen, clipboard);

        // The app/global match cannot overrule a possible website opt-out. Gate each source
        // before reading it, including when an extension reports a tab without an address.
        return _profiles.TryGetProfiles(out var profiles)
            ? RespectWebsiteOptOuts(profiles, _settings.Current, screen, clipboard)
            : (false, false);
    }

    internal static (bool Screen, bool Clipboard) RespectWebsiteOptOuts(
        IReadOnlyList<Profile> profiles, AppSettings settings, bool screen, bool clipboard)
    {
        foreach (var website in profiles)
        {
            if (!website.IsEnabled || website.UrlPatterns.Count == 0)
                continue;
            screen &= website.ScreenContextOverride ?? settings.ScreenContextEnabled;
            clipboard &= website.ClipboardContextOverride ?? settings.ClipboardContextEnabled;
        }
        return (screen, clipboard);
    }

    /// <summary>
    ///     Captures the opt-in reference context (clipboard read + focused-element harvest),
    ///     each source independently gated, and commits it under the session-id guard so a late
    ///     write can't corrupt the next dictation. Runs in the background snapshot task.
    /// </summary>
    private async Task CaptureReferenceContextAsync(
        int sessionId,
        bool screenEnabled,
        bool clipboardEnabled,
        string? windowProcess,
        string? windowTitle,
        int? windowProcessId,
        bool windowProcessIdUnresolved
    )
    {
        if (!_sessionActivityMonitor.IsInputAllowed)
        {
            return;
        }

        // Run the two reads concurrently (independent subprocesses) so the capture is bounded by
        // max(clipboard, screen) ≈ 1 s, not their sum — keeps a post-URL supplementary capture
        // inside the stop wait budget.
        var clipboardTask = clipboardEnabled
            ? CaptureClipboardContextAsync()
            : Task.FromResult<string?>(null);
        var screenTask = screenEnabled
            ? CaptureScreenContextAsync(windowProcess, windowTitle, windowProcessId, windowProcessIdUnresolved)
            : Task.FromResult<string?>(null);

        var clipboard = await clipboardTask.ConfigureAwait(false);
        var screen = await screenTask.ConfigureAwait(false);

        lock (_recordingSessionLock)
        {
            if (_recordingSession != sessionId)
            {
                return;
            }

            if (!_sessionActivityMonitor.IsInputAllowed)
            {
                return;
            }

            // Only write the sources this pass actually captured, so a supplementary (delta)
            // capture can't clobber a source an earlier pass already committed.
            if (screenEnabled)
            {
                _recordingScreenContext = screen;
            }

            if (clipboardEnabled)
            {
                _recordingClipboardContext = clipboard;
            }
        }
    }

    private async Task<string?> CaptureClipboardContextAsync()
    {
        try
        {
            using var clipboardCts = new CancellationTokenSource(s_clipboardContextBudget);
            return TruncateReferenceContext(
                await _textInsertion
                    .TryGetClipboardTextAsync(ReferenceContextMaxChars, clipboardCts.Token)
                    .ConfigureAwait(false)
            );
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[Dictation] Clipboard context capture failed: {ex.Message}");
            return null;
        }
    }

    private async Task<string?> CaptureScreenContextAsync(
        string? windowProcess,
        string? windowTitle,
        int? windowProcessId,
        bool windowProcessIdUnresolved
    )
    {
        try
        {
            return TruncateReferenceContext(
                await Task.Run(
                        () => _sessionActivityMonitor.IsInputAllowed
                            ? _activeWindow.GetFocusedScreenContext(
                                windowProcess,
                                windowTitle,
                                windowProcessId,
                                windowProcessIdUnresolved
                            )
                            : null
                    )
                    .ConfigureAwait(false)
            );
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[Dictation] Screen context capture failed: {ex.Message}");
            return null;
        }
    }

    private static async Task AwaitContextCaptureAsync(Task? captureTask)
    {
        if (captureTask is null)
        {
            return;
        }

        try
        {
            await captureTask.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[Dictation] Reference-context capture failed: {ex.Message}");
        }
    }

    private static string? TruncateReferenceContext(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var trimmed = text.Trim();
        return trimmed.Length > ReferenceContextMaxChars
            ? trimmed[..ReferenceContextMaxChars]
            : trimmed;
    }

    /// <summary>
    ///     Builds the labelled reference string threaded into cleanup, or null when both
    ///     sources are empty. Untrusted content — the injection-safe framing lives in
    ///     <see cref="PromptProcessingService.AppendReferenceContext" />.
    /// </summary>
    private static string? BuildReferenceContext(RecordingContext context)
    {
        return BuildReferenceContext(context.ScreenContext, context.ClipboardContext);
    }

    internal static string? BuildReferenceContext(string? screenContext, string? clipboardContext)
    {
        var screen = string.IsNullOrWhiteSpace(screenContext) ? null : screenContext.Trim();
        var clipboard = string.IsNullOrWhiteSpace(clipboardContext) ? null : clipboardContext.Trim();
        if (screen is null && clipboard is null)
        {
            return null;
        }

        // Split the shared budget when both sources are present so a long on-screen snippet
        // can't push the clipboard section past the downstream cap (and vice-versa) — otherwise
        // one enabled source silently never reaches the cleanup prompt.
        var perSourceBudget = screen is not null && clipboard is not null
            ? ReferenceContextMaxChars / 2
            : ReferenceContextMaxChars;

        var sections = new List<string>(2);
        if (screen is not null)
        {
            sections.Add(FormatReferenceSection("On-screen text:", screen, perSourceBudget));
        }

        if (clipboard is not null)
        {
            sections.Add(FormatReferenceSection("Clipboard text:", clipboard, perSourceBudget));
        }

        return string.Join("\n\n", sections);
    }

    private static string FormatReferenceSection(string label, string text, int budget)
    {
        // budget covers the whole section (label + newline + text).
        var room = budget - label.Length - 1;
        if (room > 0 && text.Length > room)
        {
            text = text[..room];
        }

        return $"{label}\n{text}";
    }

    private static VoiceCommandParseResult ReadVoiceCommands(PostProcessingResult processed) =>
        new(
            VoiceCommandParser.TrimEdges(processed.Text),
            processed.VoiceCommands?.AutoEnter == true,
            processed.VoiceCommands?.CancelInsertion == true
        );

    private string ApplyProfileStyleFormatting(RecordingContext context, string text)
    {
        if (context.Profile is null)
        {
            return text;
        }

        var style = ProfileStylePresetService.Resolve(context.Profile.StylePreset);
        var developerFormattingEnabled =
            context.Profile.DeveloperFormattingOverride ?? style.DeveloperFormattingEnabled;
        if (!developerFormattingEnabled)
        {
            return text;
        }

        var fileReference = _ideFileReferences.TryFormatReferenceCommand(text);
        return fileReference ?? DeveloperFormattingService.Format(text);
    }

    private TextInsertionStrategy ResolveInsertionStrategy(string? processName)
    {
        return AppInsertionStrategyResolver.Resolve(
            _settings.Current.AppInsertionStrategies,
            processName
        );
    }

    private static string ClipboardToolMissingMessage()
    {
        var installHint = Localization.Loc.Instance.GetString(
            "TextInsertion.ClipboardInstallHint",
            WaylandSessionDetector.HasWaylandDisplay() ? "wl-clipboard" : "xclip"
        );
        return Localization.Loc.Instance.GetString("TextInsertion.FailedWithHint", installHint);
    }

    private async Task<LockedFocusTarget?> CaptureLockedFieldAsync(
        AtSpiFocusTracking focusTracking,
        AtSpiElementRef? initialElement,
        long connectionId,
        CancellationToken cancellationToken
    )
    {
        var capturedAfterStart = false;
        // ReSharper disable once ConvertIfStatementToSwitchStatement -- the second check also depends on initialElement.
        if (focusTracking == AtSpiFocusTracking.Unavailable)
        {
            return null;
        }

        // ReSharper disable once InvertIf -- inverting would duplicate the capture call below.
        if (focusTracking == AtSpiFocusTracking.Lost
            || (focusTracking == AtSpiFocusTracking.Pending && initialElement is null))
        {
            if (!_atSpiClient!.IsRunning)
            {
                _targetAppLearning.RetryListening();
            }

            // After a loss, focus can have moved before the service is back, so only a first start is waited for.
            if (focusTracking == AtSpiFocusTracking.Pending)
            {
                focusTracking = await WaitForFocusTrackingAsync(cancellationToken);
            }

            if (focusTracking == AtSpiFocusTracking.Unavailable)
            {
                Trace.WriteLine("[Dictation] Focus lock skipped: no accessibility service.");
                return null;
            }

            var currentConnection = _atSpiClient.ConnectionId;
            if (focusTracking != AtSpiFocusTracking.Ready || (connectionId != 0 && connectionId != currentConnection))
            {
                Trace.WriteLine("[Dictation] Focus lock rejected: the accessibility service is not available.");
                return LockedFocusTarget.ServiceUnavailable;
            }

            connectionId = currentConnection;
            initialElement = _atSpiClient.CurrentFocusedElement;
            capturedAfterStart = true;
        }

        return await CaptureKnownFieldAsync(initialElement, cancellationToken) is { } target
            ? target with { ConnectionId = connectionId, CapturedAfterStart = capturedAfterStart }
            : null;
    }

    private async Task<AtSpiFocusTracking> WaitForFocusTrackingAsync(CancellationToken cancellationToken)
    {
        while (_atSpiClient!.FocusTracking == AtSpiFocusTracking.Pending && !cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(s_focusTrackingPollInterval, CancellationToken.None);
        }

        return _atSpiClient.FocusTracking;
    }

    private async Task<LockedFocusTarget?> CaptureKnownFieldAsync(
        AtSpiElementRef? initialElement,
        CancellationToken cancellationToken
    )
    {
        // Consent withdrawn is feature unavailable (lock off); a stopped client still fails closed.
        if (!_settings.Current.TargetAppCorrectionLearningEnabled)
        {
            Trace.WriteLine("[Dictation] Focus lock skipped: target-app correction learning is off.");
            return null;
        }

        if (_atSpiClient?.IsRunning != true)
        {
            Trace.WriteLine("[Dictation] Focus lock capture unavailable: accessibility client stopped.");
            return new LockedFocusTarget(null);
        }

        try
        {
            if (initialElement is not { } element)
            {
                Trace.WriteLine("[Dictation] Focus lock fell back to the window: no focused element.");
                return LockedFocusTarget.Window;
            }

            // An unreadable password status is treated as a password field.
            if (await _atSpiClient.IsPasswordFieldAsync(element).WaitAsync(cancellationToken) != false)
            {
                Trace.WriteLine("[Dictation] Focus lock rejected: field is a password field or its role is unreadable.");
                return LockedFocusTarget.Refused;
            }

            switch (await _atSpiClient.IsElementEditableAsync(element).WaitAsync(cancellationToken))
            {
                case true:
                    return await CaptureEditableFieldAsync(element, cancellationToken);
                case false:
                    Trace.WriteLine("[Dictation] Focus lock fell back to the window: focused element is not an editable field.");
                    return LockedFocusTarget.Window;
                default:
                    Trace.WriteLine("[Dictation] Focus lock rejected: the focused element's state is unreadable.");
                    return LockedFocusTarget.Refused;
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[Dictation] Focus lock capture failed: {ex.Message}");
            return LockedFocusTarget.Refused;
        }
    }

    // An app that emits no focus events (Chromium without renderer accessibility) leaves the field
    // of the window the user left as the tracked focus. Locking it would paste there once they return.
    private async Task<LockedFocusTarget?> CaptureEditableFieldAsync(
        AtSpiElementRef element,
        CancellationToken cancellationToken
    )
    {
        // Consent can be withdrawn during the editable read.
        if (!_settings.Current.TargetAppCorrectionLearningEnabled)
        {
            Trace.WriteLine("[Dictation] Focus lock skipped: target-app correction learning is off.");
            return null;
        }

        switch (await _atSpiClient!.IsElementFocusedAsync(element).WaitAsync(cancellationToken))
        {
            case true:
                Trace.WriteLine($"[Dictation] Focus lock captured field {element.BusName} {element.ObjectPath}.");
                return new LockedFocusTarget(element);
            case false:
                Trace.WriteLine(
                    $"[Dictation] Focus lock fell back to the window: tracked field {element.BusName} "
                    + $"{element.ObjectPath} no longer holds focus."
                );
                return LockedFocusTarget.Window;
            default:
                Trace.WriteLine("[Dictation] Focus lock rejected: the focused element's state is unreadable.");
                return LockedFocusTarget.Refused;
        }
    }

    // A window-only lock needs a verifiable window; TextInsertionService re-checks it right before input.
    internal LockedFocusTarget? ResolveLockedFocusForDelivery(RecordingContext context)
    {
        if (context.LockedFocusField is { WindowOnly: false, CapturedAfterStart: true, Element: not null } lateField
            && !CanVerifyTargetWindow(context))
        {
            Trace.WriteLine("[Dictation] Focus lock rejected: can't tell whether the field is in the recording's window.");
            return LockedFocusTarget.Refused with { ConnectionId = lateField.ConnectionId };
        }

        if (context.LockedFocusField is not { WindowOnly: true } lockedFocus)
        {
            return context.LockedFocusField;
        }

        return CanVerifyTargetWindow(context)
            ? lockedFocus with
            {
                // The connection last: it can be replaced while the window check runs.
                IsWindowStillFocused = async () => await IsLockedWindowStillFocusedAsync(context)
                    && lockedFocus.ConnectionId == (_atSpiClient?.ConnectionId ?? 0),
            }
            : LockedFocusTarget.Refused with { ConnectionId = lockedFocus.ConnectionId };
    }

    // X11 compares the xdotool id itself, so an unreadable id fails closed; otherwise the compositor snapshot decides.
    private Task<bool> IsLockedWindowStillFocusedAsync(RecordingContext context)
    {
        return !context.IsWaylandSession && !string.IsNullOrEmpty(context.WindowId)
            ? Task.FromResult(_activeWindow.GetActiveWindowId() == context.WindowId)
            : IsCapturedWindowFocusedAsync(context);
    }

    /// <summary>
    ///     Reason-aware fallback notification for the
    ///     <see cref="InsertionResult.CopiedToClipboard" /> branch. The detail
    ///     comes from <see cref="TextInsertionService.LastFailureReason" />,
    ///     which the service sets on the same call that produced this result —
    ///     so we can guide the user to the actual setup gap (e.g. ydotool not
    ///     running) instead of the generic "paste with Ctrl+V" line.
    ///     Reason-specific guidance wins even in a terminal; the terminal hint
    ///     (which names the terminal's Ctrl+Shift+V chord) only covers the cases
    ///     with no actionable diagnosis behind them.
    /// </summary>
    private string ClipboardFallbackMessage(string? targetProcessName, LockedFocusTarget? lockedFocus)
    {
        // One snapshot for both the terminal guard and the switch: a concurrent
        // insertion could change LastFailureReason between the two reads and
        // produce guidance that matches neither outcome.
        var failureReason = _textInsertion.LastFailureReason;
        if (IsAccessibilityConnectionLost(lockedFocus)
            && ResolveInsertionStrategy(targetProcessName) is not TextInsertionStrategy.CopyOnly)
        {
            return Localization.Loc.Instance["Dictation.LockedFieldServiceUnavailable"];
        }

        if (
            TextInsertionService.IsTerminalApp(targetProcessName)
            && failureReason
                is InsertionFailureReason.None
                or InsertionFailureReason.PasteRetriesExhausted
        )
        {
            return Localization.Loc.Instance[
                TextInsertionService.IsXterm(targetProcessName)
                    ? "TextInsertion.XtermClipboardFallback"
                    : "TextInsertion.TerminalClipboardFallback"
            ];
        }

        return failureReason switch
        {
            InsertionFailureReason.WtypeCompositorUnsupported =>
                Localization.Loc.Instance["TextInsertion.CompositorClipboardFallback"],
            InsertionFailureReason.YdotoolSocketUnreachable =>
                Localization.Loc.Instance["TextInsertion.YdotoolSocketClipboardFallback"],
            InsertionFailureReason.WtypeTargetUnverified =>
                Localization.Loc.Instance["TextInsertion.WtypeTargetUnverifiedClipboardFallback"],
            InsertionFailureReason.WtypeXWaylandTarget =>
                Localization.Loc.Instance["TextInsertion.WtypeXWaylandClipboardFallback"],
            InsertionFailureReason.WtypeGtk3PasteTarget =>
                Localization.Loc.Instance["TextInsertion.WtypeGtk3ClipboardFallback"],
            InsertionFailureReason.NoWaylandTypingTool =>
                Localization.Loc.Instance.GetString(
                    "TextInsertion.ClipboardFallbackWithHint", _commands.GetSnapshot().PasteToolInstallHint),
            InsertionFailureReason.LockedFieldUnavailable =>
                Localization.Loc.Instance["Dictation.LockedFieldGone"],
            InsertionFailureReason.TextTooLongToType =>
                Localization.Loc.Instance["TextInsertion.LongTypingClipboardFallback"],
            InsertionFailureReason.NonAsciiTypingUnavailable =>
                Localization.Loc.Instance["TextInsertion.NonAsciiTypingClipboardFallback"],
            InsertionFailureReason.FocusFailed =>
                Localization.Loc.Instance["TextInsertion.FocusFailedClipboardFallback"],
            _ => Localization.Loc.Instance["TextInsertion.ClipboardFallback"],
        };
    }

    private bool IsAccessibilityConnectionLost(LockedFocusTarget? lockedFocus) =>
        lockedFocus is not null
        && _atSpiClient is not null
        && _settings.Current.TargetAppCorrectionLearningEnabled
        && (lockedFocus.IsServiceUnavailable
            || !_atSpiClient.IsRunning
            || (lockedFocus.ConnectionId != 0 && lockedFocus.ConnectionId != _atSpiClient.ConnectionId));

    private IActionPlugin? ResolveActionPlugin(PromptAction? promptAction)
    {
        if (string.IsNullOrWhiteSpace(promptAction?.TargetActionPluginId))
        {
            return null;
        }

        return _models.PluginManager.ActionPlugins.FirstOrDefault(plugin =>
            string.Equals(
                plugin.PluginId,
                promptAction.TargetActionPluginId,
                StringComparison.OrdinalIgnoreCase
            )
            || string.Equals(
                plugin.ActionId,
                promptAction.TargetActionPluginId,
                StringComparison.OrdinalIgnoreCase
            )
        );
    }

    /// <summary>
    ///     Gate for arming silent target-app correction learning: the feature is enabled,
    ///     the text went into the field directly (typed or pasted — not a clipboard
    ///     fallback), it was plain dictation output (no action plugin), and it is short
    ///     enough to be a normal edit rather than a document dump. AT-SPI availability is
    ///     checked inside <see cref="TargetAppCorrectionLearningService.ArmAsync" />.
    /// </summary>
    private bool ShouldArmTargetAppLearning(
        InsertionResult insertion,
        IActionPlugin? actionPlugin,
        string insertionText
    )
    {
        return TargetAppCorrectionLearningService.ShouldArm(
            _settings.Current.TargetAppCorrectionLearningEnabled,
            insertion,
            actionPlugin is not null,
            insertionText.Length
        );
    }

    private static void FireAndLog(Func<Task> start, string label)
    {
        Task task;
        try
        {
            task = start();
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[Dictation] {label} threw synchronously: {ex.GetType().Name}: {FailureMessageSanitizer.Sanitize(ex.Message)}");
            return;
        }

        task.ContinueWith(
            t =>
                Trace.WriteLine(
                    $"[Dictation] {label} faulted: {t.Exception?.GetBaseException().Message}"
                ),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
    }

    private string BuildRecordingStartFailureMessage(Exception? ex)
    {
        if (ex is SoundServiceNotRespondingException)
        {
            return ex.Message;
        }

        var selectedDevice = ResolveSelectedInputDeviceForMessage();
        if (selectedDevice is null)
        {
            return Localization.Loc.Instance["Overlay.RecordStartFailedNoDevice"];
        }

        var baseMessage = Localization.Loc.Instance.GetString(
            "Overlay.RecordStartFailedDevice",
            selectedDevice.Name
        );
        var detail = ex?.Message;
        if (!string.IsNullOrWhiteSpace(detail))
        {
            baseMessage += $" {detail}.";
        }

        var suffix = IsBluetoothDeviceName(selectedDevice.Name)
            ? Localization.Loc.Instance["Overlay.RecordStartFailedBluetooth"]
            : Localization.Loc.Instance["Overlay.RecordStartFailedGeneric"];
        return $"{baseMessage} {suffix}";
    }

    private AudioInputDevice? ResolveSelectedInputDeviceForMessage()
    {
        try
        {
            return _audio.ResolveConfiguredDevice(
                _settings.Current.SelectedMicrophoneDevice,
                _settings.Current.SelectedMicrophoneDeviceId
            );
        }
        catch
        {
            return null;
        }
    }

    private static bool IsBluetoothDeviceName(string name)
    {
        return name.Contains("airpod", StringComparison.OrdinalIgnoreCase)
               || name.Contains("bluetooth", StringComparison.OrdinalIgnoreCase)
               || name.Contains("bluez", StringComparison.OrdinalIgnoreCase)
               || name.Contains("headset", StringComparison.OrdinalIgnoreCase);
    }

    // Builds a TranscriptionRecord pre-filled with the fields shared by both history paths
    // (dictation and spoken command). Callers supply the path-specific values — InsertionStatus,
    // pipeline flags, IsSpokenCommand, LlmCalls, … — via a `with` expression on the result.
    private TranscriptionRecord BuildHistoryRecord(
        RecordingContext context,
        string id,
        DateTime timestamp,
        string rawText,
        string finalText,
        double duration,
        PluginTranscriptionResult? result,
        string? wavPath,
        string engineUsed,
        string? modelUsed
    )
    {
        var engine = string.IsNullOrEmpty(engineUsed) ? "unknown" : engineUsed;
        var language = result?.DetectedLanguage ?? ChosenSpokenLanguage(context);
        var llm = LlmUsageSummary.From(context.Capture?.Calls ?? []);

        return new TranscriptionRecord
        {
            Id = id,
            Timestamp = timestamp,
            RawText = rawText,
            FinalText = finalText,
            AppName = context.AppTitle,
            AppProcessName = context.AppProcess,
            AppUrl = context.AppUrl,
            DurationSeconds = duration,
            Language = language,
            ProfileName = context.Profile?.Name,
            ProfileId = context.Profile?.Id,
            EngineUsed = engine,
            ModelUsed = modelUsed,
            AudioFileName = Path.GetFileName(wavPath),
            TranscriptionTaskUsed = ResolveTranscriptionTask(context),
            TranscriptionSeconds = context.TranscriptionSeconds,
            LlmProvider = llm.Provider,
            LlmModel = llm.Model,
            LlmSeconds = llm.Seconds,
        };
    }

    private static IReadOnlyList<LlmCallProvenance> PersistedLlmCalls(RecordingContext context) =>
        context.PersistLlmCalls ? context.Capture?.Calls ?? [] : [];

    // Records statistics for a completed spoken command and saves its history entry
    // when history saving is enabled. RawText is the source text the command acted on
    // (selected text for an edit, the command itself for a create); FinalText is the
    // generated/transformed text that was produced, so the raw→final diff reads
    // "source → result". InsertionStatus is the real result of the insert
    // (typed/pasted/copied). LlmCalls carries the command's request/response
    // (context.Capture) so the Inspect panel shows it exactly like a dictation's prompt action.
    private void AddSpokenCommandHistoryRecord(
        RecordingContext context,
        string rawText,
        string finalText,
        double duration,
        PluginTranscriptionResult? result,
        string? wavPath,
        string engineUsed,
        string? modelUsed,
        TextInsertionStatus insertionStatus
    )
    {
        try
        {
            var timestamp =
                context.RecordingStart == default ? DateTime.UtcNow : context.RecordingStart;

            var record =
                BuildHistoryRecord(
                    context,
                    Guid.NewGuid().ToString(),
                    timestamp,
                    rawText,
                    finalText,
                    duration,
                    result,
                    wavPath,
                    engineUsed,
                    modelUsed
                ) with
                {
                    InsertionStatus = insertionStatus,
                    CleanupLevelUsed = CleanupLevel.None,
                    PromptActionApplied = true,
                    IsSpokenCommand = true,
                    LlmCalls = PersistedLlmCalls(context),
                };
            // Statistics before history: RecordTranscription may still be catching up from history, and a
            // record persisted first would be imported by that backfill and then counted a second time.
            try
            {
                _usageStatistics?.RecordTranscription(record);
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[Command] RecordTranscription failed: {ex.Message}");
            }
            if (_settings.Current.SaveToHistoryEnabled && !TrySaveHistoryRecord(record, wavPath))
            {
                ShowHistorySaveFailure(context);
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[Command] AddSpokenCommandHistoryRecord failed: {ex.GetType().Name}: {FailureMessageSanitizer.Sanitize(ex.Message)}");
        }
    }

    // Records statistics for a completed dictation and saves its history entry when
    // history saving is enabled.
    private void AddHistoryRecord(
        RecordingContext context,
        string id,
        DateTime timestamp,
        string rawText,
        string finalText,
        double duration,
        PluginTranscriptionResult? result,
        string? wavPath,
        InsertionResult insertion,
        PostProcessingResult pipelineResult,
        CleanupLevel cleanupLevel,
        string engineUsed,
        string? modelUsed,
        bool promptActionUnavailable,
        string? failureReason = null
    )
    {
        try
        {
            // Captured references count as applied only when a cleanup request carried them.
            var referenceContextSent = context.ReferenceContextUse.Sent;

            var record =
                BuildHistoryRecord(
                    context,
                    id,
                    timestamp,
                    rawText,
                    finalText,
                    duration,
                    result,
                    wavPath,
                    engineUsed,
                    modelUsed
                ) with
                {
                    InsertionStatus = ToTextInsertionStatus(insertion),
                    InsertionFailureReason = failureReason ?? InsertionFailureReasonFor(insertion, promptActionUnavailable),
                    CleanupLevelUsed = cleanupLevel,
                    CleanupApplied = WasPipelineStepChanged(
                        pipelineResult,
                        PostProcessingStepNames.Cleanup
                    ),
                    SnippetApplied = WasPipelineStepChanged(
                        pipelineResult,
                        PostProcessingStepNames.Snippets
                    ),
                    DictionaryCorrectionApplied = WasPipelineStepChanged(
                        pipelineResult,
                        PostProcessingStepNames.Dictionary
                    ),
                    PromptActionApplied = WasPipelineStepSucceeded(
                        pipelineResult,
                        PostProcessingStepNames.Llm
                    ),
                    TranslationApplied = WasPipelineStepChanged(
                        pipelineResult,
                        PostProcessingStepNames.Translation
                    ),
                    ScreenContextApplied = referenceContextSent
                        && !string.IsNullOrWhiteSpace(context.ScreenContext),
                    ClipboardContextApplied = referenceContextSent
                        && !string.IsNullOrWhiteSpace(context.ClipboardContext),
                    LlmCalls = PersistedLlmCalls(context),
                };
            // Statistics before history: RecordTranscription may still be catching up from history, and a
            // record persisted first would be imported by that backfill and then counted a second time.
            try
            {
                _usageStatistics?.RecordTranscription(record);
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[Dictation] RecordTranscription failed: {ex.Message}");
            }
            if (_settings.Current.SaveToHistoryEnabled && !TrySaveHistoryRecord(record, wavPath))
            {
                ShowHistorySaveFailure(context);
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[Dictation] AddHistoryRecord failed: {ex.GetType().Name}: {FailureMessageSanitizer.Sanitize(ex.Message)}");
        }
    }

    private static TextInsertionStatus ToTextInsertionStatus(InsertionResult insertion)
    {
        return insertion switch
        {
            InsertionResult.Pasted => TextInsertionStatus.Pasted,
            InsertionResult.Typed => TextInsertionStatus.Typed,
            InsertionResult.CopiedToClipboard => TextInsertionStatus.CopiedToClipboard,
            InsertionResult.NoText => TextInsertionStatus.NoText,
            InsertionResult.ActionHandled => TextInsertionStatus.ActionHandled,
            InsertionResult.ActionFailed => TextInsertionStatus.ActionFailed,
            InsertionResult.ActionUnavailable => TextInsertionStatus.ActionUnavailable,
            InsertionResult.MissingClipboardTool => TextInsertionStatus.MissingClipboardTool,
            InsertionResult.MissingPasteTool => TextInsertionStatus.MissingPasteTool,
            InsertionResult.Failed => TextInsertionStatus.Failed,
            _ => TextInsertionStatus.Unknown,
        };
    }

    private static bool WasPipelineStepChanged(PostProcessingResult result, string name)
    {
        return result.Steps.Any(step =>
            step.Changed && string.Equals(step.Name, name, StringComparison.OrdinalIgnoreCase)
        );
    }

    private static bool WasPipelineStepSucceeded(PostProcessingResult result, string name)
    {
        return result.Steps.Any(step =>
            step.Succeeded && string.Equals(step.Name, name, StringComparison.OrdinalIgnoreCase)
        );
    }

    private static string? InsertionFailureReasonFor(InsertionResult insertion, bool promptActionUnavailable)
    {
        return insertion switch
        {
            InsertionResult.ActionFailed => "Action plugin failed.",
            InsertionResult.ActionUnavailable =>
                promptActionUnavailable ? "Configured prompt action is unavailable."
                    : "Configured action plugin destination is unavailable.",
            InsertionResult.MissingClipboardTool => ClipboardToolMissingMessage(),
            InsertionResult.MissingPasteTool => "Automatic paste tool is unavailable.",
            InsertionResult.Failed => "Text insertion failed.",
            _ => null,
        };
    }

    private void ReportStatus(string message)
    {
        StatusMessage?.Invoke(this, message);
        SetOverlayState(state =>
            state with
            {
                IsOverlayVisible = true,
                StatusText = message,
                Phase = DictationOverlayPhase.Idle,
                ShowFeedback = false,
                FeedbackText = null,
                ActionResultUrl = null,
                NotificationIconName = null,
                FeedbackDurationMilliseconds = null,
            }
        );
    }

    private async Task ReportLongInsertionWaitAsync(RecordingContext context, Task turn)
    {
        // An ordinary insertion ahead is over sooner, and the message would only flicker.
        if (turn.IsCompleted || await Task.WhenAny(turn, Task.Delay(500)).ConfigureAwait(false) == turn)
        {
            return;
        }

        if (context.Dictation is { } dictation)
        {
            dictation.IsWaitingForTurn = true;
        }

        var message = Localization.Loc.Instance["Overlay.WaitingForPreviousDictation"];
        lock (_recordingSessionLock)
        {
            // A newer recording has its own status; the message comes if the overlay is given back.
            // Sent under the lock, because a new recording takes it before it sends its status.
            if (context.CancelToken.IsCancellationRequested || !IsSessionStillOwningOverlayLocked(context.SessionId))
            {
                return;
            }

            StatusMessage?.Invoke(this, message);
        }

        ShowStatus(context, message, DictationOverlayPhase.Transcribing);
    }

    // Wait a short beat before firing the synthesized paste/type so the
    // compositor has time to settle any in-flight focus state. We
    // deliberately do NOT mutate the overlay here — an earlier version
    // hid the overlay via SetOverlayState, which flipped
    // HasVisibleContent off and triggered Avalonia's Window.Hide().
    // On Wayland with ShowActivated=False / Topmost=True, the matching
    // Show() that fires on the next StartAsync can fail to re-display
    // the window — the overlay "disappears" for every dictation after
    // the first, even though dictation itself keeps working. The
    // overlay is already configured to not grab keyboard focus, so
    // there's no need to hide it for the paste to land correctly.
    private static Task YieldFocusForInsertionAsync()
    {
        return Task.Delay(90);
    }

    // Without an xdotool window id, TextInsertionService can't re-activate the recording's window,
    // so a paste would land in whatever is focused now. Compare compositor snapshots instead.
    internal static bool HasTargetWindowChanged(ActiveWindowSnapshot? captured, ActiveWindowSnapshot? current)
    {
        // Nothing to compare against: deliver to the focused window as before.
        if (string.IsNullOrWhiteSpace(captured?.WindowId))
        {
            return false;
        }

        return current is null
               || !string.Equals(captured.Source, current.Source, StringComparison.Ordinal)
               || !string.Equals(captured.WindowId, current.WindowId, StringComparison.Ordinal);
    }

    internal static bool CanVerifyTargetWindow(RecordingContext context)
    {
        if (!context.IsWaylandSession)
        {
            return !string.IsNullOrEmpty(context.WindowId) || !string.IsNullOrWhiteSpace(context.TargetWindow?.WindowId);
        }

        // xdotool only sees XWayland windows and keeps reporting the last one after focus moves
        // to a native window, so only a compositor snapshot can vouch for focus here.
        return !string.IsNullOrWhiteSpace(context.TargetWindow?.WindowId)
               && !string.Equals(context.TargetWindow.Source, "xdotool", StringComparison.Ordinal);
    }

    private async Task<bool> IsDeliveryTargetStillFocusedAsync(RecordingContext context)
    {
        // A locked field is restored through AT-SPI by TextInsertionService, which falls back to
        // the clipboard itself (with its own reason) when it can't be or none was captured.
        // A window-only lock has no field to compare and a late field may be in another window: check the window.
        // ReSharper disable once InvertIf -- the locked case is the exception; the plain check stays last.
        if (context.LockedFocusField is { } lockedFocus)
        {
            // Copied here, because for multiline terminal text a refused paste puts the old clipboard back.
            // ReSharper disable once InvertIf -- guard clause.
            if (IsAccessibilityConnectionLost(lockedFocus))
            {
                Trace.WriteLine("[Dictation] Auto paste fell back to clipboard: the accessibility service was lost.");
                return false;
            }

            return lockedFocus is { WindowOnly: false, CapturedAfterStart: false }
                   || await IsCapturedWindowFocusedAsync(context).ConfigureAwait(false);
        }

        return await IsCapturedWindowFocusedAsync(context).ConfigureAwait(false)
               && IsTargetFieldStillFocused(context);
    }

    // Compares the client's tracked focus rather than querying the element: an app without an
    // accessibility tree leaves the last focus event in place, which still matches while it stays focused.
    // Without a tracked field (learning consent off, no AT-SPI) the window check alone decides.
    private bool IsTargetFieldStillFocused(RecordingContext context)
    {
        if (context.TargetField is not { } field
            || _atSpiClient?.IsRunning != true
            || !_settings.Current.TargetAppCorrectionLearningEnabled)
        {
            return true;
        }

        // After a reconnect the same field has another connection id.
        if (_atSpiClient.CurrentFocusedElement is { } focused
            && focused with { ConnectionId = field.ConnectionId } == field)
        {
            return true;
        }

        Trace.WriteLine("[Dictation] Auto paste fell back to clipboard: focus moved off the dictation's field.");
        return false;
    }

    // Reads around the cursor of the recording's field only with the correction-learning opt-in, a running
    // client (never started here) and that field still focused.
    private bool CanReadInsertionContext(RecordingContext context, out AtSpiElementRef field)
    {
        field = context.TargetField.GetValueOrDefault();
        return IsInsertionContextAllowed()
               && context.TargetField is not null
               && _atSpiClient!.CurrentFocusedElement == field;
    }

    private async Task<DictationInsertionContext?> ReadInsertionContextAsync(
        AtSpiElementRef field,
        CancellationToken cancelToken
    )
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancelToken);
        limit.CancelAfter(s_insertionContextReadLimit);

        // An opt-out mid-read must stop the next AT-SPI request, not only discard the result.
        void OnSettingsChanged(AppSettings settings)
        {
            if (settings is { TargetAppCorrectionLearningEnabled: true, FitDictationToCursorContext: true })
            {
                return;
            }

            try
            {
                // ReSharper disable once AccessToDisposedClosure -- unsubscribed in the finally below before the dispose; a notification already in flight is caught.
                limit.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The read already finished.
            }
        }

        _settings.SettingsChanged += OnSettingsChanged;
        try
        {
            // A withdrawal just before subscribing raised no event. The tracked focus can outlive a switch to an
            // app without an accessibility tree, so the field must confirm it too.
            if (!IsInsertionContextAllowed()
                || await _atSpiClient!.IsElementFocusedAsync(field).WaitAsync(limit.Token).ConfigureAwait(false) != true)
            {
                return null;
            }

            var read = await _atSpiClient
                .TryReadTextAroundCaretAsync(field, DictationInsertionText.ContextLength, limit.Token)
                .WaitAsync(limit.Token)
                .ConfigureAwait(false);
            Trace.WriteLine($"[Dictation] Cursor context available={read is not null}.");
            return read;
        }
        catch (OperationCanceledException) when (!cancelToken.IsCancellationRequested)
        {
            Trace.WriteLine("[Dictation] Cursor context read timed out or was opted out of.");
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.WriteLine($"[Dictation] Cursor context read failed: {ex.GetType().Name}");
            return null;
        }
        finally
        {
            _settings.SettingsChanged -= OnSettingsChanged;
        }
    }

    private bool IsInsertionContextAllowed()
    {
        var settings = _settings.Current;
        return settings is { FitDictationToCursorContext: true, TargetAppCorrectionLearningEnabled: true }
               && _atSpiClient?.IsRunning == true;
    }

    // Re-activates the recording's window where xdotool can, then confirms it holds focus.
    private async Task<bool> IsVerifiedTargetFocusedAsync(RecordingContext context)
    {
        return await _textInsertion.FocusWindowAsync(context.WindowId).ConfigureAwait(false)
               && await IsCapturedWindowFocusedAsync(context).ConfigureAwait(false);
    }

    private async Task<bool> IsCapturedWindowFocusedAsync(RecordingContext context)
    {
        // On X11 TextInsertionService re-activates an xdotool id instead.
        if ((!context.IsWaylandSession && !string.IsNullOrEmpty(context.WindowId)) || context.TargetWindow is null)
        {
            return true;
        }

        if (!HasTargetWindowChanged(context.TargetWindow, await ReadActiveWindowAsync().ConfigureAwait(false)))
        {
            return true;
        }

        Trace.WriteLine("[Dictation] Auto paste fell back to clipboard: focus moved off the recording's window.");
        return false;
    }

    private async Task<ActiveWindowSnapshot?> ReadActiveWindowAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            return await _activeWindow.GetActiveWindowSnapshotAsync(cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[Dictation] Target window re-check failed: {ex.GetType().Name}");
            return null;
        }
    }

    // Asked while the text is being inserted, so only a certain switch counts: unlike HasTargetWindowChanged,
    // an unreadable window or one reported by another provider doesn't. Null when there is nothing to compare.
    private Func<Task<bool>>? TargetStillFocusedCheck(RecordingContext context)
    {
        if (context is { IsWaylandSession: false, WindowId: { Length: > 0 } windowId })
        {
            return () => Task.FromResult(_activeWindow.GetActiveWindowId() is not { } activeId || activeId == windowId);
        }

        if (string.IsNullOrWhiteSpace(context.TargetWindow?.WindowId))
        {
            return null;
        }

        return async () => await ReadActiveWindowAsync().ConfigureAwait(false) is not { } current
                           || string.IsNullOrWhiteSpace(current.WindowId)
                           || !string.Equals(context.TargetWindow.Source, current.Source, StringComparison.Ordinal)
                           || string.Equals(context.TargetWindow.WindowId, current.WindowId, StringComparison.Ordinal);
    }

    internal static bool IsUnidentifiedWindow(ActiveWindowSnapshot? snapshot) =>
        snapshot is null || snapshot.ProcessIdUnresolved
        || (string.IsNullOrWhiteSpace(snapshot.ProcessName) && string.IsNullOrWhiteSpace(snapshot.AppId));

    private async Task<(string? Url, bool Uncertain)> ReadVerifiedBrowserUrlAsync(
        ActiveWindowSnapshot initial, BrowserExtensionReport? report, CancellationToken ct)
    {
        var (url, inferred) = report is not null
            ? (report.Url, false)
            : await Task.Run(() => _activeWindow.ReadAddressBarUrl(initial), ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(url))
            return default;

        var accepted = false;
        ActiveWindowSnapshot? check = null;
        string? repeated = null;
        try
        {
            check = await VerificationSnapshotAsync(ct).ConfigureAwait(false);
            if (check is null || !IsSameWindow(initial, check) || !ReportStillAgrees(check))
                return default;
            // Extension reports are stored per window. A different tab may already have
            // taken focus before both snapshots, while its report is still on the way.
            var missingTitle = string.IsNullOrWhiteSpace(initial.Title) || string.IsNullOrWhiteSpace(report?.Title);
            var titlesAgree = report is null || missingTitle || MatchesTabTitle(initial, report.Title!);
            // The extension store permits partial identity for profile matching. It
            // cannot establish consent when only one side knows the owner or window.
            var uncertain = report is not null && (missingTitle
                || report.ProcessId != initial.ProcessId || report.WindowId != initial.WindowId);
            if (IsSameWindowAndTab(initial, check, allowUntitled: report is not null) && titlesAgree)
            {
                accepted = true;
                return (url, inferred || uncertain);
            }

            // A timer or a tab switch may have changed the title. Only an extension report naming the tab
            // recording started in can tell whose address this is.
            if (report is null || !titlesAgree || uncertain
                || string.IsNullOrWhiteSpace(initial.WindowId) || string.IsNullOrWhiteSpace(check.Title))
                return default;

            var second = await Task.Run(() => _activeWindow.ReadAddressBarUrl(check), ct).ConfigureAwait(false);
            repeated = second.Url;
            if (second.Inferred || repeated != url)
                return default;

            var final = await VerificationSnapshotAsync(ct).ConfigureAwait(false);
            if (final is null || !IsSameWindowAndTab(check, final) || !ReportStillAgrees(final))
                return default;

            accepted = true;
            return (url, false);
        }
        finally
        {
            // Polling must not reuse a live address read while another tab was taking focus.
            if (!accepted)
            {
                _activeWindow.ForgetBrowserUrl(initial, url);
                if (check is not null && repeated is not null)
                    _activeWindow.ForgetBrowserUrl(check, repeated);
            }
        }

        bool ReportStillAgrees(ActiveWindowSnapshot current)
        {
            var latest = _activeWindow.GetBrowserExtensionReport(current);
            return latest is null ? report is null
                : latest.Url == url && (report is null || latest.ClientId == report.ClientId);
        }
    }

    private async Task<ActiveWindowSnapshot?> VerificationSnapshotAsync(CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMilliseconds(500));
        var result = await _activeWindow.GetActiveWindowSnapshotAsync(limit.Token).ConfigureAwait(false);
        return limit.IsCancellationRequested ? null : result;
    }

    private static bool MatchesTabTitle(ActiveWindowSnapshot window, string tabTitle)
    {
        if (window.Title == tabTitle)
            return true;
        // Accept a browser suffix, not another page whose title starts with the same words.
        if (window.Title is not { } title || !title.StartsWith(tabTitle, StringComparison.Ordinal)
            || title.AsSpan(tabTitle.Length) is not [' ', '—' or '–' or '-', ' ', ..])
            return false;

        var suffix = title[(tabTitle.Length + 3)..];
        var browser = ActiveWindowService.ResolveBrowserDescriptor(window);
        return browser is not null
            ? browser.WindowIdentityAliases.Contains(suffix, StringComparer.OrdinalIgnoreCase)
            : string.Equals(suffix, window.ProcessName?.Replace('-', ' '), StringComparison.OrdinalIgnoreCase);
    }

    // A tab switch keeps the window ID, so the title is the only tab signal the snapshot has;
    // a missing title can't prove the tab stayed the same. allowUntitled accepts a window that has no
    // title on either side (xdotool can't always read one), for a URL the extension reported.
    internal static bool IsSameWindowAndTab(
        ActiveWindowSnapshot? a,
        ActiveWindowSnapshot? b,
        bool allowUntitled = false
    )
    {
        var sameTab = string.IsNullOrWhiteSpace(a?.Title)
            ? allowUntitled && string.IsNullOrWhiteSpace(b?.Title)
            : string.Equals(a.Title, b?.Title, StringComparison.Ordinal);
        return sameTab && IsSameWindow(a, b);
    }

    private static bool IsSameWindow(ActiveWindowSnapshot? a, ActiveWindowSnapshot? b) =>
        a is { ProcessIdUnresolved: false } && b is { ProcessIdUnresolved: false }
        && a.Source == b.Source && a.WindowId == b.WindowId && a.ProcessId == b.ProcessId
        && string.Equals(a.ProcessName, b.ProcessName, StringComparison.OrdinalIgnoreCase)
        && string.Equals(a.AppId, b.AppId, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    ///     <see cref="ReportStatus(string)" /> variant that suppresses overlay/status updates
    ///     once a newer dictation has taken over the overlay. The
    ///     <see cref="StatusMessage" /> event still fires for observers that care
    ///     about completion (history/log surfaces), but the visible overlay is left
    ///     alone so the live recording's "Recording…" status is not clobbered.
    /// </summary>
    private void ReportStatus(RecordingContext context, string message)
    {
        ReportStatus(context, message, DictationOverlayPhase.Idle);
    }

    private void ReportStatus(RecordingContext context, string message, DictationOverlayPhase phase)
    {
        // Progress from work a cancel has abandoned would bring the overlay back.
        if (context.SuppressStatus || (phase != DictationOverlayPhase.Idle && context.CancelToken.IsCancellationRequested))
        {
            return;
        }

        StatusMessage?.Invoke(this, message);
        if (!IsContextStillOwningOverlay(context))
        {
            return;
        }

        ShowStatus(context, message, phase);
    }

    private void ShowStatus(RecordingContext context, string message, DictationOverlayPhase phase)
    {
        SetOverlayState(context, state =>
            state with
            {
                IsOverlayVisible = true,
                StatusText = message,
                Phase = phase,
                ShowFeedback = false,
                FeedbackText = null,
                ActionResultUrl = null,
                NotificationIconName = null,
                FeedbackDurationMilliseconds = null,
            }
        );
    }

    private void ShowFeedback(
        string text,
        bool isError,
        bool isCanceled = false,
        bool playSound = true,
        ActionPluginExecutionResult? actionResult = null
    )
    {
        SetOverlayState(state => FeedbackState(state, text, isError, actionResult));

        // Terminal-outcome cue, matching the Windows build's success/error
        // sounds. ShowFeedback is the single chokepoint every terminal toast
        // flows through, so classify off the caller's intent. Cancellation
        // surfaces with isError=false but is neither success nor failure —
        // callers flag it via isCanceled rather than us sniffing the text
        // (which varies: "Canceled", "Dictation canceled.", …). Transient
        // (non-dictation) feedback passes playSound: false — its cue is
        // fire-and-forget and would otherwise outlive the ownership check and
        // bleed into a microphone a dictation opens moments later.
        if (!playSound || !_settings.Current.SoundFeedbackEnabled)
        {
            return;
        }

        TryRunTerminalFeedback(isError, isCanceled);
    }

    private void TryRunTerminalFeedback(bool isError, bool isCanceled)
    {
        _speechFeedback.TryRunOrdinaryFeedback(() =>
        {
            if (isError)
            {
                _soundFeedback.PlayError();
            }
            else if (!isCanceled)
            {
                _soundFeedback.PlaySuccess();
            }
        });
    }

    internal static DictationOverlayState FeedbackState(
        DictationOverlayState state,
        string text,
        bool isError,
        ActionPluginExecutionResult? actionResult = null
    )
    {
        return state with
        {
            IsOverlayVisible = false,
            ShowFeedback = true,
            FeedbackIsError = isError,
            FeedbackText = text,
            ActionResultUrl = actionResult?.Url,
            NotificationIconName = actionResult?.Icon,
            FeedbackDurationMilliseconds = actionResult?.DisplayDurationMilliseconds,
            PartialText = null,
            LlmResponseText = null,
            IsRecording = false,
            ActiveProfileName = null,
            ActiveAppName = null,
            SessionStartedAtUtc = null,
        };
    }

    /// <summary>
    ///     True while a dictation owns the overlay, so non-dictation feedback must not
    ///     clobber that state. Ownership is read from four signals:
    ///     <list type="bullet">
    ///         <item>the toggle gate, held through the whole start/stop transition —
    ///         including before the mic opens, when the pre-capture start-up cue plays —
    ///         so a toast's cue can't bleed into a recording that's just starting;</item>
    ///         <item>the audio-capture flag, raised by any consumer of the shared recorder
    ///         (e.g. transform selection) that bypasses this gate, so a toast (and its cue)
    ///         never lands on a mic owned by another capture;</item>
    ///         <item>a visible overlay showing status rather than a terminal toast
    ///         (<c>IsOverlayVisible &amp;&amp; !ShowFeedback</c>) — covers the post-stop
    ///         pipeline, including "Inserting…", whose awaited insertion runs after the
    ///         in-flight tracker has already cleared;</item>
    ///         <item>the in-flight tracker, covering hand-off between back-to-back
    ///         dictations.</item>
    ///     </list>
    ///     One copy of the gate: every publisher below reads it, so the signals can't
    ///     drift apart. Callers must hold <c>_overlayStateLock</c>.
    /// </summary>
    private bool HasDictationOwningOverlayLocked()
    {
        // CurrentCount == 0 means a start or stop owns the gate; reading it takes no
        // lock, so it cannot invert against _overlayStateLock.
        var toggleInProgress = _toggleGate.CurrentCount == 0;
        var overlayOwnedByActiveSession =
            _overlayState is { IsOverlayVisible: true, ShowFeedback: false };
        return toggleInProgress
               || _audio.IsRecording
               || overlayOwnedByActiveSession
               || HasActiveOverlayOwningDictation();
    }

    /// <summary>
    ///     Publishes non-dictation feedback through the standard overlay state pipeline,
    ///     skipped while a dictation owns the overlay so a secondary hotkey can't clobber
    ///     that state — see <see cref="HasDictationOwningOverlayLocked" />.
    /// </summary>
    internal bool TryPublishTransientFeedback(string text, bool isError)
    {
        lock (_overlayStateLock)
        {
            if (!CanPublishTransientFeedback(HasDictationOwningOverlayLocked()))
            {
                return false;
            }

            ShowFeedback(text, isError, playSound: false);
            return true;
        }
    }

    /// <summary>
    ///     Presents a Prompt Palette action result unless an active dictation owns the overlay.
    /// </summary>
    internal bool TryPublishActionFeedback(ActionPluginExecutionResult result)
    {
        lock (_overlayStateLock)
        {
            if (!CanPublishTransientFeedback(HasDictationOwningOverlayLocked()))
            {
                return false;
            }

            ShowFeedback(
                result.Message,
                result is { Success: false, IsCanceled: false },
                playSound: false,
                actionResult: result
            );
            return true;
        }
    }

    internal static bool CanPublishTransientFeedback(bool hasActiveDictation)
    {
        return !hasActiveDictation;
    }

    private bool HasActiveOverlayOwningDictation()
    {
        lock (_recordingSessionLock)
        {
            return _recordingSession > 0
                   && (
                       _inFlightTracker.Contains(_recordingSession)
                       || _inFlightTracker.Contains(_recordingSession - 1)
                   );
        }
    }

    /// <summary>
    ///     <see cref="ShowFeedback(string, bool, bool, bool, ActionPluginExecutionResult)" /> variant that no-ops once a newer dictation has
    ///     taken over the overlay. Prevents the previous recording's terminal
    ///     feedback ("Typed N char(s)", "Transcription failed", "Canceled") from
    ///     hiding the new recording's overlay.
    /// </summary>
    private void ShowFeedback(
        RecordingContext context,
        string text,
        bool isError,
        bool isCanceled = false
    )
    {
        if (!IsContextStillOwningOverlay(context))
        {
            return;
        }

        SetOverlayState(
            context,
            state => FeedbackState(state, text, isError)
        );
        TryRunSessionTerminalFeedback(context, isError, isCanceled);
    }

    private void ShowActionFeedback(
        RecordingContext context,
        ActionPluginExecutionResult result
    )
    {
        if (!IsContextStillOwningOverlay(context))
        {
            return;
        }

        var isError = result is { Success: false, IsCanceled: false };

        SetOverlayState(
            context,
            state => FeedbackState(state, result.Message, isError, result)
        );
        TryRunSessionTerminalFeedback(context, isError, result.IsCanceled);
    }

    private void TryRunSessionTerminalFeedback(
        RecordingContext context,
        bool isError,
        bool isCanceled
    )
    {
        if (!_settings.Current.SoundFeedbackEnabled)
        {
            return;
        }

        lock (_recordingSessionLock)
        {
            if (!IsSessionStillOwningOverlayLocked(context.SessionId))
            {
                return;
            }

            // Keep the generation check held through the speech-service guard.
            // Startup claims the next generation before releasing that guard,
            // so a prior terminal cue linearizes entirely before or after startup.
            TryRunTerminalFeedback(isError, isCanceled);
        }
    }

    private void TryPublishSessionSpeechFeedback(RecordingContext context, Func<Action?> begin)
    {
        Action? launch;
        lock (_recordingSessionLock)
        {
            if (!IsSessionStillOwningOverlayLocked(context.SessionId))
            {
                return;
            }

            // Registration (version allocation + request swap) happens under the
            // session lock so it linearizes with startup's generation claim and
            // ReserveStartupFeedback, but the launch crosses the TTS provider /
            // plugin trust boundary and must run after the lock is released — a
            // hung provider or plugin Stop() must not be able to freeze the
            // dictation toggle path.
            launch = begin();
        }

        launch?.Invoke();
    }

    /// <summary>
    ///     True if no newer dictation has started since the context was captured.
    ///     StopAsync increments <c>_recordingSession</c> exactly once at the
    ///     transition out of recording, so the just-stopped context is still
    ///     "current" while <c>_recordingSession == context.SessionId + 1</c>. Any
    ///     higher value means a subsequent StartAsync has claimed the overlay.
    /// </summary>
    private bool IsContextStillOwningOverlay(RecordingContext context)
    {
        return IsSessionStillOwningOverlay(context.SessionId);
    }

    // Internal so a test holding only a session id reaches the same arithmetic; keeping one
    // copy stops a refactor from moving production off the rule the test pins.
    internal bool IsSessionStillOwningOverlay(int sessionId)
    {
        lock (_recordingSessionLock)
        {
            return IsSessionStillOwningOverlayLocked(sessionId);
        }
    }

    private bool IsSessionStillOwningOverlayLocked(int sessionId)
    {
        return _recordingSession <= sessionId + 1
               || (_returnedOverlay is { } returned && returned.SessionId == sessionId
                   && returned.Generation == _recordingSession);
    }

    private void RollBackStartedRecording(AudioRecordingService.AudioCaptureSession captureSession)
    {
        try
        {
            if (_audio.IsRecordingOwnedBy(captureSession))
            {
                _audio.StopRecording(captureSession);
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine(
                $"[Dictation] Failed to stop recording during start rollback: {ex.GetType().Name}: {FailureMessageSanitizer.Sanitize(ex.Message)}"
            );
        }
        finally
        {
            Interlocked.CompareExchange(ref _audioCaptureSession, null, captureSession);
        }

        try
        {
            _audioDucking.RestoreAudio();
        }
        catch (Exception ex)
        {
            Trace.WriteLine(
                $"[Dictation] Failed to restore audio during start rollback: {ex.GetType().Name}: {FailureMessageSanitizer.Sanitize(ex.Message)}"
            );
        }

        try
        {
            _mediaPause.ResumeMedia();
        }
        catch (Exception ex)
        {
            Trace.WriteLine(
                $"[Dictation] Failed to resume media during start rollback: {ex.GetType().Name}: {FailureMessageSanitizer.Sanitize(ex.Message)}"
            );
        }

        RecordingStateChanged?.Invoke(this, false);
        SetOverlayState(state =>
            // ReSharper disable once WithExpressionModifiesAllMembers -- `with` preserves any future-added state members; intentional even though all current members are set.
            state with
            {
                IsOverlayVisible = false,
                ShowFeedback = false,
                FeedbackIsError = false,
                FeedbackText = null,
                ActionResultUrl = null,
                NotificationIconName = null,
                FeedbackDurationMilliseconds = null,
                PartialText = null,
                LlmResponseText = null,
                IsRecording = false,
                StatusText = Localization.Loc.Instance["Overlay.Ready"],
                Phase = DictationOverlayPhase.Idle,
                ActiveProfileName = null,
                ActiveAppName = null,
                SessionStartedAtUtc = null,
            }
        );
    }

    private void SetOverlayState(Func<DictationOverlayState, DictationOverlayState> updater)
    {
        // The current token is read inside the lock so a concurrent re-acquire cannot
        // slip between the read and the publication.
        SetOverlayState(token: null, updater);
    }

    private void SetOverlayState(
        RecordingContext context,
        Func<DictationOverlayState, DictationOverlayState> updater
    )
    {
        OverlayPresentationToken? token;
        lock (_recordingSessionLock)
        {
            token = OverlayTokenLocked(context);
        }

        if (token is not null)
        {
            SetOverlayState(token, updater);
        }
    }

    private void SetOverlayState(
        OverlayPresentationToken? token,
        Func<DictationOverlayState, DictationOverlayState> updater
    )
    {
        // Serialize updates: SetOverlayState is invoked from the toggle path,
        // the active-window snapshot Task.Run, and the partial-transcription
        // loop concurrently. Without a lock, the read-modify-write on
        // _overlayState and the OverlayStateChanged dispatch can interleave
        // and emit a stale state after a newer one.
        lock (_overlayStateLock)
        {
            // Derive from the COORDINATOR's slot state, not the _overlayState
            // mirror: after feedback expiry retires the slot, the mirror still
            // carries ShowFeedback and republishing from it would resurrect the
            // expired toast. The mirror becomes a write-behind copy of what was
            // actually published. Updaters stay pure record-withs, so running
            // them under the coordinator lock is within Update's contract.
            DictationOverlayState? published = null;
            var accepted = _overlayCoordinator.Update(
                token ?? _overlayToken,
                current =>
                {
                    var next = updater(current);
                    published = next;
                    return next;
                }
            );
            if (!accepted || published is null)
            {
                return;
            }

            _overlayState = published;
            OverlayStateChanged?.Invoke(this, _overlayState);
        }
    }

    private void StartPartialTranscriptionSession(
        int sessionVersion,
        AudioRecordingService.AudioCaptureSession captureSession,
        DictationLiveTarget liveTarget
    )
    {
        _partialTranscriptionCts?.Cancel();
        _partialTranscriptionCts?.Dispose();

        _lastPublishedPartialText = null;
        var cts = new CancellationTokenSource();
        _partialTranscriptionCts = cts;
        // ReSharper disable once MethodSupportsCancellation -- the loop receives cts.Token directly; a Task.Run token would be redundant.
        _partialTranscriptionTask = Task.Run(() =>
            RunPartialTranscriptionLoopAsync(sessionVersion, captureSession, liveTarget, cts.Token)
        );
    }

    private bool StartStreamingTranscriptionSession(
        ITranscriptionEngineRole plugin,
        string? engineModelId,
        LanguageSelection languageSelection,
        IReadOnlyList<string> languageHints,
        int sessionId,
        int sessionVersion,
        AudioRecordingService.AudioCaptureSession captureSession,
        string? prompt,
        bool isPreviewOnly,
        Func<bool> mayStream,
        LiveStreamAudioHold? hold
    )
    {
        var coordinator = new StreamingTranscriptionCoordinator(
            plugin,
            languageSelection,
            languageHints,
            sessionVersion,
            (version, text) => TryPublishPartialTranscript(version, captureSession, text),
            ex =>
            {
                // Coordinator already sets its own Faulted flag — just log.
                // Keeping fault state per-coordinator avoids cross-session
                // races (rapid stop/start) where a shared field could be
                // reset by a new dictation before the previous teardown reads it.
                Trace.WriteLine(
                    $"[Dictation] Streaming fault: {ex.GetType().Name}: {FailureMessageSanitizer.Sanitize(ex.Message)}"
                );
            },
            prompt: prompt,
            isPreviewOnly: isPreviewOnly,
            mayStream: mayStream
        );

        // Wire the audio tap BEFORE StartAsync resolves so frames captured
        // during the connect handshake queue in the coordinator. The audio
        // service detaches it at the token-protected stop boundary. Held audio
        // moves over before a stop can see the coordinator and finalize it.
        if (hold is null)
        {
            AttachLiveFrameSink(
                captureSession,
                samples => coordinator.AcceptAudioFrame(samples, _audio.CaptureSampleRate)
            );
        }
        else if (!hold.ForwardTo(coordinator.AcceptAudioFrame))
        {
            return false;
        }

        // Owns cancellation of the queued connect handshake. The coordinator
        // creates its own internal _cts inside StartAsync, but if teardown
        // runs BEFORE the queued Task.Run executes, the coordinator's _cts
        // doesn't exist yet — DisposeAsync's _cts?.Cancel() is a no-op and
        // the plugin's StartStreamingAsync would still fire after the recording
        // had ended. Owning a startup CTS here lets teardown cancel the
        // connect at any point in its lifecycle.
        CancellationTokenSource startupCts;
        lock (_recordingSessionLock)
        {
            // A held stream opens in the background, so its recording may be over.
            if (_disposed || _recordingSession != sessionId || !_audio.IsRecordingOwnedBy(captureSession))
            {
                return false;
            }

            startupCts = new CancellationTokenSource();
            _streamingStartupCts = startupCts;
            _streamingCoordinator = coordinator;
            // Capture the engine identity bound to this streaming session so the
            // post-stop path can detect a profile-driven model swap. The same typed
            // languageSelection instance is retained in the recording context for
            // either the streaming result or batch fallback.
            _streamingProviderId = plugin.ProviderId;
            _streamingModelId = engineModelId;
            _streamingLanguageSelection = languageSelection;
            _streamingLanguageHints = languageHints;
        }

        // Fire-and-forget the connect. The coordinator owns its internal CTS
        // and its own Faulted flag once StartAsync runs; before then, our
        // startupCts is the only thing teardown can cancel.
        // ReSharper disable once MethodSupportsCancellation -- fire-and-forget; the coordinator owns its internal CTS once StartAsync runs (see comment above).
        _ = Task.Run(async () =>
        {
            if (startupCts.IsCancellationRequested)
            {
                return;
            }

            try
            {
                await coordinator.StartAsync(startupCts.Token);
            }
            catch (Exception ex)
            {
                Trace.WriteLine(
                    $"[Dictation] Unexpected streaming start error: {ex.GetType().Name}: {FailureMessageSanitizer.Sanitize(ex.Message)}"
                );
            }
        });
        return true;
    }

    private static async Task<(string? FinalText, bool Faulted, string? DetectedLanguage)> TeardownStreamingSessionAsync(
        StreamingTranscriptionCoordinator? coordinator,
        CancellationTokenSource? startupCts,
        bool finalize,
        CancellationToken ct
    )
    {
        // Cancel the startup CTS only on non-finalize paths (cancel / discard
        // / dispose). On the finalize path the coordinator's internal _cts is
        // linked from this token; cancelling here would propagate into
        // RunSenderAsync's ReadAllAsync(ct) and abort the queued-audio drain
        // mid-FinalizeAsync, truncating the streamed transcript. DisposeAsync
        // (called below after FinalizeAsync) cancels the coordinator's _cts
        // anyway, so the startup CTS gets implicitly cancelled too.
        if (startupCts is not null && !finalize)
        {
            try
            {
                await startupCts.CancelAsync();
            }
            catch
            {
                /* ignore */
            }
        }

        if (coordinator is null)
        {
            startupCts?.Dispose();
            return (null, false, null);
        }

        string? finalText = null;
        var finalizeThrew = false;
        if (finalize)
        {
            try
            {
                finalText = await coordinator.FinalizeAsync(ct);
            }
            catch (TimeoutException ex)
            {
                Trace.WriteLine(
                    $"[Dictation] Streaming finalize deadline exhausted; "
                    + $"using complete-WAV batch fallback: {ex.GetType().Name}: {FailureMessageSanitizer.Sanitize(ex.Message)}"
                );
                finalizeThrew = true;
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[Dictation] Streaming finalize error: {ex.GetType().Name}: {FailureMessageSanitizer.Sanitize(ex.Message)}");
                finalizeThrew = true;
            }
        }

        var detectedLanguage = coordinator.DetectedLanguage;
        await coordinator.DisposeAsync();
        startupCts?.Dispose();
        return (finalText, coordinator.Faulted || finalizeThrew, detectedLanguage);
    }

    private async Task<string> StopPartialTranscriptionSessionAsync()
    {
        var cts = _partialTranscriptionCts;
        var task = _partialTranscriptionTask;
        _partialTranscriptionCts = null;
        _partialTranscriptionTask = null;

        if (cts is not null)
        {
            await cts.CancelAsync();
            cts.Dispose();
        }

        if (task is null)
        {
            return _partialTranscriptState.StopSession();
        }

        try
        {
            // ReSharper disable once MethodSupportsCancellation -- bounded 500 ms wait during teardown; intentionally not externally cancellable.
            await task.WaitAsync(TimeSpan.FromMilliseconds(500));
        }
        catch (OperationCanceledException) { }
        catch (TimeoutException) { }
        catch (Exception ex)
        {
            Trace.WriteLine($"[Dictation] Partial transcription shutdown failed: {ex.GetType().Name}: {FailureMessageSanitizer.Sanitize(ex.Message)}");
        }

        return _partialTranscriptState.StopSession();
    }

    private async Task AwaitRecordingSnapshotAsync()
    {
        var snapshotTask = _recordingSnapshotTask;
        _recordingSnapshotTask = null;
        if (snapshotTask is null)
        {
            return;
        }

        try
        {
            // Keep the same stop ceiling even when the title changed and verification
            // needs a second address-bar walk. Late results cannot enter another session.
            // Without this, any dictation shorter than the walker's runtime
            // would advance _recordingSession before the late URL write
            // lands, and the session-id guard would drop the write —
            // silently dropping URL-based profile matches (and per-URL
            // reference-context opt-ins) for short browser dictations.
            //
            // Cost: stop-to-transcription latency grows by up to ~5 s on
            // browser tabs when the walker uses its full budget. Non-
            // browser processes early-return from GetBrowserUrl in
            // milliseconds and aren't affected. Long dictations (>4 s of
            // recording) also aren't affected because the walker has
            // already completed in the background by the time Stop fires.
            await snapshotTask.WaitAsync(TimeSpan.FromMilliseconds(5000));
        }
        catch (TimeoutException)
        {
            Trace.WriteLine("[Dictation] Active-window snapshot timed out during stop.");
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[Dictation] Active-window snapshot wait failed: {ex.GetType().Name}: {FailureMessageSanitizer.Sanitize(ex.Message)}");
        }
    }

    private void ShutdownPartialTranscriptionSession()
    {
        var cts = _partialTranscriptionCts;
        var task = _partialTranscriptionTask;
        _partialTranscriptionCts = null;
        _partialTranscriptionTask = null;

        if (cts is not null)
        {
            cts.Cancel();
            cts.Dispose();
        }

        if (task is not null)
        {
            try
            {
                task.Wait(TimeSpan.FromSeconds(1));
            }
            catch (Exception ex)
            {
                Trace.WriteLine(
                    $"[Dictation] Partial transcription dispose wait failed: {ex.GetType().Name}: {FailureMessageSanitizer.Sanitize(ex.Message)}"
                );
            }
        }

        _partialTranscriptState.StopSession();
    }

    private async Task RunPartialTranscriptionLoopAsync(
        int sessionVersion,
        AudioRecordingService.AudioCaptureSession captureSession,
        DictationLiveTarget liveTarget,
        CancellationToken ct
    )
    {
        var partialPollInterval = TimeSpan.FromSeconds(3);
        var loopDelay = TimeSpan.FromMilliseconds(250);
        var nextPartialPollAtUtc = DateTime.UtcNow + partialPollInterval;

        try
        {
            while (
                !ct.IsCancellationRequested
                && _audio.IsRecordingOwnedBy(captureSession)
            )
            {
                // With the microphone gone the user decides when to stop; silence must not.
                if (_audio.HasSpeechEnergy || ReferenceEquals(_captureWithoutMicrophone, captureSession))
                {
                    _lastSpeechDetectedAtUtc = DateTime.UtcNow;
                }
                else if (ShouldAutoStopForSilence())
                {
                    _silenceStopRequested = true;
                    ReportStatus(Localization.Loc.Instance["Overlay.SilenceStopping"]);
                    // ReSharper disable once MethodSupportsCancellation -- fire-and-forget silence auto-stop; StopAsync runs teardown to completion.
                    FireAndLog(() => Task.Run(StopAsync), "silence auto-stop");
                    return;
                }

                if (DateTime.UtcNow >= nextPartialPollAtUtc)
                {
                    var wav = _audio.GetCurrentBuffer(captureSession);
                    // Partials are best-effort/cosmetic. Only poll when a model is
                    // already loaded (never *initiate* a load for a partial), and
                    // use TryAcquire so a partial silently skips when a final
                    // transcription holds the lease.
                    if (
                        wav is not null
                        && wav.Length > 44
                        && _audio.HasSpeechEnergy
                        && _models.ActiveModelId is not null
                    )
                    {
                        var partialModelId = DictationLiveTarget.ResolveModelId(_recordingProfile, _settings.Current);
                        await using var lease = await _models.TryAcquireTranscriptionAsync(
                            partialModelId,
                            cancellationToken: ct
                        );
                        // Local engines poll cheaply; online batch providers
                        // re-upload the whole growing buffer each poll, so they
                        // stay off unless the user opts in. The lease still
                        // disposes either way, and the loop keeps running for
                        // silence auto-stop when live preview is gated off.
                        // Audio also waits here until the profile match has settled the model,
                        // unless the engine runs on this machine.
                        if (
                            lease is not null
                            && (lease.Plugin.SupportsModelDownload || liveTarget.ModelId == partialModelId)
                            && LinuxLiveTranscriptionStartupPolicy.Select(
                                _settings.Current,
                                lease.Plugin,
                                TranscriptionPromptComposer.ForDictation(lease.Plugin, _dictionary.GetEnabledTerms())
                            ) == LiveTranscriptionMode.Polling
                        )
                        {
                            await PollPartialTranscriptOnceAsync(
                                lease.Plugin,
                                wav,
                                sessionVersion,
                                captureSession,
                                ct
                            );
                        }
                    }

                    nextPartialPollAtUtc = DateTime.UtcNow + partialPollInterval;
                }

                await Task.Delay(loopDelay, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Trace.WriteLine($"[Dictation] Partial transcription loop failed: {ex.GetType().Name}: {FailureMessageSanitizer.Sanitize(ex.Message)}");
        }
    }

    private void OnMicrophoneLossChanged(
        AudioRecordingService.AudioCaptureSession captureSession,
        OverlayPresentationToken overlayToken,
        MicrophoneLoss? loss
    )
    {
        if (!_audio.IsRecordingOwnedBy(captureSession))
        {
            return;
        }

        _captureWithoutMicrophone = loss is null ? null : captureSession;
        var warning = loss switch
        {
            null => null,
            { Replacement: { } replacement } =>
                Localization.Loc.Instance.GetString("Dictation.StatusMicrophoneSwitched", replacement),
            _ => Localization.Loc.Instance["Dictation.StatusMicrophoneLost"],
        };
        SetOverlayState(overlayToken, state =>
            state.IsRecording
                ? state with
                {
                    StatusText = warning ?? Localization.Loc.Instance["Dictation.StatusRecording"],
                    MicrophoneWarning = warning,
                }
                : state
        );
    }

    private bool ShouldAutoStopForSilence()
    {
        if (_silenceStopRequested || !_settings.Current.SilenceAutoStopEnabled)
        {
            return false;
        }

        var timeoutSeconds = _settings.Current.SilenceAutoStopSeconds;
        if (timeoutSeconds <= 0)
        {
            return false;
        }

        return DateTime.UtcNow - _lastSpeechDetectedAtUtc >= TimeSpan.FromSeconds(timeoutSeconds);
    }

    private async Task PollPartialTranscriptOnceAsync(
        ITranscriptionEngineRole plugin,
        byte[] wav,
        int sessionVersion,
        AudioRecordingService.AudioCaptureSession captureSession,
        CancellationToken ct
    )
    {
        var translate = string.Equals(
            _recordingProfile?.SelectedTask ?? _settings.Current.TranscriptionTask,
            "translate",
            StringComparison.OrdinalIgnoreCase
        );
        // Each poll would fail the same way; the final pass reports the refusal once.
        if (DescribeTranslationRejection(_recordingProfile, _settings.Current, _models) is not null)
        {
            return;
        }

        try
        {
            // Read live: the profile snapshot can land mid-recording, and later
            // previews should use the matched profile's language.
            var resolvedHints = LanguageSelectionResolver.ResolveHints(_recordingProfile, _settings.Current);
            var (languageSelection, languageHints) = plugin.ResolveEffectiveLanguage(
                LanguageSelectionResolver.ResolvePrimary(resolvedHints),
                resolvedHints
            );
            using var dictation = TranscriptionRequestContext.Begin(TranscriptionPurpose.Dictation);
            var result = await plugin.TranscribeStreamingAsync(
                wav,
                languageSelection,
                languageHints,
                translate,
                TranscriptionPromptComposer.ForDictation(plugin, _dictionary.GetEnabledTerms()),
                partial =>
                {
                    TryPublishPartialTranscript(sessionVersion, captureSession, partial);
                    return !ct.IsCancellationRequested
                           && _audio.IsRecordingOwnedBy(captureSession);
                },
                ct
            );

            TryPublishPartialTranscript(sessionVersion, captureSession, result.Text);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Trace.WriteLine($"[Dictation] Partial transcription polling failed: {ex.GetType().Name}: {FailureMessageSanitizer.Sanitize(ex.Message)}");
        }
    }

    private void ClearSessionInFlight(int sessionId)
    {
        _inFlightTracker.End(sessionId);
    }

    private void PublishSessionResult(DictationSessionResult result)
    {
        ClearSessionInFlight(result.SessionId);
        try
        {
            SessionCompleted?.Invoke(result);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[Dictation] SessionCompleted handler threw: {ex.GetType().Name}: {FailureMessageSanitizer.Sanitize(ex.Message)}\n{ex.StackTrace}");
        }
    }

    private void PublishSessionTerminal(int sessionId, string status, string? message)
    {
        _telemetry.Finish(sessionId, status);
        PublishSessionResult(
            new DictationSessionResult(
                sessionId,
                status,
                string.Empty,
                null,
                null,
                0,
                null,
                null,
                message
            )
        );
    }

    /// <summary>
    ///     StopAsync calls this on the pre-transcription terminal paths
    ///     (canceled, too-short, no-speech). The post-transcription pipeline
    ///     calls <see cref="PublishSessionResult" /> directly.
    /// </summary>
    private void FinalizeSession(int sessionId, string status, string? message)
    {
        PublishSessionTerminal(sessionId, status, message);
    }

    private void TryPublishPartialTranscript(
        int sessionVersion,
        AudioRecordingService.AudioCaptureSession captureSession,
        string? text
    )
    {
        if (
            !_partialTranscriptState.TryApplyPolling(
                sessionVersion,
                text ?? "",
                _dictionary.PreviewCorrections,
                out var partialText
            )
        )
        {
            return;
        }

        try
        {
            ScheduleLiveCleanup(sessionVersion, captureSession, partialText);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[Dictation] Live cleanup scheduling failed: {ex.GetType().Name}");
        }

        if (string.Equals(_lastPublishedPartialText, partialText, StringComparison.Ordinal))
        {
            return;
        }

        _lastPublishedPartialText = partialText;
        _models.PluginManager.EventBus.Publish(
            new PartialTranscriptionUpdateEvent
            {
                PartialText = partialText,
                IsRecording = _audio.IsRecordingOwnedBy(captureSession),
                ElapsedSeconds =
                    _recordingStart == default
                        ? 0
                        : Math.Max(0, (DateTime.UtcNow - _recordingStart).TotalSeconds),
            }
        );

        SetOverlayState(state => state with { PartialText = partialText });
    }
    private void ScheduleLiveCleanup(int sessionVersion,
        AudioRecordingService.AudioCaptureSession captureSession, string rawText)
    {
        var settings = _settings.Current;
        if (!settings.LiveCleanupEnabled) return;
        // The initial application match and deferred URL match can select None,
        // Light or a prompt action. Never send provisional global-policy fragments.
        if (_recordingSnapshotTask?.IsCompletedSuccessfully != true) return;
        if (!_audio.IsRecordingOwnedBy(captureSession)) return;
        var profile = _recordingProfile;
        var action = ResolveAutoPromptAction(profile?.PromptActionId, _promptActions.EnabledActions);
        var level = profile is null ? settings.CleanupLevel
            : profile.CleanupLevelOverride ?? ProfileStylePresetService.Resolve(profile.StylePreset).CleanupLevel;
        var language = LanguageSelectionResolver.ResolveOrAutomatic(profile?.InputLanguage, settings.Language).LanguageTag;
        if (rawText.Length > 8192 || level < CleanupLevel.Medium || action is not null
            || (settings.CommandModeEnabled
                && SpokenCommandKeyphrase.TryStrip(rawText, settings.CommandKeyphrase, out _))
            || _models.PluginManager.PostProcessors.Any(processor => processor.Priority <= 250)
            || string.Equals(profile?.SelectedTask ?? settings.TranscriptionTask, "translate", StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrWhiteSpace(profile?.TranslationTarget ?? settings.TranslationTargetLanguage))
        {
            lock (_liveCleanupLock)
            {
                if (_liveCleanupSessionVersion != sessionVersion) return;
                _liveCleanupDraft?.Dispose();
                _liveCleanupDraft = null;
            }
            return;
        }
        try
        {
            var provider = _promptProcessing.GetCleanupProviderSelection();
            if (provider is null) return;
            lock (_liveCleanupLock)
            {
                if (_liveCleanupSessionVersion != sessionVersion) return;
                if (_liveCleanupDraft is null || !_liveCleanupDraft.Matches(level, language, provider))
                {
                    _liveCleanupDraft?.Dispose();
                    _liveCleanupDraft = null;
                    var engine = _models.GetTranscriptionPlugin(DictationLiveTarget.ResolveModelId(profile, settings));
                    if (engine is null) return;
                    var hints = LanguageSelectionResolver.ResolveHints(profile, settings);
                    var (selection, effectiveHints) = engine.ResolveEffectiveLanguage(
                        LanguageSelectionResolver.ResolvePrimary(hints), hints);
                    var context = new RecordingContext(sessionVersion, default, _recordingAppProcess,
                        _recordingAppTitle, _recordingAppUrl, null, profile, "", null, false,
                        null, null, selection, effectiveHints, CancellationToken.None);
                    var options = BuildPreCleanupOptions(context, language, selection.LanguageTag,
                        effectiveHints, false, engine.SupportsTranslation, engine.ProviderId, engine.SelectedModelId) with
                    {
                        VoiceCommandParser = CreateVoiceCommandParser(context, alreadyCorrected: true, skipVocabularyBooster: false),
                    };
                    LiveCleanupDraft? newDraft = null;
                    newDraft = new LiveCleanupDraft(_cleanup, level, language, provider,
                        async (input, token) =>
                        {
                            if (!_settings.Current.LiveCleanupEnabled || !_audio.IsRecordingOwnedBy(captureSession))
                                throw new OperationCanceledException(token);
                            return (await _pipeline.ProcessAsync(input, options, token)).Text;
                        },
                        (_, output) =>
                        {
                            // ReSharper disable once AccessToModifiedClosure -- newDraft is assigned once, before Submit starts work that publishes.
                            if (ReferenceEquals(_liveCleanupDraft, newDraft) && _settings.Current.LiveCleanupEnabled
                                && _liveCleanupSessionVersion == sessionVersion && _audio.IsRecordingOwnedBy(captureSession))
                                SetOverlayState(state => state with { PartialText = output });
                        });
                    _liveCleanupDraft = newDraft;
                }
                _liveCleanupDraft.Submit(rawText.Trim());
            }
        }
        catch (PluginRequestException)
        {
            // Final cleanup reports invalid provider configuration through its normal path.
        }
    }
}
