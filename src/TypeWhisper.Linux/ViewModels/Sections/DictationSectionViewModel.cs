// ReSharper disable ArrangeObjectCreationWhenTypeNotEvident -- target-typed `new(...)` inside collection
// expressions and record construction is the prevailing style across this codebase.
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Collections.ObjectModel;
using System.Globalization;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Core.Services.SpokenFormatting;
using TypeWhisper.Linux.Controls;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.ActiveWindow;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Linux.ViewModels.Sections;

// MVVM Toolkit [ObservableProperty] generates the On<Property>Changed(value) partial hooks; the
// value parameter is part of the generated signature and cannot be dropped even when ignored here.
// ReSharper disable UnusedParameterInPartialMethod
public partial class DictationSectionViewModel : ObservableObject
{
    // ReSharper disable once InconsistentNaming -- "a11y" is the standard accessibility numeronym (a + 11 letters + y) mirroring the org.a11y.Bus service name; ReSharper's camelCase splitter mis-reads "11y" and wants the non-standard "a11YBus".
    private readonly IAccessibilityBusActivation _a11yBus;
    private readonly AudioRecordingService _audio;
    private readonly Func<IReadOnlyList<AudioInputDevice>> _getInputDevices;
    private readonly SystemCommandAvailabilityService _commands;
    private readonly CudaLibraryPathSetupService _cudaLibraryPathSetup;
    private readonly DictationOrchestrator _dictation;
    private readonly IErrorLogService? _errorLog;
    private readonly ModelManagerService _models;
    private readonly PluginManager _pluginManager;
    private readonly ISettingsService _settings;
    private readonly SpokenFormattingRulesLoader _spokenFormattingRules = new();
    private readonly SpokenFormattingProfileStore _spokenFormattingProfiles;
    private readonly SpokenFormattingStrategyResolver _spokenFormattingResolver;
    private readonly LocalModelStorageService _modelStorage;
    private readonly Action<Action> _postToUi;
    private readonly TimeProvider _timeProvider;

    // Cached snapshot of the selected engine's CUDA-provisioned state; CanUseCuda reads this
    // instead of probing the plugin inline (see CanUseCuda). Recomputed off the UI thread by
    // RefreshSelectedPluginCudaProvisionedAsync; _cudaProbeGeneration discards a probe whose
    // selection has since changed.
    private bool _selectedPluginCudaProvisioned;
    private int _cudaProbeGeneration;

    [ObservableProperty]
    private string _activeModelLabel = Loc.Instance["Dictation.NoModelLoaded"];

    [ObservableProperty]
    private string _modelStoragePath = "";

    [ObservableProperty]
    private bool _isUsingCustomModelStorage;

    [ObservableProperty]
    private bool _isMigratingModelStorage;

    [ObservableProperty]
    private string _modelStorageStatusText = "";

    [ObservableProperty]
    private bool _audioDuckingEnabled;

    [ObservableProperty]
    private double _audioDuckingLevel = 0.4;

    [ObservableProperty]
    private bool _autoAddDictionaryCorrections;

    [ObservableProperty]
    private bool _targetAppCorrectionLearningEnabled;

    // Reflects org.a11y.Status.IsEnabled on the session bus. Drives which of the
    // accessibility-bridge buttons (enable vs remove) is shown.
    [ObservableProperty]
    private bool _accessibilityBridgeActivated;

    // Set once the flag has been successfully read from the session bus; until then neither
    // bridge button is offered (a toggle on an unreadable bus could only fail).
    private bool _accessibilityBridgeStateKnown;

    // Monotonic token for bridge-state refreshes. Async bus reads can complete out of order
    // (multiple refreshes overlap on startup and around a toggle), so each refresh captures the
    // generation it started with and applies its result only if newer than the last one applied.
    private int _accessibilityBridgeRefreshGeneration;

    // Highest refresh generation whose read actually landed. Advanced only when a value is
    // applied, so a newer read that fails (null) cannot suppress an older read that succeeded.
    private int _accessibilityBridgeAppliedGeneration;

    [ObservableProperty]
    private string _accessibilityBridgeStatus = "";

    // Ownership of the bridge flag (did TypeWhisper turn it on?) lives in persisted settings
    // (AppSettings.AccessibilityBridgeEnabledByApp) so the Remove button survives app
    // restarts — the flag itself is dconf-backed on GNOME and outlives the session, so a
    // session-only memory would strand users with no in-app undo. Removal is still never
    // offered for a flag some other tool (screen reader) enabled: only a flip WE made while
    // it read as off records ownership.

    [ObservableProperty]
    private bool _autoPaste;

    [ObservableProperty]
    private bool _lockPasteToFocusedField;

    [ObservableProperty]
    private bool _preserveClipboard;

    private readonly IAtSpiEventClient? _atSpiClient;

    public bool IsLockPasteToFocusedFieldAvailable => TargetAppCorrectionLearningEnabled && _atSpiClient?.IsRunning == true;

    [ObservableProperty]
    private bool _fitDictationToCursorContext = true;

    [ObservableProperty]
    private bool _stripFinalPeriodFromStandaloneValues = true;

    /// <summary>Cursor-context formatting reads the field through the same AT-SPI listener as the paste lock.</summary>
    public bool IsCursorContextFormattingAvailable => IsLockPasteToFocusedFieldAvailable;

    [ObservableProperty]
    private CleanupLevel _cleanupLevel = CleanupLevel.None;

    [ObservableProperty]
    private bool _liveCleanupEnabled;

    // Match the scheduler's conservative guard: plugin processors have no safe preview contract.
    public bool CanUseLiveCleanup => !_pluginManager.PostProcessors.Any(processor => processor.Priority <= 250);
    public bool ShowLiveCleanupUnavailableReason => !CanUseLiveCleanup;
    public string LiveCleanupUnavailableReason
    {
        get
        {
            var blockers = _pluginManager.PostProcessors
                .Where(processor => processor.Priority <= 250)
                .Select(processor => processor.ProcessorName)
                .Distinct()
                .ToArray();
            return blockers.Length == 0 ? "" : Loc.Instance.GetString(
                "Dictation.LiveCleanupBlockedByPlugins", string.Join(", ", blockers));
        }
    }

    private void RefreshLiveCleanupAvailability()
    {
        OnPropertyChanged(nameof(CanUseLiveCleanup));
        OnPropertyChanged(nameof(ShowLiveCleanupUnavailableReason));
        OnPropertyChanged(nameof(LiveCleanupUnavailableReason));
    }

    [ObservableProperty]
    private SpokenFormattingStrategy _spokenFormattingStrategy = SpokenFormattingStrategy.Automatic;

    [ObservableProperty]
    private EnglishOutputVariant _englishOutputVariant = EnglishOutputVariant.AsTranscribed;

    [ObservableProperty]
    private GermanOutputVariant _germanOutputVariant = GermanOutputVariant.AsTranscribed;

    [ObservableProperty]
    private string _cudaSetupStatus = "";

    [ObservableProperty]
    private bool _isDownloadingCudaRuntime;

    [ObservableProperty]
    private bool _isClearingGpuRuntime;

    // Set once the GPU runtime cache has been cleared this session. The deleted libs are
    // re-downloaded only on the next process start (the old ones are held until exit), so
    // this suppresses the Download action until restart (see ShowDownloadCudaRuntimeAction).
    private bool _gpuRuntimeClearedPendingRestart;

    [ObservableProperty]
    private string _engineName = Loc.Instance["Dictation.NoEngineSelected"];

    [ObservableProperty]
    private bool _isModelDownloading;

    [ObservableProperty]
    private bool _isRecording;

    [ObservableProperty]
    private string _language = "auto";

    [ObservableProperty]
    private SpokenLanguageOption? _selectedAdditionalLanguage;

    // The dropdown's pending choice by code, so a rebuild of the choices (interface language,
    // engine change) can restore it after the collection has been emptied and refilled.
    private string? _pendingAdditionalLanguageCode;

    [ObservableProperty]
    private bool _languageSelectionRequired;

    // The active model detects the language itself, so the choice only drives text processing.
    [ObservableProperty]
    private bool _languageIsTextOnly;

    [ObservableProperty]
    private string? _lastCapturePath;

    [ObservableProperty]
    private string? _lastTranscription;

    [ObservableProperty]
    private bool _liveTranscriptionEnabled;

    [ObservableProperty]
    private bool _liveTranscriptionStreamingEnabled;

    [ObservableProperty]
    private string _localModelAcceleration = AppSettings.LocalModelAccelerationAuto;

    [ObservableProperty]
    private string _microphoneStatus = "";

    [ObservableProperty]
    private bool _isMicrophoneUnavailable;

    [ObservableProperty]
    private double _modelDownloadProgress;

    [ObservableProperty]
    private bool _modelReady;

    private CancellationTokenSource? _modelSelectionCts;

    // Set while hydrating from saved settings so OnLocalModelAccelerationChanged doesn't
    // run its CUDA-availability revert guard against a not-yet-loaded engine.
    private bool _suppressAccelerationGuard;
    private bool _isLocalizedOptionRefresh;

    [ObservableProperty]
    private string _modelStatusText = Loc.Instance["Dictation.StatusNotReady"];

    [ObservableProperty]
    private string _newInsertionAppProcess = "";

    [ObservableProperty]
    private TextInsertionStrategy _newInsertionStrategy = TextInsertionStrategy.Auto;

    [ObservableProperty]
    private bool _onlineAsrBatchLiveTranscriptionEnabled;

    [ObservableProperty]
    private bool _pauseMediaDuringRecording;

    // True when the Dictation page is visible; restarts mic preview after recording
    // ends so the level meter doesn't go dark while the page is still open.
    private bool _previewAttached;

    // The selection the audio service was last pointed at, so reselecting it is a no-op.
    private (string? PersistentId, int Index)? _appliedDevice;
    private bool _reportedAudioUnavailable;

    [ObservableProperty]
    private double _previewLevel;

    [ObservableProperty]
    private AudioInputDevice? _selectedDevice;

    [ObservableProperty]
    private DictationModelOption? _selectedModel;

    [ObservableProperty]
    private bool _silenceAutoStopEnabled;

    [ObservableProperty]
    private int _silenceAutoStopSeconds = 10;

    [ObservableProperty]
    private bool _soundFeedbackEnabled = true;

    [ObservableProperty]
    private string _statusText = Loc.Instance["Dictation.StatusPressHotkey"];

    [ObservableProperty]
    private bool _transcribeShortQuietClipsAggressively;

    [ObservableProperty]
    private bool _transcriptionNumberNormalizationEnabled = true;

    [ObservableProperty]
    private bool _shortUtterancePunctuationEnabled = true;

    [ObservableProperty]
    private string? _translationTargetLanguage;

    [ObservableProperty]
    private bool _whisperModeEnabled;

    public DictationSectionViewModel(
        DictationOrchestrator dictation,
        ModelManagerService models,
        AudioRecordingService audio,
        ISettingsService settings,
        PluginManager pluginManager,
        SystemCommandAvailabilityService commands,
        CudaLibraryPathSetupService cudaLibraryPathSetup,
        // ReSharper disable once InconsistentNaming -- "a11y" is the standard accessibility numeronym mirroring org.a11y.Bus; ReSharper's camelCase splitter mis-reads "11y".
        IAccessibilityBusActivation a11yBus,
        IErrorLogService? errorLog = null,
        IAtSpiEventClient? atSpiClient = null
    )
        : this(
            dictation,
            models,
            audio,
            settings,
            pluginManager,
            commands,
            cudaLibraryPathSetup,
            a11yBus,
            audio.ListInputDevices,
            errorLog,
            atSpiClient
        )
    {
    }

    internal DictationSectionViewModel(
        DictationOrchestrator dictation,
        ModelManagerService models,
        AudioRecordingService audio,
        ISettingsService settings,
        PluginManager pluginManager,
        SystemCommandAvailabilityService commands,
        CudaLibraryPathSetupService cudaLibraryPathSetup,
        // ReSharper disable once InconsistentNaming -- "a11y" is the standard accessibility numeronym mirroring org.a11y.Bus; ReSharper's camelCase splitter mis-reads "11y".
        IAccessibilityBusActivation a11yBus,
        Func<IReadOnlyList<AudioInputDevice>> getInputDevices,
        IErrorLogService? errorLog = null,
        IAtSpiEventClient? atSpiClient = null,
        Action<Action>? dispatchNotification = null,
        TimeProvider? timeProvider = null
    )
    {
        dispatchNotification ??= action => Dispatcher.UIThread.Post(action);
        _postToUi = dispatchNotification;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _atSpiClient = atSpiClient;
        if (_atSpiClient is not null)
        {
            _atSpiClient.RunningChanged += () => dispatchNotification(NotifyFocusedFieldFeaturesAvailability);
        }

        _dictation = dictation;
        _models = models;
        _audio = audio;
        _errorLog = errorLog;
        _getInputDevices = getInputDevices;
        _settings = settings;
        _spokenFormattingProfiles = new SpokenFormattingProfileStore(settings);
        _spokenFormattingResolver = new SpokenFormattingStrategyResolver(_spokenFormattingProfiles, _spokenFormattingRules);
        _pluginManager = pluginManager;
        _commands = commands;
        _cudaLibraryPathSetup = cudaLibraryPathSetup;
        _a11yBus = a11yBus;
        // Unload the active local model before moving its files so the source
        // path isn't held open during migration.
        _modelStorage = new LocalModelStorageService(_settings);

        _dictation.RecordingStateChanged += (_, recording) =>
            Dispatcher.UIThread.Post(() =>
            {
                IsRecording = recording;
                StatusText = recording
                    ? Loc.Instance["Dictation.StatusRecording"]
                    : Loc.Instance["Dictation.StatusStopped"];

                if (recording)
                {
                    // The audio service ends the test as dictation claims the capture;
                    // show that now rather than on the next refresh tick.
                    RefreshMicrophoneTest();
                    _audio.StopPreview();
                    PreviewLevel = 0;
                }
                else if (_previewAttached)
                {
                    ActivatePreview();
                }
            });

        _dictation.RecordingCaptured += (_, path) =>
            Dispatcher.UIThread.Post(() => LastCapturePath = path);

        _dictation.TranscriptionCompleted += (_, text) =>
            Dispatcher.UIThread.Post(() => LastTranscription = text);

        _dictation.StatusMessage += (_, msg) => Dispatcher.UIThread.Post(() => StatusText = msg);

        _audio.LevelChanged += OnLevelChanged;
        _audio.InputDevicesRecovered += () => dispatchNotification(OnInputDevicesRecovered);
        _models.PropertyChanged += (_, _) => dispatchNotification(OnModelStatusChanged);
        _pluginManager.PluginStateChanged += (_, _) => Dispatcher.UIThread.Post(RefreshModels);
        _pluginManager.PluginStateChanged += (_, _) => dispatchNotification(RefreshLiveCleanupAvailability);
        _settings.SettingsChanged += settingsValue =>
            Dispatcher.UIThread.Post(() => RefreshFromSettings(settingsValue));

        foreach (var option in TranslationTargetLabels.GlobalOptions())
        {
            TranslationTargetOptions.Add(option);
        }

        RefreshModels();
        RefreshDevices();
        RefreshFromSettings(_settings.Current);

        // Read the current accessibility-bridge flag so the enable/remove button reflects
        // reality on first paint.
        _ = RefreshAccessibilityBridgeStateAsync();
        Loc.Instance.LanguageChanged += OnInterfaceLanguageChanged;
    }

    public ObservableCollection<DictationModelOption> ModelOptions { get; } = [];
    public ObservableCollection<AudioInputDevice> Devices { get; } = [];

    public ObservableCollection<AccelerationOption> AccelerationOptions { get; } =
        new(CreateAccelerationOptions());

    public ObservableCollection<SpokenLanguageOption> LanguageChoices { get; } =
        new(CreateLanguageChoices());

    public ObservableCollection<SpokenLanguageOption> AdditionalLanguages { get; } = [];
    public ObservableCollection<SpokenLanguageOption> AvailableAdditionalLanguages { get; } = [];

    public bool IsAdditionalLanguagesVisible =>
        !string.Equals(Language, "auto", StringComparison.OrdinalIgnoreCase);

    public bool HasAdditionalLanguages => AdditionalLanguages.Count > 0;

    public ObservableCollection<TranslationTargetOption> TranslationTargetOptions { get; } = [];

    public ObservableCollection<CleanupLevelOption> CleanupLevelOptions { get; } =
        new(CreateCleanupLevelOptions());

    public ObservableCollection<EnglishOutputVariantOption> EnglishOutputVariantOptions { get; } =
        new(CreateEnglishOutputVariantOptions());

    public ObservableCollection<SpokenFormattingStrategyOption> SpokenFormattingStrategyOptions { get; } =
        new(CreateSpokenFormattingStrategyOptions());

    public ObservableCollection<GermanOutputVariantOption> GermanOutputVariantOptions { get; } =
        new(CreateGermanOutputVariantOptions());

    public ObservableCollection<InsertionStrategyOption> InsertionStrategyOptions { get; } =
        new(CreateInsertionStrategyOptions());

    public ObservableCollection<AppInsertionStrategyRow> AppInsertionStrategies { get; } = [];

    public bool CanUseAudioDucking => _commands.HasPactl;
    public bool ShowAudioDuckingUnavailableReason => !CanUseAudioDucking;

    // ReSharper disable once MemberCanBeMadeStatic.Global
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "XAML binding surface; ViewModel properties must be instance members for compiled bindings")]
    public string AudioDuckingUnavailableReason =>
        Loc.Instance["Dictation.PactlUnavailable"];

    public bool CanUseMediaPause => _commands.HasPlayerCtl;
    public bool ShowMediaPauseUnavailableReason => !CanUseMediaPause;

    // ReSharper disable once MemberCanBeMadeStatic.Global
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "XAML binding surface; ViewModel properties must be instance members for compiled bindings")]
    public string MediaPauseUnavailableReason =>
        Loc.Instance["Dictation.PlayerctlUnavailable"];

    public bool CanUseSoundFeedback => _commands.HasAudioPlayer;
    public bool ShowSoundFeedbackUnavailableReason => !CanUseSoundFeedback;

    // ReSharper disable once MemberCanBeMadeStatic.Global
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "XAML binding surface; ViewModel properties must be instance members for compiled bindings")]
    public string SoundFeedbackUnavailableReason =>
        Loc.Instance["Dictation.AudioPlayerUnavailable"];

    // Most desktops (GNOME through 50, Hyprland/wlroots) leave the session accessibility
    // flag off, and Chromium/Electron and Qt apps won't expose their text to correction
    // learning until it's on. Offer the enable button only when the feature is on, the flag
    // was positively read as off (never on systems where it can't be read — the click would
    // just fail), and offer removal only when WE turned it on this session — the flag is
    // session-global, so a screen reader or other tool may have enabled it and we must never
    // present a button that disables their accessibility.
    public bool ShowAccessibilityBridgeSetup =>
        _accessibilityBridgeStateKnown
        && TargetAppCorrectionLearningEnabled
        && !AccessibilityBridgeActivated;

    public bool ShowAccessibilityBridgeRemove =>
        AccessibilityBridgeActivated && _settings.Current.AccessibilityBridgeEnabledByApp;

    public bool CanDeleteSelectedModel =>
        SelectedModel is { } selected && CanDelete(selected.ModelId);

    private bool CanDelete(string modelId) =>
        _models.CanDeleteModel(modelId) && !_models.IsDownloading(modelId);

    // The loader-path fix only applies when the system CUDA libraries exist on disk but
    // aren't currently loadable. Once they are loadable (HasCudaRuntimeLibraries) there is
    // nothing to fix — a self-provisioning engine that still lacks its own GPU build is then
    // handled by ShowDownloadCudaRuntimeAction instead. The !CanUseCuda gate also hides it
    // once an engine is fully provisioned from its own cache (CUDA already usable).
    public bool ShowCudaLibraryPathAction =>
        _commands.HasCudaGpu
        && !CanUseCuda
        && !_commands.HasCudaRuntimeLibraries
        && _cudaLibraryPathSetup.FindCuda12LibraryPath() is not null;

    // ReSharper disable once MemberCanBeMadeStatic.Global
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "XAML binding surface; ViewModel properties must be instance members for compiled bindings")]
    public string CudaLibraryPathActionText => Loc.Instance["Dictation.FixCudaPath"];

    // CUDA is usable only when the GPU/driver is present AND the runtime the SELECTED engine
    // needs is fully available. A self-provisioning engine needs its own GPU native build
    // (the sherpa-onnx GPU ORT / whisper.cpp CUDA build) on top of the CUDA math libraries —
    // even a complete host CUDA toolkit never ships that engine build — so the system-library
    // flag alone is not enough: we require the engine's full provisioned state. That keeps the
    // "Download CUDA runtime" action available to prefetch the engine build instead of hiding
    // it and deferring a large download to the lazy model-load path. Engines that rely on a
    // host-provided runtime are usable as soon as the system CUDA libraries are present.
    //
    // The provisioned arm reads a cached flag rather than the plugin's IsCudaRuntimeProvisioned:
    // the probe can shell out to `ldconfig -p` (~1s) once per missing CUDA library on a
    // driver-only host, and CanUseCuda is read by several bindings and re-evaluated on every
    // ModelStatusText change — calling it inline would freeze the UI thread.
    // RefreshSelectedPluginCudaProvisionedAsync recomputes the flag off-thread.
    public bool CanUseCuda =>
        _commands.HasCudaGpu
        && (
            SelectedModelPlugin?.ProvisionsCudaRuntimeOnDemand == true
                ? _selectedPluginCudaProvisioned
                : _commands.HasCudaRuntimeLibraries
        );

    public bool CanUseVulkan => _commands.HasVulkanGpu && SelectedModelPlugin?.SupportedAccelerationBackends.Contains(
        TranscriptionAccelerationBackend.Vulkan
    ) == true;

    // The engine that owns the model selected in the Dictation UI — the one a CUDA download
    // must target. Distinct from ActiveTranscriptionPlugin (the loaded engine), which is null
    // before any model loads (e.g. at startup) and can lag a freshly selected model.
    private ITranscriptionEngineRole? SelectedModelPlugin =>
        _models.GetTranscriptionPlugin(SelectedModel?.ModelId);

    // Offer the in-app download when there's a GPU but CUDA isn't usable yet and the
    // selected engine can fetch its own runtime — i.e. a driver-only host, or a partial
    // install where only some libraries are present (the engine downloads just the gaps).
    // Suppressed while a download is in flight, and when the libs exist on disk but only
    // need a loader-path fix (that's the ShowCudaLibraryPathAction button's job instead).
    // Also suppressed once the GPU runtime has been cleared this session: clearing
    // requires a restart to take effect (the old native libs are pinned until exit), so
    // re-offering a multi-GB download in the same poisoned process would contradict the
    // "restart to re-download" guidance. A fresh launch starts the flag false.
    public bool ShowDownloadCudaRuntimeAction =>
        _commands.HasCudaGpu
        && !CanUseCuda
        && !IsDownloadingCudaRuntime
        && !ShowCudaLibraryPathAction
        && !_gpuRuntimeClearedPendingRestart
        && SelectedModelPlugin?.ProvisionsCudaRuntimeOnDemand == true;

    // ReSharper disable once MemberCanBeMadeStatic.Global
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "XAML binding surface; ViewModel properties must be instance members for compiled bindings")]
    public string DownloadCudaRuntimeText => Loc.Instance["Dictation.DownloadCudaRuntime"];

    // Offer "Clear GPU runtime" exactly in the corrupt-but-present case: a provisioning
    // engine is selected and reports provisioned (the files exist on disk, so Download is
    // hidden), yet a cached lib may be corrupt — deleting the cache so the next restart
    // re-downloads is the only in-app repair. Mutually exclusive with the Download button
    // (which shows only when NOT provisioned) and hidden while either action is running.
    public bool ShowClearGpuRuntimeAction =>
        SelectedModelPlugin?.ProvisionsCudaRuntimeOnDemand == true
        && _selectedPluginCudaProvisioned
        && !IsClearingGpuRuntime
        && !IsDownloadingCudaRuntime;

    // ReSharper disable once MemberCanBeMadeStatic.Global
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "XAML binding surface; ViewModel properties must be instance members for compiled bindings")]
    public string ClearGpuRuntimeText => Loc.Instance["Dictation.ClearGpuRuntime"];

    public string AccelerationStatusText
    {
        get
        {
            var status = _models.ActiveTranscriptionPlugin?.AccelerationStatus;
            if (status is null)
            {
                return LocalModelAcceleration switch
                {
                    AppSettings.LocalModelAccelerationCpu => Loc.Instance["Dictation.AccelCpuActive"],
                    AppSettings.LocalModelAccelerationNvidiaCuda when !CanUseCuda =>
                        _cudaLibraryPathSetup.FindCuda12LibraryPath() is null
                            ? Loc.Instance["Dictation.AccelCudaNotInstalled"]
                            : Loc.Instance["Dictation.AccelCudaNotVisible"],
                    AppSettings.LocalModelAccelerationNvidiaCuda =>
                        Loc.Instance["Dictation.AccelCudaReady"],
                    AppSettings.LocalModelAccelerationVulkan when !_commands.HasVulkanGpu =>
                        Loc.Instance["Dictation.AccelVulkanUnavailable"],
                    AppSettings.LocalModelAccelerationVulkan when !CanUseVulkan =>
                        Loc.Instance["Dictation.AccelVulkanNotSupported"],
                    AppSettings.LocalModelAccelerationVulkan =>
                        Loc.Instance["Dictation.AccelVulkanReady"],
                    _ => Loc.Instance["Dictation.AccelAutoStatus"],
                };
            }

            return FormatAccelerationStatus(status);
        }
    }

    internal static string FormatAccelerationStatus(TranscriptionAccelerationStatus status)
    {
        // The SDK carries diagnostic text. Translate only exact stock messages
        // for the matching backend. Device names and provider diagnostics pass through.
        var text = (status.ActiveBackend, status.DisplayText) switch
        {
            (TranscriptionAccelerationBackend.Cpu, "Using CPU") => Loc.Instance["Dictation.AccelCpuActive"],
            (TranscriptionAccelerationBackend.NvidiaCuda, "Using NVIDIA CUDA") => Loc.Instance["Dictation.AccelCudaActive"],
            (TranscriptionAccelerationBackend.Vulkan, "Using Vulkan") => Loc.Instance["Dictation.AccelVulkanActive"],
            _ => status.DisplayText,
        };
        if (!string.IsNullOrWhiteSpace(status.Detail))
        {
            const string gpuFallback =
                "The engine stopped unexpectedly on the graphics card, so TypeWhisper switched it to the CPU. "
                + "Change the acceleration setting to try the graphics card again.";
            const string qwenCpuOnly = "Qwen3-ASR always runs on the CPU; a graphics card does not make it faster.";
            var detail = (status.ActiveBackend, status.DisplayText, status.Detail) switch
            {
                (TranscriptionAccelerationBackend.Cpu, "Using CPU", gpuFallback) => Loc.Instance["Dictation.AccelGpuFallback"],
                (TranscriptionAccelerationBackend.Cpu, "Using CPU", qwenCpuOnly) => Loc.Instance["Dictation.AccelQwenCpuOnly"],
                _ => status.Detail,
            };
            text += " — " + detail;
        }

        if (status.RequiresRestart)
        {
            text += " " + Loc.Instance["Dictation.RestartToApply"];
        }

        return text;
    }

    public AccelerationOption? SelectedAccelerationOption
    {
        get =>
            AccelerationOptions.FirstOrDefault(option =>
                string.Equals(option.Value, LocalModelAcceleration, StringComparison.OrdinalIgnoreCase)
            );
        set
        {
            var selected = value?.Value ?? AppSettings.LocalModelAccelerationAuto;
            if (string.Equals(selected, LocalModelAcceleration, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            LocalModelAcceleration = selected;
            OnPropertyChanged();
        }
    }

    public TranslationTargetOption? SelectedTranslationTargetOption
    {
        get =>
            TranslationTargetOptions.FirstOrDefault(option =>
                string.Equals(option.Code, TranslationTargetLanguage, StringComparison.Ordinal)
            );
        set
        {
            // A null item is the ComboBox clearing while its options are replaced, not a choice.
            if (value is null)
            {
                return;
            }

            var code = value.Code;
            if (string.Equals(code, TranslationTargetLanguage, StringComparison.Ordinal))
            {
                return;
            }

            TranslationTargetLanguage = code;
            OnPropertyChanged();
        }
    }

    public SpokenLanguageOption? SelectedLanguageOption
    {
        get =>
            LanguageChoices.FirstOrDefault(option =>
                string.Equals(option.Code, Language, StringComparison.OrdinalIgnoreCase)
            );
        set
        {
            if (value is null)
            {
                return;
            }

            var code = value.Code;
            if (string.Equals(code, Language, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            Language = code;
            OnPropertyChanged();
        }
    }

    private bool _autoIsOnlyLanguageChoice;

    public string LanguageSelectionWarning =>
        _autoIsOnlyLanguageChoice
            ? Loc.Instance["Dictation.LanguageSelectionRequiredAuto"]
            : Loc.Instance["Dictation.LanguageSelectionRequired"];

    public CleanupLevelOption? SelectedCleanupLevelOption
    {
        get => CleanupLevelOptions.FirstOrDefault(option => option.Value == CleanupLevel);
        set
        {
            var selected = value?.Value ?? CleanupLevel.None;
            if (selected == CleanupLevel)
            {
                return;
            }

            CleanupLevel = selected;
        }
    }

    public EnglishOutputVariantOption? SelectedEnglishOutputVariantOption
    {
        get => EnglishOutputVariantOptions.FirstOrDefault(option => option.Value == EnglishOutputVariant);
        set
        {
            var selected = value?.Value ?? EnglishOutputVariant.AsTranscribed;
            if (selected == EnglishOutputVariant)
            {
                return;
            }

            EnglishOutputVariant = selected;
        }
    }

    public SpokenFormattingStrategyOption? SelectedSpokenFormattingStrategyOption
    {
        get => SpokenFormattingStrategyOptions.FirstOrDefault(option => option.Value == SpokenFormattingStrategy);
        set
        {
            if (value is not null)
                SpokenFormattingStrategy = value.Value;
        }
    }

    partial void OnSpokenFormattingStrategyChanged(SpokenFormattingStrategy value)
    {
        if (_isLocalizedOptionRefresh)
            return;

        _settings.Update(current => current with { SpokenFormattingStrategy = value });
        OnPropertyChanged(nameof(SelectedSpokenFormattingStrategyOption));
        RefreshSpokenFormattingVerification();
    }

    private static IReadOnlyList<SpokenFormattingStrategyOption> CreateSpokenFormattingStrategyOptions() =>
    [
        new(SpokenFormattingStrategy.NativeOnly, Loc.Instance["Dictation.SpokenFormattingNative"]),
        new(SpokenFormattingStrategy.Automatic, Loc.Instance["Dictation.SpokenFormattingAutomatic"]),
        new(SpokenFormattingStrategy.FallbackOnly, Loc.Instance["Dictation.SpokenFormattingFallback"]),
    ];

    private ResolvedSpokenFormattingStrategy? ResolveSpokenFormattingVerification()
    {
        var identity = _models.ResolveTranscriptionIdentity(SelectedModel?.ModelId);
        if (identity is null)
            return null;

        var language = string.Equals(Language, "auto", StringComparison.OrdinalIgnoreCase) ? "en" : Language;
        var translateRequested = string.Equals(_settings.Current.TranscriptionTask, "translate", StringComparison.OrdinalIgnoreCase);
        var supportsTranslation = _models.SupportsTranslation(SelectedModel?.ModelId);
        var outputLanguage = DictationOrchestrator.ResolvePostProcessingSourceLanguage(
            null, language, translateRequested, supportsTranslation);
        return DictationOrchestrator.ResolveSpokenFormattingStrategy(
            _spokenFormattingResolver, identity.Value.EngineId, identity.Value.ModelId, [language],
            outputLanguage, translateRequested && supportsTranslation, SpokenFormattingStrategy);
    }

    public bool IsSpokenFormattingVerificationVisible =>
        ResolveSpokenFormattingVerification() is { RulesAvailable: true, Profile: not null };

    public bool IsSpokenFormattingVerifyNativeFirstVisible =>
        ResolveSpokenFormattingVerification() is { Strategy: not SpokenFormattingStrategy.NativeOnly };

    public bool HasSpokenFormattingOverride =>
        ResolveSpokenFormattingVerification()?.Profile is { } profile
        && _spokenFormattingProfiles.Profile(profile.EngineId, profile.ModelId, profile.LanguageCode) is not null;

    public string SpokenFormattingProfileStatus => Loc.Instance[
        ResolveSpokenFormattingVerification()?.Profile?.VerificationState switch
        {
            SpokenFormattingVerificationState.VendorHint => "Dictation.SpokenFormattingStatusVendorHint",
            SpokenFormattingVerificationState.UserVerifiedGood => "Dictation.SpokenFormattingStatusVerifiedGood",
            SpokenFormattingVerificationState.UserVerifiedBad => "Dictation.SpokenFormattingStatusVerifiedBad",
            _ => "Dictation.SpokenFormattingStatusUnknown",
        }];

    public string SpokenFormattingProfileContext => ResolveSpokenFormattingVerification()?.Profile is { } profile
        ? Loc.Instance.GetString("Dictation.SpokenFormattingProfileContext",
            SelectedModel?.EngineName ?? profile.EngineId, profile.ModelId ?? "", profile.LanguageCode)
        : "";

    public IReadOnlyList<SpokenFormattingScenarioRow> SpokenFormattingScenarios =>
        _spokenFormattingRules.RuleSetFor(ResolveSpokenFormattingVerification()?.LanguageCode) is { } rules
            ? [.. rules.VerificationScenarios.Select(scenario => new SpokenFormattingScenarioRow(
                $"{Loc.Instance["Dictation.SpokenFormattingSay"]}: {scenario.Spoken}",
                $"{Loc.Instance["Dictation.SpokenFormattingExpected"]}: {scenario.Expected.Replace("\n", "⏎").Replace("\t", "⇥")}"))]
            : [];

    private void RefreshSpokenFormattingVerification()
    {
        OnPropertyChanged(nameof(IsSpokenFormattingVerificationVisible));
        OnPropertyChanged(nameof(IsSpokenFormattingVerifyNativeFirstVisible));
        OnPropertyChanged(nameof(HasSpokenFormattingOverride));
        OnPropertyChanged(nameof(SpokenFormattingProfileStatus));
        OnPropertyChanged(nameof(SpokenFormattingProfileContext));
        OnPropertyChanged(nameof(SpokenFormattingScenarios));
    }

    [RelayCommand]
    private void SpokenFormattingNativeWorks() => SaveSpokenFormattingVerification(
        SpokenFormattingStrategy.NativeOnly, SpokenFormattingVerificationState.UserVerifiedGood);

    [RelayCommand]
    private void SpokenFormattingUseFallback() => SaveSpokenFormattingVerification(
        SpokenFormattingStrategy.FallbackOnly, SpokenFormattingVerificationState.UserVerifiedBad);

    private void SaveSpokenFormattingVerification(SpokenFormattingStrategy strategy, SpokenFormattingVerificationState state)
    {
        if (ResolveSpokenFormattingVerification() is not { RulesAvailable: true, Profile: { } profile })
            return;

        _spokenFormattingProfiles.SaveUserOverride(
            profile.EngineId, profile.ModelId, profile.LanguageCode, strategy, state, updateVerificationDate: true);
        RefreshSpokenFormattingVerification();
    }

    [RelayCommand]
    private void SpokenFormattingResetOverride()
    {
        if (ResolveSpokenFormattingVerification()?.Profile is not { } profile)
            return;

        _spokenFormattingProfiles.ClearUserOverride(profile.EngineId, profile.ModelId, profile.LanguageCode);
        RefreshSpokenFormattingVerification();
    }

    public GermanOutputVariantOption? SelectedGermanOutputVariantOption
    {
        get => GermanOutputVariantOptions.FirstOrDefault(option => option.Value == GermanOutputVariant);
        set
        {
            var selected = value?.Value ?? GermanOutputVariant.AsTranscribed;
            if (selected == GermanOutputVariant)
            {
                return;
            }

            GermanOutputVariant = selected;
        }
    }

    public InsertionStrategyOption? SelectedNewInsertionStrategyOption
    {
        get =>
            InsertionStrategyOptions.FirstOrDefault(option => option.Value == NewInsertionStrategy);
        set
        {
            var selected = value?.Value ?? TextInsertionStrategy.Auto;
            if (selected == NewInsertionStrategy)
            {
                return;
            }

            NewInsertionStrategy = selected;
            OnPropertyChanged();
        }
    }

    public string ModelDownloadPercentText => $"{ModelDownloadProgress * 100:0}%";

    public void ActivatePreview() => ActivatePreview(deviceTableIsFresh: false);

    private void ActivatePreview(bool deviceTableIsFresh)
    {
        _previewAttached = true;
        // With no microphone at all, the status already says so.
        if (!_audio.StartPreview(deviceTableIsFresh) && !IsMicrophoneUnavailable)
        {
            MicrophoneStatus = Loc.Instance["Dictation.PreviewStartFailed"];
        }
    }

    public void DeactivatePreview()
    {
        StopMicrophoneTest(MicrophoneTestEnd.PageClosed);
        _previewAttached = false;
        _audio.StopPreview();
        PreviewLevel = 0;
    }

    public Task<string?> DeleteModelAsync(DictationModelOption model)
    {
        // The model may have been renamed while the confirmation was open.
        var modelId = _models.ResolveCurrentModelId(model.ModelId)!;
        return CanDelete(modelId)
            ? DeleteModelFilesAsync(modelId, model.DisplayLabel)
            : Task.FromResult<string?>(null);
    }

    private async Task<string?> DeleteModelFilesAsync(string modelId, string label)
    {
        if (SelectedModel?.ModelId == modelId && _modelSelectionCts is not null)
        {
            await _modelSelectionCts.CancelAsync();
        }

        StatusText = Loc.Instance.GetString("Dictation.DeletingModel", label);

        try
        {
            await _models.DeleteModelAsync(modelId);
            if (_models.ResolveCurrentModelId(_settings.Current.SelectedModelId) == modelId)
            {
                _settings.Update(current => current with { SelectedModelId = null });
            }

            if (SelectedModel?.ModelId == modelId)
            {
                SelectedModel = null;
            }

            StatusText = Loc.Instance.GetString("Dictation.ModelDeleted", label);
            return null;
        }
        catch (Exception ex)
        {
            StatusText = Loc.Instance.GetString("Dictation.ModelDeleteFailed", ex.Message);
            return StatusText;
        }
        finally
        {
            RefreshLocalModelCards(checkDisk: true);
            RefreshModelState();
        }
    }

    /// <summary>
    ///     Re-polls providers when the model dropdown opens so newly added models appear
    ///     without a manual "Validate". Debounce/guard live in <see cref="PluginManager" />.
    /// </summary>
    public Task RefreshProviderModelsAsync()
    {
        return _pluginManager.RefreshProviderModelsAsync();
    }

    [RelayCommand]
    private async Task Toggle()
    {
        await _dictation.ToggleAsync();
    }

    [RelayCommand]
    private void RefreshDevices()
    {
        Devices.Clear();
        // "Automatic (follow system default)" sits at the top so a user who once
        // pinned a device can opt back into auto-follow; it's a synthetic entry
        // whose PersistentId is the follow-default sentinel (Index -1).
        Devices.Add(
            AudioRecordingService.CreateFollowSystemDefaultOption(
                Loc.Instance["Dictation.FollowSystemDefaultMic"]
            )
        );
        foreach (var d in _getInputDevices())
        {
            Devices.Add(d);
        }

        // Enumeration yields an empty table rather than throwing when the native audio
        // stack is missing, so say why in the error log — otherwise an empty microphone
        // list looks like the app simply found no hardware. Once per session: this also
        // runs from the refresh command.
        if (
            !_reportedAudioUnavailable
            && AudioRecordingService.NativeAudioUnavailableReason is { } audioFailure
        )
        {
            _reportedAudioUnavailable = true;
            _errorLog?.AddEntry(
                $"Audio device enumeration unavailable: {audioFailure}",
                ErrorCategory.Recording
            );
        }

        var resolvedDevice = ResolveSelectedDeviceOption(
            _settings.Current.SelectedMicrophoneDevice,
            _settings.Current.SelectedMicrophoneDeviceId
        );
        SelectedDevice = resolvedDevice;
        if (resolvedDevice is null)
        {
            // Preserve the configured preference; runtime capture falls back to the
            // system default until the device returns.
            _audio.SelectedDeviceIndex = null;
        }

        RefreshMicrophoneStatus();
    }

    private void RefreshMicrophoneStatus()
    {
        // Devices always contains at least the synthetic follow-default entry, so
        // count the real input devices when reporting availability.
        var realDeviceCount = Devices.Count(d => d.Index >= 0);
        IsMicrophoneUnavailable = realDeviceCount == 0;
        MicrophoneStatus =
            IsMicrophoneUnavailable
                ? Loc.Instance[
                    _audio.IsSoundServiceNotResponding
                        ? SoundServiceNotRespondingException.MessageKey
                        : "Dictation.NoInputDevices"
                ]
                : Loc.Instance.GetString("Dictation.InputDevicesAvailable", realDeviceCount);
    }

    private void OnInputDevicesRecovered()
    {
        RefreshDevices();
        if (_previewAttached && !IsRecording && !_audio.IsPreviewing)
        {
            // Another refresh could be just as slow, and would freeze the window and end up here again.
            ActivatePreview(deviceTableIsFresh: true);
        }
    }

    // Map the persisted selection to an item in the Devices collection so the
    // ComboBox highlights it. The follow-default sentinel maps to the synthetic
    // top entry; anything else resolves to a concrete device via the service.
    private AudioInputDevice? ResolveSelectedDeviceOption(int? index, string? deviceId)
    {
        if (AudioRecordingService.IsFollowSystemDefault(deviceId))
        {
            return Devices.FirstOrDefault(d => d.Index < 0) ?? Devices.FirstOrDefault();
        }

        var resolved = _audio.ResolveConfiguredDevice(index, deviceId);
        if (resolved is null)
        {
            return null;
        }

        // Return the instance actually in Devices (reference equality drives the
        // ComboBox highlight) rather than the freshly built one from the service.
        return Devices.FirstOrDefault(d => d.PersistentId == resolved.PersistentId) ?? resolved;
    }

    private void RefreshModels()
    {
        ModelOptions.Clear();
        foreach (var engine in _pluginManager.TranscriptionEngines)
        {
            foreach (var model in engine.TranscriptionModels)
            {
                var fullModelId = ModelManagerService.GetPluginModelId(
                    engine.GetTranscriptionSelectionId(),
                    model.Id);
                ModelOptions.Add(
                    new DictationModelOption(
                        fullModelId,
                        model.DisplayName,
                        engine.ProviderDisplayName
                    )
                );
            }
        }

        SelectSavedModel();
        RebuildLocalModelCards();
        RefreshModelState();
    }

    /// <summary>
    ///     Shows the saved default, in a marked row when its provider doesn't list it: dictation
    ///     still tries it.
    /// </summary>
    private void SelectSavedModel()
    {
        var savedId = _models.ResolveCurrentModelId(_settings.Current.SelectedModelId);
        foreach (var stale in ModelOptions.Where(option => option.IsUnlisted && option.ModelId != savedId).ToList())
        {
            ModelOptions.Remove(stale);
        }

        var saved = ModelOptions.FirstOrDefault(option => option.ModelId == savedId);
        // A local engine can't run a model it doesn't list.
        if (saved is null && savedId is not null
            && FindUnlistedModelEngine(savedId) is { } engine)
        {
            var modelId = ModelManagerService.ParsePluginModelId(savedId).ModelId;
            var usedName = FindReplacementName(engine, modelId);
            saved = new DictationModelOption(
                savedId,
                usedName is null
                    ? Loc.Instance.GetString("Dictation.ModelNotListedFormat", modelId)
                    : Loc.Instance.GetString("Dictation.ModelReplacedFormat", modelId, usedName),
                engine.ProviderDisplayName,
                IsUnlisted: true,
                usedName
            );
            ModelOptions.Add(saved);
        }

        _isShowingSavedModel = true;
        try
        {
            SelectedModel = saved;
        }
        finally
        {
            _isShowingSavedModel = false;
        }
    }

    private ITranscriptionEngineRole? FindUnlistedModelEngine(string fullModelId) =>
        _pluginManager.TranscriptionEngines.FirstOrDefault(candidate => !candidate.SupportsModelDownload
            && fullModelId.StartsWith(
                ModelManagerService.GetPluginModelId(candidate.GetTranscriptionSelectionId(), ""),
                StringComparison.Ordinal));

    private static string? FindReplacementName(ITranscriptionEngineRole engine, string modelId)
    {
        var usedId = engine.TranscriptionModelForUnlistedSelection(modelId);
        return engine.TranscriptionModels.FirstOrDefault(model => model.Id == usedId)?.DisplayName;
    }

    /// <summary>
    ///     Reloads the list when the selected model left it, or its replacement changed, without a
    ///     plugin notification, as on a shutdown date.
    /// </summary>
    public void RefreshDroppedModel()
    {
        if (SelectedModel is not { } selected)
        {
            return;
        }

        var isStale = selected.IsUnlisted
            ? FindUnlistedModelEngine(selected.ModelId) is { } engine
                && FindReplacementName(engine, ModelManagerService.ParsePluginModelId(selected.ModelId).ModelId)
                    != selected.UsedInstead
            : !_models.IsListed(selected.ModelId);
        if (isStale)
        {
            RefreshModels();
        }
    }

    // Keeps a restored selection from being saved: the default may have changed since it was read.
    private bool _isShowingSavedModel;

    private void RefreshFromSettings(AppSettings settings)
    {
        var languageHints = settings.GetLanguageHints();
        var wasLocalizedOptionRefresh = _isLocalizedOptionRefresh;
        _isLocalizedOptionRefresh = true;
        try
        {
            Language = languageHints.Count > 0 ? languageHints[0] : "auto";
            ReplaceCollection(AdditionalLanguages, languageHints.Skip(1).Select(ResolveLanguageOption));
            LockPasteToFocusedField = settings.LockPasteToFocusedField;
            PreserveClipboard = settings.PreserveClipboard;
            FitDictationToCursorContext = settings.FitDictationToCursorContext;
            StripFinalPeriodFromStandaloneValues = settings.StripFinalPeriodFromStandaloneValues;
        }
        finally
        {
            _isLocalizedOptionRefresh = wasLocalizedOptionRefresh;
        }
        OnPropertyChanged(nameof(IsAdditionalLanguagesVisible));
        OnPropertyChanged(nameof(HasAdditionalLanguages));
        RefreshAvailableAdditionalLanguages();
        TranslationTargetLanguage = settings.TranslationTargetLanguage;
        CleanupLevel = settings.CleanupLevel;
        LiveCleanupEnabled = settings.LiveCleanupEnabled;
        EnglishOutputVariant = settings.EnglishOutputVariant;
        GermanOutputVariant = settings.GermanOutputVariant;
        SpokenFormattingStrategy = settings.SpokenFormattingStrategy;
        // Hydrate the saved acceleration WITHOUT running the change guard: at startup no
        // model is loaded yet, so ActiveTranscriptionPlugin is null and CanUseCuda would
        // read false even when the runtime is fully provisioned — the guard would then
        // revert a saved "nvidia-cuda" back to CPU and persist it, losing the user's
        // choice. The model-load path provisions/falls back and AccelerationStatus
        // reports the truth; we just reflect the saved value here.
        _suppressAccelerationGuard = true;
        LocalModelAcceleration = AppSettings.NormalizeLocalModelAcceleration(
            settings.LocalModelAcceleration
        );
        _suppressAccelerationGuard = false;
        ModelStoragePath = _modelStorage.ResolvedModelStoragePath;
        IsUsingCustomModelStorage = _modelStorage.IsUsingCustomPath;
        AutoPaste = settings.AutoPaste;
        NotifyFocusedFieldFeaturesAvailability();
        DictationRecoveryRetentionDays = settings.DictationRecoveryRetentionDays.ToString(CultureInfo.InvariantCulture);
        AutoAddDictionaryCorrections = settings.AutoAddDictionaryCorrections;
        TargetAppCorrectionLearningEnabled = settings.TargetAppCorrectionLearningEnabled;
        LiveTranscriptionEnabled = settings.LiveTranscriptionEnabled;
        OnlineAsrBatchLiveTranscriptionEnabled = settings.OnlineAsrBatchLiveTranscriptionEnabled;
        LiveTranscriptionStreamingEnabled = settings.LiveTranscriptionStreamingEnabled;
        RefreshAppInsertionStrategies(settings.AppInsertionStrategies);
        WhisperModeEnabled = settings.WhisperModeEnabled;
        SoundFeedbackEnabled = settings.SoundFeedbackEnabled && CanUseSoundFeedback;
        TranscribeShortQuietClipsAggressively = settings.TranscribeShortQuietClipsAggressively;
        TranscriptionNumberNormalizationEnabled = settings.TranscriptionNumberNormalizationEnabled;
        ShortUtterancePunctuationEnabled = settings.ShortUtterancePunctuationEnabled;
        SilenceAutoStopEnabled = settings.SilenceAutoStopEnabled;
        SilenceAutoStopSeconds = settings.SilenceAutoStopSeconds;
        AudioDuckingEnabled = settings.AudioDuckingEnabled && CanUseAudioDucking;
        AudioDuckingLevel = settings.AudioDuckingLevel;
        PauseMediaDuringRecording = settings.PauseMediaDuringRecording && CanUseMediaPause;

        SelectedDevice = ResolveSelectedDeviceOption(
            settings.SelectedMicrophoneDevice,
            settings.SelectedMicrophoneDeviceId
        );
        SelectSavedModel();

        OnPropertyChanged(nameof(SelectedLanguageOption));
        OnPropertyChanged(nameof(SelectedTranslationTargetOption));
        OnPropertyChanged(nameof(SelectedCleanupLevelOption));
        OnPropertyChanged(nameof(SelectedEnglishOutputVariantOption));
        OnPropertyChanged(nameof(SelectedGermanOutputVariantOption));
        OnPropertyChanged(nameof(SelectedSpokenFormattingStrategyOption));
        RefreshSpokenFormattingVerification();
        OnPropertyChanged(nameof(IsEnglishOutputVariantVisible));
        OnPropertyChanged(nameof(IsGermanOutputVariantVisible));
        OnPropertyChanged(nameof(SelectedNewInsertionStrategyOption));
        OnPropertyChanged(nameof(SelectedAccelerationOption));
        OnPropertyChanged(nameof(AccelerationStatusText));
        // Remove-button visibility reads AccessibilityBridgeEnabledByApp from settings, so a
        // reload (e.g. backup restore) must re-notify it or the button can go stale.
        OnPropertyChanged(nameof(ShowAccessibilityBridgeRemove));
        RefreshModelState();
    }

    private void OnInterfaceLanguageChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(MicrophoneTestButtonText));

        var acceleration = LocalModelAcceleration;
        var language = Language;
        var additionalLanguageCodes = AdditionalLanguages.Select(option => option.Code).ToArray();
        var cleanupLevel = CleanupLevel;
        var englishOutputVariant = EnglishOutputVariant;
        var germanOutputVariant = GermanOutputVariant;
        var spokenFormattingStrategy = SpokenFormattingStrategy;
        var newInsertionStrategy = NewInsertionStrategy;
        var appInsertionStrategies = AppInsertionStrategies
            .Select(row => (Row: row, row.Strategy))
            .ToList();

        _isLocalizedOptionRefresh = true;
        try
        {
            ReplaceCollection(AccelerationOptions, CreateAccelerationOptions());
            RefreshLanguageChoices();
            ReplaceCollection(CleanupLevelOptions, CreateCleanupLevelOptions());
            ReplaceCollection(EnglishOutputVariantOptions, CreateEnglishOutputVariantOptions());
            ReplaceCollection(GermanOutputVariantOptions, CreateGermanOutputVariantOptions());
            ReplaceCollection(SpokenFormattingStrategyOptions, CreateSpokenFormattingStrategyOptions());
            ReplaceCollection(InsertionStrategyOptions, CreateInsertionStrategyOptions());
            RelabelFollowSystemDefaultDevice();
            RefreshMicrophoneStatus();
            ReplaceCollection(TranslationTargetOptions, TranslationTargetLabels.GlobalOptions());

            LocalModelAcceleration = acceleration;
            Language = language;
            ReplaceCollection(AdditionalLanguages, additionalLanguageCodes.Select(ResolveLanguageOption));
            OnPropertyChanged(nameof(IsAdditionalLanguagesVisible));
            OnPropertyChanged(nameof(HasAdditionalLanguages));
            RefreshAvailableAdditionalLanguages();
            CleanupLevel = cleanupLevel;
            EnglishOutputVariant = englishOutputVariant;
            GermanOutputVariant = germanOutputVariant;
            SpokenFormattingStrategy = spokenFormattingStrategy;
            NewInsertionStrategy = newInsertionStrategy;
            foreach (var (row, strategy) in appInsertionStrategies)
            {
                row.RestoreStrategySelection(strategy);
            }

            OnPropertyChanged(nameof(SelectedAccelerationOption));
            OnPropertyChanged(nameof(SelectedTranslationTargetOption));
            OnPropertyChanged(nameof(SelectedLanguageOption));
            OnPropertyChanged(nameof(LanguageSelectionWarning));
            OnPropertyChanged(nameof(SelectedCleanupLevelOption));
            OnPropertyChanged(nameof(SelectedEnglishOutputVariantOption));
            OnPropertyChanged(nameof(SelectedGermanOutputVariantOption));
            OnPropertyChanged(nameof(SelectedSpokenFormattingStrategyOption));
            RefreshSpokenFormattingVerification();
            OnPropertyChanged(nameof(IsEnglishOutputVariantVisible));
            OnPropertyChanged(nameof(IsGermanOutputVariantVisible));
            OnPropertyChanged(nameof(SelectedNewInsertionStrategyOption));
            OnPropertyChanged(nameof(AudioDuckingUnavailableReason));
            OnPropertyChanged(nameof(MediaPauseUnavailableReason));
            OnPropertyChanged(nameof(SoundFeedbackUnavailableReason));
            OnPropertyChanged(nameof(LiveCleanupUnavailableReason));
            OnPropertyChanged(nameof(CudaLibraryPathActionText));
            OnPropertyChanged(nameof(DownloadCudaRuntimeText));
            OnPropertyChanged(nameof(ClearGpuRuntimeText));
            OnPropertyChanged(nameof(AccelerationStatusText));
            // Model options and cards also cache the provider's localized display name.
            RefreshModels();
        }
        finally
        {
            _isLocalizedOptionRefresh = false;
        }

        // After the Automatic entry is relabeled: the result line names the selected device.
        RelocalizeMicrophoneTest();
    }

    private void RelabelFollowSystemDefaultDevice()
    {
        var index = Devices.ToList().FindIndex(device => device.Index < 0);
        if (index < 0)
        {
            return;
        }

        var wasSelected = SelectedDevice is { Index: < 0 };
        Devices[index] = AudioRecordingService.CreateFollowSystemDefaultOption(
            Loc.Instance["Dictation.FollowSystemDefaultMic"]
        );
        if (wasSelected)
        {
            SelectedDevice = Devices[index];
        }
    }

    private static IReadOnlyList<AccelerationOption> CreateAccelerationOptions()
    {
        return
        [
            new(AppSettings.LocalModelAccelerationAuto, Loc.Instance["Dictation.AccelerationAuto"]),
            new(AppSettings.LocalModelAccelerationCpu, Loc.Instance["Dictation.AccelerationCpu"]),
            new(AppSettings.LocalModelAccelerationNvidiaCuda, Loc.Instance["Dictation.AccelerationNvidiaCuda"]),
            new(AppSettings.LocalModelAccelerationVulkan, Loc.Instance["Dictation.AccelerationVulkan"]),
        ];
    }

    // Offered when no engine is active or the engine accepts any language.
    private static readonly string[] s_defaultLanguageCodes =
        ["de", "en", "fr", "es", "it", "pt", "nl", "pl", "cs", "sv", "da", "fi", "el", "ar", "ja", "ko", "zh", "vi"];

    // Offered when the choice only drives text processing (see LanguageIsTextOnly).
    private static readonly string[] s_allLanguageCodes = CultureInfo.GetCultures(CultureTypes.NeutralCultures)
        .Select(culture => culture.TwoLetterISOLanguageName)
        .Where(code => code != "iv" && code.Length is 2 or 3 && code.All(c => c is >= 'a' and <= 'z'))
        .Distinct()
        .ToArray();

    // Tags engines use that .NET has no culture for, on every ICU or only on older ones
    // (ba before ICU 78, oc before 74).
    private static readonly Dictionary<string, string> s_uncataloguedLanguageNames =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["ba"] = "Башҡорт",
            ["ht"] = "Kreyòl ayisyen",
            ["jw"] = "Basa Jawa",
            ["la"] = "Latina",
            ["oc"] = "Occitan",
            ["vo"] = "Volapük",
        };

    private static IReadOnlyList<SpokenLanguageOption> CreateLanguageChoices() =>
        CreateLanguageChoices(s_defaultLanguageCodes);

    // Unnamed tags such as Deepgram's "multi" are modes, not spoken languages, so they are dropped.
    internal static IReadOnlyList<SpokenLanguageOption> CreateLanguageChoices(IEnumerable<string> codes)
    {
        var options = codes
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(code => !string.Equals(code, "auto", StringComparison.OrdinalIgnoreCase))
            .Select(code => (Code: code, Name: GetLanguageDisplayName(code)))
            .Where(option => option.Name is not null)
            .ToList();
        // Tags sharing a name (iw and he) also show their code.
        var duplicateNames = options
            .GroupBy(option => option.Name, StringComparer.CurrentCultureIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.CurrentCultureIgnoreCase);
        return
        [
            new("auto", Loc.Instance["Dictation.LanguageAutoDetect"]),
            .. options
                .Select(option => new SpokenLanguageOption(
                    option.Code,
                    duplicateNames.Contains(option.Name!) ? $"{option.Name} ({option.Code})" : option.Name!))
                .OrderBy(option => option.DisplayName, StringComparer.CurrentCultureIgnoreCase),
        ];
    }

    internal static string? GetLanguageDisplayName(string code)
    {
        if (s_uncataloguedLanguageNames.TryGetValue(code, out var name))
            return name;
        try
        {
            var culture = CultureInfo.GetCultureInfo(code, predefinedOnly: true);
            var nativeName = culture.NativeName;
            // "" and "und" resolve to the invariant culture, which is not a language.
            return nativeName.Length == 0 || culture.Equals(CultureInfo.InvariantCulture)
                ? null
                : culture.TextInfo.ToUpper(nativeName[0]) + nativeName[1..];
        }
        catch (CultureNotFoundException)
        {
            return null;
        }
    }

    private void RefreshLanguageChoices()
    {
        var selectedModelIsActive =
            SelectedModel is { } selected
            && string.Equals(
                selected.ModelId,
                _models.ActiveModelId,
                StringComparison.Ordinal
            )
            && _models.GetStatus(selected.ModelId).Type == ModelStatusType.Ready;
        if (!selectedModelIsActive || _models.ActiveTranscriptionPlugin is not { } engine)
        {
            ReplaceCollection(LanguageChoices, CreateUnrestrictedLanguageChoices(s_defaultLanguageCodes));
            LanguageSelectionRequired = false;
            LanguageIsTextOnly = false;
            OnPropertyChanged(nameof(SelectedLanguageOption));
            RefreshAvailableAdditionalLanguages();
            return;
        }

        var capabilities = engine as ITranscriptionLanguageSelectionCapabilities;
        var automaticSupported =
            capabilities?.AutomaticDetectionSupport != LanguageSelectionSupport.Unsupported;
        LanguageIsTextOnly = TranscriptionLanguageSelectionInvoker.KeepsTextLanguage(engine);
        var explicitSupported =
            LanguageIsTextOnly
            || capabilities?.ExplicitSelectionSupport != LanguageSelectionSupport.Unsupported;
        var supportedLanguages = engine.SupportedLanguages;
        var choices = supportedLanguages.Count == 0
            ? CreateUnrestrictedLanguageChoices(LanguageIsTextOnly ? s_allLanguageCodes : s_defaultLanguageCodes)
            : CreateLanguageChoices(supportedLanguages);

        ReplaceCollection(
            LanguageChoices,
            choices.Where(option => option.Code == "auto" ? automaticSupported : explicitSupported)
        );
        OnPropertyChanged(nameof(SelectedLanguageOption));
        // An engine that lists languages but rejects every explicit one offers only Auto,
        // so the warning says to switch to Auto rather than pick a language.
        _autoIsOnlyLanguageChoice = LanguageChoices is [{ Code: "auto" }];
        LanguageSelectionRequired = SelectedLanguageOption is null;
        OnPropertyChanged(nameof(LanguageSelectionWarning));
        RefreshAvailableAdditionalLanguages();
    }

    // With no engine, or one accepting any language, the saved choice stays selectable, by its
    // code when it has no name.
    private IReadOnlyList<SpokenLanguageOption> CreateUnrestrictedLanguageChoices(IEnumerable<string> codes)
    {
        var choices = CreateLanguageChoices([.. codes, Language]);
        return string.IsNullOrWhiteSpace(Language)
            || choices.Any(option => string.Equals(option.Code, Language, StringComparison.OrdinalIgnoreCase))
                ? choices
                : [.. choices, new SpokenLanguageOption(Language, Language)];
    }

    // A chip the current engine cannot offer still shows its name rather than its code.
    private static SpokenLanguageOption ResolveLanguageOption(string code) =>
        new(code, GetLanguageDisplayName(code) ?? code);

    private void RefreshAvailableAdditionalLanguages()
    {
        var selectedCode = _pendingAdditionalLanguageCode;
        ReplaceCollection(
            AvailableAdditionalLanguages,
            LanguageChoices.Where(option =>
                !string.Equals(option.Code, "auto", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(option.Code, Language, StringComparison.OrdinalIgnoreCase)
                && !AdditionalLanguages.Any(additional =>
                    string.Equals(additional.Code, option.Code, StringComparison.OrdinalIgnoreCase)))
        );
        SelectedAdditionalLanguage = AvailableAdditionalLanguages.FirstOrDefault(option =>
            string.Equals(option.Code, selectedCode, StringComparison.OrdinalIgnoreCase));
    }

    private void PersistLanguageHints()
    {
        if (!_isLocalizedOptionRefresh)
        {
            _settings.Update(current =>
                current.WithLanguageHints([Language, .. AdditionalLanguages.Select(option => option.Code)]));
        }
        OnPropertyChanged(nameof(HasAdditionalLanguages));
        RefreshAvailableAdditionalLanguages();
    }

    [RelayCommand]
    private void AddAdditionalLanguage()
    {
        if (IsAdditionalLanguagesVisible
            && SelectedAdditionalLanguage is { } option
            && !string.Equals(option.Code, "auto", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(option.Code, Language, StringComparison.OrdinalIgnoreCase)
            && !AdditionalLanguages.Any(existing =>
                string.Equals(existing.Code, option.Code, StringComparison.OrdinalIgnoreCase)))
        {
            AdditionalLanguages.Add(option);
        }
        _pendingAdditionalLanguageCode = null;
        SelectedAdditionalLanguage = null;
        PersistLanguageHints();
    }

    partial void OnSelectedAdditionalLanguageChanged(SpokenLanguageOption? value)
    {
        if (value is not null)
        {
            _pendingAdditionalLanguageCode = value.Code;
        }
    }

    [RelayCommand]
    private void RemoveAdditionalLanguage(SpokenLanguageOption option)
    {
        AdditionalLanguages.Remove(option);
        PersistLanguageHints();
    }

    [RelayCommand]
    private void MoveAdditionalLanguageEarlier(SpokenLanguageOption option)
    {
        var index = AdditionalLanguages.IndexOf(option);
        if (index > 0)
        {
            AdditionalLanguages.Move(index, index - 1);
        }
        PersistLanguageHints();
    }

    [RelayCommand]
    private void MoveAdditionalLanguageLater(SpokenLanguageOption option)
    {
        var index = AdditionalLanguages.IndexOf(option);
        if (index >= 0 && index < AdditionalLanguages.Count - 1)
        {
            AdditionalLanguages.Move(index, index + 1);
        }
        PersistLanguageHints();
    }

    private static IReadOnlyList<EnglishOutputVariantOption> CreateEnglishOutputVariantOptions()
    {
        return
        [
            new(EnglishOutputVariant.AsTranscribed, Loc.Instance["Dictation.EnglishOutputVariantAsTranscribed"]),
            new(EnglishOutputVariant.UnitedStates, Loc.Instance["Dictation.EnglishOutputVariantUnitedStates"]),
            new(EnglishOutputVariant.UnitedKingdom, Loc.Instance["Dictation.EnglishOutputVariantUnitedKingdom"]),
        ];
    }

    private static IReadOnlyList<GermanOutputVariantOption> CreateGermanOutputVariantOptions()
    {
        return
        [
            new(GermanOutputVariant.AsTranscribed, Loc.Instance["Dictation.GermanOutputVariantAsTranscribed"]),
            new(GermanOutputVariant.Germany, Loc.Instance["Dictation.GermanOutputVariantGermany"]),
            new(GermanOutputVariant.Austria, Loc.Instance["Dictation.GermanOutputVariantAustria"]),
            new(GermanOutputVariant.Switzerland, Loc.Instance["Dictation.GermanOutputVariantSwitzerland"]),
        ];
    }

    // English spelling only matters when English can be the final language: an English or
    // auto-detected input, or an English translation target.
    public bool IsEnglishOutputVariantVisible =>
        IsEnglishOrAuto(Language) || IsEnglish(TranslationTargetLanguage);

    // Unlike English, auto-detect never lands on German by default, so the German selector waits
    // for an explicit German input or translation target.
    public bool IsGermanOutputVariantVisible =>
        IsGerman(Language) || IsGerman(TranslationTargetLanguage);

    private static bool IsEnglish(string? code) => IsLanguage(code, "en");

    private static bool IsGerman(string? code) => IsLanguage(code, "de");

    private static bool IsLanguage(string? code, string primary) =>
        string.Equals(code?.Trim().Split('-', '_')[0], primary, StringComparison.OrdinalIgnoreCase);

    private static bool IsEnglishOrAuto(string? code) =>
        string.IsNullOrWhiteSpace(code)
        || string.Equals(code.Trim(), "auto", StringComparison.OrdinalIgnoreCase)
        || IsEnglish(code);

    private static IReadOnlyList<CleanupLevelOption> CreateCleanupLevelOptions()
    {
        return
        [
            new(CleanupLevel.None, Loc.Instance["Dictation.CleanupNone"]),
            new(CleanupLevel.Light, Loc.Instance["Dictation.CleanupLight"]),
            new(CleanupLevel.Medium, Loc.Instance["Dictation.CleanupMedium"]),
            new(CleanupLevel.High, Loc.Instance["Dictation.CleanupHigh"]),
        ];
    }

    private static IReadOnlyList<InsertionStrategyOption> CreateInsertionStrategyOptions()
    {
        return
        [
            new(TextInsertionStrategy.Auto, Loc.Instance["Dictation.AccelerationAuto"]),
            new(TextInsertionStrategy.ClipboardPaste, Loc.Instance["Dictation.StrategyClipboardPaste"]),
            new(TextInsertionStrategy.DirectTyping, Loc.Instance["Dictation.StrategyDirectTyping"]),
            new(TextInsertionStrategy.CopyOnly, Loc.Instance["Dictation.StrategyCopyOnly"]),
        ];
    }

    private static void ReplaceCollection<T>(
        ObservableCollection<T> target,
        IEnumerable<T> items
    )
    {
        target.Clear();
        foreach (var item in items)
        {
            target.Add(item);
        }
    }

    private void RefreshAppInsertionStrategies(
        IReadOnlyDictionary<string, TextInsertionStrategy>? strategies
    )
    {
        AppInsertionStrategies.Clear();

        foreach (var strategy in strategies ?? new Dictionary<string, TextInsertionStrategy>())
        {
            if (string.IsNullOrWhiteSpace(strategy.Key))
            {
                continue;
            }

            AppInsertionStrategies.Add(
                new AppInsertionStrategyRow(
                    strategy.Key,
                    strategy.Value,
                    InsertionStrategyOptions,
                    SaveAppInsertionStrategies
                )
            );
        }
    }

    // Progress ticks are unthrottled; RefreshModelState on every tick would saturate the UI.
    // Drive the cheap progress update each tick and refresh the status badge only when settled.
    private void OnModelStatusChanged()
    {
        UpdateDownloadProgress();
        RefreshLocalModelCards(checkDisk: false);

        // Another card's download ticks leave the selected model unchanged.
        var snapshot = CaptureModelStateSnapshot();
        if (IsModelDownloading)
        {
            return;
        }

        if (snapshot != _lastModelStateSnapshot)
        {
            RefreshModelState();
        }

        RefreshDroppedModel();
    }

    private ModelStateSnapshot? _lastModelStateSnapshot;

    private sealed record ModelStateSnapshot(
        string? SelectedModelId,
        ModelStatusType? SelectedType,
        string? SelectedError,
        string? ActiveModelId,
        string BusyCards);

    private ModelStateSnapshot CaptureModelStateSnapshot()
    {
        var selected = SelectedModel is { } model ? _models.GetStatus(model.ModelId) : null;
        return new ModelStateSnapshot(
            SelectedModel?.ModelId,
            selected?.Type,
            selected?.ErrorMessage,
            _models.ActiveModelId,
            string.Join('\n', LocalModelCards.Where(card => card.WasBusy).Select(card => card.ModelId)));
    }

    private void UpdateDownloadProgress()
    {
        if (SelectedModel is not { } model)
        {
            IsModelDownloading = false;
            return;
        }

        var status = _models.GetStatus(model.ModelId);
        IsModelDownloading = status.Type == ModelStatusType.Downloading;
        if (IsModelDownloading)
        {
            ModelDownloadProgress = Math.Clamp(status.Progress, 0, 1);
        }
    }

    partial void OnModelDownloadProgressChanged(double value)
    {
        OnPropertyChanged(nameof(ModelDownloadPercentText));
    }

    private void RefreshModelState()
    {
        RefreshLocalModelCards(checkDisk: false);
        _lastModelStateSnapshot = CaptureModelStateSnapshot();
        RefreshSpokenFormattingVerification();
        var active = _models.ActiveModelId;
        ActiveModelLabel = string.IsNullOrEmpty(active)
            ? Loc.Instance["Dictation.NoModelLoaded"]
            : Loc.Instance.GetString("Dictation.ActiveModel", active);

        var selected = SelectedModel;
        if (selected is null)
        {
            EngineName = Loc.Instance["Dictation.NoEngineSelected"];
            ModelStatusText = Loc.Instance["Dictation.StatusNotSelected"];
            ModelReady = false;
            RefreshLanguageChoices();
            OnPropertyChanged(nameof(CanDeleteSelectedModel));
            return;
        }

        EngineName = selected.EngineName;
        var status = _models.GetStatus(selected.ModelId);
        ModelReady = status.Type == ModelStatusType.Ready && !selected.IsUnlisted;
        ModelStatusText = status.Type switch
        {
            ModelStatusType.Ready when selected.UsedInstead is { } used =>
                Loc.Instance.GetString("Dictation.StatusReplacedFormat", used),
            ModelStatusType.Ready when selected.IsUnlisted => Loc.Instance["Dictation.StatusNotListed"],
            ModelStatusType.Ready => Loc.Instance["Dictation.StatusReady"],
            ModelStatusType.Loading => Loc.Instance["Dictation.StatusLoading"],
            ModelStatusType.Downloading => Loc.Instance.GetString(
                "Dictation.StatusDownloading",
                status.Progress.ToString("P0", CultureInfo.CurrentCulture)
            ),
            ModelStatusType.Error => FormatModelStatusError(status.ErrorMessage),
            _ => Loc.Instance["Dictation.StatusNotReady"],
        };
        RefreshLanguageChoices();
        OnPropertyChanged(nameof(CanDeleteSelectedModel));
        OnPropertyChanged(nameof(CanUseCuda));
        OnPropertyChanged(nameof(CanUseVulkan));
        OnPropertyChanged(nameof(ShowCudaLibraryPathAction));
        OnPropertyChanged(nameof(ShowDownloadCudaRuntimeAction));
        OnPropertyChanged(nameof(AccelerationStatusText));
        _ = RefreshSelectedPluginCudaProvisionedAsync();
    }

    partial void OnSelectedModelChanged(DictationModelOption? value)
    {
        // Showing a model saved under a former ID is not a new choice, so it must not save or load it.
        if (value is null || _isShowingSavedModel || _models.ResolveCurrentModelId(_settings.Current.SelectedModelId) == value.ModelId)
        {
            RefreshModelState();
            return;
        }

        _settings.Update(current => current with { SelectedModelId = value.ModelId });
        RefreshModelState();
        _ = DownloadAndLoadSelectedModelAsync(value);
    }

    partial void OnLocalModelAccelerationChanged(string value)
    {
        if (_isLocalizedOptionRefresh)
        {
            return;
        }

        // During settings hydration just reflect the saved value — no revert, no persist,
        // no reload (see RefreshFromSettings). The guard below is only for live user edits.
        if (_suppressAccelerationGuard)
        {
            OnPropertyChanged(nameof(SelectedAccelerationOption));
            OnPropertyChanged(nameof(AccelerationStatusText));
            return;
        }

        var normalized = AppSettings.NormalizeLocalModelAcceleration(value);

        // ReSharper disable once ConvertIfStatementToSwitchStatement -- two independent availability guards with their own revert handling; braced switch arms read worse.
        if (normalized == AppSettings.LocalModelAccelerationVulkan && !CanUseVulkan)
        {
            var supportsVulkan = SelectedModelPlugin?.SupportedAccelerationBackends.Contains(
                TranscriptionAccelerationBackend.Vulkan) == true;
            var message = Loc.Instance[supportsVulkan
                ? "Dictation.AccelVulkanUnavailable" : "Dictation.AccelVulkanNotSupported"];
            _postToUi(() =>
            {
                LocalModelAcceleration = AppSettings.LocalModelAccelerationCpu;
                OnPropertyChanged(nameof(SelectedAccelerationOption));
                StatusText = message;
            });
            return;
        }

        // Guard: CUDA can't be selected when unavailable; Auto always works and resolves to CPU.
        if (normalized == AppSettings.LocalModelAccelerationNvidiaCuda && !CanUseCuda)
        {
            // A system toolkit can be present while the selected engine still needs its GPU build.
            var message = Loc.Instance[this switch
            {
                _ when !_commands.HasCudaGpu => "Dictation.CudaNoGpu",
                _ when _gpuRuntimeClearedPendingRestart => "Dictation.GpuRuntimeCleared",
                { IsDownloadingCudaRuntime: true } => "Dictation.CudaDownloadingShort",
                { ShowCudaLibraryPathAction: true } => "Dictation.CudaNotOnPath",
                { ShowDownloadCudaRuntimeAction: true } => "Dictation.CudaRuntimeMissing",
                _ => "Dictation.CudaNotInstalledRestart",
            }];
            // Revert on the next UI frame: a ComboBox ignores SelectedItem changes inside its
            // own selection-change cycle, leaving the dropdown stuck on "NVIDIA CUDA".
            // Write the message after the revert — the CPU re-entry clears CudaSetupStatus.
            _postToUi(() =>
            {
                LocalModelAcceleration = AppSettings.LocalModelAccelerationCpu;
                OnPropertyChanged(nameof(SelectedAccelerationOption));
                CudaSetupStatus = message;
                StatusText = message;
            });

            OnPropertyChanged(nameof(AccelerationStatusText));
            OnPropertyChanged(nameof(ShowCudaLibraryPathAction));
            return;
        }

        // Clear any stale CUDA-unavailable warning on a successful selection.
        CudaSetupStatus = "";

        if (
            !string.Equals(
                _settings.Current.LocalModelAcceleration,
                normalized,
                StringComparison.OrdinalIgnoreCase
            )
        )
        {
            _settings.Update(current => current with { LocalModelAcceleration = normalized });
        }

        OnPropertyChanged(nameof(SelectedAccelerationOption));
        OnPropertyChanged(nameof(AccelerationStatusText));
        OnPropertyChanged(nameof(ShowCudaLibraryPathAction));

        // A canceled download of GPU files counts only for the setting it was for.
        RefreshLocalModelCards(checkDisk: false);

        // Reload so EnsureModelLoadedAsync re-evaluates; AccelerationStatus surfaces
        // RequiresRestart when the process-pinned runtime no longer matches.
        if (
            _models.ActiveTranscriptionPlugin is not null
            && SelectedModel is { } selected
            && _models.IsDownloaded(selected.ModelId)
        )
        {
            _ = ReloadActiveModelForAccelerationChangeAsync(selected);
        }
    }

    // Moves any already-downloaded models to the chosen folder and makes it the
    // active storage location. Invoked from the section code-behind, which supplies
    // the folder path picked via the platform folder picker.
    public async Task ChangeModelStorageAsync(string? folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !CanChangeModelStorage)
        {
            return;
        }

        IsMigratingModelStorage = true;
        ModelStorageStatusText = Loc.Instance["Dictation.ModelStorageMoving"];
        try
        {
            var stayed = await _models.MoveModelStorageAsync(_modelStorage, folderPath);
            ModelStorageStatusText = stayed.Count == 0
                ? Loc.Instance["Dictation.ModelStorageUpdated"]
                : Loc.Instance.GetString("Dictation.ModelStorageUpdatedFilesStayed", string.Join('\n', stayed));
        }
        catch (LocalModelStorageUnavailableException ex)
        {
            ModelStorageStatusText = ex.Reason switch
            {
                LocalModelStorageUnavailableReason.DoesNotExist =>
                    Loc.Instance.GetString("Dictation.ModelStorageDoesNotExist", ex.Path),
                LocalModelStorageUnavailableReason.NotWritable =>
                    Loc.Instance.GetString("Dictation.ModelStorageNotWritable", ex.Path),
                LocalModelStorageUnavailableReason.NestedUnderCurrentFolder =>
                    Loc.Instance.GetString(
                        "Dictation.ModelStorageNestedUnderCurrent", ex.Path, ex.CurrentPath ?? string.Empty),
                _ => Loc.Instance.GetString("Dictation.ModelStorageChangeFailed", ex.Message),
            };
        }
        catch (Exception ex)
        {
            ModelStorageStatusText = Loc.Instance.GetString("Dictation.ModelStorageChangeFailed", ex.Message);
        }
        finally
        {
            IsMigratingModelStorage = false;
            // SettingsChanged already fires RefreshFromSettings on success, but refresh
            // explicitly so the displayed path is correct even on the no-op/equal path.
            ModelStoragePath = _modelStorage.ResolvedModelStoragePath;
            IsUsingCustomModelStorage = _modelStorage.IsUsingCustomPath;
            RefreshLocalModelCards(checkDisk: true);
        }
    }

    [RelayCommand]
    private void ResetModelStorage()
    {
        if (!IsUsingCustomModelStorage || !CanChangeModelStorage)
        {
            return;
        }

        // Leaves already-moved files where they are and points future downloads back
        // at the default app-data location.
        _modelStorage.ResetToDefault();
        ModelStorageStatusText = Loc.Instance["Dictation.ModelStorageResetStatus"];
        RefreshLocalModelCards(checkDisk: true);
    }

    private async Task ReloadActiveModelForAccelerationChangeAsync(DictationModelOption selected)
    {
        try
        {
            await _models.EnsureModelLoadedAsync(selected.ModelId);
        }
        catch (ModelDownloadCanceledException)
        {
            // The user canceled a download of the model itself.
        }
        catch (Exception ex)
        {
            StatusText = Loc.Instance.GetString(
                "Dictation.ModelReloadFailed",
                FormatModelStatusError(ex.Message)
            );
        }
        finally
        {
            OnPropertyChanged(nameof(AccelerationStatusText));
            RefreshModelState();
        }
    }

    private async Task DownloadAndLoadSelectedModelAsync(DictationModelOption selected)
    {
        if (_modelSelectionCts is not null)
        {
            await _modelSelectionCts.CancelAsync();
        }

        _modelSelectionCts?.Dispose();
        var cts = _modelSelectionCts = new CancellationTokenSource();

        try
        {
            StatusText = _models.IsDownloaded(selected.ModelId)
                ? Loc.Instance.GetString("Dictation.LoadingModel", selected.DisplayLabel)
                : Loc.Instance.GetString("Dictation.DownloadingModel", selected.DisplayLabel);

            await _models.DownloadAndLoadModelAsync(selected.ModelId, cts.Token);

            if (cts.IsCancellationRequested || SelectedModel?.ModelId != selected.ModelId)
            {
                return;
            }

            StatusText = Loc.Instance.GetString("Dictation.ModelIsReady", selected.DisplayLabel);
            RefreshModelState();
        }
        catch (OperationCanceledException)
        {
            // A newer model selection replaced this request.
        }
        catch (Exception ex)
        {
            if (SelectedModel?.ModelId == selected.ModelId)
            {
                StatusText = Loc.Instance.GetString(
                    "Dictation.ModelSetupFailed",
                    FormatModelStatusError(ex.Message)
                );
            }

            RefreshModelState();
        }
        finally
        {
            if (ReferenceEquals(_modelSelectionCts, cts))
            {
                _modelSelectionCts = null;
            }

            cts.Dispose();
        }
    }

    [RelayCommand]
    private async Task AddCudaLibraryPathToShellProfileAsync()
    {
        try
        {
            var result = await _cudaLibraryPathSetup.SetUpAsync(CancellationToken.None);
            // ReSharper disable once SwitchStatementMissingSomeEnumCasesNoDefault -- only the two failures with a dedicated message are handled here; the rest fall through to the generic !Success branch below.
            switch (result.Failure)
            {
                // Clear the detail line in both: a stale "saved" note from an earlier run
                // would otherwise stay on screen contradicting the failure below it.
                case CudaLibraryPathSetupFailure.HomeDirectoryUnavailable:
                    CudaSetupStatus = "";
                    StatusText = Loc.Instance["Dictation.NoHomeDirectory"];
                    return;
                case CudaLibraryPathSetupFailure.CudaLibrariesUnavailable:
                    CudaSetupStatus = "";
                    StatusText = Loc.Instance["Dictation.CudaLibsMissingRetry"];
                    return;
            }

            if (!result.Success)
            {
                var detail = result.Detail ?? string.Empty;
                CudaSetupStatus = Loc.Instance.GetString(
                    "Dictation.CudaPathSaveFailed",
                    detail
                );
                StatusText = Loc.Instance.GetString(
                    "Dictation.ShellProfileUpdateFailed",
                    detail
                );
                return;
            }

            CudaSetupStatus = Loc.Instance["Dictation.CudaPathSavedDetail"];
            StatusText = Loc.Instance["Dictation.CudaPathSaved"];
        }
        catch (Exception ex)
        {
            CudaSetupStatus = Loc.Instance.GetString("Dictation.CudaPathSaveFailed", ex.Message);
            StatusText = Loc.Instance.GetString("Dictation.ShellProfileUpdateFailed", ex.Message);
        }
    }

    // Driver-only host (or partial install): download just the CUDA libraries the selected
    // engine is missing, show progress, then ask the user to restart so a clean process
    // loads the GPU build. The engine itself skips any library already on the system.
    [RelayCommand]
    private async Task DownloadCudaRuntimeAsync()
    {
        var plugin = SelectedModelPlugin;
        if (plugin is not { ProvisionsCudaRuntimeOnDemand: true } || IsDownloadingCudaRuntime)
        {
            return;
        }

        IsDownloadingCudaRuntime = true;
        OnPropertyChanged(nameof(ShowDownloadCudaRuntimeAction));
        StatusText = Loc.Instance["Dictation.CudaDownloadingShort"];
        CudaSetupStatus = Loc.Instance.GetString("Dictation.CudaDownloading", "0%");

        // Marshal progress onto the UI thread — the provisioner reports from a background
        // task, and CudaSetupStatus binds straight into the view.
        var progress = new Progress<double>(p =>
            CudaSetupStatus = Loc.Instance.GetString(
                "Dictation.CudaDownloading",
                Math.Clamp(p, 0, 1).ToString("P0", CultureInfo.CurrentCulture)
            )
        );

        try
        {
            await plugin.EnsureCudaRuntimeReadyAsync(progress, CancellationToken.None);

            // Refresh the cached provisioned flag (cheap now — the cache is populated, so the
            // probe is file-existence checks, no `ldconfig`) so CanUseCuda reads true before
            // we select CUDA below.
            await RefreshSelectedPluginCudaProvisionedAsync();

            // Auto-select CUDA so the single restart we prompt for lands directly on the
            // GPU — the user downloaded the runtime in order to use it, so making them
            // also toggle the dropdown (and restart a second time) is needless friction.
            // CanUseCuda is now true (the selected engine just provisioned the cache), so
            // this persists the preference instead of the guard reverting it to CPU. Set
            // the status text AFTER, since the acceleration-change handler clears it.
            LocalModelAcceleration = AppSettings.LocalModelAccelerationNvidiaCuda;
            CudaSetupStatus = Loc.Instance["Dictation.CudaDownloaded"];
            StatusText = Loc.Instance["Dictation.CudaDownloadedShort"];

            // With CUDA already chosen, nothing above moved a model whose own download was canceled.
            if (SelectedModel is { } selected
                && ReferenceEquals(SelectedModelPlugin, plugin)
                && _models.IsAccelerationDownloadCanceled(selected.ModelId))
            {
                _ = DownloadAndLoadSelectedModelAsync(selected);
            }
        }
        catch (Exception ex)
        {
            CudaSetupStatus = Loc.Instance.GetString("Dictation.CudaDownloadFailed", ex.Message);
            StatusText = Loc.Instance["Dictation.CudaDownloadFailedShort"];
        }
        finally
        {
            IsDownloadingCudaRuntime = false;
            OnPropertyChanged(nameof(CanUseCuda));
            OnPropertyChanged(nameof(ShowDownloadCudaRuntimeAction));
            OnPropertyChanged(nameof(ShowClearGpuRuntimeAction));
            OnPropertyChanged(nameof(ShowCudaLibraryPathAction));
            OnPropertyChanged(nameof(AccelerationStatusText));
        }
    }

    // Recovery for a corrupt cached GPU runtime: delete every provisioning engine's
    // cached CUDA runtime (the shared math libs + each engine's own GPU build) so the
    // next process start re-provisions from scratch. The libs already dlopen'd this
    // session are held until exit, so the success message prompts the user to restart.
    [RelayCommand]
    private async Task ClearGpuRuntimeAsync()
    {
        var plugin = SelectedModelPlugin;
        if (plugin is not { ProvisionsCudaRuntimeOnDemand: true } || IsClearingGpuRuntime)
        {
            return;
        }

        IsClearingGpuRuntime = true;
        OnPropertyChanged(nameof(ShowClearGpuRuntimeAction));
        CudaSetupStatus = Loc.Instance["Dictation.ClearingGpuRuntime"];

        try
        {
            // Run the (potentially multi-GB) recursive deletes off the UI thread: the
            // service's awaits all complete synchronously on an uncontended lock, so the
            // plugins' synchronous ClearCache()/Directory.Delete would otherwise run on the
            // dispatcher and freeze the UI (the "Clearing…" status wouldn't even paint).
            await Task.Run(() => _models.ClearCudaRuntimeCacheAsync());
            // Re-provisioning happens on the next process start, so don't re-offer the
            // in-session download (it would just re-fetch into a process that can't use it).
            _gpuRuntimeClearedPendingRestart = true;
            CudaSetupStatus = Loc.Instance["Dictation.GpuRuntimeCleared"];
            StatusText = Loc.Instance["Dictation.GpuRuntimeCleared"];
        }
        catch (Exception ex)
        {
            CudaSetupStatus = Loc.Instance.GetString("Dictation.GpuRuntimeClearFailed", ex.Message);
        }
        finally
        {
            IsClearingGpuRuntime = false;
            // The cache is now gone, so the engine reports unprovisioned: this flips
            // _selectedPluginCudaProvisioned false, hiding the Clear button and re-showing
            // Download (the off-thread probe is now cheap file-existence checks).
            await RefreshSelectedPluginCudaProvisionedAsync();
            OnPropertyChanged(nameof(ShowClearGpuRuntimeAction));
            OnPropertyChanged(nameof(ShowDownloadCudaRuntimeAction));
            OnPropertyChanged(nameof(CanUseCuda));
            OnPropertyChanged(nameof(AccelerationStatusText));
        }
    }

    partial void OnModelStatusTextChanged(string value)
    {
        OnPropertyChanged(nameof(CanUseCuda));
        OnPropertyChanged(nameof(ShowCudaLibraryPathAction));
        OnPropertyChanged(nameof(ShowDownloadCudaRuntimeAction));
        OnPropertyChanged(nameof(ShowClearGpuRuntimeAction));
        _ = RefreshSelectedPluginCudaProvisionedAsync();
    }

    // Recompute the cached CanUseCuda provisioned flag off the UI thread — the selected
    // engine's IsCudaRuntimeProvisioned can shell out to `ldconfig -p` (~1s) per missing CUDA
    // library, so it must never run inline on a binding (see CanUseCuda). A generation guard
    // drops the result if the selection changed while the probe was in flight.
    private async Task RefreshSelectedPluginCudaProvisionedAsync()
    {
        var generation = ++_cudaProbeGeneration;
        var provisioned = false;
        if (SelectedModelPlugin is { ProvisionsCudaRuntimeOnDemand: true } plugin)
        {
            provisioned = await Task
                .Run(() => plugin.IsCudaRuntimeProvisioned)
                .ConfigureAwait(true);
        }

        if (generation != _cudaProbeGeneration)
        {
            return;
        }

        SetSelectedPluginCudaProvisioned(provisioned);
    }

    private void SetSelectedPluginCudaProvisioned(bool value)
    {
        if (_selectedPluginCudaProvisioned == value)
        {
            return;
        }

        _selectedPluginCudaProvisioned = value;
        OnPropertyChanged(nameof(CanUseCuda));
        OnPropertyChanged(nameof(ShowCudaLibraryPathAction));
        OnPropertyChanged(nameof(ShowDownloadCudaRuntimeAction));
        OnPropertyChanged(nameof(ShowClearGpuRuntimeAction));
        OnPropertyChanged(nameof(AccelerationStatusText));
    }

    private string FormatModelStatusError(string? message)
    {
        if (!IsCudaMissingLibraryError(message))
        {
            return string.IsNullOrWhiteSpace(message) ? Loc.Instance["Dictation.StatusError"] : message;
        }

        var cudaLibraryPath = _cudaLibraryPathSetup.FindCuda12LibraryPath();
        return cudaLibraryPath is null
            ? Loc.Instance["Dictation.CudaNotInstalledRestart"]
            : Loc.Instance["Dictation.CudaNotVisibleRestart"];
    }

    private static bool IsCudaMissingLibraryError(string? message)
    {
        return !string.IsNullOrWhiteSpace(message)
               && (
                   message.Contains("libcudart.so.12", StringComparison.Ordinal)
                   || message.Contains("libcublas.so.12", StringComparison.Ordinal)
               )
               && message.Contains("cannot open shared object file", StringComparison.OrdinalIgnoreCase);
    }

    partial void OnSelectedDeviceChanged(AudioInputDevice? value)
    {
        // A relabeled entry is the same choice; nothing to persist.
        if (value is null || _isLocalizedOptionRefresh)
        {
            return;
        }

        if (AudioRecordingService.IsFollowSystemDefault(value.PersistentId))
        {
            // Auto-follow: persist the sentinel, clear any pinned index, and put the
            // service into follow-default mode so it re-resolves the OS default.
            _audio.FollowSystemDefault = true;
            _audio.SelectedDeviceIndex = null;
            _settings.Update(current =>
                current with
                {
                    SelectedMicrophoneDevice = null,
                    SelectedMicrophoneDeviceId = AppSettings.FollowSystemDefaultMicrophoneId,
                }
            );
        }
        else
        {
            // The list can predate a device-table refresh that renumbered the inputs, so pin the
            // device's current index, found by its stable id.
            value = _audio.ResolveConfiguredDevice(value.Index, value.PersistentId) ?? value;
            _audio.FollowSystemDefault = false;
            _audio.SelectedDeviceIndex = value.Index;
            _settings.Update(current =>
                current with
                {
                    SelectedMicrophoneDevice = value.Index, SelectedMicrophoneDeviceId = value.PersistentId,
                }
            );
        }

        // Refresh reselects the same device after the ComboBox clears it; only a different
        // device, or one re-indexed after reconnecting, needs the preview reopened.
        var appliedDevice = (value.PersistentId, value.Index);
        if (appliedDevice == _appliedDevice)
        {
            return;
        }

        _appliedDevice = appliedDevice;
        ReopenPreviewOnSelectedDevice();
    }

    // The preview stream stays bound to the device it opened on, so the meter and any
    // running test would keep reporting the previous microphone until reopened.
    private void ReopenPreviewOnSelectedDevice()
    {
        StopMicrophoneTest(MicrophoneTestEnd.DeviceChanged);
        if (!_previewAttached || IsRecording)
        {
            return;
        }

        _audio.StopPreview();
        PreviewLevel = 0;
        ActivatePreview();
    }

    partial void OnLanguageChanged(string value)
    {
        RefreshSpokenFormattingVerification();
        OnPropertyChanged(nameof(IsAdditionalLanguagesVisible));
        RefreshAvailableAdditionalLanguages();
        OnPropertyChanged(nameof(IsEnglishOutputVariantVisible));
        OnPropertyChanged(nameof(IsGermanOutputVariantVisible));
        if (_isLocalizedOptionRefresh)
        {
            return;
        }

        if (string.Equals(value, "auto", StringComparison.OrdinalIgnoreCase))
        {
            // An empty hint list means unrestricted auto-detection, so the tail cannot survive an Auto primary.
            AdditionalLanguages.Clear();
        }
        else
        {
            var matchingChip = AdditionalLanguages.FirstOrDefault(option =>
                string.Equals(option.Code, value, StringComparison.OrdinalIgnoreCase));
            if (matchingChip is not null)
            {
                AdditionalLanguages.Remove(matchingChip);
            }
        }
        _settings.Update(current => current.WithLanguageHints(
            string.Equals(value, "auto", StringComparison.OrdinalIgnoreCase)
                ? []
                : [value, .. AdditionalLanguages.Select(option => option.Code)]));
        OnPropertyChanged(nameof(HasAdditionalLanguages));
        RefreshAvailableAdditionalLanguages();
        LanguageSelectionRequired = false;
        OnPropertyChanged(nameof(SelectedLanguageOption));
    }

    partial void OnTranslationTargetLanguageChanged(string? value)
    {
        OnPropertyChanged(nameof(IsEnglishOutputVariantVisible));
        OnPropertyChanged(nameof(IsGermanOutputVariantVisible));
        _settings.Update(current => current with { TranslationTargetLanguage = value });
        OnPropertyChanged(nameof(SelectedTranslationTargetOption));
    }

    partial void OnCleanupLevelChanged(CleanupLevel value)
    {
        if (_isLocalizedOptionRefresh)
        {
            return;
        }

        _settings.Update(current => current with { CleanupLevel = value });
        OnPropertyChanged(nameof(SelectedCleanupLevelOption));
    }

    partial void OnLiveCleanupEnabledChanged(bool value) =>
        _settings.Update(current => current with { LiveCleanupEnabled = value });

    partial void OnEnglishOutputVariantChanged(EnglishOutputVariant value)
    {
        if (_isLocalizedOptionRefresh)
        {
            return;
        }

        _settings.Update(current => current with { EnglishOutputVariant = value });
        OnPropertyChanged(nameof(SelectedEnglishOutputVariantOption));
    }

    partial void OnGermanOutputVariantChanged(GermanOutputVariant value)
    {
        if (_isLocalizedOptionRefresh)
        {
            return;
        }

        _settings.Update(current => current with { GermanOutputVariant = value });
        OnPropertyChanged(nameof(SelectedGermanOutputVariantOption));
    }

    partial void OnLockPasteToFocusedFieldChanged(bool value)
    {
        if (_isLocalizedOptionRefresh)
        {
            return;
        }

        _settings.Update(current => current with { LockPasteToFocusedField = value });
    }

    partial void OnPreserveClipboardChanged(bool value)
    {
        if (_isLocalizedOptionRefresh)
        {
            return;
        }

        _settings.Update(current => current with { PreserveClipboard = value });
    }

    partial void OnFitDictationToCursorContextChanged(bool value)
    {
        if (_isLocalizedOptionRefresh)
        {
            return;
        }

        _settings.Update(current => current with { FitDictationToCursorContext = value });
    }

    partial void OnStripFinalPeriodFromStandaloneValuesChanged(bool value)
    {
        if (_isLocalizedOptionRefresh)
        {
            return;
        }

        _settings.Update(current => current with { StripFinalPeriodFromStandaloneValues = value });
    }

    private void NotifyFocusedFieldFeaturesAvailability()
    {
        OnPropertyChanged(nameof(IsLockPasteToFocusedFieldAvailable));
        OnPropertyChanged(nameof(IsCursorContextFormattingAvailable));
    }

    [ObservableProperty]
    private string _dictationRecoveryRetentionDays = "30";

    partial void OnDictationRecoveryRetentionDaysChanged(string value)
    {
        if (!int.TryParse(value, NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var days))
            return;
        days = days == -1 ? -1 : Math.Clamp(days, 1, 365);
        _settings.Update(current => current with { DictationRecoveryRetentionDays = days });
        // The binding commits per keystroke, so show what was persisted rather than what was typed.
        DictationRecoveryRetentionDays = days.ToString(CultureInfo.InvariantCulture);
    }

    partial void OnAutoPasteChanged(bool value)
    {
        _settings.Update(current => current with { AutoPaste = value });
    }

    partial void OnAutoAddDictionaryCorrectionsChanged(bool value)
    {
        _settings.Update(current => current with { AutoAddDictionaryCorrections = value });
    }

    partial void OnTargetAppCorrectionLearningEnabledChanged(bool value)
    {
        _settings.Update(current => current with { TargetAppCorrectionLearningEnabled = value });
        NotifyFocusedFieldFeaturesAvailability();
        OnPropertyChanged(nameof(ShowAccessibilityBridgeSetup));
        // Re-read the live flag when the feature is switched on so the enable button appears
        // if the bridge isn't active yet.
        if (value)
        {
            _ = RefreshAccessibilityBridgeStateAsync();
        }
    }

    partial void OnAccessibilityBridgeActivatedChanged(bool value)
    {
        NotifyFocusedFieldFeaturesAvailability();
        OnPropertyChanged(nameof(ShowAccessibilityBridgeSetup));
        OnPropertyChanged(nameof(ShowAccessibilityBridgeRemove));
    }

    // Turns the session-bus accessibility bridge on so Electron/Chromium/Qt apps expose their
    // text to correction learning. An already-running target app must be restarted to pick it
    // up, which the status message calls out.
    [RelayCommand]
    private Task EnableAccessibilityBridge()
    {
        return ToggleAccessibilityBridgeAsync(true);
    }

    [RelayCommand]
    private Task RemoveAccessibilityBridge()
    {
        return ToggleAccessibilityBridgeAsync(false);
    }

    private async Task ToggleAccessibilityBridgeAsync(bool enable)
    {
        bool ok;
        if (enable)
        {
            // Flip the bridge on only when we can confirm it is currently off. AccessibilityBridgeActivated
            // is read asynchronously and defaults to false, so the Enable button can be showing over a
            // bridge a screen reader already turned on — blindly re-writing would re-assert persistent
            // global accessibility flags we won't offer a Remove for, leaving no in-app undo. So we no-op
            // an already-on bridge, fail an indeterminate read, and claim ownership only on a flip we made.
            var activated = await _a11yBus.IsActivatedAsync();
            if (activated == false)
            {
                ok = await _a11yBus.SetActivatedAsync(true);
                if (ok)
                {
                    _settings.Update(current =>
                        current with { AccessibilityBridgeEnabledByApp = true }
                    );
                }
            }
            else
            {
                ok = activated == true;
            }
        }
        else
        {
            // Ownership only proves TypeWhisper originally enabled the flag — a screen
            // reader (Orca) may have started SINCE and rely on session accessibility staying
            // on. Refuse the removal while ScreenReaderEnabled reads true, and fail closed
            // on an indeterminate read (an unreadable bus would fail the remove write too).
            if (await _a11yBus.IsScreenReaderActiveAsync() != false)
            {
                await RefreshAccessibilityBridgeStateAsync();
                AccessibilityBridgeStatus = Loc.Instance[
                    "Dictation.A11yBridgeRemoveBlockedScreenReader"
                ];
                return;
            }

            ok = await _a11yBus.SetActivatedAsync(false);
            if (ok)
            {
                // A successful remove always clears ownership. See ShowAccessibilityBridgeRemove
                // for why this gates the button.
                _settings.Update(current =>
                    current with { AccessibilityBridgeEnabledByApp = false }
                );
            }
        }

        if (ok)
        {
            // A confirmed write is authoritative — the follow-up read applies nothing when it
            // returns null (bus timeout), leaving Setup/Remove on the pre-toggle state after a
            // toggle that succeeded. Claiming the newest generation stops a slower refresh undoing it.
            _accessibilityBridgeAppliedGeneration = ++_accessibilityBridgeRefreshGeneration;
            _accessibilityBridgeStateKnown = true;
            AccessibilityBridgeActivated = enable;
            OnPropertyChanged(nameof(ShowAccessibilityBridgeSetup));
        }

        await RefreshAccessibilityBridgeStateAsync();
        OnPropertyChanged(nameof(ShowAccessibilityBridgeRemove));
        AccessibilityBridgeStatus = ok
            ? Loc.Instance[
                enable ? "Dictation.A11yBridgeEnabledStatus" : "Dictation.A11yBridgeRemovedStatus"
            ]
            : Loc.Instance["Dictation.A11yBridgeActionFailed"];
    }

    private async Task RefreshAccessibilityBridgeStateAsync()
    {
        var generation = ++_accessibilityBridgeRefreshGeneration;
        var activated = await _a11yBus.IsActivatedAsync();

        // A null read (bus timeout / transient failure) applies nothing, so it must not
        // invalidate another refresh's valid result — arbitration is on the newest *applied*
        // value below, never on the newest *started* request.
        if (activated is not { } value)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            // Drop this result only if a newer refresh has already applied one; a slower older
            // read still lands when the newer read failed and posted nothing.
            if (generation <= _accessibilityBridgeAppliedGeneration)
            {
                return;
            }

            _accessibilityBridgeAppliedGeneration = generation;
            _accessibilityBridgeStateKnown = true;
            AccessibilityBridgeActivated = value;
            // The activated setter only notifies on a change; the state-known flip alone
            // (false -> false read) must still reveal the setup panel.
            OnPropertyChanged(nameof(ShowAccessibilityBridgeSetup));
        });
    }

    partial void OnLiveTranscriptionEnabledChanged(bool value)
    {
        _settings.Update(current => current with { LiveTranscriptionEnabled = value });
    }

    partial void OnOnlineAsrBatchLiveTranscriptionEnabledChanged(bool value)
    {
        _settings.Update(current => current with { OnlineAsrBatchLiveTranscriptionEnabled = value });
    }

    partial void OnLiveTranscriptionStreamingEnabledChanged(bool value)
    {
        _settings.Update(current => current with { LiveTranscriptionStreamingEnabled = value });
    }

    [RelayCommand]
    private void AddAppInsertionStrategy()
    {
        var processName = NormalizeProcessName(NewInsertionAppProcess);
        if (string.IsNullOrWhiteSpace(processName))
        {
            StatusText = Loc.Instance["Dictation.EnterProcessName"];
            return;
        }

        var existing = AppInsertionStrategies.FirstOrDefault(row =>
            string.Equals(row.ProcessName, processName, StringComparison.OrdinalIgnoreCase)
        );
        if (existing is not null)
        {
            existing.Strategy = NewInsertionStrategy;
            SaveAppInsertionStrategies();
            NewInsertionAppProcess = "";
            StatusText = Loc.Instance.GetString("Dictation.UpdatedStrategy", processName);
            return;
        }

        AppInsertionStrategies.Add(
            new AppInsertionStrategyRow(
                processName,
                NewInsertionStrategy,
                InsertionStrategyOptions,
                SaveAppInsertionStrategies
            )
        );
        SaveAppInsertionStrategies();
        NewInsertionAppProcess = "";
        StatusText = Loc.Instance.GetString("Dictation.AddedStrategy", processName);
    }

    [RelayCommand]
    private void RemoveAppInsertionStrategy(AppInsertionStrategyRow? row)
    {
        if (row is null)
        {
            return;
        }

        AppInsertionStrategies.Remove(row);
        SaveAppInsertionStrategies();
        StatusText = Loc.Instance.GetString("Dictation.RemovedStrategy", row.ProcessName);
    }

    private void SaveAppInsertionStrategies()
    {
        if (_isLocalizedOptionRefresh)
        {
            return;
        }

        var strategies = AppInsertionStrategies
            .Select(row => (ProcessName: NormalizeProcessName(row.ProcessName), row.Strategy))
            .Where(row => !string.IsNullOrWhiteSpace(row.ProcessName))
            .GroupBy(row => row.ProcessName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => group.First().ProcessName,
                group => group.Last().Strategy,
                StringComparer.OrdinalIgnoreCase
            );

        _settings.Update(current => current with { AppInsertionStrategies = strategies });
    }

    private static string NormalizeProcessName(string? processName)
    {
        return ProcessNameNormalizer.Normalize(processName);
    }

    partial void OnWhisperModeEnabledChanged(bool value)
    {
        _settings.Update(current => current with { WhisperModeEnabled = value });
    }

    partial void OnSoundFeedbackEnabledChanged(bool value)
    {
        if (value && !CanUseSoundFeedback)
        {
            SoundFeedbackEnabled = false;
            return;
        }

        _settings.Update(current => current with { SoundFeedbackEnabled = value });
    }

    partial void OnTranscribeShortQuietClipsAggressivelyChanged(bool value)
    {
        _settings.Update(current => current with { TranscribeShortQuietClipsAggressively = value });
    }

    partial void OnTranscriptionNumberNormalizationEnabledChanged(bool value)
    {
        _settings.Update(current => current with { TranscriptionNumberNormalizationEnabled = value });
    }

    partial void OnShortUtterancePunctuationEnabledChanged(bool value)
    {
        _settings.Update(current => current with { ShortUtterancePunctuationEnabled = value });
    }

    partial void OnSilenceAutoStopEnabledChanged(bool value)
    {
        _settings.Update(current => current with { SilenceAutoStopEnabled = value });
    }

    partial void OnSilenceAutoStopSecondsChanged(int value)
    {
        if (value <= 0)
        {
            return;
        }

        _settings.Update(current => current with { SilenceAutoStopSeconds = value });
    }

    partial void OnAudioDuckingEnabledChanged(bool value)
    {
        if (value && !CanUseAudioDucking)
        {
            AudioDuckingEnabled = false;
            return;
        }

        _settings.Update(current => current with { AudioDuckingEnabled = value });
    }

    // Lower and upper bounds for how quiet ducking may make other audio,
    // expressed as the surviving volume fraction. 0.1 => reduce by 90%
    // (near-silent), 0.8 => reduce by 20% (gentle). Keeps the slider out of
    // the sub-audible cliff while still allowing a strong duck.
    private const double MinDuckingLevel = 0.1;
    private const double MaxDuckingLevel = 0.8;

    /// <summary>
    ///     Slider-facing value: how much to reduce other audio, as a percent
    ///     (higher = quieter). Backed by <see cref="AudioDuckingLevel" />, which
    ///     stores the surviving volume fraction the ducking service multiplies by.
    /// </summary>
    public double AudioDuckingReductionPercent
    {
        get => Math.Round((1d - AudioDuckingLevel) * 100d);
        set => AudioDuckingLevel = Math.Clamp(1d - value / 100d, MinDuckingLevel, MaxDuckingLevel);
    }

    partial void OnAudioDuckingLevelChanged(double value)
    {
        _settings.Update(current =>
            current with
            {
                AudioDuckingLevel = (float)Math.Clamp(value, MinDuckingLevel, MaxDuckingLevel),
            }
        );
        OnPropertyChanged(nameof(AudioDuckingReductionPercent));
    }

    partial void OnPauseMediaDuringRecordingChanged(bool value)
    {
        if (value && !CanUseMediaPause)
        {
            PauseMediaDuringRecording = false;
            return;
        }

        _settings.Update(current => current with { PauseMediaDuringRecording = value });
    }

    private void OnLevelChanged(object? sender, float level)
    {
        if (_previewAttached && !IsRecording)
        {
            PreviewLevel = Math.Clamp(level * 8, 0, 1);
        }
    }
}

/// <summary>A choice in the default model picker.</summary>
/// <param name="IsUnlisted">The saved default, missing from its provider's model list.</param>
/// <param name="UsedInstead">The model an unlisted one is replaced with, when the provider names it.</param>
public sealed record DictationModelOption(
    string ModelId, string DisplayName, string EngineName, bool IsUnlisted = false, string? UsedInstead = null) : IKeyedChoice
{
    string IKeyedChoice.Value => ModelId;

    // A collapsed ComboBox announces its selected item through ToString().
    public override string ToString() => DisplayLabel;

    public string DisplayLabel => $"{EngineName} / {DisplayName}";
}

public sealed record AccelerationOption(string Value, string DisplayName)
{
    public override string ToString() => DisplayName;
}

public sealed record SpokenLanguageOption(string Code, string DisplayName) : ISearchableChoice
{
    public override string ToString() => DisplayName;

    string ISearchableChoice.SearchLabel => DisplayName;
    string? ISearchableChoice.SearchCode => Code == "auto" ? null : Code;
    IEnumerable<string> ISearchableChoice.SearchAliases => ChoiceSearch.LanguageAliases(Code == "auto" ? null : Code);
}

public sealed record CleanupLevelOption(CleanupLevel Value, string DisplayName)
{
    public override string ToString() => DisplayName;
}

public sealed record EnglishOutputVariantOption(EnglishOutputVariant Value, string DisplayName)
{
    public override string ToString() => DisplayName;
}

public sealed record GermanOutputVariantOption(GermanOutputVariant Value, string DisplayName)
{
    public override string ToString() => DisplayName;
}

public sealed record InsertionStrategyOption(TextInsertionStrategy Value, string DisplayName)
{
    public override string ToString() => DisplayName;
}

public sealed class AppInsertionStrategyRow : ObservableObject
{
    private readonly Action _changed;
    private string _processName;
    private TextInsertionStrategy _strategy;

    public AppInsertionStrategyRow(
        string processName,
        TextInsertionStrategy strategy,
        IReadOnlyList<InsertionStrategyOption> strategyOptions,
        Action changed
    )
    {
        _processName = processName;
        _strategy = strategy;
        StrategyOptions = strategyOptions;
        _changed = changed;
    }

    public string ProcessName
    {
        get => _processName;
        set
        {
            if (SetProperty(ref _processName, value))
            {
                _changed();
            }
        }
    }

    public TextInsertionStrategy Strategy
    {
        get => _strategy;
        set
        {
            if (!SetProperty(ref _strategy, value))
            {
                return;
            }

            OnPropertyChanged(nameof(SelectedStrategyOption));
            _changed();
        }
    }

    public IReadOnlyList<InsertionStrategyOption> StrategyOptions { get; }

    public InsertionStrategyOption? SelectedStrategyOption
    {
        get => StrategyOptions.FirstOrDefault(option => option.Value == Strategy);
        set
        {
            var selected = value?.Value ?? TextInsertionStrategy.Auto;
            if (selected == Strategy)
            {
                return;
            }

            Strategy = selected;
        }
    }

    internal void RestoreStrategySelection(TextInsertionStrategy strategy)
    {
        if (_strategy != strategy)
        {
            _strategy = strategy;
            OnPropertyChanged(nameof(Strategy));
        }

        OnPropertyChanged(nameof(SelectedStrategyOption));
    }
}

public sealed record SpokenFormattingStrategyOption(SpokenFormattingStrategy Value, string DisplayName)
{
    public override string ToString() => DisplayName;
}

public sealed record SpokenFormattingScenarioRow(string Spoken, string Expected);
