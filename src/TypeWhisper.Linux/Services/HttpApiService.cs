using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TypeWhisper.Core;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Core.Services.HistorySearch;
using TypeWhisper.Linux.Services.ActiveWindow;
using TypeWhisper.Linux.Services.Ipc;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.Services.Vocabulary;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Linux.Services;

internal sealed class HttpApiRequestDispatcher : IDisposable
{
    private readonly Lock _admissionLock = new();
    private readonly Action<Exception> _reportException;
    private readonly Dictionary<HttpApiRequestGroup, SemaphoreSlim> _slots;
    private int _admittedHandlerCount;
    private bool _closed;
    private bool _slotsDisposed;
    private TaskCompletionSource? _handlersCompleted;

    public HttpApiRequestDispatcher(
        int workCapacity,
        Action<Exception>? reportException = null,
        int shortRequestCapacity = HttpApiService.MaxConcurrentShortRequests
    )
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(workCapacity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(shortRequestCapacity);
        _slots = Enum.GetValues<HttpApiRequestGroup>().ToDictionary(
            group => group,
            group =>
            {
                var capacity = group == HttpApiRequestGroup.Work ? workCapacity : shortRequestCapacity;
                return new SemaphoreSlim(capacity, capacity);
            }
        );
        _reportException = reportException ?? (ex =>
            Trace.WriteLine($"[HttpApiService] Dispatched request failed: {ex}"));
    }

    public HttpApiDispatchResult TryRun(Func<Task> handler) =>
        TryRun(HttpApiRequestGroup.Work, _ => handler());

    /// <summary>
    ///     Runs the handler if its group has a free slot. The handler may call the action it is given to
    ///     free the slot before it finishes; <see cref="DrainAsync" /> still waits for the handler.
    /// </summary>
    public HttpApiDispatchResult TryRun(HttpApiRequestGroup group, Func<Action, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var slots = _slots[group];
        lock (_admissionLock)
        {
            if (_closed)
            {
                return new HttpApiDispatchResult(HttpApiDispatchStatus.Closed, null);
            }

            if (!slots.Wait(0))
            {
                return new HttpApiDispatchResult(
                    HttpApiDispatchStatus.CapacityExceeded,
                    null
                );
            }

            if (_admittedHandlerCount++ == 0)
            {
                _handlersCompleted = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
            }
        }

        return new HttpApiDispatchResult(
            HttpApiDispatchStatus.Admitted,
            RunAsync(slots, handler)
        );
    }

    public void CloseAdmission()
    {
        lock (_admissionLock)
        {
            _closed = true;
        }
    }

    public async Task<bool> DrainAsync(TimeSpan timeout)
    {
        Task handlersCompleted;
        lock (_admissionLock)
        {
            if (_admittedHandlerCount == 0)
            {
                return true;
            }

            handlersCompleted = _handlersCompleted!.Task;
        }

        try
        {
            await handlersCompleted.WaitAsync(timeout).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        lock (_admissionLock)
        {
            _closed = true;
            if (_slotsDisposed)
            {
                return;
            }

            if (_admittedHandlerCount != 0)
            {
                Trace.WriteLine(
                    "[HttpApiService] Requests still in flight at dispose; leaving their slots undisposed."
                );
                return;
            }

            foreach (var slots in _slots.Values)
            {
                slots.Dispose();
            }

            _slotsDisposed = true;
        }
    }

    private async Task RunAsync(SemaphoreSlim slots, Func<Action, Task> handler)
    {
        var slotReleased = false;
        try
        {
            await handler(ReleaseSlot);
        }
        catch (Exception ex)
        {
            _reportException(ex);
        }
        finally
        {
            TaskCompletionSource? handlersCompleted = null;
            ReleaseSlot();
            lock (_admissionLock)
            {
                if (--_admittedHandlerCount == 0)
                {
                    handlersCompleted = _handlersCompleted;
                    _handlersCompleted = null;
                }
            }

            handlersCompleted?.TrySetResult();
        }

        return;

        void ReleaseSlot()
        {
            lock (_admissionLock)
            {
                if (slotReleased)
                {
                    return;
                }

                slotReleased = true;
                slots.Release();
            }
        }
    }
}

/// <summary>Requests with a concurrency limit of their own, so one kind cannot crowd out another.</summary>
internal enum HttpApiRequestGroup
{
    /// <summary>
    ///     Uploads, transcription, model and text work, every route that reads a JSON body, and anything
    ///     that is not in the route catalog.
    /// </summary>
    Work,

    /// <summary>Stopping dictation and the recorder. Nothing else may use up the slots a stop needs.</summary>
    Stop,

    /// <summary>Reads, starts and other short calls that take no request body.</summary>
    Short,

    /// <summary>The documentation and every request without a valid token.</summary>
    Public,
}

internal enum HttpApiDispatchStatus
{
    Admitted,
    CapacityExceeded,
    Closed,
}

internal readonly record struct HttpApiDispatchResult(
    HttpApiDispatchStatus Status,
    Task? HandlerTask
);

internal sealed record HttpApiOverCapacityResponse(
    int StatusCode,
    string RetryAfter,
    string Body
);

internal sealed record HttpApiClosedResponse(
    int StatusCode,
    string? RetryAfter,
    string Body
);

internal readonly record struct BearerTokenProtectionResult(
    string PlainText,
    string StoredValue,
    bool Changed
);

/// <summary>
///     Local HTTP API for dictation/transcription/history. Kestrel serves the
///     same API over loopback TCP and an owner-only Unix socket. CORS is echoed
///     only for the same loopback origin and port.
/// </summary>
public sealed partial class HttpApiService : IDisposable
{
    // Protects memory: work may hold a 100 MiB upload and decoded audio.
    internal const int MaxConcurrentRequests = 2;
    // Applies to each of the other groups separately.
    internal const int MaxConcurrentShortRequests = 16;
    internal const long MaxTranscribeRequestBytes = 100 * 1024 * 1024;
    private const string ApiVersion = "1.0";
    private const string UploadFilePrefix = "typewhisper-api-";
    private static readonly string[] s_responseFormats = ["json", "verbose_json", "text", "srt", "vtt"];
    private const int LifecycleRunning = 0;
    private const int LifecycleQuiescing = 1;
    private const int LifecycleDisposed = 2;

    // Applies to every JSON endpoint, including bulk PUT /v1/dictionary/terms uploads. A body
    // over this limit is rejected with 413 "Request body too large" rather than truncated, so
    // clients with a larger dictionary must split it across requests.
    internal const long MaxJsonRequestBytes = 1 * 1024 * 1024;

    private const string AllowedCorsHeaders =
        "Authorization, Content-Type, X-Language, X-Language-Hints, X-Task, X-Target-Language, "
        + "X-Response-Format, X-Prompt, X-Engine, X-Model, X-Apply-Corrections";

    private const string UntranslatedSegmentsHeader = "X-Untranslated-Segments";

    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
    };
    private static readonly TimeSpan s_defaultQuiesceBudget = TimeSpan.FromSeconds(5);

    private readonly IActiveWindowService? _activeWindow;
    private readonly AudioFileService _audioFiles;
    private readonly BrowserExtensionContextStore? _browserContext;
    private readonly HotkeyService _hotkeys;
    private readonly DictationOrchestrator _dictation;
    private readonly RecorderService _recorder;
    private readonly IDictionaryService _dictionary;
    private readonly ApiDiscoveryFile _discoveryFile;
    private readonly IHistoryService _history;
    private readonly HistorySearchService? _historySearch;
    private readonly ModelManagerService _models;
    private readonly IPostProcessingPipeline _pipeline;
    private readonly IProfileService _profiles;
    private readonly IPromptActionService _promptActions;
    private readonly HttpApiRequestDispatcher _requestDispatcher = new(MaxConcurrentRequests);
    private readonly CancellationTokenSource _serviceLifetime = new();
    private readonly CancellationToken _serviceLifetimeToken;
    private readonly Lock _lifecycleLock = new();
    private readonly Lock _settingsLifecycleLock = new();
    private readonly Lock _settingsQueueLock = new();
    private Task _settingsApplyTail = Task.CompletedTask;
    private long _settingsApplyVersion;
    private readonly DictationSessionResultStore _sessionResults;
    private readonly ISettingsService _settings;
    private readonly ITranslationService _translation;
    private readonly IVocabularyBoostingService _vocabularyBoosting;
    private readonly IVocabularyRescoringService _vocabularyRescoring;
    private readonly string? _apiSocketPathOverride;
    private int _leftoverUploadsChecked;
    private readonly Func<Socket, bool> _validateUnixPeer;
    private readonly string _secretProtectionKeyFilePath;
    private bool _disposeStarted;
    private int _lifecycleGeneration;
    private int _lifecycleState;
    private Task<bool>? _quiesceTask;

    private WebApplication? _host;
    private WebApplication? _hostPendingDisposal;
    private ApiSocketOwnership? _ownership;
    private ApiSocketOwnership? _ownershipPendingDisposal;
    private int _port;
    private string? _socketPath;
    private string? _socketPathPendingDisposal;

    public HttpApiService(
        ModelManagerService models,
        ISettingsService settings,
        AudioFileService audioFiles,
        IHistoryService history,
        IProfileService profiles,
        IPromptActionService promptActions,
        HotkeyService hotkeys,
        IDictionaryService dictionary,
        IVocabularyBoostingService vocabularyBoosting,
        IVocabularyRescoringService vocabularyRescoring,
        IPostProcessingPipeline pipeline,
        ITranslationService translation,
        DictationOrchestrator dictation,
        DictationSessionResultStore sessionResults,
        RecorderService recorder,
        ApiDiscoveryFile discoveryFile,
        IActiveWindowService activeWindow,
        BrowserExtensionContextStore browserContext,
        HistorySearchService? historySearch = null,
        string? secretProtectionKeyFilePath = null
    )
        : this(
            models,
            settings,
            audioFiles,
            history,
            profiles,
            promptActions,
            hotkeys,
            dictionary,
            vocabularyBoosting,
            vocabularyRescoring,
            pipeline,
            translation,
            dictation,
            sessionResults,
            recorder,
            discoveryFile,
            secretProtectionKeyFilePath,
            null,
            null,
            activeWindow,
            browserContext,
            historySearch
        )
    {
    }

    internal HttpApiService(
        ModelManagerService models,
        ISettingsService settings,
        AudioFileService audioFiles,
        IHistoryService history,
        IProfileService profiles,
        IPromptActionService promptActions,
        HotkeyService hotkeys,
        IDictionaryService dictionary,
        IVocabularyBoostingService vocabularyBoosting,
        IVocabularyRescoringService vocabularyRescoring,
        IPostProcessingPipeline pipeline,
        ITranslationService translation,
        DictationOrchestrator dictation,
        DictationSessionResultStore sessionResults,
        RecorderService recorder,
        ApiDiscoveryFile discoveryFile,
        string? secretProtectionKeyFilePath,
        string? apiSocketPath,
        Func<Socket, bool>? validateUnixPeer,
        IActiveWindowService? activeWindow = null,
        BrowserExtensionContextStore? browserContext = null,
        HistorySearchService? historySearch = null
    )
    {
        _activeWindow = activeWindow;
        _historySearch = historySearch;
        _browserContext = browserContext;
        _models = models;
        _settings = settings;
        _audioFiles = audioFiles;
        _history = history;
        _profiles = profiles;
        _promptActions = promptActions;
        _hotkeys = hotkeys;
        _dictionary = dictionary;
        _vocabularyBoosting = vocabularyBoosting;
        _vocabularyRescoring = vocabularyRescoring;
        _pipeline = pipeline;
        _translation = translation;
        _dictation = dictation;
        _sessionResults = sessionResults;
        _recorder = recorder;
        _discoveryFile = discoveryFile;
        _apiSocketPathOverride = apiSocketPath;
        _validateUnixPeer =
            validateUnixPeer ?? UnixPeerCredentials.IsOwnedByEffectiveUser;
        _secretProtectionKeyFilePath =
            secretProtectionKeyFilePath
            ?? TypeWhisperEnvironment.SecretProtectionKeyFilePath;
        _serviceLifetimeToken = _serviceLifetime.Token;
    }

    private const string DisabledStatusKey = "General.ApiStatusDisabled";
    private const string RunningStatusKey = "General.ApiStatusRunning";
    private const string RunningWithoutDiscoveryStatusKey = "General.ApiStatusRunningNoDiscovery";

    // Kept as a catalog key and arguments, so StatusText follows a live language switch.
    private ApiStatus _status = new(DisabledStatusKey, []);

    public string StatusText
    {
        get
        {
            // One read, so a concurrent update cannot pair one status's key with another's arguments.
            var status = _status;
            return Loc.Instance.GetString(status.Key, status.Args);
        }
    }

    // ReSharper disable once InconsistentlySynchronizedField -- racy-read-tolerant status probe;
    // _host is published under _lifecycleLock and a stale read only skews advisory status text.
    internal bool IsRunning => _host is not null;

    // ReSharper disable once InconsistentlySynchronizedField -- same advisory-read tolerance as IsRunning.
    internal IHostLifetime? HostLifetime => _host?.Services.GetService<IHostLifetime>();

    public void Dispose()
    {
        lock (_lifecycleLock)
        {
            if (_disposeStarted || _lifecycleState == LifecycleDisposed)
            {
                return;
            }

            _disposeStarted = true;
        }

        // A false drain result still reaches resource teardown here. App owns the fail-fast guard
        // that avoids provider disposal (and therefore this Dispose call) after its drain budget.
        try
        {
            QuiesceAsync(s_defaultQuiesceBudget).GetAwaiter().GetResult();
        }
        finally
        {
            DisposeQuiescedResources();
            _requestDispatcher.Dispose();
            _serviceLifetime.Dispose();
            Volatile.Write(ref _lifecycleState, LifecycleDisposed);
        }
    }

    public Task<bool> QuiesceAsync(TimeSpan budget)
    {
        if (budget < TimeSpan.Zero && budget != Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(nameof(budget));
        }

        lock (_lifecycleLock)
        {
            if (_lifecycleState == LifecycleDisposed)
            {
                return Task.FromResult(true);
            }

            if (_quiesceTask is not null)
            {
                if (!_quiesceTask.IsCompletedSuccessfully || _quiesceTask.Result)
                {
                    return _quiesceTask;
                }

                // A timed-out drain is only a snapshot. Admission remains closed, so a later
                // caller cheaply checks the remaining handlers again instead of trusting stale
                // false forever.
                _quiesceTask = Task.Run(() => RedrainCoreAsync(budget), CancellationToken.None);
                return _quiesceTask;
            }

            Volatile.Write(ref _lifecycleState, LifecycleQuiescing);
            _lifecycleGeneration++;
            _requestDispatcher.CloseAdmission();

            var host = _host;
            var ownership = _ownership;
            var socketPath = _socketPath;
            _hostPendingDisposal = host;
            _ownershipPendingDisposal = ownership;
            _socketPathPendingDisposal = socketPath;
            _host = null;
            _ownership = null;
            _socketPath = null;
            _port = 0;

            // Queue the body so it cannot run inline before the memo is published and this
            // lifecycle-lock handoff completes.
            _quiesceTask = Task.Run(
                () => QuiesceCoreAsync(host, ownership, socketPath, budget),
                CancellationToken.None
            );
            return _quiesceTask;
        }
    }

    private void StartCore(int port)
    {
        WebApplication? priorHost;
        ApiSocketOwnership? priorOwnership;
        string? priorSocketPath;
        WebApplication? currentHost;
        string? currentSocketPath;
        int generation;
        lock (_lifecycleLock)
        {
            if (_lifecycleState != LifecycleRunning)
            {
                return;
            }

            generation = _lifecycleGeneration;
            if (IsRunning && _port == port)
            {
                priorHost = null;
                priorOwnership = null;
                priorSocketPath = null;
                currentHost = _host;
                currentSocketPath = _socketPath;
            }
            else
            {
                generation = ++_lifecycleGeneration;
                priorHost = _host;
                priorOwnership = _ownership;
                priorSocketPath = _socketPath;
                _host = null;
                _ownership = null;
                _socketPath = null;
                _port = 0;
                currentHost = null;
                currentSocketPath = null;
            }
        }

        if (currentHost is not null)
        {
            var discoveryPublished = PublishDiscovery(port, currentSocketPath);
            if (IsCurrentHost(generation, currentHost))
            {
                SetRunningStatus(port, currentSocketPath, discoveryPublished);
            }
            else
            {
                TryDeleteDiscoveryFile();
            }

            return;
        }

        TryDeleteDiscoveryFile();
        StopHostResources(priorHost, priorSocketPath, priorOwnership);

        if (port is <= 0 or > 65535)
        {
            if (IsCurrentGeneration(generation))
            {
                SetStatus("General.ApiStatusInvalidPort", port);
            }

            return;
        }

        ApiSocketOwnership? ownership = null;
        WebApplication? host = null;
        WebApplication? publishedHost = null;
        string? socketPath = null;
        try
        {
            socketPath = _apiSocketPathOverride ?? SocketPathResolver.ResolveApiSocketPath();
            if (!ApiSocketOwnership.TryAcquire(socketPath, out ownership))
            {
                throw new IOException($"API socket ownership is already held for {socketPath}.");
            }

            var cleanup = ownership.CleanupStaleSocket();
            if (cleanup is not (ApiSocketCleanupResult.Missing or ApiSocketCleanupResult.Removed))
            {
                throw new IOException(
                    $"API socket path {socketPath} could not be prepared ({cleanup})."
                );
            }

            // Owning the user's real API socket means no other instance has uploads in flight.
            if (_apiSocketPathOverride is null && Interlocked.Exchange(ref _leftoverUploadsChecked, 1) == 0)
            {
                using var process = Process.GetCurrentProcess();
                var processStartUtc = process.StartTime.ToUniversalTime();
                _ = Task.Run(() => RemoveLeftoverUploads(Path.GetTempPath(), processStartUtc), CancellationToken.None);
            }

            host = BuildHost(port, socketPath);
            host.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
            SetOwnerOnlySocketMode(socketPath);

            lock (_lifecycleLock)
            {
                if (
                    _lifecycleState == LifecycleRunning
                    && generation == _lifecycleGeneration
                )
                {
                    _port = port;
                    _socketPath = socketPath;
                    _host = host;
                    _ownership = ownership;
                    publishedHost = host;
                    host = null;
                    ownership = null;
                }
            }

            if (host is not null)
            {
                StopHostResources(host, socketPath, ownership);
                return;
            }

            var discoveryPublished = PublishDiscovery(port, socketPath);
            if (IsCurrentHost(generation, publishedHost!))
            {
                SetRunningStatus(port, socketPath, discoveryPublished);
            }
            else
            {
                TryDeleteDiscoveryFile();
            }
        }
        catch (Exception ex)
        {
            WebApplication? failedPublishedHost = null;
            ApiSocketOwnership? failedPublishedOwnership = null;
            string? failedPublishedSocketPath = null;
            var reportFailure = false;
            if (publishedHost is not null)
            {
                lock (_lifecycleLock)
                {
                    if (
                        _lifecycleState == LifecycleRunning
                        && generation == _lifecycleGeneration
                        && ReferenceEquals(_host, publishedHost)
                    )
                    {
                        _lifecycleGeneration++;
                        failedPublishedHost = _host;
                        failedPublishedOwnership = _ownership;
                        failedPublishedSocketPath = _socketPath;
                        _host = null;
                        _ownership = null;
                        _socketPath = null;
                        _port = 0;
                        reportFailure = true;
                    }
                }
            }
            else
            {
                reportFailure = IsCurrentGeneration(generation);
            }

            StopHostResources(host, socketPath, ownership);
            if (failedPublishedHost is not null)
            {
                TryDeleteDiscoveryFile();
                StopHostResources(
                    failedPublishedHost,
                    failedPublishedSocketPath,
                    failedPublishedOwnership
                );
            }

            if (reportFailure)
            {
                SetStatus("General.ApiStatusFailed", ex.Message);
            }
        }
    }

    /// <summary>Applies the API settings on the calling thread; used at startup and by tests.</summary>
    public void ApplySettings()
    {
        if (PrepareSettingsAction() is not { } action)
        {
            return;
        }

        RunSettingsAction(action, Interlocked.Increment(ref _settingsApplyVersion));
    }

    /// <summary>
    /// Applies the API settings without blocking the caller. Stopping Kestrel waits for in-flight
    /// requests for up to ~3 s, which must not freeze the UI thread raising SettingsChanged.
    /// Queued applies run one at a time and in order, so a stopping host keeps its socket
    /// ownership until teardown finishes and a quick off→on cannot race it for api.sock.
    /// </summary>
    public Task ApplySettingsInBackground()
    {
        if (PrepareSettingsAction() is not { } action)
        {
            return Task.CompletedTask;
        }

        lock (_settingsQueueLock)
        {
            var version = Interlocked.Increment(ref _settingsApplyVersion);
            _settingsApplyTail = _settingsApplyTail.ContinueWith(
                _ => RunSettingsAction(action, version),
                CancellationToken.None,
                TaskContinuationOptions.DenyChildAttach,
                TaskScheduler.Default
            );
            return _settingsApplyTail;
        }
    }

    // Runs on the caller's thread: protecting the token can write settings, and SettingsChanged
    // subscribers expect the thread that raised the original change.
    private SettingsAction? PrepareSettingsAction()
    {
        if (Volatile.Read(ref _lifecycleState) != LifecycleRunning)
        {
            return null;
        }

        if (!_settings.Current.ApiServerEnabled)
        {
            return new SettingsAction(SettingsActionKind.Stop, 0);
        }

        try
        {
            EnsureBearerToken();
        }
        catch (Exception ex) when (
            ex is CryptographicException
                or IOException
                or UnauthorizedAccessException
        )
        {
            Trace.WriteLine(
                $"[HttpApiService] Bearer token protection unavailable: {ex}"
            );
            return new SettingsAction(SettingsActionKind.StopSecretUnavailable, 0);
        }

        return new SettingsAction(SettingsActionKind.Start, _settings.Current.ApiServerPort);
    }

    private void RunSettingsAction(SettingsAction action, long version)
    {
        // Serialize settings-driven starts/stops with each other, while quiescence uses only the
        // short lifecycle-state lock and therefore never waits behind a Kestrel bind.
        lock (_settingsLifecycleLock)
        {
            // Only the newest requested state matters, so superseded applies are skipped.
            if (version != Interlocked.Read(ref _settingsApplyVersion))
            {
                return;
            }

            try
            {
                switch (action.Kind)
                {
                    case SettingsActionKind.Start:
                        StartCore(action.Port);
                        break;
                    case SettingsActionKind.Stop:
                        StopCore();
                        break;
                    case SettingsActionKind.StopSecretUnavailable:
                        StopCore();
                        SetStatus("Security.SecretProtectionUnavailable");
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(action), action.Kind, null);
                }
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[HttpApiService] Applying API settings failed: {ex}");
            }
        }
    }

    private enum SettingsActionKind
    {
        Start,
        Stop,
        StopSecretUnavailable,
    }

    private readonly record struct SettingsAction(SettingsActionKind Kind, int Port);

    internal static string ReadBearerToken(
        AppSettings settings,
        string? secretProtectionKeyFilePath = null
    )
    {
        if (string.IsNullOrWhiteSpace(settings.ApiServerBearerToken))
        {
            return "";
        }

        var result = ApiKeyProtection.Decrypt(
            settings.ApiServerBearerToken,
            secretProtectionKeyFilePath
        );
        return result.Succeeded ? result.PlainText ?? "" : "";
    }

    internal static object? BuildAccelerationDto(
        ITranscriptionEngineRole? plugin,
        AppSettings settings
    )
    {
        if (plugin?.AccelerationStatus is not { } status)
        {
            return null;
        }

        return new
        {
            preference = AppSettings.NormalizeLocalModelAcceleration(settings.LocalModelAcceleration),
            activeBackend = FormatAccelerationBackend(status.ActiveBackend),
            displayText = status.DisplayText,
            detail = status.Detail,
            requiresRestart = status.RequiresRestart,
        };
    }

    public event Action? StateChanged;

    private void StopCore()
    {
        WebApplication? host;
        ApiSocketOwnership? ownership;
        string? socketPath;
        lock (_lifecycleLock)
        {
            if (_lifecycleState != LifecycleRunning)
            {
                return;
            }

            _lifecycleGeneration++;
            host = _host;
            ownership = _ownership;
            socketPath = _socketPath;
            _host = null;
            _ownership = null;
            _socketPath = null;
            _port = 0;
        }

        TryDeleteDiscoveryFile();
        StopHostResources(host, socketPath, ownership);
        SetStatus(DisabledStatusKey);
    }

    private async Task<bool> QuiesceCoreAsync(
        WebApplication? host,
        ApiSocketOwnership? ownership,
        string? socketPath,
        TimeSpan budget
    )
    {
        var elapsed = Stopwatch.StartNew();
        try
        {
            await _serviceLifetime.CancelAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Trace.WriteLine(
                $"[HttpApiService] Request cancellation during quiesce failed: {ex.Message}"
            );
        }

        try
        {
            // ReSharper disable once InconsistentlySynchronizedField -- runs after admission is
            // closed and the quiesce memo is published; no concurrent discovery writer remains.
            _discoveryFile.Delete();
        }
        catch (Exception ex)
        {
            Trace.WriteLine(
                $"[HttpApiService] Discovery cleanup during quiesce failed: {ex.Message}"
            );
        }
        await StopHostForQuiesceAsync(host, RemainingBudget(budget, elapsed))
            .ConfigureAwait(false);
        var settingsSettled = await WaitForQueuedSettingsAsync(RemainingBudget(budget, elapsed))
            .ConfigureAwait(false);
        var drained = await _requestDispatcher
            .DrainAsync(RemainingBudget(budget, elapsed))
            .ConfigureAwait(false);
        TryUnlinkSocket(socketPath, ownership);
        return drained && settingsSettled;
    }

    // A queued settings apply may still be tearing down a host it took over before quiesce.
    private async Task<bool> WaitForQueuedSettingsAsync(TimeSpan budget)
    {
        Task pending;
        lock (_settingsQueueLock)
        {
            pending = _settingsApplyTail;
        }

        try
        {
            await pending.WaitAsync(budget, CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    private async Task<bool> RedrainCoreAsync(TimeSpan budget)
    {
        var elapsed = Stopwatch.StartNew();
        var settingsSettled = await WaitForQueuedSettingsAsync(budget).ConfigureAwait(false);
        var drained = await _requestDispatcher
            .DrainAsync(RemainingBudget(budget, elapsed))
            .ConfigureAwait(false);
        return drained && settingsSettled;
    }

    private void DisposeQuiescedResources()
    {
        WebApplication? host;
        ApiSocketOwnership? ownership;
        string? socketPath;
        lock (_lifecycleLock)
        {
            host = _hostPendingDisposal;
            ownership = _ownershipPendingDisposal;
            socketPath = _socketPathPendingDisposal;
            _hostPendingDisposal = null;
            _ownershipPendingDisposal = null;
            _socketPathPendingDisposal = null;
        }

        if (host is not null)
        {
            try
            {
                host.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[HttpApiService] Kestrel disposal failed: {ex.Message}");
            }
        }

        TryUnlinkSocket(socketPath, ownership);
        try
        {
            ownership?.Dispose();
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[HttpApiService] Socket ownership disposal failed: {ex.Message}");
        }
    }

    private static async Task StopHostForQuiesceAsync(
        WebApplication? host,
        TimeSpan remainingBudget
    )
    {
        if (host is null)
        {
            return;
        }

        var stopBudget = remainingBudget == Timeout.InfiniteTimeSpan
            ? TimeSpan.FromSeconds(2)
            : TimeSpan.FromTicks(
                Math.Min(remainingBudget.Ticks, TimeSpan.FromSeconds(2).Ticks)
            );
        try
        {
            using var timeout = new CancellationTokenSource(stopBudget);
            await host.StopAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[HttpApiService] Kestrel shutdown failed: {ex.Message}");
        }
    }

    private static TimeSpan RemainingBudget(TimeSpan budget, Stopwatch elapsed)
    {
        if (budget == Timeout.InfiniteTimeSpan)
        {
            return budget;
        }

        var remaining = budget - elapsed.Elapsed;
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    private void SetStatus(string key, params object?[] args)
    {
        var status = new ApiStatus(key, args);
        if (_status.Key == key && _status.Args.SequenceEqual(args))
        {
            return;
        }

        _status = status;
        StateChanged?.Invoke();
    }

    private sealed record ApiStatus(string Key, object?[] Args);

    private bool PublishDiscovery(int port, string? socketPath)
    {
        var token = ReadBearerToken(
            _settings.Current,
            _secretProtectionKeyFilePath
        );
        return !string.IsNullOrWhiteSpace(token)
               && socketPath is not null
               && _discoveryFile.Write(port, token, socketPath);
    }

    private bool IsCurrentGeneration(int generation)
    {
        lock (_lifecycleLock)
        {
            return _lifecycleState == LifecycleRunning
                   && generation == _lifecycleGeneration;
        }
    }

    private bool IsCurrentHost(int generation, WebApplication host)
    {
        lock (_lifecycleLock)
        {
            return _lifecycleState == LifecycleRunning
                   && generation == _lifecycleGeneration
                   && ReferenceEquals(_host, host);
        }
    }

    private void TryDeleteDiscoveryFile()
    {
        try
        {
            _discoveryFile.Delete();
        }
        catch (Exception ex)
        {
            Trace.WriteLine(
                $"[HttpApiService] Discovery cleanup failed: {ex.Message}"
            );
        }
    }

    // The CLI reaches the API only through the discovery file's socket path, so a
    // failed publish is a client-visible outage even though the listeners are up.
    private void SetRunningStatus(int port, string? socketPath, bool discoveryPublished) =>
        SetStatus(discoveryPublished ? RunningStatusKey : RunningWithoutDiscoveryStatusKey, port, socketPath);

    private static void SetOwnerOnlySocketMode(string socketPath)
    {
        const UnixFileMode ownerReadWrite =
            UnixFileMode.UserRead | UnixFileMode.UserWrite;
#pragma warning disable CA1416 // TypeWhisper.Linux is a Linux-only assembly.
        File.SetUnixFileMode(socketPath, ownerReadWrite);
        if (File.GetUnixFileMode(socketPath) != ownerReadWrite)
#pragma warning restore CA1416
        {
            throw new IOException($"Could not secure API socket {socketPath} with mode 0600.");
        }
    }

    private static void StopHost(WebApplication? host)
    {
        if (host is null)
        {
            return;
        }

        // Settings changes stop the host from the UI thread. Kestrel's stop and dispose
        // continuations resume on the caller's SynchronizationContext, so blocking that
        // thread on them deadlocks; run the teardown on the pool instead.
        Task.Run(() => StopHostAsync(host)).GetAwaiter().GetResult();
    }

    private static async Task StopHostAsync(WebApplication host)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await host.StopAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[HttpApiService] Kestrel shutdown failed: {ex.Message}");
        }
        finally
        {
            try
            {
                await host.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[HttpApiService] Kestrel disposal failed: {ex.Message}");
            }
        }
    }

    private static void StopHostResources(
        WebApplication? host,
        string? socketPath,
        ApiSocketOwnership? ownership
    )
    {
        StopHost(host);
        TryUnlinkSocket(socketPath, ownership);
        try
        {
            ownership?.Dispose();
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[HttpApiService] Socket ownership disposal failed: {ex.Message}");
        }
    }

    private static void TryUnlinkSocket(
        string? socketPath,
        ApiSocketOwnership? ownership
    )
    {
        if (socketPath is null || ownership is null)
        {
            return;
        }

        try
        {
            var cleanup = ownership.CleanupStaleSocket();
            // ReSharper disable once ConvertIfStatementToSwitchStatement -- only the two "leave it alone" outcomes are reported; a switch would need its own missing-enum-cases suppression.
            if (cleanup is ApiSocketCleanupResult.Live)
            {
                Trace.WriteLine(
                    $"[HttpApiService] API socket path {socketPath} is held by a live listener; leaving it in place."
                );
            }
            else if (cleanup is ApiSocketCleanupResult.Indeterminate)
            {
                Trace.WriteLine(
                    $"[HttpApiService] API socket cleanup was indeterminate for {socketPath}; leaving it in place."
                );
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine(
                $"[HttpApiService] Could not remove API socket {socketPath}: {ex.Message}"
            );
        }
    }

    private WebApplication BuildHost(int port, string socketPath)
    {
        // Empty, not slim: the slim builder's reload-on-change appsettings.json source
        // recursively inotify-watches the working directory — seconds of boot and one
        // watch per directory when launched from $HOME.
        var builder = WebApplication.CreateEmptyBuilder(
            new WebApplicationOptions
            {
                Args = [],
                ApplicationName = typeof(HttpApiService).Assembly.GetName().Name,
            }
        );
        // UseKestrelCore never binds the Kestrel config section, and sources stay cleared:
        // Kestrel *adds* an ambient Kestrel:Endpoints entry to the listeners below, which
        // would bind this local-only API to a public interface.
        builder.WebHost.UseKestrelCore();
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        // ConsoleLifetime would install SIGINT/SIGQUIT/SIGTERM handlers that cancel
        // the signal and only stop this embedded host, leaving the desktop app alive
        // and unkillable while the API is enabled.
        builder.Services.AddSingleton<IHostLifetime, EmbeddedHostLifetime>();
        builder.WebHost.ConfigureKestrel(options =>
        {
            // The request parser's 100 MiB / 1 MiB route-specific limits remain
            // authoritative instead of Kestrel's lower 30 MB default.
            options.Limits.MaxRequestBodySize = null;
            options.ListenLocalhost(port);
            options.ListenUnixSocket(socketPath, listenOptions =>
            {
                // This boundary runs before HTTP parses headers or bodies. Rejecting
                // here prevents a different UID from presenting bearer data or audio.
                listenOptions.Use(next => async connection =>
                {
                    var socket = connection.Features.Get<IConnectionSocketFeature>()?.Socket;
                    bool owned;
                    try
                    {
                        // A credential read that fails tells us nothing about the peer,
                        // so it must fail closed here rather than unwind into Kestrel.
                        owned = socket is not null && _validateUnixPeer(socket);
                    }
                    catch (IOException)
                    {
                        owned = false;
                    }

                    if (!owned)
                    {
                        connection.Abort();
                        return;
                    }

                    await next(connection);
                });
            });
        });

        var app = builder.Build();
        app.Run(DispatchRequestAsync);
        return app;
    }

    private async Task DispatchRequestAsync(HttpContext context)
    {
        var connectionAborted = context.RequestAborted;
        using var requestLifetime = CancellationTokenSource.CreateLinkedTokenSource(
            connectionAborted,
            _serviceLifetimeToken
        );
        context.RequestAborted = requestLifetime.Token;
        try
        {
            // Checked once, so a token changed in between cannot let work run under the public limit.
            var isAuthorized = IsAuthorized(context.Request);
            var group = isAuthorized
                ? HttpApiRoutes.GroupOf(context.Request.Method, context.Request.Path.Value ?? "")
                : HttpApiRequestGroup.Public;
            // ReSharper disable once AccessToDisposedClosure -- the dispatcher runs the handler
            // to completion before this method's finally disposes requestLifetime.
            var dispatch = _requestDispatcher.TryRun(group, releaseSlot =>
                HandleRequestAsync(context, isAuthorized, releaseSlot, requestLifetime.Token, connectionAborted)
            );
            // ReSharper disable once ConvertIfStatementToSwitchStatement -- the chain continues with a different kind of check; a partial switch would split it.
            if (dispatch.Status == HttpApiDispatchStatus.CapacityExceeded)
            {
                await RejectOverCapacityAsync(context, requestLifetime.Token);
                return;
            }

            if (dispatch.Status == HttpApiDispatchStatus.Closed)
            {
                await RejectClosedAsync(context, connectionAborted);
                return;
            }

            await dispatch.HandlerTask!;
        }
        finally
        {
            context.RequestAborted = connectionAborted;
        }
    }

    internal static HttpApiOverCapacityResponse CreateOverCapacityResponse()
    {
        return new HttpApiOverCapacityResponse(
            (int)HttpStatusCode.TooManyRequests,
            "1",
            Serialize(new { error = "Too many concurrent requests" })
        );
    }

    internal static HttpApiClosedResponse CreateClosedResponse()
    {
        return new HttpApiClosedResponse(
            (int)HttpStatusCode.ServiceUnavailable,
            null,
            Serialize(new { error = "Service unavailable" })
        );
    }

    private async Task RejectOverCapacityAsync(
        HttpContext context,
        CancellationToken ct
    )
    {
        var response = context.Response;
        try
        {
            var rejection = CreateOverCapacityResponse();
            response.Headers["Retry-After"] = rejection.RetryAfter;
            await WriteJsonAsync(
                response,
                rejection.StatusCode,
                rejection.Body,
                GetAllowedOrigin(context.Request),
                ct
            );
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[HttpApiService] Over-capacity response failed: {ex}");
        }
        finally
        {
            await response.CompleteAsync();
        }
    }

    private async Task RejectClosedAsync(HttpContext context, CancellationToken ct)
    {
        var response = context.Response;
        try
        {
            var rejection = CreateClosedResponse();
            await WriteJsonAsync(
                response,
                rejection.StatusCode,
                rejection.Body,
                GetAllowedOrigin(context.Request),
                ct
            );
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[HttpApiService] Closed-service response failed: {ex}");
        }
        finally
        {
            await response.CompleteAsync();
        }
    }

    private async Task HandleRequestAsync(
        HttpContext context,
        bool isAuthorized,
        Action releaseSlot,
        CancellationToken ct,
        CancellationToken connectionAborted
    )
    {
        var response = context.Response;
        try
        {
            var request = context.Request;
            var path = request.Path.Value ?? "";
            var method = request.Method;
            var allowedOrigin = GetAllowedOrigin(request);
            var isPublicRoute = method == "GET" && path is "/docs" or "/docs/";

            // Before the preflight and auth, so every request another page triggers gets 403.
            if (!isPublicRoute && !IsAllowedFetchSite(request))
            {
                await WriteJsonAsync(response, 403, Serialize(new { error = "Forbidden" }), null, ct);
                return;
            }

            // CORS preflight: respond before auth so browsers can complete the handshake.
            if (string.Equals(method, "OPTIONS", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrWhiteSpace(allowedOrigin))
                {
                    response.Headers["Access-Control-Allow-Origin"] = allowedOrigin;
                    response.Headers["Access-Control-Allow-Methods"] =
                        "GET, POST, PUT, DELETE, OPTIONS";
                    response.Headers["Access-Control-Allow-Headers"] = AllowedCorsHeaders;
                    response.Headers["Access-Control-Max-Age"] = "600";
                }

                response.StatusCode = 204;
                response.ContentLength = 0;
                return;
            }

            if (!isPublicRoute && !isAuthorized)
            {
                response.Headers["WWW-Authenticate"] = "Bearer";
                // Include CORS so browser clients from allowed loopback origins can read the 401.
                await WriteJsonAsync(
                    response,
                    401,
                    Serialize(new { error = "Unauthorized" }),
                    allowedOrigin,
                    ct
                );
                return;
            }

            if (!IsValidOrigin(request) || !IsAllowedLoopbackHost(request.Host.Host))
            {
                // Origin itself is forbidden — do not send CORS to it.
                await WriteJsonAsync(
                    response,
                    403,
                    Serialize(new { error = "Forbidden" }),
                    null,
                    ct
                );
                return;
            }

            if (!HttpApiRoutes.Contains(method, path))
            {
                var allowedMethods = HttpApiRoutes.All.Where(route => route.Path == path)
                    .Select(route => route.Method).ToArray();
                if (allowedMethods.Length > 0)
                {
                    response.Headers["Allow"] = string.Join(", ", allowedMethods);
                    await WriteJsonAsync(response, 405, Serialize(new { error = "Method not allowed" }), allowedOrigin, ct);
                    return;
                }
            }

            // ReSharper disable once SuggestVarOrType_SimpleTypes -- target-typed switch: the arms mix (int, string) tuples and HttpApiResponse, so var would not compile.
            HttpApiResponse apiResponse = (path, method) switch
            {
                ("/docs" or "/docs/", "GET") => new HttpApiResponse(200, HttpApiDocumentation.Html(_port), "text/html; charset=utf-8"),
                ("/v1/status", "GET") => HandleStatus(),
                ("/v1/capabilities", "GET") => HandleCapabilities(),
                ("/v1/models", "GET") => HandleModels(),
                ("/v1/models/load", "POST") => await HandleModelLoadAsync(context, ct),
                ("/v1/models/unload", "POST") => await HandleModelUnloadAsync(context, ct),
                ("/v1/models", "DELETE") => await HandleModelDeleteAsync(request, ct),
                ("/v1/transcribe", "POST") => await HandleTranscribeAsync(context, ct),
                ("/v1/transcribe/local-file", "POST") =>
                    await HandleTranscribeLocalFileAsync(context, ct),
                ("/v1/history", "GET") => HandleHistorySearch(request),
                ("/v1/history", "DELETE") => HandleHistoryDelete(request),
                ("/v1/profiles" or "/v1/rules", "GET") => HandleProfilesList(),
                ("/v1/profiles/toggle" or "/v1/rules/toggle", "PUT") => HandleProfileToggle(request),
                ("/v1/dictation/start", "POST") => await HandleDictationStartAsync(),
                ("/v1/dictation/stop", "POST") => await HandleDictationStopAsync(releaseSlot),
                ("/v1/dictation/status", "GET") => HandleDictationStatus(),
                ("/v1/dictation/transcription", "GET") => HandleDictationTranscription(request),
                ("/v1/browser/context", "PUT") => await HandleBrowserContextAsync(context, ct),
                ("/v1/recorder/start", "POST") => await HandleRecorderStartAsync(request, ct),
                ("/v1/recorder/stop", "POST") => await HandleRecorderStopAsync(),
                ("/v1/recorder/status", "GET") => HandleRecorderStatus(),
                ("/v1/recorder/session", "GET") => HandleRecorderSession(request),
                ("/v1/dictionary/terms", "GET") => HandleGetDictionaryTerms(),
                ("/v1/dictionary/terms", "PUT") => await HandlePutDictionaryTermsAsync(context, ct),
                ("/v1/dictionary/terms", "DELETE") =>
                    await HandleDeleteDictionaryTermAsync(context, ct),
                ("/v1/dictionary/corrections", "GET") => HandleGetDictionaryCorrections(),
                ("/v1/dictionary/corrections", "PUT") =>
                    await HandlePutDictionaryCorrectionAsync(context, ct),
                ("/v1/dictionary/corrections", "DELETE") =>
                    await HandleDeleteDictionaryCorrectionAsync(context, ct),
                ("/v1/text/process", "POST") => await HandleTextProcessAsync(context, ct),
                _ => (404, Serialize(new { error = "Not found" })),
            };

            ct.ThrowIfCancellationRequested();
            // Shutdown must not cut off a response that is being written.
            await WriteResponseAsync(response, apiResponse, allowedOrigin, connectionAborted);
        }
        catch (Exception) when (_serviceLifetimeToken.IsCancellationRequested
            && !connectionAborted.IsCancellationRequested && !response.HasStarted)
        {
            // Shutdown cancelled the handler, but the caller is still connected.
            var closed = CreateClosedResponse();
            await WriteJsonAsync(response, closed.StatusCode, closed.Body, GetAllowedOrigin(context.Request), connectionAborted);
        }
        catch (HttpApiRequestException ex)
        {
            await WriteJsonAsync(
                response,
                ex.StatusCode,
                Serialize(new { error = ex.Message }),
                GetAllowedOrigin(context.Request),
                ct
            );
        }
        catch (InvalidLanguageSelectionException ex)
        {
            await WriteJsonAsync(
                response,
                400,
                Serialize(
                    new
                    {
                        error = ex.Message,
                        reason = "invalid_language_selection",
                    }
                ),
                GetAllowedOrigin(context.Request),
                ct
            );
        }
        catch (TranscriptionLanguageNotSupportedException ex)
        {
            await WriteJsonAsync(
                response,
                400,
                Serialize(
                    new
                    {
                        error = ex.Message,
                        reason = "language_not_supported",
                    }
                ),
                GetAllowedOrigin(context.Request),
                ct
            );
        }
        catch (LanguageSelectionNotSupportedException ex)
        {
            await WriteJsonAsync(
                response,
                400,
                Serialize(
                    new
                    {
                        error = ex.Message,
                        reason = "language_selection_not_supported",
                    }
                ),
                GetAllowedOrigin(context.Request),
                ct
            );
        }
        catch (Exception ex) when (
            !ct.IsCancellationRequested
            && ModelManagerService.IsDownloadFailure(ex)
            && DescribeDownloadFailure(ex) is not null)
        {
            Trace.WriteLine($"[HttpApiService] Model download failed: {ex}");
            await WriteJsonAsync(
                response,
                503,
                Serialize(
                    new
                    {
                        error = DescribeDownloadFailure(ex),
                        reason = "model_download_failed",
                    }
                ),
                GetAllowedOrigin(context.Request),
                ct
            );
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[HttpApiService] Request failed: {ex}");
            // Re-resolve origin: allowedOrigin may not be in scope if the exception
            // was thrown before it was computed.
            var recoveredOrigin = GetAllowedOrigin(context.Request);
            await WriteJsonAsync(
                response,
                500,
                Serialize(new { error = "Internal server error" }),
                recoveredOrigin,
                ct
            );
        }
        finally
        {
            await response.CompleteAsync();
        }
    }

    // Plugin messages can name local paths and URLs, so callers get a fixed text per kind of failure.
    // Null: not a recognized kind.
    private static string? DescribeDownloadFailure(Exception ex) =>
        ex switch
        {
            // ENOSPC and EDQUOT; .NET reports the errno as the HResult.
            IOException { HResult: 28 or 122 } => "The model download failed: there is not enough disk space.",
            HttpRequestException { StatusCode: { } status } =>
                $"The model download failed: the server answered HTTP {(int)status}.",
            HttpRequestException or HttpIOException or EndOfStreamException
                or IOException { InnerException: SocketException } =>
                "The model download failed: the connection to the server failed or was interrupted.",
            TimeoutException or OperationCanceledException { InnerException: TimeoutException } =>
                "The model download failed: the server stopped responding.",
            UnauthorizedAccessException or LocalModelStorageUnavailableException =>
                "The model download failed: the model folder is missing or not writable.",
            OperationCanceledException => "The model download was stopped before it finished.",
            InvalidDataException =>
                "The model download failed: the downloaded files did not pass verification. Please retry the download.",
            _ => null,
        };

    private static (int, string) HandleCapabilities()
    {
        return (200, Serialize(new
        {
            apiVersion = ApiVersion,
            endpoints = HttpApiRoutes.All.Select(route => route.Path).Distinct(),
            routes = HttpApiRoutes.All.Select(route => new { method = route.Method, path = route.Path }),
            responseFormats = s_responseFormats,
            maxUploadBytes = MaxTranscribeRequestBytes,
            modelSelection = "request-scoped engine/model overrides; await_download supported",
            supportsDictationControl = true,
            supportsRecorderControl = true,
            supportsBrowserContext = true,
            requiresAuthentication = true,
        }));
    }

    private (int, string) HandleStatus()
    {
        var plugin = _models.ActiveTranscriptionPlugin;
        var activeModel =
            _models.ActiveModelId is { } activeModelId
            && ModelManagerService.IsPluginModel(activeModelId)
                ? ModelManagerService.ParsePluginModelId(activeModelId).ModelId
                : plugin?.SelectedModelId;
        return (
            200,
            Serialize(
                new
                {
                    status = plugin is not null ? "ready" : "no_model",
                    engine = plugin?.ProviderId,
                    model = activeModel,
                    activeModel = _models.ActiveModelId,
                    apiVersion = ApiVersion,
                    supportsStreaming = plugin?.SupportsStreaming ?? false,
                    supportsTranslation = plugin?.SupportsTranslation ?? false,
                    supportsBrowserContext = true,
                    acceleration = BuildAccelerationDto(plugin, _settings.Current),
                }
            )
        );
    }

    private static string FormatAccelerationBackend(TranscriptionAccelerationBackend backend)
    {
        return backend switch
        {
            TranscriptionAccelerationBackend.NvidiaCuda => "nvidia-cuda",
            TranscriptionAccelerationBackend.Vulkan => "vulkan",
            _ => "cpu",
        };
    }

    private (int, string) HandleModels()
    {
        var selectedModelId = _models.ResolveCurrentModelId(_settings.Current.SelectedModelId);
        var models = _models.PluginManager.TranscriptionEngines.SelectMany(engine =>
            engine.TranscriptionModels.Select(model =>
            {
                var id = ModelManagerService.GetPluginModelId(engine.GetTranscriptionSelectionId(), model.Id);
                return new
                {
                    id = model.Id,
                    fullId = id,
                    name = $"{engine.ProviderDisplayName}: {model.DisplayName}",
                    sizeDescription = model.SizeDescription
                                      ?? (engine.SupportsModelDownload ? "Local" : "Cloud"),
                    engine = engine.ProviderId,
                    // Null when the engine declares translation only engine-wide (see /v1/status).
                    supportsTranslation = model.SupportsTranslation,
                    downloaded = _models.IsDownloaded(id),
                    selected = selectedModelId == id,
                    active = _models.ActiveModelId == id,
                    status = _models.IsDownloaded(id) ? "ready"
                        : engine.SupportsModelDownload ? "not_downloaded"
                        : "not_configured",
                };
            })
        );

        return (200, Serialize(new { models }));
    }

    private const string ModelOperationBusy = "A transcription or model operation is in progress";

    private static async Task<(string? Engine, string? Model)> ReadModelRequestAsync(
        HttpContext context, bool requireEngine, CancellationToken ct)
    {
        var request = await HttpApiRequestParser.FromHttpContextAsync(context, MaxJsonRequestBytes, ct);
        if (!requireEngine && request.Body.IsEmpty)
        {
            return (null, null);
        }

        const string expectedJson = "Expected JSON with 'engine' and optional 'model'.";
        string? engine = null;
        string? model = null;
        try
        {
            using var document = JsonDocument.Parse(request.Body);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new HttpApiRequestException(400, expectedJson);
            }

            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!keys.Add(property.Name))
                {
                    throw new HttpApiRequestException(400, expectedJson);
                }

                if (property.Name.Equals("engine", StringComparison.OrdinalIgnoreCase))
                {
                    if (property.Value.ValueKind != JsonValueKind.String)
                    {
                        throw new HttpApiRequestException(400, expectedJson);
                    }

                    engine = property.Value.GetString()?.Trim();
                    if (string.IsNullOrWhiteSpace(engine))
                    {
                        throw new HttpApiRequestException(400, "'engine' is required.");
                    }
                }
                else if (property.Name.Equals("model", StringComparison.OrdinalIgnoreCase))
                {
                    if (property.Value.ValueKind != JsonValueKind.String)
                    {
                        throw new HttpApiRequestException(400, expectedJson);
                    }

                    model = property.Value.GetString()?.Trim();
                }
            }
        }
        catch (JsonException)
        {
            throw new HttpApiRequestException(400, expectedJson);
        }

        if (requireEngine && string.IsNullOrWhiteSpace(engine))
        {
            throw new HttpApiRequestException(400, "'engine' is required.");
        }

        return (engine, model);
    }

    private async Task<HttpApiResponse> HandleModelLoadAsync(HttpContext context, CancellationToken ct)
    {
        var (engine, model) = await ReadModelRequestAsync(context, requireEngine: true, ct);
        var awaitDownload = HttpApiRequestParser.ParseBooleanOption(
            context.Request.Query["await_download"].FirstOrDefault(), "await_download") ?? false;
        var id = ResolveRequestedModelId(engine, model)!;
        var plugin = _models.GetTranscriptionPlugin(id)
            ?? throw new HttpApiRequestException(404, $"Unknown model: {id}");
        if (ProviderNotConfiguredResponse(plugin) is { } notConfigured)
        {
            return notConfigured;
        }

        var downloaded = _models.IsDownloaded(id);
        if (!downloaded && !awaitDownload)
        {
            return (409, Serialize(new { error = "Model is not downloaded" }));
        }

        // Download under the model lock with status tracking, like the transcribe route's await_download.
        var loaded = downloaded
            ? await _models.TryLoadModelAsync(id, ct)
            : await _models.TryDownloadAndLoadModelAsync(id, ct);
        if (!loaded)
        {
            return (409, Serialize(new { error = ModelOperationBusy }));
        }

        return (200, Serialize(new Dictionary<string, object?>
        {
            ["engine"] = plugin.ProviderId,
            ["model"] = ModelManagerService.ParsePluginModelId(id).ModelId,
            ["fullId"] = id,
            ["status"] = "ready",
        }));
    }

    private async Task<HttpApiResponse> HandleModelUnloadAsync(HttpContext context, CancellationToken ct)
    {
        var (engine, _) = await ReadModelRequestAsync(context, requireEngine: false, ct);
        var requestedPlugin = engine is null ? null : _models.PluginManager.TranscriptionEngines.FirstOrDefault(
            candidate => string.Equals(candidate.ProviderId, engine, StringComparison.OrdinalIgnoreCase)
                || string.Equals(candidate.PluginId, engine, StringComparison.OrdinalIgnoreCase));
        if (engine is not null && requestedPlugin is null)
        {
            return (404, Serialize(new { error = $"Unknown engine: {engine}" }));
        }

        var (outcome, id) = await _models.TryUnloadModelAsync(requestedPlugin);
        return outcome switch
        {
            ModelUnloadOutcome.Busy => (409, Serialize(new { error = ModelOperationBusy })),
            ModelUnloadOutcome.NothingLoaded => (200, Serialize(
                new { engine = requestedPlugin?.ProviderId, model = (string?)null, status = "unloaded" })),
            ModelUnloadOutcome.OtherEngine => (409, Serialize(new { error = "That engine has no loaded model" })),
            ModelUnloadOutcome.Failed => (409, Serialize(new { error = "This engine cannot unload the model" })),
            _ => (200, Serialize(new
            {
                engine = _models.GetTranscriptionPlugin(id)?.ProviderId,
                model = ModelManagerService.ParsePluginModelId(id!).ModelId,
                status = "unloaded",
            })),
        };
    }

    private async Task<HttpApiResponse> HandleModelDeleteAsync(HttpRequest request, CancellationToken ct)
    {
        var engine = request.Query["engine"].FirstOrDefault()?.Trim();
        var model = request.Query["model"].FirstOrDefault()?.Trim();
        if (string.IsNullOrWhiteSpace(engine) || string.IsNullOrWhiteSpace(model))
        {
            return (400, Serialize(new { error = "Both 'engine' and 'model' are required." }));
        }

        var id = ResolveRequestedModelId(engine, model)!;
        if (_models.ResolveCurrentModelId(_settings.Current.SelectedModelId) == id)
        {
            return (409, Serialize(new { error = "The selected model cannot be deleted" }));
        }

        var plugin = _models.GetTranscriptionPlugin(id)
            ?? throw new HttpApiRequestException(404, $"Unknown model: {id}");
        if (!plugin.SupportsModelDownload)
        {
            return (409, Serialize(new { error = "This engine does not support deleting model files" }));
        }

        if (!_models.IsDownloaded(id))
        {
            return (404, Serialize(new { error = "Downloaded model not found" }));
        }

        var outcome = await _models.TryDeleteModelAsync(id, ct);
        return outcome switch
        {
            ModelDeleteOutcome.Busy => (409, Serialize(new { error = ModelOperationBusy })),
            ModelDeleteOutcome.Loaded => (409, Serialize(new { error = "Unload the model first" })),
            ModelDeleteOutcome.Failed => (500, Serialize(new { error = "Model files could not be deleted" })),
            _ => (200, Serialize(new
            {
                engine = plugin.ProviderId,
                model = ModelManagerService.ParsePluginModelId(id).ModelId,
                status = "deleted",
            })),
        };
    }

    private async Task<HttpApiResponse> HandleTranscribeAsync(
        HttpContext context,
        CancellationToken ct
    )
    {
        // Empty body — answer with the same contract ParseTranscribe would produce.
        if (context.Request.ContentLength == 0)
        {
            return (400, Serialize(new { error = "No audio data provided" }));
        }

        var prepared = await PrepareTranscriptionRequestAsync(context, ct);
        try
        {
            return await RunTranscriptionAsync(prepared.TempPath, prepared.Options, ct);
        }
        finally
        {
            DeleteTemporaryFileBestEffort(prepared.TempPath);
        }
    }

    private static async Task<PreparedTranscriptionRequest> PrepareTranscriptionRequestAsync(
        HttpContext context,
        CancellationToken ct
    )
    {
        var apiRequest = await HttpApiRequestParser.FromHttpContextAsync(
            context,
            MaxTranscribeRequestBytes,
            ct
        );
        var transcribeRequest = HttpApiRequestParser.ParseTranscribe(apiRequest);

        var tempPath = Path.Join(
            Path.GetTempPath(),
            $"{UploadFilePrefix}{Guid.NewGuid():N}.{SanitizeExtension(transcribeRequest.FileExtension)}"
        );
        try
        {
            var fileOptions = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous,
            };
            if (!OperatingSystem.IsWindows())
            {
                fileOptions.UnixCreateMode =
                    UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            await using (var destination = new FileStream(tempPath, fileOptions))
            {
                await destination.WriteAsync(transcribeRequest.AudioData, ct);
            }
            var opts = new TranscriptionRunOptions(
                transcribeRequest.Language,
                transcribeRequest.LanguageHints,
                transcribeRequest.Task,
                transcribeRequest.TargetLanguage,
                transcribeRequest.ResponseFormat,
                transcribeRequest.Prompt,
                transcribeRequest.Engine,
                transcribeRequest.Model,
                transcribeRequest.AwaitDownload,
                transcribeRequest.ApplyCorrections ?? true
            );
            return new PreparedTranscriptionRequest(tempPath, opts);
        }
        catch
        {
            DeleteTemporaryFileBestEffort(tempPath);
            throw;
        }
    }

    /// <summary>
    ///     Deletes uploads a crash or kill left in <paramref name="directory" />: this user's
    ///     regular files with the upload prefix written before <paramref name="cutoffUtc" />.
    ///     Each request deletes its own upload, so only leftovers match.
    /// </summary>
    internal static int RemoveLeftoverUploads(string directory, DateTime cutoffUtc)
    {
        var removed = 0;
        try
        {
            foreach (var path in Directory.EnumerateFiles(directory, UploadFilePrefix + "*"))
            {
                try
                {
                    // No symlinks, other users' files, or uploads an in-flight request may still own.
                    if (!NativeFile.IsOwnedRegularFile(path) || File.GetLastWriteTimeUtc(path) >= cutoffUtc)
                    {
                        continue;
                    }

                    File.Delete(path);
                    removed++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Trace.WriteLine($"[HttpApiService] Could not remove leftover upload: {ex.Message}");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine($"[HttpApiService] Could not scan for leftover uploads: {ex.Message}");
        }

        return removed;
    }

    private static void DeleteTemporaryFileBestEffort(string tempPath)
    {
        try
        {
            File.Delete(tempPath);
        }
        catch
        {
            // Best-effort temp-file cleanup.
        }
    }

    private sealed record TextProcessApiRequest(
        string? Text,
        string? Language,
        string? AppProcess,
        string? Url,
        string? ProfileId
    );

    /// <summary>
    ///     Runs raw text through the final dictation pipeline without inserting or saving it.
    ///     For quality evals; it does not exercise the audio path.
    /// </summary>
    private async Task<HttpApiResponse> HandleTextProcessAsync(HttpContext context, CancellationToken ct)
    {
        var apiRequest = await HttpApiRequestParser.FromHttpContextAsync(context, MaxJsonRequestBytes, ct);
        if (apiRequest.Body.Length == 0)
        {
            return (400, Serialize(new { error = "Missing JSON body" }));
        }

        TextProcessApiRequest? payload;
        try
        {
            payload = JsonSerializer.Deserialize<TextProcessApiRequest>(apiRequest.Body.Span, s_jsonOptions);
        }
        catch (JsonException)
        {
            return (400, Serialize(new { error = "Invalid JSON body" }));
        }

        if (payload is null || string.IsNullOrWhiteSpace(payload.Text))
        {
            return (400, Serialize(new { error = "Missing required field: text" }));
        }

        if (!string.IsNullOrWhiteSpace(payload.Language))
        {
            try
            {
                LanguageSelectionResolver.Resolve(payload.Language);
            }
            catch (InvalidLanguageSelectionException ex)
            {
                return (400, Serialize(new { error = ex.Message, reason = "invalid_language_selection" }));
            }
        }

        TextProcessingResult result;
        try
        {
            result = await _dictation.ProcessTextAsync(
                new TextProcessingRequest(payload.Text, payload.Language, payload.AppProcess, payload.Url, payload.ProfileId),
                ct
            );
        }
        catch (InvalidLanguageSelectionException ex)
        {
            return (400, Serialize(new { error = ex.Message, reason = "invalid_language_selection" }));
        }
        catch (KeyNotFoundException ex)
        {
            return (404, Serialize(new { error = ex.Message, reason = "profile_not_found" }));
        }
        catch (Exception ex) when (ex is NotSupportedException or UnsupportedTranslationException)
        {
            return (501, Serialize(new { error = ex.Message, reason = "not_supported" }));
        }
        catch (PluginRequestException ex) when (!ct.IsCancellationRequested)
        {
            return (502, Serialize(new { error = ex.Message, reason = "provider_failed" }));
        }
        catch (InvalidOperationException ex)
        {
            return (409, Serialize(new { error = ex.Message, reason = "processing_failed" }));
        }

        return (200, Serialize(new
        {
            text = result.Text,
            raw_text = result.RawText,
            language = result.Language,
            profile_id = result.ProfileId,
            profile_name = result.ProfileName,
            cleanup_level = result.CleanupLevel.ToString(),
            engine = result.EngineProviderId,
            model = result.EngineModelId,
            steps = result.Steps.Select(step => new
            {
                name = step.Name,
                milliseconds = step.Milliseconds,
                changed = step.Changed,
                succeeded = step.Succeeded,
            }),
            llm_calls = result.LlmCalls.Select(call => new
            {
                stage = call.Stage,
                provider = call.ProviderId,
                model = call.ModelId,
                ran_locally = call.RanLocally,
                succeeded = call.Succeeded,
            }),
        }));
    }

    private async Task<HttpApiResponse> HandleTranscribeLocalFileAsync(
        HttpContext context,
        CancellationToken ct
    )
    {
        var apiRequest = await HttpApiRequestParser.FromHttpContextAsync(
            context,
            MaxJsonRequestBytes,
            ct
        );
        if (apiRequest.Body.Length == 0)
        {
            return (400, Serialize(new { error = "Missing JSON body" }));
        }

        LocalFileTranscribeRequest? payload;
        try
        {
            payload = JsonSerializer.Deserialize<LocalFileTranscribeRequest>(
                apiRequest.Body.Span,
                s_jsonOptions
            );
        }
        catch (JsonException)
        {
            return (400, Serialize(new { error = "Invalid JSON body" }));
        }

        if (payload is null || string.IsNullOrWhiteSpace(payload.Path))
        {
            return (400, Serialize(new { error = "Missing required field: path" }));
        }

        var (task, responseFormat) = HttpApiRequestParser.ParseTranscriptionOptions(
            payload.Task,
            payload.ResponseFormat
        );
        var opts = new TranscriptionRunOptions(
            payload.Language,
            // ReSharper disable once NullCoalescingConditionIsAlwaysNotNullAccordingToAPIContract -- LanguageHints is deserialized from JSON and can be null when the field is omitted
            payload.LanguageHints ?? [],
            task,
            payload.TargetLanguage,
            responseFormat,
            payload.Prompt,
            payload.Engine,
            payload.Model,
            payload.AwaitDownload,
            payload.ApplyCorrections ?? true
        );
        return await RunTranscriptionAsync(payload.Path, opts, ct, isLocalFile: true);
    }

    // Plugin messages are already credential-redacted, so they can be returned as-is.
    private static HttpApiResponse MapProviderFailure(PluginRequestException ex)
    {
        var (status, reason) = ex.FailureKind switch
        {
            PluginRequestFailureKind.Network
                or PluginRequestFailureKind.Timeout
                or PluginRequestFailureKind.ServerError => (503, "provider_unavailable"),
            PluginRequestFailureKind.RateLimit => (503, "provider_rate_limited"),
            PluginRequestFailureKind.Configuration => (503, "provider_not_configured"),
            PluginRequestFailureKind.Authentication
                or PluginRequestFailureKind.Permission => (502, "provider_authentication_failed"),
            PluginRequestFailureKind.InvalidRequest
                or PluginRequestFailureKind.RequestTooLarge => (502, "provider_rejected_request"),
            _ => (502, "provider_failed"),
        };
        return new HttpApiResponse(status, Serialize(new { error = ex.Message, reason })) { RetryAfter = ex.RetryAfter };
    }

    private static HttpApiResponse MapTranslationFailure(InvalidOperationException ex) => ex switch
    {
        PluginRequestException provider => MapProviderFailure(provider),
        UnusableTranslationException => (422, Serialize(new { error = ex.Message, reason = "translation_failed" })),
        _ => (501, Serialize(new { error = ex.Message, reason = "translation_unsupported_language" })),
    };

    // One answer for every unusable local file, given after the model and option checks,
    // so a caller cannot probe which paths exist.
    private static HttpApiResponse UnreadableLocalFileResponse()
    {
        return (
            422,
            Serialize(
                new
                {
                    error = "The audio file could not be read or decoded. Use an existing, readable audio or video file.",
                    reason = "audio_file_unreadable",
                }
            )
        );
    }

    private async Task<HttpApiResponse?> CheckLocalFileAsync(string path, CancellationToken ct)
    {
        // File.Exists admits FIFOs and device nodes, whose opens can block ffmpeg
        // indefinitely and pin a dispatcher slot — reject them before any probe.
        if (!File.Exists(path) || !NativeFile.IsRegularFile(path))
        {
            return UnreadableLocalFileResponse();
        }

        try
        {
            return await _audioFiles.IsSupportedAsync(path, ct) ? null : UnreadableLocalFileResponse();
        }
        catch (TimeoutException)
        {
            return (
                503,
                Serialize(
                    new
                    {
                        error = "Audio probe timed out",
                        reason = "audio_probe_timeout",
                    }
                )
            );
        }
    }

    private async Task<HttpApiResponse> RunTranscriptionAsync(
        string audioPath,
        TranscriptionRunOptions opts,
        CancellationToken ct,
        bool isLocalFile = false
    )
    {
        var modelId = ResolveRequestedModelId(opts.Engine, opts.Model);
        var resolvedModelId = modelId ?? _settings.Current.SelectedModelId;

        // Ahead of any download, decode or load.
        if (opts.Task == TranscriptionTask.Translate && _models.GetTranslationRejection(resolvedModelId) is not null)
        {
            return TranslationUnsupportedResponse();
        }

        var requestedPlugin = _models.GetTranscriptionPlugin(resolvedModelId);
        if (ProviderNotConfiguredResponse(requestedPlugin) is { } notConfigured)
        {
            return notConfigured;
        }

        // Downloads require explicit opt-in. Local files use a JSON boolean. Uploads use the URL query string.
        if (!opts.AwaitDownload)
        {
            if (
                !string.IsNullOrWhiteSpace(resolvedModelId)
                && !_models.IsDownloaded(resolvedModelId)
            )
            {
                return (
                    503,
                    Serialize(
                        new
                        {
                            error = isLocalFile
                                ? "Model is not downloaded. Set \"await_download\": true in the JSON body or pass --await-download to typewhisper-cli."
                                : "Model is not downloaded. Add await_download=1 to the URL query string to wait for the download.",
                        }
                    )
                );
            }
        }

        var settings = _settings.Current;
        var (languageSelection, languageHints) = ResolveRequestLanguage(opts.Language, opts.LanguageHints, settings);
        string? configuredLanguage;
        bool severalLanguages;

        // Ahead of the upload, so a translation that is certain to fail costs no transcription.
        // Speech that may already be in the target language is checked once the engine reports it.
        var translatesToEnglish = opts.Task == TranscriptionTask.Translate;
        // An engine describes its selected model, so what a different one may report is unknown.
        var namesOtherModel = modelId is not null && requestedPlugin is not null
            && ModelManagerService.ParsePluginModelId(modelId).ModelId != requestedPlugin.SelectedModelId;
        if (!string.IsNullOrWhiteSpace(opts.TargetLanguage)
            && (translatesToEnglish
                || !(namesOtherModel
                    || MayReport(requestedPlugin, languageSelection, languageHints, opts.TargetLanguage))))
        {
            try
            {
                _translation.EnsureCanTranslate(translatesToEnglish ? "en" : null, opts.TargetLanguage);
            }
            catch (InvalidOperationException ex) when (ex is UnsupportedTranslationException or PluginRequestException)
            {
                return MapTranslationFailure(ex);
            }
        }

        // A recognized extension passes the format gate without ffmpeg, but the
        // conversion below requires it — answer as service-unavailable up front
        // (both the local-file and upload routes funnel through here) instead of
        // letting the loader's failure surface as a generic 500.
        if (!_audioFiles.IsImporterAvailable)
        {
            return (
                503,
                Serialize(
                    new
                    {
                        error = "Audio conversion is unavailable because ffmpeg is not installed",
                        reason = "audio_importer_unavailable",
                    }
                )
            );
        }

        if (isLocalFile && await CheckLocalFileAsync(audioPath, ct) is { } refused)
        {
            return refused;
        }

        // Decode audio before acquiring the lease — ffmpeg shells out and
        // must not hold the model lock while no transcription runs.
        byte[] wav;
        try
        {
            wav = await _audioFiles.LoadAudioAsWavAsync(audioPath, ct);
        }
        catch (Exception ex) when (isLocalFile && ex is AudioDecodeException or IOException or UnauthorizedAccessException)
        {
            // ffmpeg's message names the file, so it stays in the log.
            Trace.WriteLine($"[HttpApiService] Local file could not be decoded: {ex.Message}");
            return UnreadableLocalFileResponse();
        }
        catch (TimeoutException)
        {
            return (
                503,
                Serialize(
                    new
                    {
                        error = "Audio conversion timed out",
                        reason = "audio_conversion_timeout",
                    }
                )
            );
        }
        catch (AudioDecodeException ex)
        {
            // ffmpeg's message names the server-side temp file, so it stays in the log.
            Trace.WriteLine($"[HttpApiService] Audio could not be decoded: {ex.Message}");
            return (
                400,
                Serialize(
                    new
                    {
                        error = "Audio could not be decoded",
                        reason = "audio_decode_failed",
                    }
                )
            );
        }

        // Hold the lease only around TranscribeAsync so no concurrent caller
        // can swap the shared plugin's model mid-run.
        PluginTranscriptionResult result;
        string engineProviderId;
        string? selectedModelId;
        bool engineSupportsTranslation;

        ModelManagerService.TranscriptionLease lease;
        try
        {
            lease = await _models.AcquireTranscriptionAsync(modelId, cancellationToken: ct);
        }
        catch (InvalidOperationException ex) when (!ModelManagerService.IsDownloadFailure(ex))
        {
            return (503, Serialize(new { error = "No model loaded" }));
        }

        await using (lease)
        {
            var plugin = lease.Plugin;
            // An engine may accept a model it doesn't list and run its default instead. Checked once
            // selected, because other engines run an unlisted model as named.
            if (!string.IsNullOrWhiteSpace(opts.Model)
                && ModelManagerService.IsPluginModel(opts.Model)
                && resolvedModelId is not null
                && ModelManagerService.ParsePluginModelId(resolvedModelId).ModelId is var namedModel
                && plugin.SelectedModelId != namedModel
                && plugin.TranscriptionModels.All(candidate => candidate.Id != namedModel))
            {
                throw new HttpApiRequestException(404, $"Unknown model: {opts.Model}");
            }

            // Not ignored like dictation's global setting: an explicit task gets refused. Checked
            // here because the engine flag reflects the requested model only once leased.
            if (opts.Task == TranscriptionTask.Translate && !CanTranslate(plugin))
            {
                return TranslationUnsupportedResponse();
            }

            (languageSelection, languageHints) = plugin.ResolveEffectiveLanguage(languageSelection, languageHints);
            configuredLanguage = languageSelection.LanguageTag;
            severalLanguages = plugin.HasSeveralLanguages([configuredLanguage, .. languageHints]);
            // Engines without native hints would otherwise lose every hint the selection
            // does not already express.
            var unexpressedHints = languageHints.Count(hint =>
                !string.Equals(hint, configuredLanguage, StringComparison.OrdinalIgnoreCase));
            var prompt = TranscriptionPromptComposer.ForApi(
                plugin,
                TranscriptionPromptComposer.MergeText(
                    opts.Prompt,
                    !plugin.SupportsLanguageHints && unexpressedHints > 0
                        ? BuildLanguageHintsPrompt(languageHints)
                        : null
                ),
                _dictionary.GetEnabledTerms()
            );
            try
            {
                result = await plugin.TranscribeAsync(
                    wav,
                    languageSelection,
                    languageHints,
                    opts.Task == TranscriptionTask.Translate,
                    prompt,
                    ct
                );
            }
            catch (TimeoutException) when (!ct.IsCancellationRequested)
            {
                return (503, Serialize(new { error = "Transcription provider timed out", reason = "provider_unavailable" }));
            }
            catch (PluginRequestException ex) when (!ct.IsCancellationRequested)
            {
                Trace.WriteLine($"[HttpApiService] Transcription provider failed ({ex.FailureKind}): {ex.Message}");
                return MapProviderFailure(ex);
            }
            engineProviderId = plugin.ProviderId;
            selectedModelId = plugin.SelectedModelId;
            engineSupportsTranslation = plugin.SupportsTranslation;
        }

        if (!settings.TranscribeShortQuietClipsAggressively)
        {
            result = TerminalHallucinationTrimmer.Trim(result);
        }

        // An engine that ignores the translate task returns source-language text; reporting
        // Translate downstream would make number normalization treat it as English.
        var effectiveTask =
            opts.Task == TranscriptionTask.Translate && engineSupportsTranslation
                ? TranscriptionTask.Translate
                : TranscriptionTask.Transcribe;

        var translate = opts.Task == TranscriptionTask.Translate;
        var rescoreEligible = _vocabularyRescoring.IsEligible(
            result.TokenTimings,
            translate,
            engineProviderId,
            selectedModelId
        );
        var pipelineText = result.Text;
        if (rescoreEligible)
        {
            var refined = await _vocabularyRescoring.RefineAsync(
                new VocabularyRescoringInput(
                    Guid.NewGuid(),
                    pipelineText,
                    wav,
                    result.TokenTimings,
                    translate,
                    engineProviderId,
                    selectedModelId
                ),
                ct
            );
            pipelineText = refined.Text;
            // The service re-checks eligibility; a model or settings change in between
            // must not leave the text booster disabled as well.
            rescoreEligible = refined.Eligible;
        }

        var processed = await _pipeline.ProcessAsync(
            pipelineText,
            new PipelineOptions
            {
                VocabularyBooster = !rescoreEligible && settings.VocabularyBoostingEnabled
                    ? _vocabularyBoosting.Apply
                    : null,
                DictionaryCorrector = opts.ApplyCorrections ? _dictionary.ApplyCorrections : null,
                TranscriptionTask = effectiveTask,
                DetectedLanguage = result.DetectedLanguage,
                ConfiguredLanguage = configuredLanguage,
                ConfiguredLanguageCandidates = AppSettings.NormalizeLanguageHints([configuredLanguage, .. languageHints]),
                TranscriptionNumberNormalizationEnabled =
                    settings.TranscriptionNumberNormalizationEnabled,
                EnglishOutputVariant = settings.EnglishOutputVariant,
                GermanOutputVariant = settings.GermanOutputVariant,
                ShortUtterancePunctuationEnabled = settings.ShortUtterancePunctuationEnabled,
            },
            ct
        );

        var finalText = processed.Text;
        string? untranslatedSegments = null;
        // An engine that translated reports the spoken language, but its text is English.
        var engineTranslated = effectiveTask == TranscriptionTask.Translate;
        var sourceLanguage = engineTranslated
            ? "en"
            : KnownLanguage(result.DetectedLanguage)
                ?? RequestedLanguage(opts)
                ?? (severalLanguages ? null : configuredLanguage)
                ?? "auto";
        var needsTranslation = !string.IsNullOrWhiteSpace(opts.TargetLanguage)
            && !TranslationLanguageCode.IsSame(sourceLanguage, opts.TargetLanguage);
        var outputLanguage = needsTranslation || (engineTranslated && !string.IsNullOrWhiteSpace(opts.TargetLanguage))
            ? opts.TargetLanguage
            : result.DetectedLanguage;
        var responseSegments = result.Segments;
        var returnsSegments = opts.ResponseFormat is "verbose_json" or "srt" or "vtt";
        if (engineTranslated && returnsSegments)
        {
            // Before the dictionary, as in the full text, so its corrections win.
            responseSegments = responseSegments.Select(segment => segment with
            {
                Text = EnglishOutputNormalizationService.NormalizeText(
                    segment.Text,
                    settings.EnglishOutputVariant,
                    effectiveTask,
                    translationTarget: opts.TargetLanguage),
            }).ToList();
        }

        if (opts.ApplyCorrections && returnsSegments && responseSegments.Count > 0)
        {
            // Preview avoids double-counting dictionary usage already recorded by the full-text pass.
            var corrected = _dictionary.PreviewSegmentCorrections(responseSegments.Select(s => s.Text).ToList());
            responseSegments = responseSegments.Select((segment, index) =>
                segment with { Text = corrected[index] }).ToList();
        }
        if (!string.IsNullOrWhiteSpace(opts.TargetLanguage))
        {
            if (sourceLanguage == "auto"
                && RefusesUnknownSourceLanguage(opts.TargetLanguage)
                && (!TranslationText.IsBlank(finalText)
                    || (returnsSegments && responseSegments.Any(segment => !TranslationText.IsBlank(segment.Text)))))
            {
                return SourceLanguageUnknownResponse();
            }

            try
            {
                var fullTextTranslated = false;
                // Subtitles are built from the segments alone.
                if (opts.ResponseFormat is not ("srt" or "vtt"))
                {
                    try
                    {
                        finalText = await _translation.TranslateAsync(
                            finalText,
                            sourceLanguage,
                            opts.TargetLanguage,
                            ct: ct
                        );
                        fullTextTranslated = true;
                    }
                    catch (UnusableTranslationException)
                        when (opts.ResponseFormat == "verbose_json"
                            && responseSegments.Any(segment => !TranslationText.IsBlank(segment.Text)))
                    {
                        // The translated segments supply the text below.
                    }
                }

                // The API translates after the pipeline, so respell the translated text here —
                // but only when the translator actually ran: it returns the input untouched when
                // source and target are the same language, and that text already carries the
                // dictionary's corrections, which a second respelling would override.
                if (needsTranslation)
                {
                    finalText = EnglishOutputNormalizationService.NormalizeText(
                        finalText,
                        settings.EnglishOutputVariant,
                        effectiveTask,
                        result.DetectedLanguage,
                        configuredLanguage,
                        opts.LanguageHints,
                        opts.TargetLanguage
                    );
                    finalText = GermanOutputNormalizationService.NormalizeText(
                        finalText,
                        settings.GermanOutputVariant,
                        effectiveTask,
                        result.DetectedLanguage,
                        configuredLanguage,
                        opts.LanguageHints,
                        opts.TargetLanguage
                    );

                    if (returnsSegments && responseSegments.Count > 0)
                    {
                        var translated = await _translation.TranslateSegmentsAsync(
                            responseSegments.Select(s => s.Text).ToList(),
                            sourceLanguage,
                            opts.TargetLanguage,
                            ct: ct
                        );
                        var untranslated = Enumerable.Range(0, translated.Count)
                            .Where(index => translated[index] is null).ToList();
                        if (untranslated.Count > 0)
                        {
                            // One short segment must not fail a whole file, but nothing translated is a failure.
                            if (!fullTextTranslated && translated.All(TranslationText.IsBlank))
                            {
                                throw new UnusableTranslationException(sourceLanguage, opts.TargetLanguage);
                            }

                            untranslatedSegments = string.Join(',', untranslated);
                        }

                        responseSegments = responseSegments.Select((segment, index) =>
                        {
                            if (translated[index] is not { } translatedText)
                            {
                                return segment;
                            }

                            var text = EnglishOutputNormalizationService.NormalizeText(
                                translatedText,
                                settings.EnglishOutputVariant,
                                effectiveTask,
                                result.DetectedLanguage,
                                configuredLanguage,
                                opts.LanguageHints,
                                translationTarget: opts.TargetLanguage
                            );
                            text = GermanOutputNormalizationService.NormalizeText(
                                text,
                                settings.GermanOutputVariant,
                                effectiveTask,
                                result.DetectedLanguage,
                                configuredLanguage,
                                opts.LanguageHints,
                                translationTarget: opts.TargetLanguage
                            );
                            return segment with { Text = text };
                        }).ToList();
                        if (!fullTextTranslated)
                        {
                            finalText = string.Join(' ', responseSegments.Select(segment => segment.Text.Trim()));
                        }
                    }
                }
            }
            catch (SegmentTranslationMismatchException ex)
            {
                return (502, Serialize(new { error = ex.Message, reason = "translation_mismatch" }));
            }
            catch (InvalidOperationException ex) when (!ct.IsCancellationRequested
                && ex is UnsupportedTranslationException or UnusableTranslationException or PluginRequestException)
            {
                Trace.WriteLine(
                    $"[HttpApiService] Translation failed: {(ex as PluginRequestException)?.FailureKind.ToString() ?? ex.GetType().Name}");
                return MapTranslationFailure(ex);
            }
        }

        // ReSharper disable once ConvertIfStatementToSwitchStatement -- each format returns a differently built body; a switch would nest the subtitle validation.
        if (opts.ResponseFormat == "text")
        {
            return new HttpApiResponse(200, finalText, "text/plain; charset=utf-8");
        }

        if (opts.ResponseFormat is "srt" or "vtt")
        {
            var previousStart = double.NegativeInfinity;
            if (responseSegments.Count == 0)
            {
                throw new HttpApiRequestException(422, "Subtitle output requires valid segment timestamps.");
            }

            var subtitles = new List<TranscriptionSegment>(responseSegments.Count);
            foreach (var segment in responseSegments)
            {
                var start = Math.Round(segment.Start * 1000);
                var end = Math.Round(segment.End * 1000);
                if (!double.IsFinite(segment.Start) || !double.IsFinite(segment.End)
                    || segment.Start < 0 || end <= start || segment.Start < previousStart)
                {
                    throw new HttpApiRequestException(422, "Subtitle output requires valid segment timestamps.");
                }

                previousStart = segment.Start;
                subtitles.Add(new TranscriptionSegment(
                    segment.Text.Replace("\r\n", "\n").Replace('\r', '\n').Trim(), start / 1000, end / 1000));
            }

            return opts.ResponseFormat == "srt"
                ? new HttpApiResponse(200, SubtitleExporter.ToSrt(subtitles), "application/x-subrip; charset=utf-8")
                    { UntranslatedSegments = untranslatedSegments }
                : new HttpApiResponse(200, SubtitleExporter.ToWebVtt(subtitles), "text/vtt; charset=utf-8")
                    { UntranslatedSegments = untranslatedSegments };
        }

        if (opts.ResponseFormat.Equals("verbose_json", StringComparison.OrdinalIgnoreCase))
        {
            return new HttpApiResponse(
                200,
                Serialize(
                    new
                    {
                        text = finalText,
                        language = outputLanguage,
                        duration = result.DurationSeconds,
                        noSpeechProbability = result.NoSpeechProbability,
                        engine = engineProviderId,
                        model = selectedModelId,
                        segments = responseSegments.Select(segment => new
                        {
                            text = segment.Text,
                            start = segment.Start,
                            end = segment.End,
                            noSpeechProbability = segment.NoSpeechProbability,
                        }),
                    }
                )
            ) { UntranslatedSegments = untranslatedSegments };
        }

        return (
            200,
            Serialize(
                new
                {
                    text = finalText,
                    language = outputLanguage,
                    duration = result.DurationSeconds,
                    noSpeechProbability = result.NoSpeechProbability,
                    engine = engineProviderId,
                    model = selectedModelId,
                }
            )
        );
    }

    private (int, string) HandleHistorySearch(HttpRequest request)
    {
        var query = request.Query["q"].ToString();
        var limit = int.TryParse(request.Query["limit"].ToString(), out var parsedLimit)
            ? parsedLimit
            : 50;
        var offset = int.TryParse(request.Query["offset"].ToString(), out var parsedOffset)
            ? parsedOffset
            : 0;

        var (matches, fileProblem) = _history.SearchWithStatus(_historySearch is null ? query : "");
        if (fileProblem is { IsUnreadable: true })
        {
            return (503, Serialize(new { error = "The History file could not be read" }));
        }

        // Failed records exist so the History UI can offer a retry; they carry no usable text, so
        // the API sees only successes — the same rule the exports and TotalRecords follow.
        // A search lists ranked full-text matches first; see HistorySearchService. Offset paging over a search is
        // best-effort: the ranking shifts while the index catches up, even with History unchanged, so pages can
        // repeat or skip an entry.
        // Without a search the newest comes first, also when an older dictation was saved later.
        var records = (string.IsNullOrWhiteSpace(query)
                ? [.. matches.OrderByDescending(record => record.Timestamp)]
                : _historySearch?.Search(matches, query) ?? matches)
            .Where(record => record.Status == TranscriptionRecordStatus.Succeeded)
            .ToArray();

        var paged = records
            .Skip(offset)
            .Take(limit)
            .Select(record => new
            {
                id = record.Id,
                timestamp = record.Timestamp.ToString("O"),
                text = record.FinalText,
                rawText = record.RawText,
                app = record.AppProcessName,
                duration = record.DurationSeconds,
                language = record.Language,
                engine = record.EngineUsed,
                model = record.ModelUsed,
                profile = record.ProfileName,
                words = record.WordCount,
            });

        // ReSharper disable once InvertIf -- the warning is the special case; the normal answer stays last.
        if (fileProblem is not null)
        {
            const string warning =
                "The History file was damaged and set aside, so earlier entries are missing. See the History page.";
            return (200, Serialize(new { total = records.Length, offset, limit, records = paged, warning }));
        }

        return (
            200,
            Serialize(
                new { total = records.Length, offset, limit, records = paged }
            )
        );
    }

    private (int, string) HandleHistoryDelete(HttpRequest request)
    {
        var id = request.Query["id"].ToString();
        if (string.IsNullOrWhiteSpace(id))
        {
            return (400, Serialize(new { error = "Missing id parameter" }));
        }

        _history.DeleteRecord(id);
        return (200, Serialize(new { deleted = true, id }));
    }

    private (int, string) HandleProfilesList()
    {
        var profiles = _profiles.Profiles.Select(profile => new
        {
            id = profile.Id,
            name = profile.Name,
            isEnabled = profile.IsEnabled,
            priority = profile.Priority,
            processNames = profile.ProcessNames,
            urlPatterns = profile.UrlPatterns,
            inputLanguage = profile.InputLanguage,
            inputLanguageHints = profile.InputLanguageHints,
            translationTarget = profile.TranslationTarget,
            selectedTask = profile.SelectedTask,
            modelOverride = profile.TranscriptionModelOverride,
            promptActionId = profile.PromptActionId,
        }).ToArray();

        return (200, Serialize(new { rules = profiles, profiles }));
    }

    private (int, string) HandleProfileToggle(HttpRequest request)
    {
        var id = request.Query["id"].ToString();
        if (string.IsNullOrWhiteSpace(id))
        {
            return (400, Serialize(new { error = "Missing id parameter" }));
        }

        var profiles = _profiles.Profiles;
        var current = profiles.FirstOrDefault(profile => profile.Id == id);
        if (current is null)
        {
            return (404, Serialize(new { error = "Profile not found" }));
        }

        if (!current.IsEnabled)
        {
            var hotkeyValidation = _hotkeys.ValidateProfileHotkeyCandidate(
                current.HotkeyData,
                current.HotkeyBehavior,
                current.PromptActionId,
                current.Id,
                _promptActions.Actions,
                profiles
            );
            if (!hotkeyValidation.IsValid)
            {
                var (reason, error) = GetProfileToggleValidationFailure(
                    hotkeyValidation.Status
                );
                return (409, Serialize(new { error, reason }));
            }
        }

        // Snapshot-then-toggle: a concurrent enable can slip through; dynamic
        // reconciliation rejects the loser and logs it.
        var profile = _profiles.ToggleProfileEnabled(id);
        if (profile is null)
        {
            return (404, Serialize(new { error = "Profile not found" }));
        }

        var isEnabled = profile.IsEnabled;
        return (200, Serialize(new { id, name = profile.Name, isEnabled }));
    }

    private static (string Reason, string Error) GetProfileToggleValidationFailure(
        HotkeyCandidateValidationStatus status
    )
    {
        return status switch
        {
            HotkeyCandidateValidationStatus.Malformed =>
                ("hotkey-malformed", "Profile hotkey cannot be enabled because it is malformed."),
            HotkeyCandidateValidationStatus.ReservedBySystem =>
                (
                    "hotkey-reserved",
                    "Profile hotkey cannot be enabled because Ctrl+Alt+F1-F12 switch the Linux virtual terminal."
                ),
            HotkeyCandidateValidationStatus.MissingEnabledPromptAction =>
                (
                    "prompt-action-required",
                    "Profile hotkey cannot be enabled because its selected-text prompt action is missing or disabled."
                ),
            HotkeyCandidateValidationStatus.CollidesWithFixedBinding
                or HotkeyCandidateValidationStatus.CollidesWithPromptAction
                or HotkeyCandidateValidationStatus.CollidesWithProfile =>
                (
                    "hotkey-collision",
                    "Profile hotkey cannot be enabled because it conflicts with an enabled shortcut."
                ),
            // A future non-collision status must not masquerade as a collision.
            _ =>
                (
                    "hotkey-invalid",
                    "Profile hotkey cannot be enabled."
                ),
        };
    }

    private async Task<(int, string)> HandleRecorderStartAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.Query.Count != 0 || await request.Body.ReadAsync(new byte[1], ct) != 0)
        {
            return (400, Serialize(new { error = "This endpoint accepts no parameters" }));
        }

        // Starting first tries to save a recording that could not be saved before.
        if (_recorder.State is not (RecorderState.Ready or RecorderState.Unsaved))
        {
            return (409, Serialize(new { error = "A recorder session is already active" }));
        }

        try
        {
            if (!await _recorder.StartAsync(RecorderStartSource.Api))
            {
                return (409, Serialize(new { error = "Failed to start recording" }));
            }

            return (200, Serialize(new { started = true, id = _recorder.ActiveSessionId, status = "recording" }));
        }
        catch (RecorderUnsavedException ex)
        {
            return (409, Serialize(new
            {
                error = "The last recording could not be saved. Save or discard it on the Recorder page first",
                reason = SaveFailureReason(ex.Failure),
            }));
        }
        catch (InvalidOperationException)
        {
            return (409, Serialize(new { error = "A recorder session is already active" }));
        }
        catch
        {
            return (500, Serialize(new { error = "Failed to start recording" }));
        }
    }

    private async Task<(int, string)> HandleRecorderStopAsync()
    {
        if (!_recorder.IsSessionActive)
        {
            return (409, Serialize(new { error = "No recorder session is active" }));
        }

        var id = _recorder.ActiveSessionId;
        try
        {
            var result = await _recorder.StopAsync();
            if (result is null)
            {
                return (409, Serialize(new { error = "No audio captured", id, status = "failed" }));
            }

            return (200, Serialize(new
            {
                stopped = true,
                id = result.SessionId,
                status = "completed",
                outputFile = result.FilePath,
                durationSeconds = result.Duration.TotalSeconds,
            }));
        }
        catch (InvalidOperationException) when (
            _recorder.TryGetSession(id!, out var snapshot) && snapshot.Status == "completed")
        {
            return (409, Serialize(new { error = "No recorder session is active" }));
        }
        catch (Exception ex)
        {
            return (500, Serialize(new
            {
                error = "Failed to save recording",
                id,
                status = "failed",
                reason = SaveFailureReason(RecorderSaveFailure.From(ex)),
            }));
        }
    }

    private static string SaveFailureReason(RecorderSaveFailure failure) => failure.Kind switch
    {
        RecorderSaveFailureKind.NoPermission => "no_permission",
        RecorderSaveFailureKind.DiskFull => "disk_full",
        _ => "other",
    };

    private (int, string) HandleRecorderStatus()
    {
        return (200, Serialize(new
        {
            recording = _recorder.IsSessionActive,
            state = _recorder.State switch
            {
                RecorderState.Recording => "recording",
                RecorderState.Paused => "paused",
                RecorderState.Saving => "saving",
                _ => "idle",
            },
            id = _recorder.ActiveSessionId,
            durationSeconds = _recorder.ActiveDuration.TotalSeconds,
            unsavedRecording = _recorder.State == RecorderState.Unsaved,
        }));
    }

    private (int, string) HandleRecorderSession(HttpRequest request)
    {
        if (request.Query.Count != 1 || !request.Query.TryGetValue("id", out var values)
            || values.Count != 1 || !Guid.TryParse(values[0], out var id))
        {
            return (400, Serialize(new { error = "Missing or invalid id" }));
        }

        return _recorder.TryGetSession(id.ToString(), out var snapshot)
            ? (200, Serialize(snapshot))
            : (404, Serialize(new { error = "Recorder session not found" }));
    }

    private async Task<(int, string)> HandleDictationStartAsync()
    {
        if (_dictation.IsRecording)
        {
            return (409, Serialize(new { error = "Already recording" }));
        }

        var sessionId = await _dictation.StartAsync();

        // Orchestrator can bail silently (no device, load failure, gate held);
        // reflect actual state in the response.
        if (!_dictation.IsRecording)
        {
            return (409, Serialize(new { error = "Failed to start dictation" }));
        }

        // sessionId <= 0 means this call didn't allocate the session — a concurrent
        // start or hotkey toggle already owned the gate. Return 409 rather than
        // handing back sessionId: 0 that a polling client would never resolve.
        if (sessionId <= 0)
        {
            return (
                409,
                Serialize(new { error = "Another dictation start is already in progress" })
            );
        }

        return (200, Serialize(new { started = true, sessionId }));
    }

    private (int, string) HandleDictationTranscription(HttpRequest request)
    {
        var sessionIdRaw = request.Query["sessionId"].ToString();
        if (string.IsNullOrWhiteSpace(sessionIdRaw) || !int.TryParse(sessionIdRaw, out var sessionId))
        {
            return (400, Serialize(new { error = "Missing or invalid sessionId" }));
        }

        if (_sessionResults.TryGet(sessionId, out var stored))
        {
            return (
                200,
                Serialize(
                    new
                    {
                        state = stored.Status,
                        text = stored.Text,
                        rawText = stored.RawText,
                        language = stored.Language,
                        durationSeconds = stored.DurationSeconds,
                        engine = stored.EngineUsed,
                        model = stored.ModelUsed,
                        message = stored.Message,
                    }
                )
            );
        }

        return _dictation.IsSessionInFlight(sessionId)
            ? (200, Serialize(new { state = "in_progress" }))
            : (200, Serialize(new { state = "not_found" }));
    }

    private async Task<(int, string)> HandleDictationStopAsync(Action releaseSlot)
    {
        if (!_dictation.IsRecording)
        {
            return (409, Serialize(new { error = "Not recording" }));
        }

        // StopAsync also waits for the text, possibly for minutes. Free the slot once the recording
        // has ended, so waiting stops cannot block the next one.
        _dictation.RecordingStateChanged += OnRecordingStateChanged;
        try
        {
            await _dictation.StopAsync();
        }
        finally
        {
            _dictation.RecordingStateChanged -= OnRecordingStateChanged;
        }

        return _dictation.IsRecording
            ? (409, Serialize(new { error = "Failed to stop dictation" }))
            : (200, Serialize(new { stopped = true }));

        void OnRecordingStateChanged(object? sender, bool recording)
        {
            if (!recording)
            {
                releaseSlot();
            }
        }
    }

    private async Task<(int, string)> HandleBrowserContextAsync(HttpContext context, CancellationToken ct)
    {
        if (context.Request.Query.Count != 0)
        {
            return (400, Serialize(new { error = "This endpoint accepts no query parameters" }));
        }

        // Ordered by arrival, before any wait (body or foreground lookup), so a slower earlier report can't
        // override a later one.
        var sequence = _browserContext?.BeginReport() ?? 0;
        var apiRequest = await HttpApiRequestParser.FromHttpContextAsync(context, MaxJsonRequestBytes, ct);
        var report = HttpApiRequestParser.ParseBrowserContext(apiRequest.Body);
        BrowserExtensionReport? stored = null;
        // ReSharper disable once InvertIf -- both paths share the response built below; an early return would duplicate it.
        if (_browserContext is not null)
        {
            // The report belongs to whatever is in front now; the extension sends it when its window gains focus.
            ActiveWindowSnapshot? foreground = null;
            if (report.Focused && _activeWindow is not null)
            {
                using var snapshotCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                snapshotCts.CancelAfter(TimeSpan.FromMilliseconds(500));
                try
                {
                    foreground = await _activeWindow.GetActiveWindowSnapshotAsync(snapshotCts.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // No foreground within the budget: the report is ignored rather than misattributed.
                }
            }

            stored = _browserContext.Report(
                sequence,
                report.ClientId,
                report.Focused,
                BrowserExtensionContextStore.NormalizeUrl(report.Url),
                BrowserExtensionContextStore.NormalizeTitle(report.Title),
                foreground
            );
        }

        return (
            200,
            Serialize(
                new
                {
                    status = !report.Focused ? "cleared" : stored is not null ? "active" : "ignored",
                    processName = stored?.ProcessName,
                    url = stored?.Url,
                }
            )
        );
    }

    private (int, string) HandleDictationStatus()
    {
        return (
            200,
            Serialize(
                new
                {
                    state = _dictation.IsRecording ? "recording" : "idle",
                    isRecording = _dictation.IsRecording,
                    activeModel = _models.ActiveModelId,
                }
            )
        );
    }

    private (int, string) HandleGetDictionaryTerms()
    {
        var terms = _dictionary.GetEnabledTerms();
        return (200, Serialize(new { terms, count = terms.Count }));
    }

    private async Task<(int, string)> HandlePutDictionaryTermsAsync(
        HttpContext context,
        CancellationToken ct
    )
    {
        var apiRequest = await HttpApiRequestParser.FromHttpContextAsync(
            context,
            MaxJsonRequestBytes,
            ct
        );
        if (apiRequest.Body.Length == 0)
        {
            return (400, Serialize(new { error = "Missing JSON body" }));
        }

        DictionaryTermsRequest? payload;
        try
        {
            payload = JsonSerializer.Deserialize<DictionaryTermsRequest>(
                apiRequest.Body.Span,
                s_jsonOptions
            );
        }
        catch (JsonException)
        {
            return (400, Serialize(new { error = "Invalid JSON body" }));
        }

        if (payload is null)
        {
            return (400, Serialize(new { error = "Invalid JSON body" }));
        }

        if (payload.Terms is null)
        {
            return (400, Serialize(new { error = "Missing required field: terms" }));
        }

        if (payload.Terms.Any(term => term is null))
        {
            return (400, Serialize(new { error = "Each item in terms must be a string" }));
        }

        _dictionary.SetTerms(payload.Terms!, payload.Replace ?? false);
        var terms = _dictionary.GetEnabledTerms();
        return (200, Serialize(new { terms, count = terms.Count }));
    }

    private async Task<(int, string)> HandleDeleteDictionaryTermAsync(
        HttpContext context,
        CancellationToken ct
    )
    {
        var apiRequest = await HttpApiRequestParser.FromHttpContextAsync(
            context,
            MaxJsonRequestBytes,
            ct
        );
        if (apiRequest.Body.Length == 0)
        {
            return (400, Serialize(new { error = "Missing JSON body: { \"term\": \"...\" }" }));
        }

        DictionaryTermDeleteRequest? payload;
        try
        {
            payload = JsonSerializer.Deserialize<DictionaryTermDeleteRequest>(
                apiRequest.Body.Span,
                s_jsonOptions
            );
        }
        catch (JsonException)
        {
            return (400, Serialize(new { error = "Invalid JSON body" }));
        }

        if (payload is null || string.IsNullOrWhiteSpace(payload.Term))
        {
            return (400, Serialize(new { error = "Missing required field: term" }));
        }

        var deleted = _dictionary.DeleteTerm(payload.Term);
        var count = _dictionary.GetEnabledTerms().Count;
        return (200, Serialize(new { deleted, term = payload.Term, count }));
    }

    private (int, string) HandleGetDictionaryCorrections()
    {
        var corrections = _dictionary.GetCorrections();
        return (
            200,
            Serialize(
                new
                {
                    corrections = corrections.Select(c => new
                    {
                        original = c.Original, replacement = c.Replacement, caseSensitive = c.CaseSensitive,
                        isRegex = c.IsRegex,
                    }),
                    count = corrections.Count,
                }
            )
        );
    }

    private async Task<(int, string)> HandlePutDictionaryCorrectionAsync(
        HttpContext context,
        CancellationToken ct
    )
    {
        var apiRequest = await HttpApiRequestParser.FromHttpContextAsync(
            context,
            MaxJsonRequestBytes,
            ct
        );
        if (apiRequest.Body.Length == 0)
        {
            return (400, Serialize(new { error = "Missing JSON body" }));
        }

        CorrectionUpsertRequest? payload;
        try
        {
            payload = JsonSerializer.Deserialize<CorrectionUpsertRequest>(
                apiRequest.Body.Span,
                s_jsonOptions
            );
        }
        catch (JsonException)
        {
            return (400, Serialize(new { error = "Invalid JSON body" }));
        }

        if (payload is null || string.IsNullOrWhiteSpace(payload.Original))
        {
            return (400, Serialize(new { error = "Missing required field: original" }));
        }

        // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract -- Replacement is deserialized from JSON and can be null when the field is omitted
        if (payload.Replacement is null)
        {
            return (400, Serialize(new { error = "Missing required field: replacement" }));
        }

        _dictionary.UpsertCorrection(
            payload.Original,
            payload.Replacement,
            payload.CaseSensitive ?? false
        );
        var corrections = _dictionary.GetCorrections();
        return (
            200,
            Serialize(
                new
                {
                    corrections = corrections.Select(c => new
                    {
                        original = c.Original, replacement = c.Replacement, caseSensitive = c.CaseSensitive,
                        isRegex = c.IsRegex,
                    }),
                    count = corrections.Count,
                }
            )
        );
    }

    private async Task<(int, string)> HandleDeleteDictionaryCorrectionAsync(
        HttpContext context,
        CancellationToken ct
    )
    {
        var apiRequest = await HttpApiRequestParser.FromHttpContextAsync(
            context,
            MaxJsonRequestBytes,
            ct
        );
        if (apiRequest.Body.Length == 0)
        {
            return (400, Serialize(new { error = "Missing JSON body" }));
        }

        CorrectionDeleteRequest? payload;
        try
        {
            payload = JsonSerializer.Deserialize<CorrectionDeleteRequest>(
                apiRequest.Body.Span,
                s_jsonOptions
            );
        }
        catch (JsonException)
        {
            return (400, Serialize(new { error = "Invalid JSON body" }));
        }

        if (payload is null || string.IsNullOrWhiteSpace(payload.Original))
        {
            return (400, Serialize(new { error = "Missing required field: original" }));
        }

        var deleted = _dictionary.DeleteCorrection(payload.Original);
        var corrections = _dictionary.GetCorrections();
        return (
            200,
            Serialize(
                new
                {
                    deleted,
                    corrections = corrections.Select(c => new
                    {
                        original = c.Original, replacement = c.Replacement, caseSensitive = c.CaseSensitive,
                        isRegex = c.IsRegex,
                    }),
                    count = corrections.Count,
                }
            )
        );
    }

    internal string? ResolveRequestedModelId(string? requestedEngine, string? requestedModel)
    {
        if (
            !string.IsNullOrWhiteSpace(requestedModel)
            && ModelManagerService.IsPluginModel(requestedModel)
        )
        {
            return _models.ResolveCurrentModelId(requestedModel);
        }

        if (!string.IsNullOrWhiteSpace(requestedEngine))
        {
            var engine = _models.PluginManager.TranscriptionEngines.FirstOrDefault(candidate =>
                string.Equals(
                    candidate.ProviderId,
                    requestedEngine,
                    StringComparison.OrdinalIgnoreCase
                )
                || string.Equals(
                    candidate.PluginId,
                    requestedEngine,
                    StringComparison.OrdinalIgnoreCase
                )
            );
            if (engine is null)
            {
                throw new HttpApiRequestException(404, $"Unknown engine: {requestedEngine}");
            }

            var model = string.IsNullOrWhiteSpace(requestedModel)
                ? engine.SelectedModelId ?? (engine.TranscriptionModels.Count > 0 ? engine.TranscriptionModels[0] : null)?.Id
                : requestedModel;
            // A retired ID resolves to its current model.
            var current = string.IsNullOrWhiteSpace(model)
                ? null
                : ModelManagerService.FindTranscriptionModel(engine.TranscriptionModels, model);
            if (current is null)
            {
                throw new HttpApiRequestException(
                    404,
                    $"Unknown model for engine {requestedEngine}: {requestedModel}"
                );
            }

            return ModelManagerService.GetPluginModelId(engine.GetTranscriptionSelectionId(), current.Id);
        }

        if (string.IsNullOrWhiteSpace(requestedModel))
        {
            return _models.ResolveCurrentModelId(_settings.Current.SelectedModelId);
        }

        // A bare model id is no longer globally unique: multiple engines/profiles
        // can advertise the same id. Don't silently route to the first match —
        // require the caller to disambiguate with an explicit engine.
        var matches = ModelManagerService.FindTranscriptionModels(_models.PluginManager.TranscriptionEngines, requestedModel);

        return matches.Count switch
        {
            0 => throw new HttpApiRequestException(404, $"Unknown model: {requestedModel}"),
            > 1 => throw new HttpApiRequestException(
                400,
                $"Ambiguous model '{requestedModel}': provided by multiple engines. "
                    + "Specify the engine explicitly or use the full plugin-qualified model id."
            ),
            _ => ModelManagerService.GetPluginModelId(matches[0].Engine.GetTranscriptionSelectionId(), matches[0].Model.Id),
        };
    }

    private static Task WriteJsonAsync(
        HttpResponse response,
        int statusCode,
        string body,
        string? origin,
        CancellationToken ct
    )
    {
        return WriteResponseAsync(response, new HttpApiResponse(statusCode, body), origin, ct);
    }

    private static async Task WriteResponseAsync(
        HttpResponse response,
        HttpApiResponse apiResponse,
        string? origin,
        CancellationToken ct
    )
    {
        response.StatusCode = apiResponse.StatusCode;
        response.ContentType = apiResponse.ContentType;
        if (!string.IsNullOrWhiteSpace(origin))
        {
            response.Headers["Access-Control-Allow-Origin"] = origin;
            response.Headers["Access-Control-Allow-Headers"] = AllowedCorsHeaders;
            response.Headers["Access-Control-Expose-Headers"] = $"{UntranslatedSegmentsHeader}, Retry-After";
        }

        if (apiResponse.UntranslatedSegments is not null)
        {
            response.Headers[UntranslatedSegmentsHeader] = apiResponse.UntranslatedSegments;
        }

        if (apiResponse.RetryAfter is { } retryAfter)
        {
            response.Headers["Retry-After"] = Math.Max(0, (long)Math.Ceiling(retryAfter.TotalSeconds))
                .ToString(CultureInfo.InvariantCulture);
        }

        var bytes = Encoding.UTF8.GetBytes(apiResponse.Body);
        response.ContentLength = bytes.Length;
        await response.Body.WriteAsync(bytes, ct);
    }

    // To let an AI provider translate from "auto" as in dictation, drop "static" and
    // return _translation.NeedsSourceLanguage(targetLanguage) instead.
    private static bool RefusesUnknownSourceLanguage(string targetLanguage) => true;

    private static HttpApiResponse SourceLanguageUnknownResponse() =>
        (
            422,
            Serialize(
                new
                {
                    error = "The spoken language is unknown, so the text could not be translated. "
                        + "Set language, or choose a speech model that reports it.",
                    reason = "source_language_unknown",
                }
            )
        );

    // Engines report an unrecognized language as null, blank or "auto".
    private static string? KnownLanguage(string? language) =>
        TranslationLanguageCode.ToBase(language) == "auto" ? null : language;

    // Automatic detection can report any language; a choice or hints narrow it down.
    private static bool MayReport(
        ITranscriptionEngineRole? plugin, LanguageSelection selection, IReadOnlyList<string> hints, string language) =>
        (plugin?.ResolveEffectiveSelection(selection) ?? selection).IsAutomatic
        || hints.Prepend(selection.LanguageTag).Any(chosen => TranslationLanguageCode.IsSame(chosen, language));

    private static string? RequestedLanguage(TranscriptionRunOptions opts) =>
        LanguageSelectionResolver.Resolve(opts.Language).LanguageTag;

    private static HttpApiResponse TranslationUnsupportedResponse() =>
        (
            400,
            Serialize(
                new
                {
                    error = "The selected model cannot translate to English",
                    reason = "translation_unsupported",
                }
            )
        );

    // A cloud engine has nothing to download, so without credentials no wait or load can help.
    private static HttpApiResponse? ProviderNotConfiguredResponse(ITranscriptionEngineRole? plugin) =>
        plugin is { SupportsModelDownload: false, IsConfigured: false }
            ? (
                503,
                Serialize(
                    new
                    {
                        error = $"{plugin.ProviderDisplayName} is not configured. Add its credentials in the plugin settings.",
                        reason = "provider_not_configured",
                    }
                )
            )
            : null;

    // The model's declaration wins, so an unconfigured engine reports that, not a refusal.
    private static bool CanTranslate(ITranscriptionEngineRole plugin) =>
        (plugin.SelectedModelId is { } selected
            ? ModelManagerService.FindTranscriptionModel(plugin.TranscriptionModels, selected)
            : null)?.SupportsTranslation
        ?? plugin.SupportsTranslation;

    private static string Serialize<T>(T value)
    {
        return JsonSerializer.Serialize(value, s_jsonOptions);
    }

    private static string SanitizeExtension(string extension)
    {
        var clean = extension.Trim().TrimStart('.').ToLowerInvariant();
        return string.IsNullOrWhiteSpace(clean) || clean.Any(c => !char.IsLetterOrDigit(c))
            ? "wav"
            : clean;
    }

    // Request hints are advisory, as they always were on this API: they never replace the
    // language selection (explicit from the request, else the global one), and engines with native
    // hints receive them as hints. "auto" plus hints, which the local-file route accepts, keeps
    // automatic detection with the hints alongside.
    internal static (LanguageSelection Selection, IReadOnlyList<string> Hints) ResolveRequestLanguage(
        string? requestLanguage,
        IReadOnlyList<string> requestHints,
        AppSettings settings
    )
    {
        if (!string.IsNullOrWhiteSpace(requestLanguage))
        {
            return (
                LanguageSelectionResolver.Resolve(requestLanguage),
                AppSettings.NormalizeLanguageHints([requestLanguage, .. requestHints])
            );
        }

        var globalHints = settings.GetLanguageHints();
        return requestHints.Count > 0
            ? (LanguageSelectionResolver.ResolvePrimary(globalHints), AppSettings.NormalizeLanguageHints(requestHints))
            : (LanguageSelectionResolver.ResolvePrimary(globalHints), globalHints);
    }

    private static string? BuildLanguageHintsPrompt(IReadOnlyList<string> languageHints)
    {
        return languageHints.Count == 0
            ? null
            : $"Likely spoken languages: {string.Join(", ", languageHints)}.";
    }

    private void EnsureBearerToken()
    {
        var tokenToProtect = _settings.Current.ApiServerBearerToken;
        var protectedToken = ProtectBearerToken(
            tokenToProtect,
            _secretProtectionKeyFilePath
        );
        if (protectedToken.Changed)
        {
            _settings.Update(current =>
                current.ApiServerBearerToken == tokenToProtect
                    ? current with { ApiServerBearerToken = protectedToken.StoredValue }
                    : current
            );
        }
    }

    internal static BearerTokenProtectionResult ProtectBearerToken(
        string? storedValue,
        string? secretProtectionKeyFilePath = null
    )
    {
        if (!string.IsNullOrWhiteSpace(storedValue))
        {
            var decrypted = ApiKeyProtection.Decrypt(
                storedValue,
                secretProtectionKeyFilePath
            );
            if (
                decrypted.Succeeded
                && !string.IsNullOrWhiteSpace(decrypted.PlainText)
            )
            {
                if (decrypted.Format == SecretProtectionFormat.Current)
                {
                    return new BearerTokenProtectionResult(
                        decrypted.PlainText,
                        storedValue,
                        false
                    );
                }

                return new BearerTokenProtectionResult(
                    decrypted.PlainText,
                    ApiKeyProtection.Encrypt(
                        decrypted.PlainText,
                        secretProtectionKeyFilePath
                    ),
                    true
                );
            }

            // Pre-encryption builds stored the generated token as plaintext hex. That decodes to
            // a CBC-shaped envelope that cannot be authenticated, and rotating it would break
            // external clients already holding the token, so re-protect it instead.
            if (LegacyPlaintextTokenRegex().IsMatch(storedValue))
            {
                return new BearerTokenProtectionResult(
                    storedValue,
                    ApiKeyProtection.Encrypt(storedValue, secretProtectionKeyFilePath),
                    true
                );
            }
        }

        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        return new BearerTokenProtectionResult(
            token,
            ApiKeyProtection.Encrypt(token, secretProtectionKeyFilePath),
            true
        );
    }

    private bool IsAuthorized(HttpRequest request)
    {
        var expectedToken = ReadBearerToken(
            _settings.Current,
            _secretProtectionKeyFilePath
        );
        if (string.IsNullOrWhiteSpace(expectedToken))
        {
            return false;
        }

        var authorization = request.Headers.Authorization.ToString();
        if (
            string.IsNullOrWhiteSpace(authorization)
            || !authorization.StartsWith("Bearer ", StringComparison.Ordinal)
        )
        {
            return false;
        }

        var providedToken = authorization["Bearer ".Length..].Trim();
        // Length short-circuit avoids allocating mismatched byte arrays;
        // FixedTimeEquals then gives constant-time comparison for same-length inputs.
        if (providedToken.Length != expectedToken.Length)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(providedToken),
            Encoding.UTF8.GetBytes(expectedToken)
        );
    }

    private string? GetAllowedOrigin(HttpRequest request)
    {
        var origin = request.Headers.Origin.ToString();
        if (string.IsNullOrWhiteSpace(origin))
        {
            return null;
        }

        // Only echo origins on the same loopback address and port — prevents
        // a cross-origin page from claiming a localhost origin.
        if (
            Uri.TryCreate(origin, UriKind.Absolute, out var originUri)
            && IsAllowedLoopbackHost(originUri.Host)
            && originUri.Port == _port
        )
        {
            return origin;
        }

        return null;
    }

    private bool IsValidOrigin(HttpRequest request)
    {
        var origin = request.Headers.Origin.ToString();
        return string.IsNullOrWhiteSpace(origin)
            || IsBrowserExtensionOrigin(origin)
            || string.Equals(origin, GetAllowedOrigin(request), StringComparison.OrdinalIgnoreCase);
    }

    // Images, links and forms from other pages carry Sec-Fetch-Site but no Origin. Only "none"
    // (user-started) and "same-origin" (the docs page) pass; local tools send neither header.
    // IsValidOrigin covers requests with an Origin.
    private static bool IsAllowedFetchSite(HttpRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.Headers.Origin.ToString()))
        {
            return true;
        }

        if (!request.Headers.TryGetValue("Sec-Fetch-Site", out var values))
        {
            return true;
        }

        var fetchSite = values.ToString().Trim();
        return fetchSite.Equals("none", StringComparison.OrdinalIgnoreCase)
            || fetchSite.Equals("same-origin", StringComparison.OrdinalIgnoreCase);
    }

    // Web pages (http(s) or "null" origin) stay blocked. Extensions call with host permission, so they need no
    // CORS headers; the token is still required.
    private static bool IsBrowserExtensionOrigin(string origin)
    {
        var separator = origin.IndexOf("://", StringComparison.Ordinal);
        return separator > 0
            && origin[..separator].ToLowerInvariant() is "chrome-extension" or "moz-extension";
    }

    private static bool IsAllowedLoopbackHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        return string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
               || string.Equals(host, "127.0.0.1", StringComparison.OrdinalIgnoreCase)
               || string.Equals(host, "::1", StringComparison.OrdinalIgnoreCase)
               || string.Equals(host, "[::1]", StringComparison.OrdinalIgnoreCase);
    }

    [GeneratedRegex("^[0-9A-Fa-f]{64}$")]
    private static partial Regex LegacyPlaintextTokenRegex();

    /// <summary>A bearer token stored as plaintext hex by pre-encryption builds; it must be kept, not rotated.</summary>
    internal static bool IsLegacyPlaintextToken(string value) => LegacyPlaintextTokenRegex().IsMatch(value);

    private sealed record TranscriptionRunOptions(
        string? Language,
        IReadOnlyList<string> LanguageHints,
        TranscriptionTask Task,
        string? TargetLanguage,
        string ResponseFormat,
        string? Prompt,
        string? Engine,
        string? Model,
        bool AwaitDownload,
        bool ApplyCorrections
    );

    private sealed record PreparedTranscriptionRequest(
        string TempPath,
        TranscriptionRunOptions Options
    );

    private static partial class NativeFile
    {
        private const int AtCurrentWorkingDirectory = -100;
        private const int AtSymlinkNoFollow = 0x100;
        private const uint StatxType = 0x0001;
        private const uint StatxUid = 0x0008;
        private const ushort FileTypeMask = 0xF000;
        private const ushort FileTypeRegular = 0x8000;

        // FOLLOW semantics on purpose: a symlink to a regular file is safe to
        // transcode — the threat is opens that block (FIFOs, device nodes),
        // not path identity. Fails closed on statx errors or an unreported
        // type field.
        // NOFOLLOW: a symlink is never an upload this process wrote.
        internal static bool IsOwnedRegularFile(string path)
        {
            if (statx(AtCurrentWorkingDirectory, path, AtSymlinkNoFollow, StatxType | StatxUid, out var stat) != 0)
            {
                return false;
            }

            return (stat.Mask & (StatxType | StatxUid)) == (StatxType | StatxUid)
                   && (ushort)(stat.Mode & FileTypeMask) == FileTypeRegular
                   && stat.UserId == geteuid();
        }

        internal static bool IsRegularFile(string path)
        {
            if (statx(AtCurrentWorkingDirectory, path, 0, StatxType, out var stat) != 0)
            {
                return false;
            }

            // statx(2): fields absent from stx_mask are undefined.
            return (stat.Mask & StatxType) == StatxType
                   && (ushort)(stat.Mode & FileTypeMask) == FileTypeRegular;
        }

        [StructLayout(LayoutKind.Sequential, Size = 256)]
        private struct StatxBuffer
        {
            public uint Mask;
            public uint BlockSize;
            public ulong Attributes;
            public uint LinkCount;
            public uint UserId;
            public uint GroupId;
            public ushort Mode;
            public ushort Spare0;
            public ulong Ino;
            public ulong Size;
            public ulong Blocks;
            public ulong AttributesMask;
        }

        // ReSharper disable once InconsistentNaming -- native libc function name; LibraryImport EntryPoint defaults to the method name.
        [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
        private static partial int statx(
            int directoryFileDescriptor,
            string path,
            int flags,
            uint mask,
            out StatxBuffer buffer
        );

        // ReSharper disable once InconsistentNaming -- native libc function name; LibraryImport EntryPoint defaults to the method name.
        [LibraryImport("libc")]
        private static partial uint geteuid();
    }

    /// <summary>Host lifetime that owns no process signals — the desktop app owns shutdown.</summary>
    private sealed class EmbeddedHostLifetime : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }
    }
}

internal sealed record DictionaryTermsRequest(IReadOnlyList<string?>? Terms, bool? Replace);
