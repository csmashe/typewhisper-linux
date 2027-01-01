using System.Diagnostics;
using TypeWhisper.Core;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services.Plugins.TranscriptionWorkers;
using TypeWhisper.Linux.Services.Telemetry;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Linux.Services.Plugins;

/// <summary>Safe outcomes for settings UI. Plugin exception text can contain secrets.</summary>
public enum PluginToggleResult
{
    Success,
    Failed,
    Network,
    Timeout,
    FileAccess,
    NotSaved,
    /// <summary>Not carried out, because the user switched again or the app is quitting.</summary>
    Superseded,
}

/// <summary>
///     Central plugin registry and lifecycle manager. Discovers plugins, maintains
///     enabled/disabled state, and provides typed capability indices for LLM providers,
///     transcription engines, and post-processors.
/// </summary>
public sealed class PluginManager : IDisposable
{
    internal const string CtcPluginId = "com.typewhisper.parakeet-ctc";
    private static readonly TimeSpan s_defaultPluginShutdownTimeout = TimeSpan.FromSeconds(5);

    // After a hung plugin spends the shared budget, later plugins still get this long, so a
    // well-behaved one isn't unloaded mid-shutdown.
    private static readonly TimeSpan s_minimumPluginShutdownGrace = TimeSpan.FromMilliseconds(250);

    private readonly HashSet<string> _activatedPlugins = [];
    // A successful deactivation is visible to capability listeners before the
    // saved switch changes. Keep it distinct from a plugin that failed to start.
    private readonly HashSet<string> _deactivatedPlugins = [];
    // Plugins with switches that run or wait. Guarded by _lock.
    private readonly Dictionary<string, PluginSwitch> _switches = [];
    private readonly IActiveWindowService _activeWindow;

    private readonly List<LoadedPlugin> _allPlugins = [];
    private readonly Dictionary<string, PluginHostServices> _hostServices = [];
    private readonly IDiagnosticsReporter? _diagnostics;
    private readonly PluginLoader _loader;
    private readonly Lock _lock = new();
    private readonly IProfileService _profiles;
    private readonly string[] _searchDirectories;
    private readonly ISettingsService _settings;
    private readonly TimeSpan _pluginShutdownTimeout;
    private readonly IErrorLogService? _errorLog;
    private readonly TaskCompletionSource _initialization = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private readonly string _secretProtectionKeyFilePath;
    private readonly IProcessRunner _processRunner;
    private readonly TranscriptionIsolation? _transcriptionIsolation;

    // Worker adapters per plugin activation, keyed by the in-process engine they present.
    // Guarded by _lock.
    private readonly Dictionary<string, Dictionary<ITranscriptionEngineRole, IsolatedTranscriptionEngine>>
        _isolatedEngines = [];

    private List<IActionPlugin> _actionPlugins = [];

    // Debounce guard for on-demand model re-polls (triggered when a dropdown opens).
    private bool _isRefreshingModels;
    private DateTime _lastModelRefresh = DateTime.MinValue;
    private volatile bool _startupPassActive;
    private volatile bool _quitting;

    private List<ILlmProviderRole> _llmProviders = [];
    private List<IPostProcessorPlugin> _postProcessors = [];
    private List<ITranscriptionEngineRole> _transcriptionEngines = [];
    private List<ITtsProviderPlugin> _ttsProviders = [];
    private List<IAudioDiarizationProvider> _diarizationProviders = [];
    private List<IVocabularyRescorerPlugin> _vocabularyRescorers = [];

    public PluginManager(
        PluginLoader loader,
        PluginEventBus eventBus,
        IActiveWindowService activeWindow,
        IProfileService profiles,
        ISettingsService settings,
        IErrorLogService? errorLog = null,
        IProcessRunner? processRunner = null,
        IDiagnosticsReporter? diagnostics = null
    )
        : this(
            loader,
            eventBus,
            activeWindow,
            profiles,
            settings,
            [TypeWhisperEnvironment.PluginsPath],
            errorLog,
            processRunner: processRunner,
            diagnostics: diagnostics,
            transcriptionIsolation: TranscriptionIsolation.CreateDefault()
        )
    {
    }

    internal PluginManager(
        PluginLoader loader,
        PluginEventBus eventBus,
        IActiveWindowService activeWindow,
        IProfileService profiles,
        ISettingsService settings,
        IEnumerable<string> searchDirectories,
        IErrorLogService? errorLog = null,
        TimeSpan? pluginShutdownTimeout = null,
        string? secretProtectionKeyFilePath = null,
        IProcessRunner? processRunner = null,
        IDiagnosticsReporter? diagnostics = null,
        TranscriptionIsolation? transcriptionIsolation = null
    )
    {
        _diagnostics = diagnostics;
        _transcriptionIsolation = transcriptionIsolation;
        _loader = loader;
        EventBus = eventBus;
        _activeWindow = activeWindow;
        _profiles = profiles;
        _settings = settings;
        _searchDirectories = searchDirectories.ToArray();
        _errorLog = errorLog;
        _processRunner = processRunner ?? new ProcessRunner();
        _secretProtectionKeyFilePath = secretProtectionKeyFilePath
            ?? Path.Join(
                Directory.GetParent(
                    Path.TrimEndingDirectorySeparator(
                        Path.GetFullPath(_loader.PluginDataRoot)
                    )
                )?.FullName
                    ?? TypeWhisperEnvironment.BasePath,
                "secret-protection.key"
            );
        _pluginShutdownTimeout =
            pluginShutdownTimeout ?? s_defaultPluginShutdownTimeout;
        if (_pluginShutdownTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(pluginShutdownTimeout),
                "The plugin shutdown timeout must be greater than zero."
            );
        }
    }

    public IReadOnlyList<LoadedPlugin> AllPlugins
    {
        get
        {
            lock (_lock)
            {
                return [.. _allPlugins];
            }
        }
    }

    internal InactiveLlmProvider? FindInactiveLlmProvider(string selectionId) =>
        InactiveLlmProvider.Find(this, selectionId, _loader.PluginDataRoot);

    internal bool IsSwitchedOff(LoadedPlugin plugin)
    {
        var id = plugin.Manifest.Id;
        var requested = _settings.Current.PluginEnabledState.GetValueOrDefault(id, IsEnabledByDefault(plugin));
        lock (_lock)
        {
            return !IsEnabledOrActivating(id) && (!requested || _deactivatedPlugins.Contains(id));
        }
    }

    public IReadOnlyList<ILlmProviderRole> LlmProviders
    {
        get
        {
            lock (_lock)
            {
                return [.. _llmProviders];
            }
        }
    }

    public IReadOnlyList<ITranscriptionEngineRole> TranscriptionEngines
    {
        get
        {
            lock (_lock)
            {
                return [.. _transcriptionEngines];
            }
        }
    }

    public IReadOnlyList<IPostProcessorPlugin> PostProcessors
    {
        get
        {
            lock (_lock)
            {
                return [.. _postProcessors];
            }
        }
    }

    public IReadOnlyList<IActionPlugin> ActionPlugins
    {
        get
        {
            lock (_lock)
            {
                return [.. _actionPlugins];
            }
        }
    }

    public IReadOnlyList<ITtsProviderPlugin> TtsProviders
    {
        get
        {
            lock (_lock)
            {
                return [.. _ttsProviders];
            }
        }
    }

    public IReadOnlyList<IAudioDiarizationProvider> DiarizationProviders
    {
        get
        {
            lock (_lock)
            {
                return [.. _diarizationProviders];
            }
        }
    }

    public IReadOnlyList<PluginLoadFailure> LoadFailures => _loader.LastLoadFailures;

    public PluginEventBus EventBus { get; }

    /// <summary>Starts no more switches, and saves the ones that have not finished yet.</summary>
    internal void StopSwitching()
    {
        List<KeyValuePair<string, PluginSwitch>> unsaved;
        lock (_lock)
        {
            if (_quitting)
            {
                return;
            }

            _quitting = true;
            unsaved = [.. _switches.Where(entry => entry.Value.ByUser)];
        }

        foreach (var (pluginId, pluginSwitch) in unsaved)
        {
            PersistEnabledState(pluginId, pluginSwitch.On, pluginSwitch);
        }
    }

    public void Dispose()
    {
        StopSwitching();

        List<LoadedPlugin> plugins;
        HashSet<string> activated;
        Dictionary<string, (PluginSwitch Switch, Task Last)> switching;
        lock (_lock)
        {
            switching = _switches.ToDictionary(entry => entry.Key, entry => (entry.Value, (Task)entry.Value.Last));
            // Last, so that one that hangs leaves the others their time, and finishes during it if it can.
            plugins = [.. _allPlugins.OrderBy(p => switching.ContainsKey(p.Manifest.Id))];
            activated = [.. _activatedPlugins];
        }

        // One budget for the whole pass: a per-plugin timeout multiplies by the plugin count.
        var shutdownBudget = Stopwatch.StartNew();

        foreach (var plugin in plugins)
        {
            var remaining = _pluginShutdownTimeout - shutdownBudget.Elapsed;
            if (remaining < s_minimumPluginShutdownGrace)
            {
                remaining = s_minimumPluginShutdownGrace;
            }

            // Dispose is synchronous and can't be canceled. A hostile plugin can strand this
            // worker past the deadline; bounded shutdown accepts that leaked thread.
            var shutdownTask = Task.Factory.StartNew(
                () => ShutdownPlugin(
                    plugin,
                    activated.Contains(plugin.Manifest.Id),
                    switching.TryGetValue(plugin.Manifest.Id, out var running) ? running : null,
                    remaining
                ),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default
            );

            AwaitPluginShutdown(shutdownTask, plugin.Manifest.Id, remaining);

            try
            {
                plugin.LoadContext.Unload();
            }
            catch (Exception ex)
            {
                Trace.WriteLine(
                    $"[PluginManager] Error unloading context for {plugin.Manifest.Id}: {ex.Message}"
                );
            }
        }

        lock (_lock)
        {
            _allPlugins.Clear();
            _hostServices.Clear();
            _activatedPlugins.Clear();
            _isolatedEngines.Clear();
            _llmProviders.Clear();
            _transcriptionEngines.Clear();
            _postProcessors.Clear();
            _actionPlugins.Clear();
            _ttsProviders.Clear();
            _diarizationProviders.Clear();
            _vocabularyRescorers.Clear();
        }
    }

    private void AwaitPluginShutdown(Task shutdownTask, string pluginId, TimeSpan remaining)
    {
        var completedTask = Task.WhenAny(shutdownTask, Task.Delay(remaining))
            .GetAwaiter()
            .GetResult();

        if (completedTask != shutdownTask)
        {
            Trace.WriteLine(
                $"[PluginManager] Timed out shutting down plugin {pluginId} "
                    + $"after {remaining.TotalSeconds:0.###} seconds"
            );

            // The stranded worker still owns ShutdownPlugin's cleanup, so retire the
            // scope here too — otherwise the plugin's children outlive the host.
            RetirePluginProcesses(pluginId);
            ObserveLateShutdown(shutdownTask, pluginId);
            return;
        }

        try
        {
            shutdownTask.GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Trace.WriteLine(
                $"[PluginManager] Error shutting down plugin {pluginId}: {ex.Message}"
            );
        }
    }

    private void ShutdownPlugin(
        LoadedPlugin plugin,
        bool deactivate,
        (PluginSwitch Switch, Task Last)? switching,
        TimeSpan limit
    )
    {
        if (switching is var (pluginSwitch, last))
        {
            // An active plugin is being switched off. One still switching on is disposed just
            // before the limit, since nothing else stops its work.
            var wait = deactivate ? limit : limit - s_minimumPluginShutdownGrace / 2;
            if (Task.WhenAny(last, Task.Delay(wait)).GetAwaiter().GetResult() == last)
            {
                // A plugin that failed to switch off is not asked a second time.
                deactivate = IsEnabled(plugin.Manifest.Id) && !pluginSwitch.TurningOff;
            }
            else if (deactivate)
            {
                RetirePluginProcesses(plugin.Manifest.Id);
                ObserveLateDeactivationThenDispose(last, plugin);
                return;
            }
            else
            {
                lock (_lock)
                {
                    deactivate = _activatedPlugins.Contains(plugin.Manifest.Id);
                    if (!deactivate)
                    {
                        // Tells the activation, if it still finishes, that it came too late.
                        _allPlugins.Remove(plugin);
                    }
                }
            }
        }

        try
        {
            if (deactivate)
            {
                // Bounded: retiring the plugin's processes below ends a worker that did not stop.
                if (!ReleaseIsolatedEnginesAsync(plugin.Manifest.Id).Wait(_pluginShutdownTimeout))
                {
                    Trace.WriteLine(
                        $"[PluginManager] Timed out stopping transcription workers of {plugin.Manifest.Id}"
                    );
                }

                try
                {
                    var deactivationTask = plugin.Instance.DeactivateAsync();
                    var completedTask = Task.WhenAny(
                            deactivationTask,
                            Task.Delay(_pluginShutdownTimeout)
                        )
                        .GetAwaiter()
                        .GetResult();

                    if (completedTask == deactivationTask)
                    {
                        deactivationTask.GetAwaiter().GetResult();
                    }
                    else
                    {
                        Trace.WriteLine(
                            $"[PluginManager] Timed out deactivating plugin {plugin.Manifest.Id} "
                                + $"after {_pluginShutdownTimeout.TotalSeconds:0.###} seconds"
                        );

                        // Ordering guarantee: deactivate and dispose never run concurrently for the
                        // same plugin. Disposing now would race the still-running deactivation, so
                        // Dispose is deferred to a continuation that fires once it completes —
                        // forfeited entirely if it never does, acceptable since the host is exiting.
                        ObserveLateDeactivationThenDispose(deactivationTask, plugin);
                        return;
                    }
                }
                catch (Exception ex)
                {
                    Trace.WriteLine(
                        $"[PluginManager] Error deactivating plugin {plugin.Manifest.Id}: {ex.Message}"
                    );
                }
            }
        }
        finally
        {
            RetirePluginProcesses(plugin.Manifest.Id);
        }

        try
        {
            plugin.Instance.Dispose();
        }
        catch (Exception ex)
        {
            Trace.WriteLine(
                $"[PluginManager] Error disposing plugin {plugin.Manifest.Id}: {ex.Message}"
            );
        }
    }

    private static void ObserveLateDeactivationThenDispose(Task deactivationTask, LoadedPlugin plugin)
    {
        var pluginId = plugin.Manifest.Id;
        _ = deactivationTask.ContinueWith(
            completedTask =>
            {
                if (completedTask.IsFaulted)
                {
                    Trace.WriteLine(
                        $"[PluginManager] Deactivation for plugin {pluginId} faulted after timeout: "
                            + completedTask.Exception!.GetBaseException().Message
                    );
                }
                else if (completedTask.IsCanceled)
                {
                    Trace.WriteLine(
                        $"[PluginManager] Deactivation for plugin {pluginId} was canceled after timeout"
                    );
                }
                else
                {
                    Trace.WriteLine(
                        $"[PluginManager] Deactivation for plugin {pluginId} completed after timeout"
                    );
                }

                try
                {
                    plugin.Instance.Dispose();
                }
                catch (Exception ex)
                {
                    Trace.WriteLine(
                        $"[PluginManager] Error disposing plugin {pluginId}: {ex.Message}"
                    );
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
    }

    private static void ObserveLateShutdown(Task shutdownTask, string pluginId)
    {
        _ = shutdownTask.ContinueWith(
            completedTask =>
            {
                if (completedTask.IsFaulted)
                {
                    Trace.WriteLine(
                        $"[PluginManager] Shutdown for plugin {pluginId} faulted after timeout: "
                            + completedTask.Exception!.GetBaseException().Message
                    );
                }
                else
                {
                    Trace.WriteLine(
                        $"[PluginManager] Shutdown for plugin {pluginId} completed after timeout"
                    );
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
    }

    public IReadOnlyList<T> GetPlugins<T>()
        where T : class
    {
        lock (_lock)
        {
            return _allPlugins
                .Where(p => _activatedPlugins.Contains(p.Manifest.Id) && p.Instance is T)
                .Select(p => (T)p.Instance)
                .ToList();
        }
    }

    /// <summary>Completes once <see cref="InitializeAsync" /> has finished, whether or not it failed.</summary>
    public Task Initialization => _initialization.Task;

    public async Task InitializeAsync()
    {
        try
        {
            await InitializeCoreAsync();
        }
        finally
        {
            _initialization.TrySetResult();
        }
    }

    // Test seam: replaces assembly discovery with seeded plugins.
    internal Func<List<LoadedPlugin>>? DiscoverPlugins { get; init; }

    private async Task InitializeCoreAsync()
    {
        // Assembly loads, plugin constructors and activations froze the UI for ~300 ms.
        await Task.Run(RunStartupPassAsync);
        // Back on the caller's thread: this can write settings, whose listeners may touch the UI.
        await MigrateApiKeysAsync();
    }

    private async Task RunStartupPassAsync()
    {
        var discovered = DiscoverPlugins?.Invoke() ?? _loader.DiscoverAndLoad(_searchDirectories);

        lock (_lock)
        {
            _allPlugins.Clear();
            _allPlugins.AddRange(discovered);
        }

        Trace.WriteLine($"[PluginManager] Discovered {discovered.Count} plugin(s)");

        // Surface plugins that were present but couldn't be loaded (bad manifest, missing
        // assembly, constructor threw) — otherwise they silently disappear from the UI.
        foreach (var failure in _loader.LastLoadFailures)
        {
            _errorLog?.AddEntry(
                $"Plugin failed to load from '{failure.PluginDirectory}': {failure.Message}",
                ErrorCategory.Plugin
            );
        }

        _startupPassActive = true;
        try
        {
            foreach (var plugin in discovered)
            {
                // Read per plugin: the UI stays live during the pass, so the user can toggle one.
                // Honor saved choice; otherwise default-enable plugins whose metadata
                // marks them local-only.
                var isEnabled = _settings.Current.PluginEnabledState.TryGetValue(plugin.Manifest.Id, out var state)
                    ? state
                    : IsEnabledByDefault(plugin);

                if (isEnabled)
                {
                    await ActivateAtStartupAsync(plugin.Manifest.Id);
                }
            }
        }
        finally
        {
            // Cleared before the rebuild, so a later notification rebuilds on its own.
            _startupPassActive = false;
        }

        RebuildCapabilityIndices();
    }

    // The saved switch can still be off while an explicit Enable is in flight.
    // Keep IsEnabled limited to completed activations for capability consumers.
    internal bool IsEnabledOrActivating(string pluginId)
    {
        lock (_lock)
        {
            return _activatedPlugins.Contains(pluginId)
                || _switches.TryGetValue(pluginId, out var pluginSwitch) && pluginSwitch.On;
        }
    }

    private async Task ActivateAtStartupAsync(string pluginId)
    {
        Task activation;
        lock (_lock)
        {
            if (!_switches.TryGetValue(pluginId, out var pluginSwitch))
            {
                activation = QueueSwitch(pluginId, true, byUser: false, async _ =>
                    // The user may have switched it off since the pass read the setting.
                    GetPlugin(pluginId) is { } plugin && !IsEnabled(pluginId)
                        && _settings.Current.PluginEnabledState.GetValueOrDefault(pluginId, IsEnabledByDefault(plugin))
                        ? await ActivatePluginAsync(plugin, atStartup: true)
                        : PluginToggleResult.Success);
            }
            else if (pluginSwitch.On && !_activatedPlugins.Contains(pluginId))
            {
                activation = pluginSwitch.Last;
            }
            else
            {
                return;
            }
        }

        await activation.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    private sealed class PluginSwitch
    {
        public Task<PluginToggleResult> Last { get; set; } = Task.FromResult(PluginToggleResult.Success);
        public int Unfinished { get; set; }
        public int Request { get; set; }
        public bool ByUser { get; set; }

        // What the last request wants. Volatile: saving reads it without _lock.
        public volatile bool On;

        // Whether the switch that ran last was an "off".
        public volatile bool TurningOff;
    }

    // Runs the switches of one plugin one after another, without the caller's context: quitting
    // blocks the UI thread while it waits for them. A null state only waits for its turn.
    private Task<PluginToggleResult> QueueSwitch(
        string pluginId,
        bool? on,
        bool byUser,
        Func<PluginSwitch, Task<PluginToggleResult>> run
    )
    {
        lock (_lock)
        {
            if (_quitting)
            {
                return Task.FromResult(PluginToggleResult.Superseded);
            }

            if (!_switches.TryGetValue(pluginId, out var pluginSwitch))
            {
                _switches[pluginId] = pluginSwitch = new PluginSwitch();
            }

            pluginSwitch.Unfinished++;
            if (on is { } state)
            {
                pluginSwitch.Request++;
                pluginSwitch.On = state;
                pluginSwitch.ByUser = byUser;
            }

            var request = pluginSwitch.Request;
            var previous = pluginSwitch.Last;
            pluginSwitch.Last = Task.Run(RunInTurnAsync);
            return pluginSwitch.Last;

            async Task<PluginToggleResult> RunInTurnAsync()
            {
                await ((Task)previous).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                try
                {
                    lock (_lock)
                    {
                        if (_quitting || (on is not null && request != pluginSwitch.Request))
                        {
                            return PluginToggleResult.Superseded;
                        }
                    }

                    return await run(pluginSwitch);
                }
                finally
                {
                    lock (_lock)
                    {
                        // Quitting still needs to know how a switch ended.
                        if (--pluginSwitch.Unfinished == 0 && !_quitting)
                        {
                            _switches.Remove(pluginId);
                        }
                    }
                }
            }
        }
    }

    // The rebuild after the startup pass answers notifications raised during it.
    private void OnPluginCapabilitiesChanged()
    {
        if (_startupPassActive)
        {
            return;
        }

        RebuildCapabilityIndices();
    }

    internal static bool IsEnabledByDefault(LoadedPlugin plugin)
    {
        return plugin.Metadata.NetworkAccess == PluginNetworkAccess.Local;
    }

    public Task<PluginToggleResult> EnablePluginAsync(string pluginId) => SwitchPluginAsync(pluginId, true);

    public Task<PluginToggleResult> DisablePluginAsync(string pluginId) => SwitchPluginAsync(pluginId, false);

    // The last request decides the state that is reached and saved.
    private Task<PluginToggleResult> SwitchPluginAsync(string pluginId, bool on) =>
        GetPlugin(pluginId) is null
            ? Task.FromResult(PluginToggleResult.Failed)
            : QueueSwitch(pluginId, on, byUser: true, async pluginSwitch =>
            {
                if (GetPlugin(pluginId) is not { } plugin)
                    return PluginToggleResult.Failed;

                if (IsEnabled(pluginId) != on)
                {
                    pluginSwitch.TurningOff = !on;
                    var result = on ? await ActivatePluginAsync(plugin) : await DeactivatePluginAsync(plugin);
                    if (result != PluginToggleResult.Success)
                        return result;

                    RebuildCapabilityIndices();
                }

                return PersistEnabledState(pluginId, on, pluginSwitch);
            });

    public bool IsEnabled(string pluginId)
    {
        lock (_lock)
        {
            return _activatedPlugins.Contains(pluginId);
        }
    }

    public LoadedPlugin? GetPlugin(string pluginId)
    {
        lock (_lock)
        {
            return _allPlugins.FirstOrDefault(p => p.Manifest.Id == pluginId);
        }
    }

    private async Task UnloadPluginAsync(string pluginId)
    {
        LoadedPlugin? plugin;
        lock (_lock)
        {
            plugin = _allPlugins.FirstOrDefault(p => p.Manifest.Id == pluginId);
        }

        if (plugin is null)
        {
            return;
        }

        bool wasActivated;
        lock (_lock)
        {
            wasActivated = _activatedPlugins.Contains(pluginId);
        }

        if (wasActivated)
        {
            await DeactivatePluginAsync(plugin);
        }

        // Unload is authoritative even when a plugin's deactivation failed: release
        // host-owned process/session state before dropping the collectible context.
        // Adapters recreated after a failed deactivation would otherwise keep it alive.
        await ReleaseIsolatedEnginesAsync(pluginId);
        ForgetIsolatedEngines(pluginId);
        RetirePluginProcesses(pluginId);
        lock (_lock)
        {
            _hostServices.Remove(pluginId);
            _activatedPlugins.Remove(pluginId);
            _deactivatedPlugins.Remove(pluginId);
        }

        // Always unload even if Dispose throws — otherwise the collectible ALC stays rooted
        // and native deps aren't freed.
        try
        {
            plugin.Instance.Dispose();
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[PluginManager] Dispose failed for {pluginId}: {ex.Message}");
        }

        try
        {
            plugin.LoadContext.Unload();
        }
        catch (Exception ex)
        {
            Trace.WriteLine(
                $"[PluginManager] LoadContext.Unload failed for {pluginId}: {ex.Message}"
            );
        }

        lock (_lock)
        {
            _allPlugins.RemoveAll(p => p.Manifest.Id == pluginId);
        }

        RebuildCapabilityIndices();
    }

    public async Task<bool> LoadPluginFromDirectoryAsync(string pluginDirectory, bool activate)
    {
        var plugin = _loader.LoadPlugin(pluginDirectory);
        if (plugin is null)
        {
            Trace.WriteLine($"[PluginManager] Failed to load plugin from {pluginDirectory}");
            return false;
        }

        // Waits for a switch of the old plugin.
        var loaded = false;
        await QueueSwitch(plugin.Manifest.Id, null, byUser: false, async pluginSwitch =>
        {
            loaded = await ReplacePluginAsync(plugin, activate, pluginSwitch);
            return loaded ? PluginToggleResult.Success : PluginToggleResult.Failed;
        });
        return loaded;
    }

    private async Task<bool> ReplacePluginAsync(LoadedPlugin plugin, bool activate, PluginSwitch pluginSwitch)
    {
        // Unload any existing plugin with the same Id to avoid leaking host services or load context.
        bool hasExisting;
        lock (_lock)
        {
            hasExisting = _allPlugins.Any(p => p.Manifest.Id == plugin.Manifest.Id);
        }

        if (hasExisting)
        {
            await UnloadPluginAsync(plugin.Manifest.Id);
        }

        lock (_lock)
        {
            _allPlugins.Add(plugin);
        }

        if (activate)
        {
            if (await ActivatePluginAsync(plugin) != PluginToggleResult.Success)
            {
                await UnloadPluginAsync(plugin.Manifest.Id);
                return false;
            }

            PersistEnabledState(plugin.Manifest.Id, true, pluginSwitch);
        }

        RebuildCapabilityIndices();
        return true;
    }

    public IVocabularyRescorerPlugin? VocabularyRescorer
    {
        get
        {
            lock (_lock)
            {
                return _vocabularyRescorers.FirstOrDefault();
            }
        }
    }

    public ITtsProviderPlugin? GetTtsProvider(string providerId)
    {
        lock (_lock)
        {
            return _ttsProviders.FirstOrDefault(provider =>
                string.Equals(provider.ProviderId, providerId, StringComparison.OrdinalIgnoreCase)
            );
        }
    }

    /// <summary>
    ///     Re-polls activated <see cref="IModelCatalogProvider" /> plugins so newly added
    ///     models (e.g. a freshly pulled Ollama model) appear without the user hitting "Validate".
    ///     Uses the narrow model-catalog contract rather than <c>ValidateAsync</c>, which can have
    ///     heavy/irreversible side effects (e.g. downloading TTS assets). Call when a model dropdown opens.
    ///     Debounced and re-entrancy-guarded; each provider gets a 10 s timeout; failures are logged.
    /// </summary>
    public async Task RefreshProviderModelsAsync()
    {
        // Claim under the lock so concurrent callers don't both pass the guard.
        // The lock only guards this cheap check, not the awaits below.
        lock (_lock)
        {
            if (_isRefreshingModels)
            {
                return;
            }

            if (DateTime.UtcNow - _lastModelRefresh < TimeSpan.FromSeconds(2))
            {
                return;
            }

            _isRefreshingModels = true;
        }

        try
        {
            List<IModelCatalogProvider> providers;
            lock (_lock)
            {
                providers = _allPlugins
                    .Where(p => _activatedPlugins.Contains(p.Manifest.Id))
                    .Select(p => p.Instance)
                    // ReSharper disable once SuspiciousTypeConversion.Global -- plugin instances are loaded from external assemblies (AssemblyLoadContext) that implement this capability interface; the cross-assembly implementer is not visible in-solution.
                    .OfType<IModelCatalogProvider>()
                    .ToList();
            }

            foreach (var provider in providers)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try
                {
                    await provider.RefreshModelCatalogAsync(cts.Token);
                }
                catch (Exception ex)
                {
                    // Best effort — one failing provider must not block the rest.
                    Trace.WriteLine(
                        $"[PluginManager] Model-catalog refresh failed for "
                        + $"{provider.GetType().Name}: {ex.Message}"
                    );
                }
            }

            lock (_lock)
            {
                _lastModelRefresh = DateTime.UtcNow;
            }
        }
        finally
        {
            lock (_lock)
            {
                _isRefreshingModels = false;
            }
        }
    }

    /// <summary>
    ///     Raised when the active plugins or their capabilities change. This event may be raised
    ///     on any thread; UI subscribers are responsible for marshalling to the UI thread.
    /// </summary>
    public event EventHandler? PluginStateChanged;

    private async Task<PluginToggleResult> ActivatePluginAsync(LoadedPlugin plugin, bool atStartup = false)
    {
        PluginProcessSupervisorScope? processScope = null;
        try
        {
            processScope = new PluginProcessSupervisorScope(
                plugin.Manifest.Id,
                _processRunner
            );
            var hostServices = new PluginHostServices(
                plugin.Manifest.Id,
                plugin.PluginDirectory,
                _activeWindow,
                EventBus,
                _profiles,
                _settings,
                OnPluginCapabilitiesChanged,
                _errorLog,
                ResolveErrorCategory(plugin),
                plugin.Manifest.Name,
                _loader.PluginDataRoot,
                _secretProtectionKeyFilePath,
                processScope,
                new PcmPlaybackService(processScope),
                atStartup
            );

            await plugin.Instance.ActivateAsync(hostServices);

            lock (_lock)
            {
                // Quitting gave up on this activation and disposed the plugin.
                if (!_allPlugins.Contains(plugin))
                {
                    processScope.Retire();
                    return PluginToggleResult.Superseded;
                }

                _hostServices[plugin.Manifest.Id] = hostServices;
                _activatedPlugins.Add(plugin.Manifest.Id);
                _deactivatedPlugins.Remove(plugin.Manifest.Id);
            }

            Trace.WriteLine($"[PluginManager] Activated plugin: {plugin.Manifest.Id}");
            return PluginToggleResult.Success;
        }
        catch (Exception ex)
        {
            // The local scope, not hostServices.ProcessScope: this also covers a
            // PluginHostServices constructor that threw before it was assigned.
            processScope?.Retire();
            CapturePluginFailure(ex, "plugin.activate", plugin);
            return ReportToggleFailure(plugin, ex, enabling: true);
        }
    }

    private PluginToggleResult ReportToggleFailure(LoadedPlugin plugin, Exception exception, bool enabling)
    {
        // Report the failure category without copying arbitrary provider output to the log or card.
        var operation = enabling ? "activate" : "deactivate";
        var message = $"Plugin '{plugin.Manifest.Name}' failed to {operation} ({exception.GetType().Name}).";
        Trace.WriteLine($"[PluginManager] {message}");
        _errorLog?.AddEntry(message, ErrorCategory.Plugin);
        // Setup can wrap a network error in an IOException with context.
        var result = PluginToggleResult.Failed;
        for (var cause = exception; cause is not null; cause = cause.InnerException)
        {
            switch (cause)
            {
                case TimeoutException:
                    return PluginToggleResult.Timeout;
                // The CTC downloader wraps a truncated HTTP response in an
                // IOException. Other plugins may encounter EOF on local files.
                case EndOfStreamException when enabling && plugin.Manifest.Id == CtcPluginId:
                case HttpRequestException or System.Net.Sockets.SocketException:
                    return PluginToggleResult.Network;
                case IOException or UnauthorizedAccessException:
                    result = PluginToggleResult.FileAccess;
                    break;
            }
        }
        return result;
    }

    private void CapturePluginFailure(Exception exception, string operation, LoadedPlugin plugin)
    {
        if (exception is OperationCanceledException)
        {
            return;
        }

        try
        {
            _diagnostics?.CaptureException(exception, operation,
                new Dictionary<string, string> { ["plugin.id"] = plugin.Manifest.Id });
        }
        catch (Exception diagnosticError)
        {
            Trace.WriteLine($"[Telemetry] Plugin capture failed: {diagnosticError.GetType().Name}");
        }
    }

    // Same normalized categories as the UI (Transcription, then Llm, take priority).
    // Legacy manifests that normalized to Unknown fall back to the instance's
    // capability interfaces instead of the generic bucket.
    private static string ResolveErrorCategory(LoadedPlugin plugin)
    {
        if (plugin.Metadata.Categories.Contains(PluginCategory.Transcription))
        {
            return ErrorCategory.Transcription;
        }

        if (plugin.Metadata.Categories.Contains(PluginCategory.Llm))
        {
            return ErrorCategory.Prompt;
        }

        return plugin.Instance switch
        {
            ITranscriptionEnginePlugin => ErrorCategory.Transcription,
            ILlmProviderPlugin => ErrorCategory.Prompt,
            _ => ErrorCategory.Plugin,
        };
    }

    private async Task<PluginToggleResult> DeactivatePluginAsync(LoadedPlugin plugin)
    {
        PluginHostServices? hostServices;
        lock (_lock)
        {
            _hostServices.TryGetValue(plugin.Manifest.Id, out hostServices);
        }

        var deactivated = false;
        try
        {
            // Workers use this activation's services, so they end before the plugin does.
            await ReleaseIsolatedEnginesAsync(plugin.Manifest.Id);
            await plugin.Instance.DeactivateAsync();

            lock (_lock)
            {
                _hostServices.Remove(plugin.Manifest.Id);
                _activatedPlugins.Remove(plugin.Manifest.Id);
                _deactivatedPlugins.Add(plugin.Manifest.Id);
            }

            deactivated = true;
            Trace.WriteLine($"[PluginManager] Deactivated plugin: {plugin.Manifest.Id}");
            return PluginToggleResult.Success;
        }
        catch (Exception ex)
        {
            CapturePluginFailure(ex, "plugin.deactivate", plugin);
            // The plugin stays active; its released workers are replaced by new adapters.
            ForgetIsolatedEngines(plugin.Manifest.Id);
            RebuildCapabilityIndices();
            return ReportToggleFailure(plugin, ex, enabling: false);
        }
        finally
        {
            // Success drops the host-services entry, so unload can no longer reach this scope:
            // retire it here. A failed deactivation leaves the plugin registered and usable,
            // so its work is merely stopped.
            if (deactivated)
            {
                ForgetIsolatedEngines(plugin.Manifest.Id);
                hostServices?.ProcessScope?.Retire();
            }
            else
            {
                hostServices?.ProcessScope?.TerminateAll();
            }
        }
    }

    // Unload and host shutdown are terminal for the scope, so it is retired rather than
    // merely stopped: nothing the plugin starts from here on may survive it.
    private void RetirePluginProcesses(string pluginId)
    {
        PluginHostServices? hostServices;
        lock (_lock)
        {
            _hostServices.TryGetValue(pluginId, out hostServices);
        }

        hostServices?.ProcessScope?.Retire();
    }

    private void RebuildCapabilityIndices()
    {
        // Listeners may be gone, and nothing uses the plugins any more.
        if (_quitting)
        {
            return;
        }

        lock (_lock)
        {
            var activeLoaded = _allPlugins
                .Where(p => _activatedPlugins.Contains(p.Manifest.Id))
                .ToList();
            var activePlugins = activeLoaded.Select(p => p.Instance).ToList();

            // Fold in extra provider/engine roles contributed by a single plugin
            // (e.g. OpenAI-compatible profiles), then de-dup by selection ID so a
            // role and the plugin's own default never collide. GroupBy().First()
            // keeps the first occurrence — the plugin's primary role is enumerated
            // before its additional roles. Resolve and validate every effective ID
            // before grouping so one malformed external role cannot poison the rebuild.
            _llmProviders = ValidLlmProviders(
                    activePlugins
                        .OfType<ILlmProviderPlugin>()
                        .Concat(
                            activePlugins
                                // ReSharper disable once SuspiciousTypeConversion.Global -- plugin instances are loaded from external assemblies (AssemblyLoadContext) that implement this capability interface; the cross-assembly implementer is not visible in-solution.
                                .OfType<IAdditionalLlmProvidersProvider>()
                                .SelectMany(SafeAdditionalLlmProviders)
                        )
                )
                .GroupBy(entry => entry.SelectionId, StringComparer.Ordinal)
                .Select(group => group.First().Provider)
                .ToList();
            _transcriptionEngines = ValidTranscriptionEngines(
                    activeLoaded
                        .Where(p => p.Instance is ITranscriptionEnginePlugin)
                        .Select(p => Isolate(p.Manifest.Id, p.PluginDirectory, (ITranscriptionEnginePlugin)p.Instance))
                        .Concat(
                            activeLoaded
                                // ReSharper disable once SuspiciousTypeConversion.Global -- plugin instances are loaded from external assemblies (AssemblyLoadContext) that implement this capability interface; the cross-assembly implementer is not visible in-solution.
                                .Where(p => p.Instance is IAdditionalTranscriptionEnginesProvider)
                                .SelectMany(p => SafeAdditionalTranscriptionEngines(
                                        (IAdditionalTranscriptionEnginesProvider)p.Instance
                                    )
                                    .Select(engine => Isolate(p.Manifest.Id, p.PluginDirectory, engine))
                                )
                        )
                )
                .GroupBy(entry => entry.SelectionId, StringComparer.Ordinal)
                .Select(group => group.First().Provider)
                .ToList();
            _postProcessors = activePlugins
                .OfType<IPostProcessorPlugin>()
                .OrderBy(p => p.Priority)
                .ToList();
            _actionPlugins = activePlugins.OfType<IActionPlugin>().ToList();
            _ttsProviders = activePlugins.OfType<ITtsProviderPlugin>().ToList();
            _diarizationProviders = activePlugins.OfType<IAudioDiarizationProvider>().ToList();
            _vocabularyRescorers = activePlugins.OfType<IVocabularyRescorerPlugin>().ToList();
        }

        // Raise outside _lock to avoid deadlock if a handler calls back into PluginManager.
        PluginStateChanged?.Invoke(this, EventArgs.Empty);
    }

    // Callers hold _lock. One adapter per engine and activation keeps the identity callers compare stable.
    private ITranscriptionEngineRole Isolate(string pluginId, string packageDirectory, ITranscriptionEngineRole engine)
    {
        if (_transcriptionIsolation is not { IsEnabled: true }
            || !_hostServices.TryGetValue(pluginId, out var services))
        {
            return engine;
        }

        if (!_isolatedEngines.TryGetValue(pluginId, out var isolated))
        {
            isolated = new Dictionary<ITranscriptionEngineRole, IsolatedTranscriptionEngine>(
                ReferenceEqualityComparer.Instance
            );
            _isolatedEngines[pluginId] = isolated;
        }

        if (isolated.TryGetValue(engine, out var existing))
        {
            return existing;
        }

        IsolatedTranscriptionEngine? created;
        try
        {
            created = _transcriptionIsolation.TryIsolate(
                engine,
                pluginId,
                packageDirectory,
                _loader.PluginDataRoot,
                services,
                services.SettingsFingerprint
            );
        }
        catch (Exception ex)
        {
            // An invalid selection id is reported once the engine is validated below.
            Trace.WriteLine($"[PluginManager] {pluginId} stays in process: {ex.Message}");
            return engine;
        }

        if (created is null)
        {
            return engine;
        }

        isolated[engine] = created;
        return created;
    }

    // Ends the plugin's workers. The adapters stay cached until ForgetIsolatedEngines, so a rebuild
    // meanwhile cannot bind new ones to the activation being torn down.
    private async Task ReleaseIsolatedEnginesAsync(string pluginId)
    {
        IsolatedTranscriptionEngine[] engines;
        lock (_lock)
        {
            if (!_isolatedEngines.TryGetValue(pluginId, out var isolated))
            {
                return;
            }

            engines = [.. isolated.Values];
        }

        foreach (var engine in engines)
        {
            try
            {
                await engine.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Trace.WriteLine($"[PluginManager] Stopping a transcription worker of {pluginId} failed: {ex.Message}");
            }
        }
    }

    private void ForgetIsolatedEngines(string pluginId)
    {
        lock (_lock)
        {
            _isolatedEngines.Remove(pluginId);
        }
    }

    private IEnumerable<(ILlmProviderRole Provider, string SelectionId)> ValidLlmProviders(
        IEnumerable<ILlmProviderRole> providers
    )
    {
        foreach (var provider in providers)
        {
            string selectionId;
            try
            {
                selectionId = provider.GetLlmSelectionId();
            }
            catch (Exception ex)
            {
                LogInvalidSelectionId(
                    "LLM provider",
                    provider,
                    ex,
                    ErrorCategory.Prompt
                );
                continue;
            }

            yield return (provider, selectionId);
        }
    }

    private IEnumerable<(
        ITranscriptionEngineRole Provider,
        string SelectionId
    )> ValidTranscriptionEngines(IEnumerable<ITranscriptionEngineRole> providers)
    {
        foreach (var provider in providers)
        {
            string selectionId;
            try
            {
                selectionId = provider.GetTranscriptionSelectionId();
            }
            catch (Exception ex)
            {
                LogInvalidSelectionId(
                    "transcription engine",
                    provider,
                    ex,
                    ErrorCategory.Transcription
                );
                continue;
            }

            yield return (provider, selectionId);
        }
    }

    private void LogInvalidSelectionId(
        string providerRole,
        object provider,
        Exception exception,
        string errorCategory
    )
    {
        var message =
            $"Skipping {providerRole} '{provider.GetType().Name}' because its effective "
            + $"selection ID is invalid: {exception.Message}";
        Trace.WriteLine($"[PluginManager] {message}");
        _errorLog?.AddEntry(message, errorCategory);
    }

    // A misbehaving third-party plugin must not be able to abort the whole
    // capability rebuild: materialize each provider's additional roles inside a
    // try/catch so a throwing getter (or one that throws mid-enumeration) just
    // contributes nothing and is logged. Grouping/dedup downstream is unchanged.
    private static IEnumerable<ILlmProviderRole> SafeAdditionalLlmProviders(
        IAdditionalLlmProvidersProvider provider
    )
    {
        try
        {
            // Drop null entries: the downstream GroupBy key selector calls an extension
            // method (GetLlmSelectionId) that dereferences the instance, so a null from a
            // misbehaving plugin would throw outside this try/catch and abort the rebuild.
            // ReSharper disable once ConditionalAccessQualifierIsNonNullableAccordingToAPIContract -- AdditionalLlmProviders comes from a third-party plugin whose nullable annotation may lie
            // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract -- defensive: a misbehaving plugin may yield null elements despite the non-null annotation
            return provider.AdditionalLlmProviders?.Where(p => p is not null).ToList() ?? [];
        }
        catch (Exception ex)
        {
            Trace.WriteLine(
                $"[PluginManager] Skipping additional LLM providers from {provider.GetType().Name}: {ex.Message}"
            );
            return [];
        }
    }

    private static List<ITranscriptionEngineRole> SafeAdditionalTranscriptionEngines(
        IAdditionalTranscriptionEnginesProvider provider
    )
    {
        try
        {
            // Drop null entries: the downstream GroupBy key selector calls an extension
            // method (GetTranscriptionSelectionId) that dereferences the instance, so a
            // null from a misbehaving plugin would throw outside this try/catch.
            // ReSharper disable once ConditionalAccessQualifierIsNonNullableAccordingToAPIContract -- AdditionalTranscriptionEngines comes from a third-party plugin whose nullable annotation may lie
            // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract -- defensive: a misbehaving plugin may yield null elements despite the non-null annotation
            return provider.AdditionalTranscriptionEngines?.Where(e => e is not null).ToList() ?? [];
        }
        catch (Exception ex)
        {
            Trace.WriteLine(
                $"[PluginManager] Skipping additional transcription engines from {provider.GetType().Name}: {ex.Message}"
            );
            return [];
        }
    }

    private PluginToggleResult PersistEnabledState(string pluginId, bool enabled, PluginSwitch pluginSwitch)
    {
        try
        {
            _settings.Update(current =>
                current with
                {
                    PluginEnabledState = new Dictionary<string, bool>(current.PluginEnabledState)
                    {
                        // When quitting, a switch that still waits must not be lost to an earlier one.
                        [pluginId] = _quitting && pluginSwitch.ByUser ? pluginSwitch.On : enabled,
                    },
                }
            );
            return PluginToggleResult.Success;
        }
        catch (Exception ex)
        {
            Trace.WriteLine(
                $"[PluginManager] Failed to persist enabled state for {pluginId}: {ex.Message}"
            );
            return PluginToggleResult.NotSaved;
        }
    }

    /// <summary>
    ///     One-shot migration for users upgrading from a build where Groq/OpenAI
    ///     keys were stored at the top level of AppSettings. New installs leave
    ///     those fields empty so this is effectively a no-op.
    /// </summary>
    private async Task MigrateApiKeysAsync()
    {
        var settings = _settings.Current;
        var migratedGroq = false;
        var migratedOpenAi = false;

        if (!string.IsNullOrEmpty(settings.GroqApiKey))
        {
            migratedGroq = await MigrateKeyToPluginAsync(
                "com.typewhisper.groq",
                "api-key",
                settings.GroqApiKey
            );
        }

        if (!string.IsNullOrEmpty(settings.OpenAiApiKey))
        {
            migratedOpenAi = await MigrateKeyToPluginAsync(
                "com.typewhisper.openai",
                "api-key",
                settings.OpenAiApiKey
            );
        }

        if (migratedGroq || migratedOpenAi)
        {
            _settings.Update(current =>
                current with
                {
                    GroqApiKey = migratedGroq && current.GroqApiKey == settings.GroqApiKey
                        ? ""
                        : current.GroqApiKey,
                    OpenAiApiKey = migratedOpenAi && current.OpenAiApiKey == settings.OpenAiApiKey
                        ? ""
                        : current.OpenAiApiKey,
                }
            );
        }
    }

    private async Task<bool> MigrateKeyToPluginAsync(
        string pluginId,
        string secretKey,
        string encryptedValue
    )
    {
        PluginHostServices? hostServices;
        lock (_lock)
        {
            _hostServices.TryGetValue(pluginId, out hostServices);
        }

        if (hostServices is null)
        {
            return false;
        }

        try
        {
            var decrypted = ApiKeyProtection.Decrypt(
                encryptedValue,
                _secretProtectionKeyFilePath
            );
            if (
                decrypted.Format is not (
                    SecretProtectionFormat.Current
                    or SecretProtectionFormat.LegacyGcm
                )
                || string.IsNullOrEmpty(decrypted.PlainText)
            )
            {
                return false;
            }

            await hostServices.StoreSecretAsync(secretKey, decrypted.PlainText);
            Trace.WriteLine($"[PluginManager] Migrated API key to plugin: {pluginId}");
            return true;
        }
        catch (Exception ex)
        {
            Trace.WriteLine(
                $"[PluginManager] Failed to migrate API key for {pluginId}: {ex.Message}"
            );
            _errorLog?.AddEntry(
                $"Failed to migrate API key for plugin '{pluginId}': {ex.Message}",
                ErrorCategory.Plugin
            );
            return false;
        }
    }
}
