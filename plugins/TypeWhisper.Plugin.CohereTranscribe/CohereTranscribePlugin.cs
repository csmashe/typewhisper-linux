using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.Plugins.Shared.Cuda;

namespace TypeWhisper.Plugin.CohereTranscribe;

/// <summary>
///     Offline Cohere Transcribe through CrispASR, which runs as a separate loopback-only process so its native code
///     never runs in the app. Models and the CrispASR runtime download on first use, pinned by size and SHA-256.
/// </summary>
public sealed class CohereTranscribePlugin
    : ITranscriptionEnginePlugin,
        ITranscriptionLanguageSelectionCapabilities,
        IPluginLocalizationAware
{
    private const string DefaultProviderName = "Cohere Transcribe (Local)";

    private readonly SemaphoreSlim _gate = new(1, 1);
    // A model download holds only this gate, so the loaded model keeps working meanwhile. Where both are needed,
    // this one is taken first.
    private readonly SemaphoreSlim _downloadGate = new(1, 1);
    private readonly HttpClient _http;
    private readonly Func<IPluginHostServices, ICrispAsrServer> _createServer;
    private readonly Func<string, CudaRuntimeProvisioner> _createCudaProvisioner;
    private IPluginHostServices? _host;
    private IPluginLocalization? _injectedLocalization;
    private ICrispAsrServer? _server;
    private string? _cudaCacheRoot;
    // Cancelled before deactivation waits for the gates, so a download in flight ends promptly.
    private CancellationTokenSource? _activation;
    private CrispAsrBackend _loadedRequest;
    private string? _fallbackDetail;
    private bool _gpuLostTranscription;
    private bool _disposed;

    public CohereTranscribePlugin()
        : this(
            // A 2 h ceiling for the 2.4 GB weights; the downloader's idle watchdog catches a stalled socket sooner.
            new HttpClient(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(30) })
            {
                Timeout = TimeSpan.FromHours(2),
            },
            host => new CrispAsrServer(() => host.Processes, host.Log),
            null
        ) { }

    // Test seam: a fake server and CUDA provisioner keep tests away from processes and the network.
    internal CohereTranscribePlugin(
        HttpClient http,
        Func<IPluginHostServices, ICrispAsrServer> createServer,
        Func<string, CudaRuntimeProvisioner>? createCudaProvisioner
    )
    {
        _http = http;
        _createServer = createServer;
        _createCudaProvisioner = createCudaProvisioner
                                 ?? (cacheRoot => new CudaRuntimeProvisioner(
                                     cacheRoot,
                                     _http,
                                     message => _host?.Log(PluginLogLevel.Info, message),
                                     () => _host?.Processes
                                           ?? throw new NotSupportedException(
                                               "The plugin host does not provide process supervision.")));
    }

    public string PluginId => "com.typewhisper.cohere-transcribe";
    public string PluginName => DefaultProviderName;
    public string PluginVersion => PluginBuildInfo.Version;
    public string ProviderId => "cohere-transcribe";

    // English when no catalog is available (L would return the bare key).
    public string ProviderDisplayName => Loc is null ? DefaultProviderName : Loc.L("Provider.DisplayName");

    // A local engine needs no key; whether a model is downloaded is reported per model.
    public bool IsConfigured => true;
    public string? SelectedModelId { get; private set; }
    public bool SupportsTranslation => false;
    public bool SupportsModelDownload => true;
    public IReadOnlyList<string> SupportedLanguages => CohereModelCatalog.Languages;
    public LanguageSelectionSupport AutomaticDetectionSupport => LanguageSelectionSupport.Supported;
    public LanguageSelectionSupport ExplicitSelectionSupport => LanguageSelectionSupport.Supported;

    public IReadOnlyList<PluginModelInfo> TranscriptionModels { get; } =
        CohereModelCatalog.All
            .Select(model => new PluginModelInfo(model.Id, model.DisplayName)
            {
                SizeDescription = model.SizeMb >= 1000 ? $"~{model.SizeMb / 1000d:0.0} GB" : $"~{model.SizeMb} MB",
                EstimatedSizeMB = model.SizeMb,
                IsRecommended = model.IsRecommended,
                LanguageCount = CohereModelCatalog.Languages.Count,
                SupportsTranslation = false,
            })
            .ToArray();

    public IReadOnlyList<TranscriptionAccelerationBackend> SupportedAccelerationBackends { get; } =
    [
        TranscriptionAccelerationBackend.Cpu,
        TranscriptionAccelerationBackend.NvidiaCuda,
        TranscriptionAccelerationBackend.Vulkan,
    ];

    /// <summary>The CUDA build of CrispASR and the CUDA 12 libraries it links download on the first CUDA load.</summary>
    public bool ProvisionsCudaRuntimeOnDemand => true;

    public bool IsCudaRuntimeProvisioned =>
        Assets?.IsRuntimeInstalled(CrispAsrRuntimeCatalog.Cuda) == true
        && CudaProvisioner?.IsProfileSatisfied(CudaRuntimeProfile.WhisperCublas) == true;

    public TranscriptionAccelerationPreference AccelerationPreference { get; private set; } =
        TranscriptionAccelerationPreference.Cpu;

    public TranscriptionAccelerationStatus AccelerationStatus
    {
        get
        {
            var preferred = ToBackend(AccelerationPreference);
            if (_server is not { IsRunning: true, ActiveBackend: { } active })
                return new TranscriptionAccelerationStatus(ToPublic(preferred), "Not loaded",
                    $"{DisplayName(preferred)} will be used when the model loads.");

            var detail = _fallbackDetail
                         ?? (active != _loadedRequest
                             ? $"{DisplayName(_loadedRequest)} was requested, but CrispASR found no usable device for it."
                             : preferred != _loadedRequest
                                 ? $"{DisplayName(preferred)} will be used when the model loads again."
                                 : $"CrispASR {CrispAsrRuntimeCatalog.Version}, local process.");
            return new TranscriptionAccelerationStatus(ToPublic(active), $"Using {DisplayName(active)}", detail);
        }
    }

    public void SetLocalization(IPluginLocalization localization) => _injectedLocalization = localization;

    private IPluginLocalization? Loc => _host?.Localization ?? _injectedLocalization;

    // Read on every use: moving the model storage folder changes the asset directory while the plugin stays active.
    private CohereLocalAssets? Assets => _host is { } host ? new CohereLocalAssets(host.PluginAssetDirectory, _http) : null;

    private CudaRuntimeProvisioner? CudaProvisioner
    {
        get
        {
            if (_host is not { } host)
                return null;
            var cacheRoot = CudaRuntimeProvisioner.CacheRootForPluginAssetDirectory(host.PluginAssetDirectory);
            if (field is not null && _cudaCacheRoot == cacheRoot)
                return field;

            _cudaCacheRoot = cacheRoot;
            return field = _createCudaProvisioner(cacheRoot);
        }
    }

    public Task ActivateAsync(IPluginHostServices host)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _activation ??= new CancellationTokenSource();
        _host = host;
        // A new server per activation: the host retires the previous activation's process scope.
        _server = _createServer(host);
        return Task.CompletedTask;
    }

    public async Task DeactivateAsync()
    {
        var activation = EndActivation();
        // ReSharper disable MethodSupportsCancellation -- deactivation has no token and must wait for the cancelled work to leave.
        await _downloadGate.WaitAsync().ConfigureAwait(false);
        await _gate.WaitAsync().ConfigureAwait(false);
        // ReSharper restore MethodSupportsCancellation
        try
        {
            _server?.Dispose();
            _server = null;
            _host = null;
            activation?.Dispose();
        }
        finally
        {
            _gate.Release();
            _downloadGate.Release();
        }
    }

    public void SelectModel(string modelId)
    {
        _ = CohereModelCatalog.Resolve(modelId);
        SelectedModelId = modelId;
    }

    /// <summary>The model's files and the CPU runtime, which every backend falls back to.</summary>
    public bool IsModelDownloaded(string modelId) =>
        CohereModelCatalog.Contains(modelId)
        && Assets is { } assets
        && assets.IsModelInstalled(modelId)
        && assets.IsRuntimeInstalled(CrispAsrRuntimeCatalog.For(CrispAsrBackend.Cpu));

    public async Task DownloadModelAsync(string modelId, IProgress<double>? progress, CancellationToken ct)
    {
        _ = CohereModelCatalog.Resolve(modelId);
        await _downloadGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var download = CancellationTokenSource.CreateLinkedTokenSource(ct, EnsureActive());
            var assets = Assets!;
            var runtime = CrispAsrRuntimeCatalog.For(CrispAsrBackend.Cpu);
            // Both callbacks report bytes on disk, kept partial downloads included, so the basis is the full size.
            var modelBytes = assets.ModelBytes(modelId);
            double total = modelBytes + runtime.Archive.Size;
            await assets.EnsureModelAsync(modelId, bytes => progress?.Report(Math.Min(bytes, modelBytes) / total),
                download.Token).ConfigureAwait(false);
            await assets.EnsureRuntimeAsync(runtime, bytes => progress?.Report(Math.Min(1, (modelBytes + bytes) / total)),
                download.Token).ConfigureAwait(false);
            progress?.Report(1);
            _host!.NotifyCapabilitiesChanged();
        }
        finally
        {
            _downloadGate.Release();
        }
    }

    public async Task DeleteModelAsync(string modelId, CancellationToken ct)
    {
        _ = CohereModelCatalog.Resolve(modelId);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var delete = CancellationTokenSource.CreateLinkedTokenSource(ct, EnsureActive());
            delete.Token.ThrowIfCancellationRequested();
            if (_server?.ModelId == modelId)
                await _server.StopAsync().ConfigureAwait(false);
            await Assets!.DeleteModelAsync(modelId, delete.Token).ConfigureAwait(false);
            if (SelectedModelId == modelId)
                SelectedModelId = null;
            _host!.NotifyCapabilitiesChanged();
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task LoadModelAsync(string modelId, CancellationToken ct) => LoadModelAsync(modelId, null, ct);

    public async Task LoadModelAsync(string modelId, IProgress<double>? progress, CancellationToken ct)
    {
        _ = CohereModelCatalog.Resolve(modelId);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var load = CancellationTokenSource.CreateLinkedTokenSource(ct, EnsureActive());
            // Loading a model again after the GPU lost a transcription tries the GPU again.
            if (_gpuLostTranscription)
                await _server!.StopAsync().ConfigureAwait(false);
            await EnsureLoadedAsync(modelId, progress, load.Token).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task UnloadModelAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_server is not null)
                await _server.StopAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The host resolves Auto before calling, so this is Cpu, NvidiaCuda or Vulkan.</summary>
    public void SetAccelerationPreference(TranscriptionAccelerationPreference preference) =>
        AccelerationPreference = preference;

    public async Task EnsureCudaRuntimeReadyAsync(IProgress<double>? progress, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var prepare = CancellationTokenSource.CreateLinkedTokenSource(ct, EnsureActive());
            await PrepareCudaAsync(progress, prepare.Token).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Deletes the CrispASR CUDA build and the shared CUDA libraries; the next CUDA load fetches both again.</summary>
    public async Task ClearCudaRuntimeAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var clear = CancellationTokenSource.CreateLinkedTokenSource(ct, EnsureActive());
            if (_server is { IsRunning: true } && _loadedRequest == CrispAsrBackend.Cuda)
                await _server.StopAsync().ConfigureAwait(false);
            await Assets!.DeleteRuntimeAsync(CrispAsrRuntimeCatalog.Cuda, clear.Token).ConfigureAwait(false);
            await CudaProvisioner!.ClearCacheAsync(clear.Token).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<PluginTranscriptionResult> TranscribeAsync(
        byte[] wavAudio,
        string? language,
        bool translate,
        string? prompt,
        CancellationToken ct
    )
    {
        ArgumentNullException.ThrowIfNull(wavAudio);
        if (translate)
            throw new NotSupportedException("Cohere Transcribe cannot translate.");

        var normalizedLanguage = NormalizeLanguage(language);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var request = CancellationTokenSource.CreateLinkedTokenSource(ct, EnsureActive());
            var modelId = SelectedModelId ?? throw new InvalidOperationException("Select a Cohere Transcribe model first.");
            for (var restarted = false;; restarted = true)
            {
                await EnsureLoadedAsync(modelId, null, request.Token).ConfigureAwait(false);
                try
                {
                    return await _server!.TranscribeAsync(wavAudio, normalizedLanguage, request.Token).ConfigureAwait(false);
                }
                catch (CrispAsrLostTranscriptionException ex) when (ex.Backend != CrispAsrBackend.Cpu)
                {
                    return await TranscribeOnCpuAsync(modelId, wavAudio, normalizedLanguage, ex, request.Token)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (!restarted
                                           && ex is not (OperationCanceledException or TimeoutException
                                               or CrispAsrLostTranscriptionException)
                                           && _server is { IsRunning: false })
                {
                    // CrispASR stopped (a crash, or its port changed hands); start it again and retry once.
                    // A hung server is not retried: the same audio could hang it again. The next request starts it.
                    _host?.Log(PluginLogLevel.Warning, $"CrispASR stopped unexpectedly ({ex.Message}); restarting {modelId}.");
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    ///     Transcribes audio the GPU lost. The model then stays on the CPU, so the next dictations don't fail first;
    ///     loading it again tries the GPU. A cancelled retry stops CrispASR, and the next request also tries the GPU.
    /// </summary>
    private async Task<PluginTranscriptionResult> TranscribeOnCpuAsync(
        string modelId,
        byte[] wavAudio,
        string? language,
        CrispAsrLostTranscriptionException lost,
        CancellationToken ct
    )
    {
        var gpu = DisplayName(lost.Backend);
        try
        {
            await StartOnCpuAsync(modelId, _loadedRequest,
                $"{gpu} failed during a transcription, so the CPU is used until the model loads again: {lost.Message}",
                ct).ConfigureAwait(false);
            _gpuLostTranscription = true;
            return await _server!.TranscribeAsync(wavAudio, language, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _host?.Log(PluginLogLevel.Error, $"The CPU could not take over {modelId}: {ex.Message}");
            // The first line only: a failed start adds CrispASR's last output. This type reaches API callers.
            throw new PluginRequestException(
                $"{gpu} failed during the transcription: {lost.Message} The CPU could not take over: {ex.Message.Split('\n')[0].Trim()}",
                PluginRequestFailureKind.Unknown, innerException: ex);
        }
    }

    /// <summary>A supported language code, or null for automatic detection; region suffixes are dropped.</summary>
    internal static string? NormalizeLanguage(string? language)
    {
        if (string.IsNullOrWhiteSpace(language) || language.Trim().Equals("auto", StringComparison.OrdinalIgnoreCase))
            return null;

        var normalized = language.Trim().ToLowerInvariant().Replace('_', '-');
        var primary = normalized.Split('-')[0];
        return CohereModelCatalog.Languages.Contains(primary)
            ? primary
            : throw new NotSupportedException($"Cohere Transcribe does not support language '{language}'.");
    }

    internal static int RecommendedThreadCount(int logicalProcessors) => Math.Clamp(logicalProcessors / 2, 1, 12);

    /// <summary>
    ///     Starts CrispASR for the model on the preferred device. A GPU runtime that cannot be prepared or started
    ///     falls back to the CPU for this load; the next load tries the GPU again.
    /// </summary>
    private async Task EnsureLoadedAsync(string modelId, IProgress<double>? progress, CancellationToken ct)
    {
        var assets = Assets!;
        var server = _server!;
        var requested = ToBackend(AccelerationPreference);
        if (server.IsRunning && server.ModelId == modelId && _loadedRequest == requested)
            return;
        if (!assets.IsModelInstalled(modelId))
            throw new InvalidOperationException("Download the Cohere Transcribe model before using it.");

        string? fallbackDetail = null;
        string? cudaLibraries = null;
        try
        {
            switch (requested)
            {
                case CrispAsrBackend.Cuda:
                    cudaLibraries = await PrepareCudaAsync(progress, ct).ConfigureAwait(false);
                    break;
                case CrispAsrBackend.Vulkan:
                    await assets.EnsureRuntimeAsync(CrispAsrRuntimeCatalog.Vulkan,
                        bytes => progress?.Report((double)bytes / CrispAsrRuntimeCatalog.Vulkan.Archive.Size), ct)
                        .ConfigureAwait(false);
                    break;
                case CrispAsrBackend.Cpu:
                default:
                    break;
            }

            if (requested != CrispAsrBackend.Cpu)
            {
                await server.StartAsync(CreateLaunch(assets, modelId, requested, cudaLibraries), ct).ConfigureAwait(false);
                Loaded(requested, null);
                return;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _host?.Log(PluginLogLevel.Warning, $"{DisplayName(requested)} is unavailable ({ex.Message}); falling back to the CPU.");
            fallbackDetail = $"{DisplayName(requested)} is unavailable, so the CPU is used: {ex.Message}";
        }

        await StartOnCpuAsync(modelId, requested, fallbackDetail, ct).ConfigureAwait(false);
    }

    private async Task StartOnCpuAsync(string modelId, CrispAsrBackend requested, string? fallbackDetail, CancellationToken ct)
    {
        var assets = Assets!;
        await assets.EnsureRuntimeAsync(CrispAsrRuntimeCatalog.For(CrispAsrBackend.Cpu), null, ct).ConfigureAwait(false);
        await _server!.StartAsync(CreateLaunch(assets, modelId, CrispAsrBackend.Cpu, null), ct).ConfigureAwait(false);
        Loaded(requested, fallbackDetail);
    }

    private void Loaded(CrispAsrBackend requested, string? fallbackDetail)
    {
        _loadedRequest = requested;
        _fallbackDetail = fallbackDetail;
        _gpuLostTranscription = false;
        _host?.NotifyCapabilitiesChanged();
    }

    private static CrispAsrLaunch CreateLaunch(
        CohereLocalAssets assets,
        string modelId,
        CrispAsrBackend backend,
        string? cudaLibraries
    ) =>
        new(
            modelId,
            assets.GetExecutablePath(CrispAsrRuntimeCatalog.For(backend)),
            assets.GetModelPaths(modelId),
            backend,
            RecommendedThreadCount(Environment.ProcessorCount),
            assets.CacheDirectory,
            cudaLibraries);

    /// <summary>Installs the CrispASR CUDA build and the CUDA 12 libraries it links; returns their library path.</summary>
    private async Task<string> PrepareCudaAsync(IProgress<double>? progress, CancellationToken ct)
    {
        var provisioner = CudaProvisioner!;
        var runtime = CrispAsrRuntimeCatalog.Cuda;
        // The CUDA libraries are the bulk of the download, unless they are already there.
        var librariesShare = provisioner.IsProfileSatisfied(CudaRuntimeProfile.WhisperCublas) ? 0.0 : 0.8;
        await provisioner.DownloadAndExtractAsync(CudaRuntimeProfile.WhisperCublas,
            progress is null ? null : new InlineProgress(value => progress.Report(value * librariesShare)), ct).ConfigureAwait(false);
        await Assets!.EnsureRuntimeAsync(runtime,
            bytes => progress?.Report(librariesShare + (1 - librariesShare) * bytes / runtime.Archive.Size), ct).ConfigureAwait(false);
        progress?.Report(1);
        return string.Join(':', provisioner.LibraryDirectories(CudaRuntimeProfile.WhisperCublas));
    }

    private static CrispAsrBackend ToBackend(TranscriptionAccelerationPreference preference) =>
        preference switch
        {
            TranscriptionAccelerationPreference.NvidiaCuda => CrispAsrBackend.Cuda,
            TranscriptionAccelerationPreference.Vulkan => CrispAsrBackend.Vulkan,
            _ => CrispAsrBackend.Cpu,
        };

    private static TranscriptionAccelerationBackend ToPublic(CrispAsrBackend backend) =>
        backend switch
        {
            CrispAsrBackend.Cuda => TranscriptionAccelerationBackend.NvidiaCuda,
            CrispAsrBackend.Vulkan => TranscriptionAccelerationBackend.Vulkan,
            _ => TranscriptionAccelerationBackend.Cpu,
        };

    private static string DisplayName(CrispAsrBackend backend) =>
        backend switch
        {
            CrispAsrBackend.Cuda => "NVIDIA CUDA",
            CrispAsrBackend.Vulkan => "Vulkan",
            _ => "CPU",
        };

    /// <returns>The token that deactivation cancels.</returns>
    private CancellationToken EnsureActive()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_host is null || Volatile.Read(ref _activation) is not { } activation)
            throw new InvalidOperationException("The Cohere Transcribe plugin is not active.");
        return activation.Token;
    }

    private CancellationTokenSource? EndActivation()
    {
        var activation = Interlocked.Exchange(ref _activation, null);
        activation?.Cancel();
        return activation;
    }

    public void Dispose()
    {
        var activation = EndActivation();
        // ReSharper disable MethodSupportsCancellation -- Dispose has no token and must wait for the cancelled work to leave.
        _downloadGate.Wait();
        _gate.Wait();
        // ReSharper restore MethodSupportsCancellation
        try
        {
            activation?.Dispose();
            if (_disposed)
                return;
            _disposed = true;
            _server?.Dispose();
            _host = null;
            _http.Dispose();
        }
        finally
        {
            _gate.Release();
            _downloadGate.Release();
        }
    }

    // Progress<T> posts each report to the thread pool, so one could land after the load ended.
    private sealed class InlineProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
