using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using TypeWhisper.Core.Audio;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.Linux.Services.Plugins.TranscriptionWorkers;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using Timer = System.Timers.Timer;

namespace TypeWhisper.Linux.Services;

public enum ModelDeleteOutcome { Deleted, Busy, Loaded, Failed }

public enum ModelUnloadOutcome { Unloaded, NothingLoaded, OtherEngine, Busy, Failed }

/// <summary>A download stopped through <see cref="ModelManagerService.CancelDownload" />.</summary>
public sealed class ModelDownloadCanceledException(Exception? innerException)
    : OperationCanceledException("The model download was canceled.", innerException);

public sealed class ModelManagerService : INotifyPropertyChanged, IDisposable
{
    private readonly SystemCommandAvailabilityService? _commands;
    private readonly SemaphoreSlim _modelLock = new(1, 1);
    private readonly ConcurrentDictionary<string, ModelStatus> _modelStatuses = new();
    private readonly ISettingsService _settings;
    private TranscriptionAccelerationPreference? _activeModelAccelerationPreference;
    private LoadedModel? _activeModel;
    // One resident model per engine selection, protected by _modelLock. The weak
    // reference distinguishes plugin activations without pinning a disabled assembly.
    private readonly Dictionary<string, LoadedModel> _loadedModels = [];

    private sealed class LoadedModel(string id, ITranscriptionEngineRole engine)
    {
        private readonly WeakReference<ITranscriptionEngineRole> _owner = new(engine);

        public string Id { get; } = id;
        // Isolated engines can also start a worker on first transcription.
        public bool Local { get; } = engine.SupportsModelDownload || engine is IsolatedTranscriptionEngine;
        public long? IdleSince { get; set; } = Stopwatch.GetTimestamp();

        public bool OwnedBy(ITranscriptionEngineRole plugin) =>
            _owner.TryGetTarget(out var owner) && ReferenceEquals(owner, plugin);
    }

    private int _autoUnloadSeconds;
    // The active engine's own selection right after the load. Plugin settings can change it
    // behind the active model, so a reuse checks it is unchanged.
    // Replaced as a whole, so a reader without the lock never pairs a model with another one's selection.
    private volatile LoadedEngineModel? _loadedEngineModel;
    private readonly ConcurrentDictionary<string, int> _engineSelectionChanges = new();
    // Guards _autoUnloadTimer, _autoUnloadGeneration and _disposed. Load/unload/acquire paths
    // already hold _modelLock, but Dispose() runs on an arbitrary thread and must not block on
    // that async lock — without its own gate it can race a lease's re-arm and leave a zombie timer.
    private readonly Lock _timerGate = new();
    private Timer? _autoUnloadTimer;
    private int _autoUnloadGeneration;
    private bool _disposed;
    // Serializes status writes with the progress-generation check. Progress<T> posts its
    // callbacks asynchronously (via the ThreadPool when no SynchronizationContext is
    // captured), so a callback that already passed a plain pre-check could land after a
    // terminal SetStatus/ClearStatus and re-insert a stale transient status — e.g. a
    // permanent phantom "downloading" after a cancel with no operation in flight. The
    // generation is advanced by every authoritative transition and validated inside the
    // same lock as the progress write, closing that check-then-write gap.
    private readonly Lock _statusGate = new();
    private long _statusGeneration;
    // Per model, so a download running beside another model's load keeps its progress.
    private readonly Dictionary<string, long> _statusGenerations = [];

    // A download started without loading runs outside _modelLock so dictation keeps working.
    // Every download and delete registers here, so two of them never touch one model's files.
    private readonly Lock _fileOperationGate = new();
    private readonly Dictionary<string, ModelFileOperation> _fileOperations = [];
    private Task<ModelFileOperationOutcome>? _storageMove;

    // Tagged rather than wrapped, so callers keep seeing the plugin's own exception.
    private static readonly ConditionalWeakTable<Exception, object> s_downloadFailures = [];

    /// <summary>Whether <paramref name="exception" /> came from downloading a model, not from loading it.</summary>
    public static bool IsDownloadFailure(Exception exception) =>
        exception is ModelDownloadCanceledException || s_downloadFailures.TryGetValue(exception, out _);

    // Why the last download of a model's GPU files failed. Its load then uses the CPU and says so.
    private readonly ConcurrentDictionary<string, AccelerationDownloadFailure> _accelerationDownloadFailures = new();

    private sealed record AccelerationDownloadFailure(TranscriptionAccelerationPreference Preference, string Reason);

    private sealed record ModelFileOperation(
        CancellationTokenSource? Download,
        Task<ModelFileOperationOutcome> Completion);

    // What waiters inherit: a CancelDownload or a failed download stops them too. A download whose
    // own caller gave up ends with neither, so a waiter that still needs the files downloads them.
    private sealed record ModelFileOperationOutcome(bool Canceled, Exception? Failure)
    {
        public static readonly ModelFileOperationOutcome Ended = new(false, null);

        public void ThrowIfStopped()
        {
            if (Canceled)
            {
                throw new ModelDownloadCanceledException(null);
            }

            if (Failure is not null)
            {
                ExceptionDispatchInfo.Throw(Failure);
            }
        }
    }

    public ModelManagerService(
        PluginManager pluginManager,
        ISettingsService settings,
        SystemCommandAvailabilityService? commands = null)
    {
        PluginManager = pluginManager;
        _settings = settings;
        _commands = commands;
        CudaRuntimePreflight = DefaultCudaRuntimePreflight;
        // ReSharper disable once ConditionalAccessQualifierIsNonNullableAccordingToAPIContract -- test hosts can omit the initial settings snapshot.
        _autoUnloadSeconds = settings.Current?.ModelAutoUnloadSeconds ?? 0;
        settings.SettingsChanged += OnSettingsChanged;
    }

    /// <summary>
    ///     Test seam for the CUDA-runtime preflight. When a commands service was injected the
    ///     default delegate gates preload behind <see cref="SystemCommandAvailabilityService.HasCudaGpu" />
    ///     so a CUDA-capable host without an NVIDIA GPU doesn't silently load with <c>UseGpu = true</c>.
    ///     Returns (success, message).
    /// </summary>
    internal Func<(bool Success, string Message)> CudaRuntimePreflight { get; set; }

    /// <summary>Test seam: true while the idle auto-unload timer is armed and pending.</summary>
    internal bool IsAutoUnloadArmed
    {
        get
        {
            lock (_timerGate)
            {
                return _autoUnloadTimer is { Enabled: true };
            }
        }
    }

    public string? ActiveModelId => _activeModel?.Id;

    public PluginManager PluginManager { get; }

    public ITranscriptionEngine Engine => ActiveTranscriptionPlugin is { } plugin
        ? new PluginTranscriptionEngineAdapter(plugin)
        : NoOpTranscriptionEngine.Instance;

    // A reactivated plugin can have exactly the same selection and still need a
    // fresh load. Both lease paths must use the instance that owns this model.
    public ITranscriptionEngineRole? ActiveTranscriptionPlugin =>
        _activeModel is { } model && GetTranscriptionPlugin(model.Id) is { } plugin && model.OwnedBy(plugin)
            ? plugin
            : null;

    /// <summary>
    ///     False when the active engine was replaced or changed selection since the load.
    ///     The next acquire restores it.
    /// </summary>
    public bool ActiveEngineSelectionIsCurrent =>
        ActiveModelId is { } modelId
        && IsActiveAndSelected(modelId, out _)
        && ActiveTranscriptionPlugin is not IsolatedTranscriptionEngine { WorkerUsesCurrentStorage: false };

    /// <summary>Counts the loads that switched this model's engine to another model, back and forth included.</summary>
    public int GetEngineSelectionChanges(string modelId) =>
        _engineSelectionChanges.GetValueOrDefault(ParsePluginModelId(modelId).PluginId);

    /// <summary>
    ///     Whether <paramref name="modelId" /> is loaded and its engine still has it selected, as
    ///     <paramref name="engineModelId" />. Without the lock, but never true for a model that another
    ///     load is just replacing.
    /// </summary>
    public bool IsActiveAndSelected(string modelId, out string? engineModelId)
    {
        var loaded = _loadedEngineModel;
        engineModelId = loaded?.EngineModelId;
        return loaded?.ModelId == modelId
            && _activeModel is { } active
            && active.Id == modelId
            && GetTranscriptionPlugin(modelId) is { } plugin
            && active.OwnedBy(plugin)
            && plugin.SelectedModelId == engineModelId;
    }

    /// <summary>
    ///     Resolves the transcription plugin that owns <paramref name="modelId" /> (a
    ///     <c>plugin:&lt;id&gt;:&lt;model&gt;</c> identifier), or null when the id is not a
    ///     plugin model or no matching engine is loaded. Lets callers target the engine for
    ///     a specific (e.g. UI-selected) model rather than only the active one.
    /// </summary>
    public ITranscriptionEngineRole? GetTranscriptionPlugin(string? modelId)
    {
        if (modelId is null || !IsPluginModel(modelId))
        {
            return null;
        }

        var (pluginId, _) = ParsePluginModelId(modelId);
        return PluginManager.TranscriptionEngines.FirstOrDefault(e => e.GetTranscriptionSelectionId() == pluginId);
    }

    /// <summary>
    ///     Catalog entry for <paramref name="modelId" />, read without selecting or loading the
    ///     model, or null when the id or its engine is unknown.
    /// </summary>
    private PluginModelInfo? GetTranscriptionModelInfo(string? modelId)
    {
        if (GetTranscriptionPlugin(modelId) is not { } plugin)
        {
            return null;
        }

        var (_, pluginModelId) = ParsePluginModelId(modelId!);
        return FindTranscriptionModel(plugin.TranscriptionModels, pluginModelId);
    }

    /// <summary>
    ///     The model named <paramref name="modelId" /> now, else the one that lists it among its
    ///     <see cref="PluginModelInfo.FormerIds" />, or null.
    /// </summary>
    public static PluginModelInfo? FindTranscriptionModel(IEnumerable<PluginModelInfo> models, string modelId)
    {
        var candidates = models as IReadOnlyCollection<PluginModelInfo> ?? [.. models];
        return candidates.FirstOrDefault(model => model.Id == modelId)
               ?? candidates.FirstOrDefault(model => model.FormerIds.Contains(modelId, StringComparer.Ordinal));
    }

    /// <summary>
    ///     The engines that offer a bare <paramref name="modelId" /> now, each with that model;
    ///     only when none does, the engines that list it among a model's former IDs.
    /// </summary>
    public static List<(ITranscriptionEngineRole Engine, PluginModelInfo Model)> FindTranscriptionModels(
        IEnumerable<ITranscriptionEngineRole> engines,
        string modelId
    )
    {
        // One catalog read per engine, so the match and its engine stay together.
        var catalogs = engines.Select(engine => (Engine: engine, Models: engine.TranscriptionModels)).ToList();
        var current = Matching(model => model.Id == modelId);
        return current.Count > 0 ? current : Matching(model => model.FormerIds.Contains(modelId, StringComparer.Ordinal));

        List<(ITranscriptionEngineRole Engine, PluginModelInfo Model)> Matching(Func<PluginModelInfo, bool> names) =>
            [.. catalogs.SelectMany(catalog => catalog.Models.Where(names).Take(1).Select(model => (catalog.Engine, model)))];
    }

    /// <summary>
    ///     <paramref name="modelId" /> under its model's current ID when it names one the provider
    ///     has retired (<see cref="PluginModelInfo.FormerIds" />), so a saved profile or setting keeps
    ///     working after a rename. Any other ID comes back unchanged.
    /// </summary>
    public string? ResolveCurrentModelId(string? modelId) =>
        ResolveCurrentModelId(PluginManager.TranscriptionEngines, modelId);

    /// <inheritdoc cref="ResolveCurrentModelId(string?)" />
    public static string? ResolveCurrentModelId(IEnumerable<ITranscriptionEngineRole> engines, string? modelId)
    {
        // A malformed ID is left for the caller's own validation to report.
        if (modelId is null || !IsPluginModel(modelId) || modelId.IndexOf(':', "plugin:".Length) < 0)
        {
            return modelId;
        }

        var (pluginId, pluginModelId) = ParsePluginModelId(modelId);
        return engines.FirstOrDefault(engine => engine.GetTranscriptionSelectionId() == pluginId) is { } plugin
               && FindTranscriptionModel(plugin.TranscriptionModels, pluginModelId) is { } model
               && model.Id != pluginModelId
            ? GetPluginModelId(pluginId, model.Id)
            : modelId;
    }

    internal sealed record DisabledSpeechPlugin(string Name, string Model)
    {
        public string Message => Localization.Loc.Instance.GetString("Dictation.SpeechPluginDisabled", Name);
    }

    // An inactive engine may still be starting or have failed activation. Only
    // direct the user to the switch when the installed plugin is actually off.
    internal DisabledSpeechPlugin? GetDisabledSpeechPlugin(string? modelId)
    {
        if (modelId is null || !IsPluginModel(modelId) || modelId.IndexOf(':', "plugin:".Length) < 0)
            return null;

        var (id, model) = ParsePluginModelId(modelId);
        if (PluginManager.GetPlugin(id) is not { Instance: ITranscriptionEnginePlugin } plugin
            || PluginManager.IsEnabledOrActivating(id)
            || _settings.Current.PluginEnabledState.GetValueOrDefault(id, PluginManager.IsEnabledByDefault(plugin))
            || GetTranscriptionPlugin(modelId) is not null)
            return null;

        // Match the Plugins page, including its fallback for third-party packages.
        var name = plugin.Manifest.Name;
        try
        {
            var localized = new PluginLocalization(plugin.PluginDirectory).GetString("Manifest.Name");
            if (localized != "Manifest.Name" && !string.IsNullOrWhiteSpace(localized))
                name = localized;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The package directory may disappear between discovery and dictation.
        }

        return new DisabledSpeechPlugin(name, model);
    }

    /// <summary>
    ///     The localized refusal for a translate task on <paramref name="modelId" />, or null when
    ///     it may run. Only a model that declares it cannot translate is refused; undeclared
    ///     engines keep ignoring the task.
    /// </summary>
    public string? GetTranslationRejection(string? modelId) =>
        GetTranscriptionModelInfo(modelId) is { SupportsTranslation: false } model
            ? Localization.Loc.Instance.GetString("Dictation.TranslationUnsupported", model.DisplayName)
            : null;

    /// <summary>
    ///     Translation capability of <paramref name="modelId" /> for display: the model's own
    ///     declaration, else the engine-level flag.
    /// </summary>
    public bool SupportsTranslation(string? modelId) =>
        GetTranscriptionModelInfo(modelId)?.SupportsTranslation
        ?? GetTranscriptionPlugin(modelId)?.SupportsTranslation == true;

    public void Dispose()
    {
        lock (_timerGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            CancelAutoUnloadLocked();
        }

        _settings.SettingsChanged -= OnSettingsChanged;

        // _modelLock is intentionally NOT disposed: an outstanding TranscriptionLease or
        // fire-and-forget UnloadModelAsync may Release() after Dispose returns. SemaphoreSlim
        // only requires disposal when AvailableWaitHandle has been accessed (it has not).
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public static bool IsPluginModel(string modelId)
    {
        return modelId.StartsWith("plugin:");
    }

    public static (string PluginId, string ModelId) ParsePluginModelId(string modelId)
    {
        if (!IsPluginModel(modelId))
        {
            throw new ArgumentException($"Not a plugin model ID: {modelId}");
        }

        var firstColon = modelId.IndexOf(':');
        var secondColon = modelId.IndexOf(':', firstColon + 1);
        return secondColon < 0
            ? throw new ArgumentException($"Invalid plugin model ID format: {modelId}")
            : (modelId[(firstColon + 1)..secondColon], modelId[(secondColon + 1)..]);
    }

    public static string GetPluginModelId(string pluginId, string modelId)
    {
        return $"plugin:{pluginId}:{modelId}";
    }

    public ModelStatus GetStatus(string modelId)
    {
        var plugin = GetTranscriptionPlugin(modelId);
        var cloudPlugin = plugin is { SupportsModelDownload: false } ? plugin : null;
        // A cloud plugin can lose or gain its key or address after the load that recorded the status.
        if (_modelStatuses.TryGetValue(modelId, out var tracked)
            && !(tracked.Type == ModelStatusType.Ready && cloudPlugin is { IsConfigured: false })
            && !(cloudPlugin is { IsConfigured: true } && tracked.ErrorMessage == NotConfiguredMessage(cloudPlugin)))
        {
            return tracked;
        }

        if (!IsPluginModel(modelId))
        {
            return ModelStatus.NotDownloaded;
        }

        if (ActiveModelId == modelId && cloudPlugin is null)
        {
            return ModelStatus.Ready;
        }

        if (plugin is null)
        {
            return ModelStatus.NotDownloaded;
        }

        if (plugin.SupportsModelDownload)
        {
            return plugin.IsModelDownloaded(ParsePluginModelId(modelId).ModelId)
                ? ModelStatus.Ready
                : ModelStatus.NotDownloaded;
        }

        return plugin.IsConfigured ? ModelStatus.Ready : ModelStatus.NotDownloaded;
    }

    private static string NotConfiguredMessage(ITranscriptionEngineRole plugin) =>
        $"{plugin.ProviderDisplayName}: not configured (missing API key or model).";

    /// <summary>The status an operation recorded, without <see cref="GetStatus" />'s disk check.</summary>
    public ModelStatus? GetTrackedStatus(string modelId) => _modelStatuses.GetValueOrDefault(modelId);

    internal (string EngineId, string? ModelId)? ResolveTranscriptionIdentity(string? selectedModelId)
    {
        if (selectedModelId is null || !IsPluginModel(selectedModelId))
            return null;

        var (selectionId, modelId) = ParsePluginModelId(selectedModelId);
        var engine = PluginManager.TranscriptionEngines.FirstOrDefault(
            engine => engine.GetTranscriptionSelectionId() == selectionId);
        return engine is null ? null : (engine.ProviderId, modelId);
    }

    public bool IsDownloaded(string modelId)
    {
        if (!IsPluginModel(modelId))
        {
            return false;
        }

        var (pluginId, pluginModelId) = ParsePluginModelId(modelId);
        var plugin = PluginManager.TranscriptionEngines.FirstOrDefault(e =>
            e.GetTranscriptionSelectionId() == pluginId
        );

        if (plugin is null)
        {
            return false;
        }

        return plugin.SupportsModelDownload
            ? plugin.IsModelDownloaded(pluginModelId)
            : plugin.IsConfigured;
    }

    public bool IsDownloading(string modelId)
    {
        lock (_fileOperationGate)
        {
            return _fileOperations.TryGetValue(modelId, out var operation) && operation.Download is not null;
        }
    }

    /// <summary>
    ///     Downloads a model without loading it or taking the model lock, so the loaded model
    ///     keeps transcribing. Waits for a download or delete of the same model already running.
    /// </summary>
    public async Task DownloadModelAsync(string modelId, CancellationToken cancellationToken = default)
    {
        if (GetTranscriptionPlugin(modelId) is not { SupportsModelDownload: true } plugin)
        {
            throw new ArgumentException($"Model cannot be downloaded: {modelId}");
        }

        var (_, pluginModelId) = ParsePluginModelId(modelId);
        await RunModelDownloadAsync(plugin, modelId, pluginModelId, clearStatusWhenDone: true, cancellationToken);
    }

    public bool IsAnyModelDownloading
    {
        get
        {
            lock (_fileOperationGate)
            {
                return _fileOperations.Values.Any(operation => operation.Download is not null);
            }
        }
    }

    /// <summary>Stops the running download of <paramref name="modelId" />, whoever started it.</summary>
    public bool CancelDownload(string modelId)
    {
        CancellationTokenSource? download;
        lock (_fileOperationGate)
        {
            download = _fileOperations.GetValueOrDefault(modelId)?.Download;
        }

        if (download is null)
        {
            return false;
        }

        try
        {
            download.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The download finished first.
            return false;
        }

        return true;
    }

    private Task RunModelDownloadAsync(
        ITranscriptionEngineRole plugin,
        string modelId,
        string pluginModelId,
        bool clearStatusWhenDone,
        CancellationToken cancellationToken) =>
        RunDownloadAsync(
            modelId,
            () => Task.FromResult(plugin.IsModelDownloaded(pluginModelId)),
            async (progress, ct) =>
            {
                await plugin.DownloadModelAsync(pluginModelId, progress, ct);
                // A cancellation-ignoring plugin may have finished writing its artifact;
                // that work is uninterruptible here, so checkpoint before the service
                // transitions to loading and leave the artifact in place for GetStatus.
                ct.ThrowIfCancellationRequested();
            },
            clearStatusWhenDone,
            cancellationToken);

    /// <summary>
    ///     Downloads files of <paramref name="modelId" /> unless they are on disk. The download that owns
    ///     the model's slot records its own end state before releasing it; a caller that only waited
    ///     for another download never writes status, so it cannot overwrite a newer download's.
    ///     A download of GPU files passes <paramref name="accelerationCanceled" />, which replaces the
    ///     exception for <see cref="CancelDownload" />.
    /// </summary>
    private async Task RunDownloadAsync(
        string modelId,
        Func<Task<bool>> isDownloaded,
        Func<IProgress<double>, CancellationToken, Task> downloadFiles,
        bool clearStatusWhenDone,
        CancellationToken cancellationToken,
        Func<Task>? accelerationCanceled = null)
    {
        while (true)
        {
            // Canceled only by CancelDownload.
            using var download = new CancellationTokenSource();
            using var running = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, download.Token);
            var completion = new TaskCompletionSource<ModelFileOperationOutcome>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            if (!TryBeginFileOperation(modelId, new ModelFileOperation(download, completion.Task), out var other))
            {
                (await other.WaitAsync(cancellationToken)).ThrowIfStopped();
                continue;
            }

            var outcome = ModelFileOperationOutcome.Ended;
            try
            {
                // Checked inside the slot, so a download that just finished is not repeated.
                if (await isDownloaded())
                {
                    return;
                }

                // The generation captured here gates this download's progress callbacks
                // (see _statusGate): every authoritative transition after this point — the
                // load's LoadingModel/Ready, Failed, or the cancel path's ClearStatus —
                // retires stragglers that would otherwise re-stick DownloadingModel.
                var generation = SetStatus(modelId, Downloading(0));
                var progress = new Progress<double>(p => SetStatusFromProgress(modelId, generation, Downloading(p)));
                await downloadFiles(progress, running.Token);

                // Before the operation ends, so a load waiting on it keeps its own status.
                if (clearStatusWhenDone)
                {
                    ClearStatus(modelId);
                }

                return;
            }
            catch (Exception) when (accelerationCanceled is not null && download.IsCancellationRequested)
            {
                try
                {
                    await accelerationCanceled();
                }
                finally
                {
                    ClearStatus(modelId);
                }

                cancellationToken.ThrowIfCancellationRequested();
                return;
            }
            catch (OperationCanceledException ex)
                when (download.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                outcome = new ModelFileOperationOutcome(true, null);
                ClearStatus(modelId);
                throw new ModelDownloadCanceledException(ex);
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                // Caller-requested cancellation, whatever the plugin threw: GetStatus re-derives
                // from the artifact state.
                ClearStatus(modelId);
                throw;
            }
            catch (Exception ex)
            {
                // Includes an OperationCanceledException nobody requested: per the SDK
                // cancellation-origin contract that is a dependency fault and records Failed.
                s_downloadFailures.AddOrUpdate(ex, ex);
                outcome = new ModelFileOperationOutcome(false, ex);
                SetStatus(modelId, ModelStatus.Failed(ex.Message));
                throw;
            }
            finally
            {
                EndFileOperation(modelId, completion, outcome);
            }
        }

        ModelStatus Downloading(double progress) =>
            ModelStatus.DownloadingModel(progress) with { IsAccelerationDownload = accelerationCanceled is not null };
    }

    /// <summary>
    ///     Downloads <paramref name="modelId" />'s files, or waits for a running download or delete of
    ///     them, before the caller takes <c>_modelLock</c>, so the loaded model stays usable meanwhile.
    /// </summary>
    private async Task PrepareModelFilesAsync(string? modelId, CancellationToken cancellationToken)
    {
        // A reusable model needs no files checked, which also keeps dictation working when its
        // storage has gone away since the load.
        if (modelId is null
            || IsLoadedAsRequested(modelId)
            || GetTranscriptionPlugin(modelId) is not { SupportsModelDownload: true } plugin)
        {
            return;
        }

        var (_, pluginModelId) = ParsePluginModelId(modelId);
        // Every dictation passes here; skip the slot when nothing is pending.
        if (!HasFileOperation(modelId) && plugin.IsModelDownloaded(pluginModelId))
        {
            return;
        }

        await RunModelDownloadAsync(plugin, modelId, pluginModelId, clearStatusWhenDone: true, cancellationToken);
    }

    /// <summary>
    ///     Downloads the GPU files a load of <paramref name="modelId" /> needs, before the caller takes
    ///     <c>_modelLock</c>. A failure or <see cref="CancelDownload" /> doesn't throw: the load then
    ///     uses the CPU and shows the reason.
    /// </summary>
    private async Task PrepareAccelerationFilesAsync(string? modelId, CancellationToken cancellationToken)
    {
        if (modelId is null || await FindAccelerationDownloadAsync(modelId) is not { } preference)
        {
            return;
        }

        var plugin = GetTranscriptionPlugin(modelId)!;
        var (_, pluginModelId) = ParsePluginModelId(modelId);
        var earlierFailure = _accelerationDownloadFailures.GetValueOrDefault(modelId);
        await RunDownloadAsync(
            modelId,
            // A failure or cancel recorded while this waited for another caller's download counts for both.
            () => Task.Run(
                () => HasNewFailure()
                      || IsAccelerationDownloadCanceled(modelId, preference)
                      || !plugin.NeedsAccelerationDownload(pluginModelId, preference),
                cancellationToken),
            async (progress, ct) =>
            {
                try
                {
                    await Task.Run(() => plugin.DownloadAccelerationFilesAsync(pluginModelId, preference, progress, ct), ct);
                    // Recorded as a failure, or the load would ask for the same download forever.
                    if (await Task.Run(() => plugin.NeedsAccelerationDownload(pluginModelId, preference), ct))
                    {
                        throw new InvalidOperationException("The GPU files are incomplete after the download.");
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    Trace.WriteLine($"[ModelManager] GPU files for {modelId} are unavailable: {ex.Message}");
                    _accelerationDownloadFailures[modelId] = new AccelerationDownloadFailure(preference, ex.Message);
                }
            },
            clearStatusWhenDone: true,
            cancellationToken,
            async () =>
            {
                // The cancel may have come just after the last file was complete.
                if (await Task.Run(() => plugin.NeedsAccelerationDownload(pluginModelId, preference), CancellationToken.None))
                {
                    RememberCanceledAccelerationDownload(modelId, preference, canceled: true);
                }
            });
        return;

        bool HasNewFailure() =>
            _accelerationDownloadFailures.GetValueOrDefault(modelId) is { } failure
            && failure.Preference == preference
            && !ReferenceEquals(failure, earlierFailure);
    }

    /// <summary>
    ///     The acceleration whose files must be downloaded before <paramref name="modelId" /> can load
    ///     with the current setting, or null when none are missing.
    /// </summary>
    private async Task<TranscriptionAccelerationPreference?> FindAccelerationDownloadAsync(string modelId)
    {
        var requested = GetAccelerationPreference(_settings.Current.LocalModelAcceleration);
        if (requested == TranscriptionAccelerationPreference.Cpu
            || GetTranscriptionPlugin(modelId) is not { SupportsModelDownload: true } plugin
            || plugin.SupportedAccelerationBackends.All(backend => backend == TranscriptionAccelerationBackend.Cpu))
        {
            return null;
        }

        // Off the caller's thread: looking for system CUDA libraries can start ldconfig.
        return await Task.Run<TranscriptionAccelerationPreference?>(() =>
        {
            var (_, pluginModelId) = ParsePluginModelId(modelId);
            var preference = AccelerationToDownload(requested);
            if (IsAccelerationDownloadCanceled(modelId, preference)
                || !plugin.NeedsAccelerationDownload(pluginModelId, preference)
                || !plugin.IsModelDownloaded(pluginModelId)
                || (preference == TranscriptionAccelerationPreference.NvidiaCuda && _commands is { HasCudaGpu: false }))
            {
                return null;
            }

            return requested != TranscriptionAccelerationPreference.Auto || CudaRuntimePreflight().Success
                ? preference
                : null;
        });
    }

    private static TranscriptionAccelerationPreference AccelerationToDownload(TranscriptionAccelerationPreference requested) =>
        requested == TranscriptionAccelerationPreference.Auto
            ? TranscriptionAccelerationPreference.NvidiaCuda
            : requested;

    /// <summary>
    ///     Whether the user canceled the GPU files of <paramref name="modelId" /> for the current
    ///     setting. It then uses the CPU until <see cref="AllowAccelerationDownload" />.
    /// </summary>
    public bool IsAccelerationDownloadCanceled(string modelId) =>
        IsAccelerationDownloadCanceled(modelId, CurrentAccelerationToDownload());

    /// <summary>Lets the next load of <paramref name="modelId" /> download the GPU files again after a cancel.</summary>
    public void AllowAccelerationDownload(string modelId) =>
        RememberCanceledAccelerationDownload(modelId, CurrentAccelerationToDownload(), canceled: false);

    private TranscriptionAccelerationPreference CurrentAccelerationToDownload() =>
        AccelerationToDownload(GetAccelerationPreference(_settings.Current.LocalModelAcceleration));

    private bool IsAccelerationDownloadCanceled(string modelId, TranscriptionAccelerationPreference preference) =>
        _settings.Current.CanceledAccelerationDownloads.Contains($"{modelId}|{preference}", StringComparer.Ordinal);

    private void RememberCanceledAccelerationDownload(
        string modelId, TranscriptionAccelerationPreference preference, bool canceled)
    {
        if (IsAccelerationDownloadCanceled(modelId, preference) == canceled)
        {
            return;
        }

        var key = $"{modelId}|{preference}";
        _settings.Update(current =>
        {
            var others = current.CanceledAccelerationDownloads.Where(entry => entry != key);
            return current with { CanceledAccelerationDownloads = canceled ? [.. others, key] : [.. others] };
        });
    }

    // True when a load now would download GPU files, or wait for them, while holding _modelLock.
    private async Task<bool> LoadWouldDownloadAsync(string modelId) =>
        IsDownloading(modelId)
        || (await FindAccelerationDownloadAsync(modelId) is { } preference
            && _accelerationDownloadFailures.GetValueOrDefault(modelId)?.Preference != preference);

    private bool IsLoadedAsRequested(string? modelId) =>
        modelId is not null
        && modelId == ActiveModelId
        && ActiveEngineSelectionIsCurrent
        && _activeModelAccelerationPreference == GetAccelerationPreference(_settings.Current.LocalModelAcceleration);

    /// <summary>
    ///     Downloads what a load of <paramref name="modelId" /> needs, then takes <c>_modelLock</c>. A
    ///     download that becomes necessary while this waits for the lock also runs without it.
    /// </summary>
    private async Task PrepareAndLockAsync(string? modelId, bool reload, CancellationToken cancellationToken)
    {
        while (true)
        {
            await PrepareModelFilesAsync(modelId, cancellationToken);
            if (reload || !IsLoadedAsRequested(modelId))
            {
                await PrepareAccelerationFilesAsync(modelId, cancellationToken);
            }

            await _modelLock.WaitAsync(cancellationToken);
            var ready = false;
            try
            {
                ready = modelId is null
                        || (!reload && IsLoadedAsRequested(modelId))
                        || !await LoadWouldDownloadAsync(modelId);
            }
            finally
            {
                if (!ready)
                {
                    _modelLock.Release();
                }
            }

            if (ready)
            {
                return;
            }

            await WaitForFileOperationAsync(modelId, cancellationToken);
        }
    }

    private bool HasFileOperation(string modelId)
    {
        lock (_fileOperationGate)
        {
            return _storageMove is not null || _fileOperations.ContainsKey(modelId);
        }
    }

    /// <summary>
    ///     Waits for a download, load or delete of <paramref name="modelId" /> to end.
    /// </summary>
    private async Task WaitForFileOperationAsync(string? modelId, CancellationToken cancellationToken)
    {
        if (modelId is null)
        {
            return;
        }

        while (true)
        {
            Task<ModelFileOperationOutcome> running;
            lock (_fileOperationGate)
            {
                if (!_fileOperations.TryGetValue(modelId, out var operation))
                {
                    return;
                }

                running = operation.Completion;
            }

            (await running.WaitAsync(cancellationToken)).ThrowIfStopped();
        }
    }

    private bool TryBeginFileOperation(
        string modelId,
        ModelFileOperation operation,
        out Task<ModelFileOperationOutcome> running)
    {
        bool begun;
        lock (_fileOperationGate)
        {
            // Downloads can start outside _modelLock. Wait for a move like any other
            // file operation, then check the model again at the resulting path.
            if (operation.Download is not null && _storageMove is { } move)
            {
                running = move;
                return false;
            }

            begun = _fileOperations.TryAdd(modelId, operation);
            running = begun ? Task.FromResult(ModelFileOperationOutcome.Ended) : _fileOperations[modelId].Completion;
        }

        if (begun && operation.Download is not null)
        {
            OnPropertyChanged(nameof(IsDownloading));
        }

        return begun;
    }

    private void EndFileOperation(
        string modelId,
        TaskCompletionSource<ModelFileOperationOutcome> completion,
        ModelFileOperationOutcome outcome)
    {
        bool wasDownload;
        lock (_fileOperationGate)
        {
            wasDownload = _fileOperations.Remove(modelId, out var operation) && operation.Download is not null;
        }

        completion.SetResult(outcome);
        if (wasDownload)
        {
            OnPropertyChanged(nameof(IsDownloading));
        }
    }

    public async Task DownloadAndLoadModelAsync(
        string modelId,
        CancellationToken cancellationToken = default
    )
    {
        await PrepareAndLockAsync(modelId, reload: true, cancellationToken);
        try
        {
            await DownloadAndLoadModelCoreAsync(modelId, cancellationToken);
        }
        finally
        {
            try
            {
                ScheduleAutoUnload();
            }
            finally
            {
                _modelLock.Release();
            }
        }
    }

    public async Task LoadModelAsync(string modelId, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            await WaitForFileOperationAsync(modelId, cancellationToken);
            await PrepareAccelerationFilesAsync(modelId, cancellationToken);
            await _modelLock.WaitAsync(cancellationToken);
            // A download that started while this waited for the lock is waited out without it.
            TaskCompletionSource<ModelFileOperationOutcome>? slot = null;
            try
            {
                if (!await LoadWouldDownloadAsync(modelId) && TryBeginLoad(modelId, out var claimed))
                {
                    slot = claimed;
                }
            }
            finally
            {
                if (slot is null)
                {
                    _modelLock.Release();
                }
            }

            if (slot is null)
            {
                continue;
            }

            try
            {
                await LoadModelFilesAsync(modelId, cancellationToken);
                return;
            }
            finally
            {
                EndFileOperation(modelId, slot, ModelFileOperationOutcome.Ended);
                try
                {
                    ScheduleAutoUnload();
                }
                finally
                {
                    _modelLock.Release();
                }
            }
        }
    }

    private bool TryBeginLoad(string modelId, out TaskCompletionSource<ModelFileOperationOutcome> slot)
    {
        slot = new TaskCompletionSource<ModelFileOperationOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        return TryBeginFileOperation(modelId, new ModelFileOperation(null, slot.Task), out _);
    }

    /// <summary>
    ///     Loads a model without waiting for another operation; returns false when busy. Missing GPU
    ///     files are downloaded first.
    /// </summary>
    public async Task<bool> TryLoadModelAsync(string modelId, CancellationToken ct)
    {
        if (IsDownloading(modelId))
        {
            return false;
        }

        await PrepareAccelerationFilesAsync(modelId, ct);
        if (!await _modelLock.WaitAsync(0, ct))
        {
            return false;
        }

        TaskCompletionSource<ModelFileOperationOutcome>? slot = null;
        try
        {
            // Claimed under the lock, so a download of this model makes it busy instead of waited for.
            if (!TryBeginLoad(modelId, out var claimed))
            {
                return false;
            }

            slot = claimed;
            await LoadModelFilesAsync(modelId, ct);
            return true;
        }
        finally
        {
            if (slot is not null)
            {
                EndFileOperation(modelId, slot, ModelFileOperationOutcome.Ended);
            }

            try
            {
                ScheduleAutoUnload();
            }
            finally
            {
                _modelLock.Release();
            }
        }
    }

    /// <summary>
    ///     Fire-and-forget unload. Mirrors <see cref="DeleteModel" />: callers on
    ///     non-blockable threads (the auto-unload timer, app shutdown) use this so
    ///     they never block waiting on <c>_modelLock</c>.
    /// </summary>
    public void UnloadModel()
    {
        _ = UnloadModelAsync();
    }

    public async Task UnloadModelAsync()
    {
        await _modelLock.WaitAsync();
        try
        {
            await UnloadModelCoreAsync();
        }
        finally
        {
            _modelLock.Release();
        }
    }

    // Wait for the current transcription lease and keep new loads out until the path
    // has been committed. Previously used engines can still have their own workers.
    internal async Task<IReadOnlyList<string>> MoveModelStorageAsync(LocalModelStorageService storage, string path)
    {
        var completion = new TaskCompletionSource<ModelFileOperationOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        await _modelLock.WaitAsync();
        try
        {
            // A download may have started while waiting for a transcription to finish.
            // Check and reserve storage atomically with download admission.
            lock (_fileOperationGate)
            {
                if (_fileOperations.Count != 0)
                    throw new InvalidOperationException("Wait for the model download to finish or cancel it first.");

                _storageMove = completion.Task;
            }

            return await storage.MoveDownloadsAndUsePathAsync(path, UnloadForMoveAsync, CancellationToken.None);
        }
        finally
        {
            lock (_fileOperationGate)
                _storageMove = null;
            completion.SetResult(ModelFileOperationOutcome.Ended);
            _modelLock.Release();
        }
    }

    private async Task UnloadForMoveAsync()
    {
        var unloaded = _loadedModels.Values
            .Select(model => GetTranscriptionPlugin(model.Id) is { } plugin && model.OwnedBy(plugin) ? plugin : null)
            .ToList();
        if (!await UnloadModelCoreAsync())
            throw new InvalidOperationException("The loaded models could not be unloaded.");

        foreach (var engine in PluginManager.TranscriptionEngines.OfType<IsolatedTranscriptionEngine>())
        {
            if (!unloaded.Contains(engine))
                await engine.UnloadModelAsync();
        }
    }

    /// <summary>
    ///     Downloads the model if needed, then loads it without waiting for the model lock; returns
    ///     false when another download of it is running or the lock is busy.
    /// </summary>
    public async Task<bool> TryDownloadAndLoadModelAsync(string modelId, CancellationToken ct)
    {
        if (IsDownloading(modelId))
        {
            return false;
        }

        await PrepareModelFilesAsync(modelId, ct);
        await PrepareAccelerationFilesAsync(modelId, ct);
        if (!await _modelLock.WaitAsync(0, ct))
        {
            return false;
        }

        try
        {
            if (IsDownloading(modelId))
            {
                return false;
            }

            await DownloadAndLoadModelCoreAsync(modelId, ct);
            return true;
        }
        finally
        {
            try
            {
                ScheduleAutoUnload();
            }
            finally
            {
                _modelLock.Release();
            }
        }
    }

    /// <summary>
    ///     Unloads all resident models without waiting, or only <paramref name="engine" />'s model when
    ///     given. The engine check runs under the lock so a concurrent load cannot swap the target.
    /// </summary>
    public async Task<(ModelUnloadOutcome Outcome, string? ModelId)> TryUnloadModelAsync(
        ITranscriptionEngineRole? engine = null)
    {
        if (!await _modelLock.WaitAsync(0))
        {
            return (ModelUnloadOutcome.Busy, null);
        }

        try
        {
            if (_loadedModels.Count == 0)
            {
                return (ModelUnloadOutcome.NothingLoaded, null);
            }

            var modelId = ActiveModelId ?? _loadedModels.Values.First().Id;
            if (engine is not null)
            {
                if (!_loadedModels.TryGetValue(engine.GetTranscriptionSelectionId(), out var target)
                    || !target.OwnedBy(engine) || !ReferenceEquals(engine, GetTranscriptionPlugin(target.Id)))
                {
                    return (ModelUnloadOutcome.OtherEngine, modelId);
                }

                modelId = target.Id;
            }

            var success = await UnloadModelCoreAsync(onlyModelId: engine is null ? null : modelId);
            return (success ? ModelUnloadOutcome.Unloaded : ModelUnloadOutcome.Failed, modelId);
        }
        finally
        {
            _modelLock.Release();
        }
    }

    private void OnSettingsChanged(AppSettings settings)
    {
        var seconds = settings.ModelAutoUnloadSeconds;
        if (Interlocked.Exchange(ref _autoUnloadSeconds, seconds) != seconds)
        {
            _ = RescheduleAutoUnloadAsync();
        }
    }

    private async Task RescheduleAutoUnloadAsync()
    {
        await _modelLock.WaitAsync();
        try
        {
            ScheduleNextUnload();
        }
        finally
        {
            _modelLock.Release();
        }
    }

    private void ScheduleAutoUnload(bool keepModelWarm = false)
    {
        // Activity on the current engine must never extend another engine's deadline.
        if (_activeModel is { } active)
        {
            active.IdleSince = keepModelWarm ? null : Stopwatch.GetTimestamp();
        }

        ScheduleNextUnload();
    }

    private void ScheduleNextUnload()
    {
        var seconds = _settings.Current.ModelAutoUnloadSeconds;
        var earliest = _loadedModels.Values.Min(model => model.IdleSince);

        lock (_timerGate)
        {
            CancelAutoUnloadLocked();

            // Never arm after disposal: a lease outstanding when Dispose() runs re-arms here on
            // its DisposeAsync, which would otherwise leave a zombie timer that fires plugin
            // unloading during or after app teardown.
            if (_disposed || seconds <= 0 || earliest is null)
            {
                return;
            }

            // Stop()/Dispose() cannot recall an Elapsed callback already dispatched to the
            // thread pool, so a superseded timer can still fire after a newer model was loaded.
            // Each callback carries the generation it was armed with; see
            // UnloadIfGenerationCurrentAsync for where that is validated.
            var generation = _autoUnloadGeneration;

            // System.Timers.Timer throws for intervals above int.MaxValue ms, and
            // ModelAutoUnloadSeconds is a raw setting a corrupt or hand-edited config could push
            // past that. Every load/lease path runs through here, so a throw must never be possible.
            var remaining = seconds * 1000.0 - Stopwatch.GetElapsedTime(earliest.Value).TotalMilliseconds;
            var intervalMs = Math.Clamp(remaining, 1, int.MaxValue);
            _autoUnloadTimer = new Timer(intervalMs) { AutoReset = false };
            _autoUnloadTimer.Elapsed += (_, _) =>
                _ = UnloadIfGenerationCurrentAsync(generation, seconds);
            _autoUnloadTimer.Start();
        }
    }

    public bool CanDeleteModel(string modelId)
    {
        if (!IsPluginModel(modelId))
        {
            return false;
        }

        var (pluginId, pluginModelId) = ParsePluginModelId(modelId);
        var plugin = PluginManager.TranscriptionEngines.FirstOrDefault(e =>
            e.GetTranscriptionSelectionId() == pluginId
        );

        return plugin is { SupportsModelDownload: true } && plugin.IsModelDownloaded(pluginModelId);
    }

    public async Task DeleteModelAsync(
        string modelId,
        CancellationToken cancellationToken = default
    )
    {
        await _modelLock.WaitAsync(cancellationToken);
        try
        {
            await DeleteModelCoreAsync(modelId, cancellationToken);
        }
        finally
        {
            _modelLock.Release();
        }
    }

    /// <summary>Deletes a model without waiting, reporting busy or loaded without unloading it.</summary>
    public async Task<ModelDeleteOutcome> TryDeleteModelAsync(string modelId, CancellationToken ct)
    {
        if (!await _modelLock.WaitAsync(0, ct))
        {
            return ModelDeleteOutcome.Busy;
        }

        try
        {
            if (GetTranscriptionPlugin(modelId) is { } plugin
                && _loadedModels.Values.Any(model => model.Id == modelId && model.OwnedBy(plugin)))
            {
                return ModelDeleteOutcome.Loaded;
            }

            if (!await TryDeleteModelCoreAsync(modelId, ct))
            {
                return ModelDeleteOutcome.Busy;
            }

            if (!IsDownloaded(modelId))
            {
                return ModelDeleteOutcome.Deleted;
            }

            // Some plugins swallow filesystem failures. Re-check disk on the next status read.
            ClearStatus(modelId);
            return ModelDeleteOutcome.Failed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ClearStatus(modelId);
            return ModelDeleteOutcome.Failed;
        }
        finally
        {
            _modelLock.Release();
        }
    }

    // ReSharper disable once UnusedMember.Global  public API surface (fire-and-forget wrapper over DeleteModelAsync); not currently called in-tree
    public void DeleteModel(string modelId)
    {
        _ = DeleteModelAsync(modelId);
    }

    /// <summary>
    ///     Deletes every on-demand-provisioning engine's cached CUDA runtime (the shared
    ///     CUDA math libraries plus each engine's own GPU build) so a corrupt cache can
    ///     be recovered: the next process start re-provisions from scratch. All models
    ///     must unload first so no <c>.so</c> is in use. Every engine is attempted
    ///     (one failing doesn't stop the others), but if any clear fails the collected
    ///     failures are thrown as an aggregate — so a corrupt runtime is never reported to
    ///     the user as repaired when it is still on disk. Note: libraries already loaded
    ///     this session are held until exit, so a restart is required for the fresh
    ///     re-download to take effect.
    /// </summary>
    public async Task ClearCudaRuntimeCacheAsync(CancellationToken cancellationToken = default)
    {
        await _modelLock.WaitAsync(cancellationToken);
        try
        {
            if (!await UnloadModelCoreAsync())
            {
                throw new InvalidOperationException("Could not unload all models. The CUDA runtime cache was left intact.");
            }

            var failures = new List<string>();
            foreach (
                var plugin in PluginManager.TranscriptionEngines.Where(e =>
                    e.ProvisionsCudaRuntimeOnDemand
                )
            )
            {
                try
                {
                    await plugin.ClearCudaRuntimeAsync(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    // The caller asked to stop: propagate immediately instead of
                    // continuing to delete other engines' caches and folding the cancel
                    // into the aggregate failure below.
                    throw;
                }
                catch (Exception ex)
                {
                    // Attempt every engine, but record the failure so it can be surfaced:
                    // a swallowed delete failure would tell the user the corrupt runtime
                    // was cleared when it is still on disk.
                    Debug.WriteLine(
                        $"ClearCudaRuntimeAsync failed for {plugin.ProviderId}: {ex.Message}"
                    );
                    failures.Add($"{plugin.ProviderId}: {ex.Message}");
                }
            }

            if (failures.Count > 0)
            {
                throw new InvalidOperationException(
                    "Failed to clear the GPU runtime cache: " + string.Join("; ", failures)
                );
            }
        }
        finally
        {
            _modelLock.Release();
        }
    }

    public async Task<bool> EnsureModelLoadedAsync(
        string? modelId = null,
        CancellationToken cancellationToken = default
    )
    {
        modelId = ResolveCurrentModelId(modelId ?? _settings.Current.SelectedModelId);
        await PrepareAndLockAsync(modelId, reload: false, cancellationToken);
        try
        {
            return await EnsureModelLoadedCoreAsync(modelId, cancellationToken);
        }
        finally
        {
            try
            {
                ScheduleAutoUnload();
            }
            finally
            {
                _modelLock.Release();
            }
        }
    }

    /// <summary>
    ///     Ensures the requested model is loaded under <c>_modelLock</c> and returns a lease
    ///     pinning the active plugin. While held, no other acquire or model load/unload/delete
    ///     can run. The lease MUST be disposed to release the lock.
    /// </summary>
    public async Task<TranscriptionLease> AcquireTranscriptionAsync(
        string? modelId = null,
        bool keepModelWarm = false,
        CancellationToken cancellationToken = default
    )
    {
        modelId = ResolveCurrentModelId(modelId ?? _settings.Current.SelectedModelId);
        await PrepareAndLockAsync(modelId, reload: false, cancellationToken);
        try
        {
            if (!await EnsureModelLoadedCoreAsync(modelId, cancellationToken))
            {
                throw new InvalidOperationException("No transcription model loaded.");
            }

            var plugin =
                ActiveTranscriptionPlugin
                ?? throw new InvalidOperationException("No transcription engine loaded.");

            return new TranscriptionLease(_modelLock, plugin, this, keepModelWarm);
        }
        catch
        {
            try
            {
                ScheduleAutoUnload();
            }
            finally
            {
                _modelLock.Release();
            }

            throw;
        }
    }

    /// <summary>
    ///     Like <see cref="AcquireTranscriptionAsync" /> but never loads a model; returns
    ///     <c>null</c> immediately if the lock is busy, nothing resolves, or the requested
    ///     model isn't already loaded. Used by best-effort callers (partial transcripts)
    ///     that must never trigger a heavyweight load from the recording loop.
    /// </summary>
    public async Task<TranscriptionLease?> TryAcquireTranscriptionAsync(
        string? modelId = null,
        bool keepModelWarm = false,
        CancellationToken cancellationToken = default
    )
    {
        if (!await _modelLock.WaitAsync(0, cancellationToken))
        {
            return null;
        }

        try
        {
            var targetModelId = ResolveCurrentModelId(modelId ?? _settings.Current.SelectedModelId);
            if (
                !string.IsNullOrWhiteSpace(targetModelId)
                && ActiveModelId == targetModelId
                && ActiveTranscriptionPlugin is { } plugin
                && ActiveEngineSelectionIsCurrent
            )
            {
                CancelAutoUnload();
                return new TranscriptionLease(_modelLock, plugin, this, keepModelWarm);
            }
        }
        catch
        {
            try
            {
                ScheduleAutoUnload();
            }
            finally
            {
                _modelLock.Release();
            }

            throw;
        }

        try
        {
            ScheduleAutoUnload();
        }
        finally
        {
            _modelLock.Release();
        }

        return null;
    }

    /// <summary>
    ///     Migrates bare model IDs (pre-plugin-scheme builds) to "plugin:pluginId:modelId" format.
    ///     Idempotent — no-ops when the stored ID is already in the new format.
    /// </summary>
    public void MigrateSettings()
    {
        _settings.Update(current =>
            current with
            {
                SelectedModelId = MigrateModelId(current.SelectedModelId),
                FileTranscriptionModelOverride = MigrateOverrideModelId(
                    current.FileTranscriptionModelOverride,
                    current.FileTranscriptionEngineOverride
                ),
                WatchFolderModelOverride = MigrateOverrideModelId(
                    current.WatchFolderModelOverride,
                    current.WatchFolderEngineOverride
                ),
            }
        );
    }

    /// <summary>
    ///     Rewrites profile transcription overrides that name a retired model ID; the profile
    ///     editor clears an override its picker cannot list, so a later save would drop it.
    /// </summary>
    public static void MigrateProfiles(IProfileService profiles)
    {
        foreach (var profile in profiles.Profiles)
        {
            var migrated = MigrateOverrideModelId(profile.TranscriptionModelOverride);
            if (!string.Equals(migrated, profile.TranscriptionModelOverride, StringComparison.Ordinal))
                profiles.UpdateProfile(profile with { TranscriptionModelOverride = migrated });
        }
    }

    private static string? MigrateModelId(string? modelId)
    {
        return modelId switch
        {
            "parakeet-tdt-0.6b" => GetPluginModelId(
                "com.typewhisper.sherpa-onnx",
                "parakeet-tdt-0.6b"
            ),
            "canary-1b-flash" or "canary-180m-flash" => GetPluginModelId(
                "com.typewhisper.sherpa-onnx",
                "canary-180m-flash"
            ),
            "plugin:com.typewhisper.voxtral:mistral-whisper"
                or "plugin:com.typewhisper.voxtral:voxtral-mini-latest" =>
                GetPluginModelId("com.typewhisper.voxtral", "voxtral-mini-transcribe-3-0"),
            "plugin:com.typewhisper.assemblyai:universal-3-pro"
                or "plugin:com.typewhisper.assemblyai:universal-3-5-pro" =>
                GetPluginModelId("com.typewhisper.assemblyai", "assemblyai-stt-3-7"),
            _ => modelId,
        };
    }

    /// <summary>
    ///     Unlike the global selection, overrides are (engine, model) pairs, so only
    ///     fully-qualified legacy IDs are rewritten: a bare "mistral-whisper" may belong
    ///     to a different engine (e.g. an OpenAI-compatible custom model), unless
    ///     <paramref name="engineId" /> names the engine it belongs to.
    /// </summary>
    private static string? MigrateOverrideModelId(string? modelId, string? engineId = null)
    {
        var assemblyAi = string.Equals(engineId, "assemblyai", StringComparison.OrdinalIgnoreCase)
                         || string.Equals(engineId, "com.typewhisper.assemblyai", StringComparison.OrdinalIgnoreCase);
        return modelId switch
        {
            "universal-3-pro" or "universal-3-5-pro" when assemblyAi => "assemblyai-stt-3-7",
            "plugin:com.typewhisper.voxtral:mistral-whisper"
                or "plugin:com.typewhisper.voxtral:voxtral-mini-latest" =>
                GetPluginModelId("com.typewhisper.voxtral", "voxtral-mini-transcribe-3-0"),
            "plugin:com.typewhisper.assemblyai:universal-3-pro"
                or "plugin:com.typewhisper.assemblyai:universal-3-5-pro" =>
                GetPluginModelId("com.typewhisper.assemblyai", "assemblyai-stt-3-7"),
            _ => modelId,
        };
    }

    private const string CohereTranscribe2Migration = "cohere-transcribe-2";
    private const string CoherePluginId = "com.typewhisper.cohere";
    private const string Cohere032026 = "cohere-transcribe-03-2026";
    private const string CohereTranscribe2 = "cohere-transcribe-2.0";

    /// <summary>
    ///     Moves saved Cohere Transcribe 03-2026 selections to Cohere Transcribe 2 once. 03-2026
    ///     stays selectable, so the move is recorded in <see cref="AppSettings.CompletedModelMigrations" />
    ///     and a later choice of it sticks.
    /// </summary>
    public void ApplyOneTimeModelMoves(IProfileService profiles)
    {
        if (_settings.Current.CompletedModelMigrations.Contains(CohereTranscribe2Migration, StringComparer.Ordinal))
            return;

        // Profiles first: the marker is written last, so a failure repeats the move on the next start.
        foreach (var profile in profiles.Profiles)
        {
            var moved = MoveCohere032026(profile.TranscriptionModelOverride, engineId: null);
            if (!string.Equals(moved, profile.TranscriptionModelOverride, StringComparison.Ordinal))
                profiles.UpdateProfile(profile with { TranscriptionModelOverride = moved });
        }

        _settings.Update(current =>
            current with
            {
                SelectedModelId = MoveCohere032026(current.SelectedModelId, engineId: null),
                FileTranscriptionModelOverride = MoveCohere032026(
                    current.FileTranscriptionModelOverride,
                    current.FileTranscriptionEngineOverride
                ),
                WatchFolderModelOverride = MoveCohere032026(
                    current.WatchFolderModelOverride,
                    current.WatchFolderEngineOverride
                ),
                CompletedModelMigrations = [.. current.CompletedModelMigrations, CohereTranscribe2Migration],
            }
        );
    }

    // Overrides may name the model bare, with the engine in a separate field.
    private static string? MoveCohere032026(string? modelId, string? engineId)
    {
        if (modelId == GetPluginModelId(CoherePluginId, Cohere032026))
            return GetPluginModelId(CoherePluginId, CohereTranscribe2);

        return modelId == Cohere032026
               && (string.Equals(engineId, CoherePluginId, StringComparison.OrdinalIgnoreCase)
                   || string.Equals(engineId, "cohere", StringComparison.OrdinalIgnoreCase))
            ? CohereTranscribe2
            : modelId;
    }

    private static TranscriptionAccelerationPreference GetAccelerationPreference(string? value)
    {
        var normalized = AppSettings.NormalizeLocalModelAcceleration(value);
        return normalized switch
        {
            AppSettings.LocalModelAccelerationNvidiaCuda =>
                TranscriptionAccelerationPreference.NvidiaCuda,
            AppSettings.LocalModelAccelerationVulkan =>
                TranscriptionAccelerationPreference.Vulkan,
            AppSettings.LocalModelAccelerationCpu => TranscriptionAccelerationPreference.Cpu,
            _ => TranscriptionAccelerationPreference.Auto,
        };
    }

    /// <summary>
    ///     Resolves Auto → NvidiaCuda or Cpu via the CUDA 12 preflight; explicit preferences
    ///     pass through unchanged. <paramref name="cudaPreflight" /> overrides the default for tests.
    /// </summary>
    private static TranscriptionAccelerationPreference ResolveAutoPreference(
        TranscriptionAccelerationPreference requested,
        Func<bool>? cudaPreflight = null
    )
    {
        if (requested != TranscriptionAccelerationPreference.Auto)
        {
            return requested;
        }

        var preflight = cudaPreflight
                        ?? (() => SystemCommandAvailabilityService.TryPreloadCuda12RuntimeLibraries(out _));

        return preflight()
            ? TranscriptionAccelerationPreference.NvidiaCuda
            : TranscriptionAccelerationPreference.Cpu;
    }

    private (bool, string) DefaultCudaRuntimePreflight()
    {
        if (_commands is { HasCudaGpu: false })
        {
            return (false, "No NVIDIA GPU/driver detected.");
        }

        var ok = SystemCommandAvailabilityService.TryPreloadCuda12RuntimeLibraries(out var message);
        return (ok, message);
    }

    private async Task DownloadAndLoadModelCoreAsync(
        string modelId,
        CancellationToken cancellationToken
    )
    {
        if (!IsPluginModel(modelId))
        {
            throw new ArgumentException($"Unknown model: {modelId}");
        }

        var (pluginId, pluginModelId) = ParsePluginModelId(modelId);
        var plugin =
            PluginManager.TranscriptionEngines.FirstOrDefault(e => e.GetTranscriptionSelectionId() == pluginId)
            ?? throw new ArgumentException($"Unknown plugin: {pluginId}");

        // A downloaded model's slot may be held for minutes by a download of its GPU files.
        if (plugin.SupportsModelDownload && !plugin.IsModelDownloaded(pluginModelId))
        {
            // Records its own end state; see RunDownloadAsync.
            await RunModelDownloadAsync(plugin, modelId, pluginModelId, clearStatusWhenDone: false, cancellationToken);
        }

        try
        {
            await LoadModelCoreAsync(modelId, cancellationToken);
        }
        catch (ModelDownloadCanceledException)
        {
            // The canceled download already recorded its end state.
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Caller-requested cancellation: drop this operation's transient entry so
            // GetStatus re-derives from the artifact state.
            ClearStatus(modelId);
            throw;
        }
        catch (Exception ex)
        {
            // Includes an OperationCanceledException whose caller token is NOT requested:
            // per the SDK cancellation-origin contract that is a dependency fault (e.g. a
            // stalled third-party download surfacing as a bare TaskCanceledException) and
            // must record Failed, never clear to an implied Ready.
            SetStatus(modelId, ModelStatus.Failed(ex.Message));
            throw;
        }
    }

    /// <summary>
    ///     Loads under <c>_modelLock</c> while holding the model's slot, so no download or delete of its
    ///     files runs meanwhile. Gives the lock up while another operation holds the slot, because a
    ///     download of GPU files can take minutes.
    /// </summary>
    private async Task LoadModelCoreAsync(string modelId, CancellationToken cancellationToken)
    {
        TaskCompletionSource<ModelFileOperationOutcome> slot;
        while (!TryBeginLoad(modelId, out slot))
        {
            _modelLock.Release();
            try
            {
                await WaitForFileOperationAsync(modelId, cancellationToken);
            }
            finally
            {
                // Never canceled: the caller releases the lock it took.
                await _modelLock.WaitAsync(CancellationToken.None);
            }
        }

        try
        {
            await LoadModelFilesAsync(modelId, cancellationToken);
        }
        finally
        {
            EndFileOperation(modelId, slot, ModelFileOperationOutcome.Ended);
        }
    }

    private async Task LoadModelFilesAsync(string modelId, CancellationToken cancellationToken)
    {
        if (!IsPluginModel(modelId))
        {
            throw new ArgumentException($"Unknown model: {modelId}");
        }

        var (pluginId, pluginModelId) = ParsePluginModelId(modelId);
        var plugin =
            PluginManager.TranscriptionEngines.FirstOrDefault(e => e.GetTranscriptionSelectionId() == pluginId)
            ?? throw new ArgumentException($"Unknown plugin: {pluginId}");

        if (plugin is { IsConfigured: false, SupportsModelDownload: false })
        {
            throw new InvalidOperationException(NotConfiguredMessage(plugin));
        }

        CancelAutoUnload();
        // The old activation has already been torn down. A canceled load on the
        // replacement must release its own provisional worker, even for the same id.
        if (_loadedModels.TryGetValue(pluginId, out var previous) && !previous.OwnedBy(plugin))
        {
            ForgetModel(pluginId, previous);
        }

        var loading = new LoadedModel(modelId, plugin);
        var provisional = false;
        // The generation gates this load's progress callbacks; see _statusGate.
        var generation = SetStatus(modelId, ModelStatus.LoadingModel);
        try
        {
            var requestedPreference = GetAccelerationPreference(
                _settings.Current.LocalModelAcceleration
            );
            var pluginSupportsCuda = plugin.SupportedAccelerationBackends.Contains(
                TranscriptionAccelerationBackend.NvidiaCuda
            );

            // CPU-only plugins (those that don't list NvidiaCuda) handle a CUDA
            // preference internally by falling back to CPU, so the preflight hard-error
            // path is irrelevant and would break valid CPU loads on CUDA-less hosts.
            // Always resolve Auto → Cpu locally so plugins never receive the unresolved
            // Auto sentinel (SDK contract).
            TranscriptionAccelerationPreference resolvedPreference;
            if (pluginSupportsCuda)
            {
                resolvedPreference = ResolveAutoPreference(
                    requestedPreference,
                    () => CudaRuntimePreflight().Success
                );
            }
            else
            {
                resolvedPreference =
                    requestedPreference == TranscriptionAccelerationPreference.Auto
                        ? TranscriptionAccelerationPreference.Cpu
                        : requestedPreference;
            }

            if (
                pluginSupportsCuda
                && resolvedPreference == TranscriptionAccelerationPreference.NvidiaCuda
            )
            {
                if (plugin.ProvisionsCudaRuntimeOnDemand)
                {
                    // This plugin downloads + preloads its own CUDA runtime during the
                    // load and falls back to CPU itself (reporting via AccelerationStatus)
                    // if that fails, so a missing *system* CUDA install is not fatal —
                    // skipping the host preflight is what lets on-demand provisioning run
                    // on a driver-only host. Still hard-fail when there's no NVIDIA GPU at
                    // all, so we don't kick off a multi-hundred-MB runtime download with
                    // nothing to run it on. (_commands is null only in unit tests, where
                    // the absence of a known-missing GPU lets the provisioning path run.)
                    if (_commands is { HasCudaGpu: false })
                    {
                        throw new InvalidOperationException("No NVIDIA GPU/driver detected.");
                    }
                }
                else
                {
                    // Plugins that rely on a host-provided CUDA runtime keep the hard-error
                    // path so broken CUDA is visible. Auto would have resolved to Cpu above;
                    // this branch is for explicit requests (or the pathological
                    // double-preflight-inconsistency case).
                    var (ok, message) = CudaRuntimePreflight();
                    if (!ok)
                    {
                        throw new InvalidOperationException(message);
                    }
                }
            }

            plugin.SetAccelerationPreference(resolvedPreference);

            if (plugin.SupportsModelDownload)
            {
                var failure = _accelerationDownloadFailures.GetValueOrDefault(modelId);
                var canceled = IsAccelerationDownloadCanceled(modelId, resolvedPreference);
                var reason = canceled ? Localization.Loc.Instance["Dictation.ModelCardStateGpuCanceled"]
                    : failure?.Preference == resolvedPreference ? failure.Reason
                    : null;
                if (reason is not null && !plugin.NeedsAccelerationDownload(pluginModelId, resolvedPreference))
                {
                    // The files arrived another way, such as with another model.
                    reason = null;
                    RememberCanceledAccelerationDownload(modelId, resolvedPreference, canceled: false);
                }

                plugin.SetAccelerationDownloadFailure(reason);

                // An engine that doesn't implement NeedsAccelerationDownload may still download a
                // multi-hundred-MB GPU runtime during the load. Surface that as DownloadingModel so the
                // UI shows a real progress bar instead of the static LoadingModel spinner
                // set above; when provisioning finishes (or none is needed) the plugin
                // reports 1.0 and we drop back to LoadingModel for the native init.
                var loadProgress = new Progress<double>(p =>
                    SetStatusFromProgress(
                        modelId,
                        generation,
                        p >= 1.0
                            ? ModelStatus.LoadingModel
                            : ModelStatus.DownloadingModel(p) with { IsAccelerationDownload = true }
                    )
                );
                // A cold load can start a worker even if it fails or cancellation wins
                // after native initialization. Never tear down an existing model on failure.
                provisional = _loadedModels.TryAdd(pluginId, loading);
                await plugin.LoadModelAsync(pluginModelId, loadProgress, cancellationToken);

                cancellationToken.ThrowIfCancellationRequested();
            }

            if (plugin.SelectedModelId != pluginModelId)
            {
                _engineSelectionChanges.AddOrUpdate(pluginId, 1, static (_, changes) => changes + 1);
            }

            plugin.SelectModel(pluginModelId);
            var engineSelection = plugin.SelectedModelId;
            // A settings save on another thread can change the selection between the two lines
            // above. Selecting again tells that apart from an engine that renames the model itself.
            if (engineSelection != pluginModelId)
            {
                plugin.SelectModel(pluginModelId);
                engineSelection = plugin.SelectedModelId;
            }

            // Only commit a switch after the new load and selection succeeded. A warm
            // lease pins the previous engine only until the user switches away.
            if (_activeModel is { } old)
            {
                if (!old.Local)
                {
                    _loadedModels.Remove(ParsePluginModelId(old.Id).PluginId);
                }
                else
                {
                    old.IdleSince ??= Stopwatch.GetTimestamp();
                }
            }

            _loadedModels[pluginId] = loading;
            provisional = false;
            _loadedEngineModel = new LoadedEngineModel(modelId, engineSelection);
            SetStatus(modelId, ModelStatus.Ready);
            _activeModel = loading;
            OnPropertyChanged(nameof(ActiveModelId));
            _activeModelAccelerationPreference = requestedPreference;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            ClearStatus(modelId);
            throw;
        }
        catch (Exception ex)
        {
            // Unrequested OperationCanceledException lands here deliberately — a
            // dependency fault must surface as Failed (cancellation-origin contract).
            SetStatus(modelId, ModelStatus.Failed(ex.Message));
            throw;
        }
        finally
        {
            if (provisional)
            {
                await UnloadModelCoreAsync(onlyModelId: modelId);
            }
        }
    }

    private async Task<bool> UnloadModelCoreAsync(string? onlyModelId = null, int? idleSeconds = null)
    {
        CancelAutoUnload();
        var success = true;
        foreach (var (engineId, model) in _loadedModels.ToArray())
        {
            if (onlyModelId is not null && onlyModelId != model.Id)
            {
                continue;
            }

            if (idleSeconds is { } seconds)
            {
                // Dispose and settings updates can run while the preceding native
                // teardown is awaiting completion, even though we hold _modelLock.
                lock (_timerGate)
                {
                    if (_disposed)
                    {
                        return success;
                    }
                }

                if (_settings.Current.ModelAutoUnloadSeconds != seconds)
                {
                    break;
                }

                if (model.IdleSince is not { } since || Stopwatch.GetElapsedTime(since).TotalSeconds < seconds)
                {
                    continue;
                }
            }

            // Keep _modelLock until native teardown completes. Failure retains the
            // entry for retry but must not strand any other idle worker.
            if (model.Local && GetTranscriptionPlugin(model.Id) is { } plugin && model.OwnedBy(plugin))
            {
                try
                {
                    await plugin.UnloadModelAsync();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"UnloadModelAsync failed: {ex.Message}");
                    model.IdleSince = Stopwatch.GetTimestamp();
                    success = false;
                    continue;
                }
            }

            ForgetModel(engineId, model);
        }

        ScheduleNextUnload();
        return success;
    }

    private void ForgetModel(string engineId, LoadedModel model)
    {
        _loadedModels.Remove(engineId);
        if (ReferenceEquals(model, _activeModel))
        {
            _activeModel = null;
            _activeModelAccelerationPreference = null;
            OnPropertyChanged(nameof(ActiveModelId));
        }

        ClearStatus(model.Id, onlyReady: true);
    }

    /// <summary>
    ///     Idle-timer unload. Checking the generation before taking <c>_modelLock</c> would not be
    ///     enough: a load or lease can win the lock in that gap, re-arm, and release — leaving this
    ///     already-validated callback to unload a model that was just loaded. Every re-arm happens
    ///     under <c>_modelLock</c>, so validating after acquiring it serializes check and unload.
    /// </summary>
    private async Task UnloadIfGenerationCurrentAsync(int generation, int idleSeconds)
    {
        await _modelLock.WaitAsync();
        try
        {
            lock (_timerGate)
            {
                if (_disposed || generation != _autoUnloadGeneration)
                {
                    return;
                }
            }

            await UnloadModelCoreAsync(idleSeconds: idleSeconds);
        }
        finally
        {
            _modelLock.Release();
        }
    }

    private void CancelAutoUnload()
    {
        lock (_timerGate)
        {
            CancelAutoUnloadLocked();
        }
    }

    private void CancelAutoUnloadLocked()
    {
        // Bump first: this retires any Elapsed callback already in flight from the timer
        // being torn down, whether or not a replacement is armed afterwards.
        _autoUnloadGeneration++;
        _autoUnloadTimer?.Stop();
        _autoUnloadTimer?.Dispose();
        _autoUnloadTimer = null;
    }

    private async Task DeleteModelCoreAsync(string modelId, CancellationToken cancellationToken)
    {
        if (!await TryDeleteModelCoreAsync(modelId, cancellationToken))
        {
            throw new InvalidOperationException("The model is downloading. Cancel the download first.");
        }
    }

    /// <summary>Deletes the model's files, or returns false when a download of them holds the slot.</summary>
    private async Task<bool> TryDeleteModelCoreAsync(string modelId, CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource<ModelFileOperationOutcome>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        if (!TryBeginFileOperation(modelId, new ModelFileOperation(null, completion.Task), out _))
        {
            return false;
        }

        try
        {
            await DeleteModelFilesAsync(modelId, cancellationToken);
            return true;
        }
        finally
        {
            EndFileOperation(modelId, completion, ModelFileOperationOutcome.Ended);
        }
    }

    private async Task DeleteModelFilesAsync(string modelId, CancellationToken cancellationToken)
    {
        if (_loadedModels.Values.Any(model => model.Id == modelId)
            && !await UnloadModelCoreAsync(onlyModelId: modelId))
        {
            throw new InvalidOperationException("The model could not be unloaded before deleting its files.");
        }

        if (IsPluginModel(modelId))
        {
            var (pluginId, pluginModelId) = ParsePluginModelId(modelId);
            var plugin = PluginManager.TranscriptionEngines.FirstOrDefault(e =>
                e.GetTranscriptionSelectionId() == pluginId
            );

            if (plugin is { SupportsModelDownload: true })
            {
                await plugin.DeleteModelAsync(pluginModelId, cancellationToken);
            }
        }

        SetStatus(modelId, ModelStatus.NotDownloaded);
    }

    private async Task<bool> EnsureModelLoadedCoreAsync(
        string? modelId,
        CancellationToken cancellationToken
    )
    {
        var targetModelId = modelId ?? _settings.Current.SelectedModelId;
        if (string.IsNullOrWhiteSpace(targetModelId))
        {
            return false;
        }

        var targetPreference = GetAccelerationPreference(
            _settings.Current.LocalModelAcceleration
        );

        if (
            ActiveModelId == targetModelId
            && _activeModelAccelerationPreference == targetPreference
            && ActiveEngineSelectionIsCurrent
        )
        {
            CancelAutoUnload();
            return true;
        }

        if (!IsDownloaded(targetModelId))
        {
            await DownloadAndLoadModelCoreAsync(targetModelId, cancellationToken);
        }
        else
        {
            await LoadModelCoreAsync(targetModelId, cancellationToken);
        }

        return true;
    }

    /// <summary>
    ///     Authoritative status write from an operation flow (serialized under <c>_modelLock</c>,
    ///     or per model for downloads). Advances the model's progress generation so every progress
    ///     callback for it still in flight from before this transition becomes a no-op; returns
    ///     the new generation for a progress scope opened by this write to capture.
    /// </summary>
    private long SetStatus(string modelId, ModelStatus status)
    {
        long generation;
        lock (_statusGate)
        {
            generation = ++_statusGeneration;
            _statusGenerations[modelId] = generation;
            _modelStatuses[modelId] = status;
        }

        OnPropertyChanged(nameof(GetStatus));
        return generation;
    }

    private void ClearStatus(string modelId, bool onlyReady = false)
    {
        bool removed;
        lock (_statusGate)
        {
            // An idle engine can have a newer download or failed load on record.
            if (onlyReady && GetTrackedStatus(modelId)?.Type != ModelStatusType.Ready)
            {
                return;
            }

            // Advance even when there is no entry to remove: a straggling progress
            // callback must not re-insert a status after this terminal transition.
            _statusGenerations[modelId] = ++_statusGeneration;
            removed = _modelStatuses.TryRemove(modelId, out _);
        }

        if (removed)
        {
            OnPropertyChanged(nameof(GetStatus));
        }
    }

    /// <summary>
    ///     Status write from a progress callback: applies only while
    ///     <paramref name="generation" /> is still current, checked atomically with the
    ///     write so a straggler can never re-stick a status after its operation's terminal
    ///     transition. Internal as a test seam (the Progress&lt;T&gt; wrappers delegate here).
    /// </summary>
    internal void SetStatusFromProgress(string modelId, long generation, ModelStatus status)
    {
        lock (_statusGate)
        {
            if (_statusGenerations.GetValueOrDefault(modelId) != generation)
            {
                return;
            }

            _modelStatuses[modelId] = status;
        }

        OnPropertyChanged(nameof(GetStatus));
    }

    /// <summary>Test seam: the generation an open progress scope has captured.</summary>
    internal long CurrentStatusGeneration
    {
        get
        {
            lock (_statusGate)
            {
                return _statusGeneration;
            }
        }
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    private sealed record LoadedEngineModel(string ModelId, string? EngineModelId);

    /// <summary>
    ///     Exclusive lease over the transcription engine. While held, no other acquire or
    ///     model load/unload/delete can run. Dispose releases the lock (idempotent).
    /// </summary>
    public sealed class TranscriptionLease : IAsyncDisposable
    {
        private readonly SemaphoreSlim _modelLock;
        private readonly ModelManagerService _owner;
        private readonly bool _keepModelWarm;
        private int _released;

        internal TranscriptionLease(
            SemaphoreSlim modelLock,
            ITranscriptionEngineRole plugin,
            ModelManagerService owner,
            bool keepModelWarm
        )
        {
            _modelLock = modelLock;
            Plugin = plugin;
            _owner = owner;
            _keepModelWarm = keepModelWarm;
        }

        /// <summary>The plugin pinned for the lifetime of this lease.</summary>
        public ITranscriptionEngineRole Plugin { get; }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
            {
                return ValueTask.CompletedTask;
            }

            // Re-arm (unless the caller asked to keep the model warm) BEFORE releasing
            // _modelLock: the lock is still held here, so this is the last point at which
            // touching _autoUnloadTimer is guaranteed serialized against every other
            // load/unload/acquire path. Never let a caller thread touch the timer after
            // the lock is released. Release in finally so a scheduling failure can never
            // strand the lock and deadlock every subsequent load/unload/acquire.
            try
            {
                _owner.ScheduleAutoUnload(_keepModelWarm);
            }
            finally
            {
                _modelLock.Release();
            }

            return ValueTask.CompletedTask;
        }
    }
}

internal sealed class NoOpTranscriptionEngine : ITranscriptionEngine
{
    public static readonly NoOpTranscriptionEngine Instance = new();

    public bool IsModelLoaded => false;

    public Task LoadModelAsync(string modelPath, CancellationToken cancellationToken = default)
    {
        return Task.CompletedTask;
    }

    public void UnloadModel() { }

    public Task<TranscriptionResult> TranscribeAsync(
        float[] audioSamples,
        string? language = null,
        TranscriptionTask task = TranscriptionTask.Transcribe,
        CancellationToken cancellationToken = default
    )
    {
        return Task.FromResult(new TranscriptionResult { Text = string.Empty });
    }
}

internal sealed class PluginTranscriptionEngineAdapter : ITranscriptionEngine
{
    private readonly ITranscriptionEngineRole _plugin;

    public PluginTranscriptionEngineAdapter(ITranscriptionEngineRole plugin)
    {
        _plugin = plugin;
    }

    public bool IsModelLoaded => _plugin is { IsConfigured: true, SelectedModelId: not null };

    public Task LoadModelAsync(string modelPath, CancellationToken cancellationToken = default)
    {
        return Task.CompletedTask;
    }

    public void UnloadModel() { }

    public async Task<TranscriptionResult> TranscribeAsync(
        float[] audioSamples,
        string? language = null,
        TranscriptionTask task = TranscriptionTask.Transcribe,
        CancellationToken cancellationToken = default
    )
    {
        var wavBytes = WavEncoder.Encode(audioSamples);
        var translate = task == TranscriptionTask.Translate;
        var languageSelection = LanguageSelectionResolver.Resolve(language);
        var result = await _plugin.TranscribeAsync(
            wavBytes,
            languageSelection,
            translate,
            null,
            cancellationToken
        );
        return new TranscriptionResult
        {
            Text = result.Text,
            DetectedLanguage = result.DetectedLanguage,
            Duration = result.DurationSeconds,
            NoSpeechProbability = result.NoSpeechProbability,
        };
    }
}
