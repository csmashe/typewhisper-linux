// The accessor block below is this fixture's API for the tests that compose against it, kept
// uniform across every service it owns; the ones with no reader yet are not fixture internals.
// ReSharper disable MemberCanBePrivate.Global
using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TypeWhisper.Core;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Integration.Tests.TestDoubles;
using TypeWhisper.Linux;
using TypeWhisper.Linux.Models;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.ActiveWindow;
using TypeWhisper.Linux.Services.Hotkey;
using TypeWhisper.Linux.Services.Hotkey.Evdev;
using TypeWhisper.Linux.Services.Insertion;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Integration.Tests;

internal sealed class OrchestratorCompositionFixture : IAsyncDisposable
{
    private readonly List<IDisposable> _eventSubscriptions = [];
    private readonly ConcurrentDictionary<int, DictationSessionResult> _results = new();
    private readonly ConcurrentDictionary<
        int,
        TaskCompletionSource<DictationSessionResult>
    > _resultWaiters = new();
    private int _disposed;

    // focusedApp names the app the headless active-window chain must report as focused; leave it
    // null (no snapshot, as on a headless box) unless the test depends on the resolved target.
    internal OrchestratorCompositionFixture(
        bool soundFeedbackEnabled = false,
        (string Process, string? Title)? focusedApp = null,
        Func<IServiceProvider, ITranslationService>? translation = null,
        IPostProcessingPipeline? pipeline = null,
        IAtSpiEventClient? atSpiClient = null,
        string? focusedWindowId = null,
        TimeSpan? microphoneCheckInterval = null,
        Func<ScriptedActiveWindowProvider, string?>? readAddressBar = null
    )
    {
        IntegrationEnvironment.ResetApplicationState();
        TypeWhisperEnvironment.EnsureDirectories();

        var services = new ServiceCollection();
        ServiceRegistrations.Register(services);
        if (pipeline is not null)
            services.Replace(ServiceDescriptor.Singleton(pipeline));
        if (translation is not null)
            services.Replace(ServiceDescriptor.Singleton(translation));

        Settings = (SettingsService)(services
            .Single(descriptor => descriptor.ServiceType == typeof(ISettingsService))
            .ImplementationInstance
            ?? throw new InvalidOperationException("The production settings registration changed."));
        Settings.Save(
            AppSettings.Default with
            {
                SelectedModelId = ModelManagerService.GetPluginModelId(
                    RecordingTranscriptionPlugin.Id,
                    RecordingTranscriptionPlugin.ModelId
                ),
                SelectedMicrophoneDevice = 0,
                LocalModelAcceleration = AppSettings.LocalModelAccelerationCpu,
                AutoPaste = true,
                SaveToHistoryEnabled = true,
                SoundFeedbackEnabled = soundFeedbackEnabled,
                SpokenFeedbackEnabled = false,
                LiveTranscriptionEnabled = false,
                TranscribeShortQuietClipsAggressively = true,
                AudioDuckingEnabled = true,
                PauseMediaDuringRecording = true,
                TargetAppCorrectionLearningEnabled = false,
                MemoryEnabled = false,
                CommandModeEnabled = false,
                CleanupLevel = CleanupLevel.None,
            }
        );

        ProcessRunner = new HeadlessProcessRunner();
        CueProcessRunner = new GatedCueProcessRunner();
        SystemAudio = new RecordingSystemAudio();
        AudioBoundary = new RecordingAudioBoundary(microphoneCheckInterval);
        PlaybackBoundary = new RecordingPlaybackBoundary();
        DeviceWatcher = new HeadlessDefaultDeviceWatcher();
        SessionActivity = new HeadlessSessionActivityMonitor();
        AtSpi = new HeadlessAtSpiClient();
        InsertionPlatform = new RecordingTextInsertionPlatform();

        var soundsDirectory = Path.Join(TypeWhisperEnvironment.BasePath, "IntegrationSounds");
        Directory.CreateDirectory(soundsDirectory);
        File.WriteAllBytes(Path.Join(soundsDirectory, "start.wav"), [0]);

        ReplaceExternalBoundaries(
            services,
            ProcessRunner,
            SystemAudio,
            AudioBoundary,
            PlaybackBoundary,
            DeviceWatcher,
            SessionActivity,
            AtSpi,
            InsertionPlatform
        );
        if (atSpiClient is not null)
            services.Replace(ServiceDescriptor.Singleton(atSpiClient));

        services.Replace(
            ServiceDescriptor.Singleton(
                new SoundFeedbackService(CueProcessRunner, "integration-player", soundsDirectory)
            )
        );
        if (focusedApp is { } focused)
        {
            // First in the chain, so the production providers' blocked compositor probes can't
            // decide the snapshot before the scripted one is reached.
            ActiveWindow = new ScriptedActiveWindowProvider(focused.Process, focused.Title, focusedWindowId);
            services.Insert(0, ServiceDescriptor.Singleton<IActiveWindowProvider>(ActiveWindow));
            if (readAddressBar is not null)
                services.Replace(ServiceDescriptor.Singleton(
                    new AtSpiUrlExtractor(ProcessRunner, null, _ => readAddressBar(ActiveWindow))));
        }

        services.Replace(
            ServiceDescriptor.Singleton<SpeechFeedbackService>(sp =>
                new SpeechFeedbackService(
                    sp.GetRequiredService<ISettingsService>(),
                    sp.GetRequiredService<PluginManager>(),
                    new UnconfiguredTtsProvider()
                )
            )
        );

        services.Replace(ServiceDescriptor.Singleton<IUsageStatisticsService>(Statistics));

        Provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true }
        );

        Plugin = new RecordingTranscriptionPlugin();
        Llm = new ScriptedLlmProvider();
        PluginManager = Provider.GetRequiredService<PluginManager>();
        InjectTranscriptionEngine(PluginManager, Plugin);
        InjectLlmProviders(PluginManager, Llm);

        EventBus = Provider.GetRequiredService<PluginEventBus>();
        RecordingStarted = new TaskCompletionSource<RecordingStartedEvent>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        TranscriptionPublished = new TaskCompletionSource<TranscriptionCompletedEvent>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _eventSubscriptions.Add(
            EventBus.Subscribe<RecordingStartedEvent>(started =>
            {
                RecordingStarted.TrySetResult(started);
                return Task.CompletedTask;
            })
        );
        _eventSubscriptions.Add(
            EventBus.Subscribe<TranscriptionCompletedEvent>(completed =>
            {
                TranscriptionPublished.TrySetResult(completed);
                return Task.CompletedTask;
            })
        );

        Orchestrator = Provider.GetRequiredService<DictationOrchestrator>();
        SessionResults = Provider.GetRequiredService<DictationSessionResultStore>();
        Orchestrator.SessionCompleted += SessionResults.Record;
        Orchestrator.SessionCompleted += OnSessionCompleted;
        Orchestrator.TranscriptionCompleted += OnTranscriptionCompleted;
        Orchestrator.Initialize();
        // Otherwise a slow startup reconcile can still see a test turn learning on and start the listener.
        Provider.GetRequiredService<TargetAppCorrectionLearningService>().LastListenTask?.GetAwaiter().GetResult();
        ProcessRunner.Reset();

        Audio = Provider.GetRequiredService<AudioRecordingService>();
        History = Provider.GetRequiredService<IHistoryService>();
        RecentStore = Provider.GetRequiredService<RecentTranscriptionStore>();
    }

    internal ServiceProvider Provider { get; }
    internal SettingsService Settings { get; }
    internal DictationOrchestrator Orchestrator { get; }
    internal AudioRecordingService Audio { get; }
    internal IHistoryService History { get; }
    internal RecordingUsageStatistics Statistics { get; } = new();
    internal RecentTranscriptionStore RecentStore { get; }
    internal DictationSessionResultStore SessionResults { get; }
    internal PluginManager PluginManager { get; }
    internal PluginEventBus EventBus { get; }
    internal RecordingTranscriptionPlugin Plugin { get; }
    internal ScriptedLlmProvider Llm { get; }
    internal RecordingTextInsertionPlatform InsertionPlatform { get; }
    internal RecordingSystemAudio SystemAudio { get; }
    internal RecordingAudioBoundary AudioBoundary { get; }
    internal RecordingPlaybackBoundary PlaybackBoundary { get; }
    internal HeadlessDefaultDeviceWatcher DeviceWatcher { get; }
    internal HeadlessSessionActivityMonitor SessionActivity { get; }
    internal HeadlessAtSpiClient AtSpi { get; }
    internal ScriptedActiveWindowProvider? ActiveWindow { get; }
    internal HeadlessProcessRunner ProcessRunner { get; }
    internal GatedCueProcessRunner CueProcessRunner { get; }
    internal TaskCompletionSource<RecordingStartedEvent> RecordingStarted { get; }
    internal TaskCompletionSource<TranscriptionCompletedEvent> TranscriptionPublished { get; }
    internal TaskCompletionSource<string> TranscriptionReady { get; } = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    internal static void ReplaceExternalBoundaries(
        IServiceCollection services,
        HeadlessProcessRunner processRunner,
        RecordingSystemAudio systemAudio,
        RecordingAudioBoundary audioBoundary,
        RecordingPlaybackBoundary playbackBoundary,
        HeadlessDefaultDeviceWatcher deviceWatcher,
        HeadlessSessionActivityMonitor sessionActivity,
        HeadlessAtSpiClient atSpi,
        RecordingTextInsertionPlatform insertionPlatform
    )
    {
        services.Replace(ServiceDescriptor.Singleton<IProcessRunner>(processRunner));
        services.Replace(ServiceDescriptor.Singleton<IAudioDuckingService>(systemAudio));
        services.Replace(ServiceDescriptor.Singleton<IMediaPauseService>(systemAudio));
        services.Replace(
            ServiceDescriptor.Singleton<IDefaultDeviceChangeWatcher>(deviceWatcher)
        );
        services.Replace(
            ServiceDescriptor.Singleton<ISessionActivityMonitor>(sessionActivity)
        );
        services.Replace(ServiceDescriptor.Singleton<IAtSpiEventClient>(atSpi));
        services.Replace(
            ServiceDescriptor.Singleton(new BackendSelector(
                static () => new HeadlessShortcutBackend()
            ))
        );
        services.Replace(
            ServiceDescriptor.Singleton<AudioRecordingService>(sp =>
                audioBoundary.CreateService(sp.GetRequiredService<IErrorLogService>())
            )
        );
        services.Replace(
            ServiceDescriptor.Singleton(playbackBoundary.CreateService())
        );
        services.Replace(
            ServiceDescriptor.Singleton<TextInsertionService>(sp =>
            {
                var settings = sp.GetRequiredService<ISettingsService>();
                return new TextInsertionService(
                    insertionPlatform,
                    sp.GetRequiredService<IErrorLogService>(),
                    sp.GetRequiredService<IPasteConfirmationSource>(),
                    atSpiClient: sp.GetRequiredService<IAtSpiEventClient>(),
                    learningConsent: () => settings.Current.TargetAppCorrectionLearningEnabled
                );
            })
        );
    }

    /// <summary>Offers a second engine beside <see cref="Plugin" />.</summary>
    internal void AddTranscriptionEngine(ITranscriptionEngineRole plugin) =>
        InjectTranscriptionEngine(PluginManager, Plugin, plugin);

    /// <summary>Offers these LLMs, in this order, instead of <see cref="Llm" />.</summary>
    internal void ReplaceLlmProviders(params ILlmProviderRole[] providers) =>
        InjectLlmProviders(PluginManager, providers);

    internal void FeedNonSilentAudio()
    {
        Audio.ProcessAudioBufferForTest(Enumerable.Repeat(0.2f, 16_000).ToArray());
    }

    internal Task<DictationSessionResult> WaitForResultAsync(int sessionId)
    {
        if (_results.TryGetValue(sessionId, out var result))
        {
            return Task.FromResult(result);
        }

        var waiter = _resultWaiters.GetOrAdd(
            sessionId,
            static _ => new TaskCompletionSource<DictationSessionResult>(
                TaskCreationOptions.RunContinuationsAsynchronously
            )
        );
        if (_results.TryGetValue(sessionId, out result))
        {
            waiter.TrySetResult(result);
        }

        return BoundedTest.WaitAsync(waiter.Task);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        CueProcessRunner.ReleaseCue();
        Orchestrator.TranscriptionCompleted -= OnTranscriptionCompleted;
        Orchestrator.SessionCompleted -= OnSessionCompleted;
        Orchestrator.SessionCompleted -= SessionResults.Record;
        foreach (var subscription in _eventSubscriptions)
        {
            subscription.Dispose();
        }

        try
        {
            await BoundedTest.WaitAsync(Task.Run(Orchestrator.Dispose));
        }
        finally
        {
            if (Orchestrator.HasUnfinishedWork)
                BoundedTest.Abandon(WaitForUnfinishedWorkAsync());
        }

        await BoundedTest.WaitAsync(Task.Run(async () => await Provider.DisposeAsync()));
    }

    private async Task WaitForUnfinishedWorkAsync()
    {
        while (Orchestrator.HasUnfinishedWork)
            await Task.Delay(20);
    }

    private void OnSessionCompleted(DictationSessionResult result)
    {
        _results[result.SessionId] = result;
        if (_resultWaiters.TryRemove(result.SessionId, out var waiter))
        {
            waiter.TrySetResult(result);
        }
    }

    private void OnTranscriptionCompleted(object? sender, string text)
    {
        TranscriptionReady.TrySetResult(text);
    }

    private static void InjectTranscriptionEngine(
        PluginManager pluginManager,
        params ITranscriptionEngineRole[] plugins
    )
    {
        var field = typeof(PluginManager).GetField(
            "_transcriptionEngines",
            BindingFlags.Instance | BindingFlags.NonPublic
        ) ?? throw new MissingFieldException(
            typeof(PluginManager).FullName,
            "_transcriptionEngines"
        );
        field.SetValue(pluginManager, new List<ITranscriptionEngineRole>(plugins));
    }

    private static void InjectLlmProviders(PluginManager pluginManager, params ILlmProviderRole[] providers)
    {
        var field = typeof(PluginManager).GetField(
            "_llmProviders",
            BindingFlags.Instance | BindingFlags.NonPublic
        ) ?? throw new MissingFieldException(typeof(PluginManager).FullName, "_llmProviders");
        field.SetValue(pluginManager, providers.ToList());
    }
}

internal sealed class RecordingUsageStatistics : IUsageStatisticsService
{
    public List<TranscriptionRecord> Records { get; } = [];
    public IReadOnlyList<UsageStatisticsDaySnapshot> Days => [];
    public bool HasAnyStatistics => Records.Count > 0;
    public event Action? StatisticsChanged;
    internal Action<TranscriptionRecord>? OnRecorded { get; set; }
    public void RecordTranscription(TranscriptionRecord record)
    {
        Records.Add(record);
        OnRecorded?.Invoke(record);
        StatisticsChanged?.Invoke();
    }
    public void BackfillFromHistoryIfNeeded(IEnumerable<TranscriptionRecord> records) { }
}
