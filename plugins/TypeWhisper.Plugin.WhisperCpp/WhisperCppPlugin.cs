// ReSharper disable MemberCanBePrivate.Global
// Plugin types are instantiated by the host via reflection and invoked through plugin interfaces
// and JSON settings binding; the analyzer cannot see those consumers, so these .Global inspections misfire.

using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using TypeWhisper.Plugins.Shared.Cuda;
using TypeWhisper.Plugins.Shared.Net;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using Whisper.net;
using Whisper.net.Ggml;
using Whisper.net.LibraryLoader;

namespace TypeWhisper.Plugin.WhisperCpp;

internal sealed record WhisperCppTranscriptionSegment(
    string Text,
    string? Language,
    TimeSpan End,
    float NoSpeechProbability
);

public sealed partial class WhisperCppPlugin
    : ITranscriptionEnginePlugin,
        ITranscriptionLanguageSelectionCapabilities,
        IPluginSettingsProvider,
        IPluginLocalizationAware
{
    private const string NoSpeechThresholdKey = "noSpeechThreshold";
    private const float DefaultNoSpeechThreshold = 0.6f;
    // Below this the host's WhisperHallucinationFilter treats a transcript as confident speech.
    private const float ConfidentSpeechNoSpeechProbability = 0.3f;
    // Downloads use this fixed revision of the whisper.net model repository, so the sizes and
    // SHA-256 values below describe the served files. Each download is verified before it is published.
    // https://huggingface.co/sandrohanea/whisper.net/tree/a28c1f379c0359332f8d101184249cba28b1ff53
    internal const string ModelRevision = "a28c1f379c0359332f8d101184249cba28b1ff53";
    private static readonly IReadOnlyList<ModelDefinition> s_models =
    [
        new(
            "tiny",
            "Tiny",
            GgmlType.Tiny,
            "ggml-tiny.bin",
            "~75 MB",
            75,
            99,
            false,
            77691713,
            "classic/ggml-tiny.bin",
            "be07e048e1e599ad46341c8d2a135645097a538221678b7acdd1b1919c6e1b21"
        ),
        new(
            "tiny.en",
            "Tiny (English)",
            GgmlType.TinyEn,
            "ggml-tiny.en.bin",
            "~75 MB",
            75,
            1,
            false,
            77704715,
            "classic/ggml-tiny.en.bin",
            "921e4cf8686fdd993dcd081a5da5b6c365bfde1162e72b08d75ac75289920b1f"
        ),
        new(
            "tiny-q5_0",
            "Tiny (Q5_0)",
            GgmlType.Tiny,
            "ggml-tiny-q5_0.bin",
            "~31 MB",
            31,
            99,
            false,
            29875721,
            "q5_0/ggml-tiny.bin",
            "bf65504605bf1b8c7775b641aae82990010ea27d589e3b84ac82592cbdd38ed0"
        ),
        new(
            "base",
            "Base",
            GgmlType.Base,
            "ggml-base.bin",
            "~142 MB",
            142,
            99,
            true,
            147951465,
            "classic/ggml-base.bin",
            "60ed5bc3dd14eea856493d334349b405782ddcaf0028d4b5df4088345fba2efe"
        ),
        new(
            "base.en",
            "Base (English)",
            GgmlType.BaseEn,
            "ggml-base.en.bin",
            "~142 MB",
            142,
            1,
            false,
            147964211,
            "classic/ggml-base.en.bin",
            "a03779c86df3323075f5e796cb2ce5029f00ec8869eee3fdfb897afe36c6d002"
        ),
        new(
            "base-q5_0",
            "Base (Q5_0)",
            GgmlType.Base,
            "ggml-base-q5_0.bin",
            "~57 MB",
            57,
            99,
            false,
            55295433,
            "q5_0/ggml-base.bin",
            "0238cb211a43e8ec0c64c0c4f98d4dbd22682579fa2ab20b49f083c529e7d1f3"
        ),
        new(
            "small",
            "Small",
            GgmlType.Small,
            "ggml-small.bin",
            "~466 MB",
            466,
            99,
            false,
            487601967,
            "classic/ggml-small.bin",
            "1be3a9b2063867b937e64e2ec7483364a79917e157fa98c5d94b5c1fffea987b"
        ),
        new(
            "small.en",
            "Small (English)",
            GgmlType.SmallEn,
            "ggml-small.en.bin",
            "~466 MB",
            466,
            1,
            false,
            487614201,
            "classic/ggml-small.en.bin",
            "c6138d6d58ecc8322097e0f987c32f1be8bb0a18532a3f88f734d1bbf9c41e5d"
        ),
        new(
            "small-q5_0",
            "Small (Q5_0)",
            GgmlType.Small,
            "ggml-small-q5_0.bin",
            "~182 MB",
            182,
            99,
            false,
            175209663,
            "q5_0/ggml-small.bin",
            "23ad5215d37677f8eb8cbc41b4d0d4e451229f811be5206ff116dd9337eba748"
        ),
        new(
            "medium",
            "Medium",
            GgmlType.Medium,
            "ggml-medium.bin",
            "~1.5 GB",
            1530,
            99,
            false,
            1533763059,
            "classic/ggml-medium.bin",
            "6c14d5adee5f86394037b4e4e8b59f1673b6cee10e3cf0b11bbdbee79c156208"
        ),
        new(
            "medium.en",
            "Medium (English)",
            GgmlType.MediumEn,
            "ggml-medium.en.bin",
            "~1.5 GB",
            1530,
            1,
            false,
            1533774781,
            "classic/ggml-medium.en.bin",
            "cc37e93478338ec7700281a7ac30a10128929eb8f427dda2e865faa8f6da4356"
        ),
        new(
            "medium-q5_0",
            "Medium (Q5_0)",
            GgmlType.Medium,
            "ggml-medium-q5_0.bin",
            "~601 MB",
            601,
            99,
            false,
            539212467,
            "q5_0/ggml-medium.bin",
            "22f1cfcb5cd29dcb9728c459ccf449ee9da4015008d784070627d41de364f0db"
        ),
        new(
            "large-v3-turbo",
            "Large V3 Turbo",
            GgmlType.LargeV3Turbo,
            "ggml-large-v3-turbo.bin",
            "~1.6 GB",
            1620,
            100,
            false,
            1624555275,
            "classic/ggml-large-v3-turbo.bin",
            "1fc70f774d38eb169993ac391eea357ef47c88757ef72ee5943879b7e8e2bc69"
        ),
        new(
            "large-v3-turbo-q5_0",
            "Large V3 Turbo (Q5_0)",
            GgmlType.LargeV3Turbo,
            "ggml-large-v3-turbo-q5_0.bin",
            "~684 MB",
            684,
            100,
            false,
            574041195,
            "q5_0/ggml-large-v3-turbo.bin",
            "394221709cd5ad1f40c46e6031ca61bce88931e6e088c188294c6d5a55ffa7e2"
        ),
        // Full large-v3 (32-layer decoder, not turbo's distilled 4-layer) garbles
        // far less on short cue words; fits a 1070's 8 GB VRAM under NVIDIA CUDA.
        new(
            "large-v3",
            "Large V3",
            GgmlType.LargeV3,
            "ggml-large-v3.bin",
            "~3.1 GB",
            3095,
            100,
            false,
            3095033483,
            "classic/ggml-large-v3.bin",
            "64d182b440b98d5203c4f9bd541544d84c605196c4f7b845dfa11fb23594d1e2"
        ),
        new(
            "large-v3-q5_0",
            "Large V3 (Q5_0)",
            GgmlType.LargeV3,
            "ggml-large-v3-q5_0.bin",
            "~1.1 GB",
            1081,
            100,
            false,
            1081140203,
            "q5_0/ggml-large-v3.bin",
            "d75795ecff3f83b5faa89d1900604ad8c780abd5739fae406de19f23ecd98ad1"
        ),
    ];

    private readonly SemaphoreSlim _gate = new(1, 1);
    // Downloads touch only their own files, so another model can load or transcribe meanwhile.
    private readonly SemaphoreSlim _downloadGate = new(1, 1);
    private CancellationTokenSource _downloadLifetime = new();

    // Drives the model downloads and the on-demand CUDA runtime downloads. They read the body
    // after the headers arrive (ResponseHeadersRead), where Timeout no longer applies, so each file
    // download stops on silence itself: ResilientDownloader for CUDA, DownloadStallLimit for models.
    private readonly HttpClient _httpClient =
        new(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(30) })
        {
            Timeout = TimeSpan.FromHours(2),
        };
    private IPluginHostServices? _host;
    private WhisperFactory? _factory;
    private GpuRuntimes? _gpuRuntimes;

    /// <summary>The installers for one asset directory; an operation uses the same ones throughout.</summary>
    private sealed record GpuRuntimes(
        string? AssetDirectory,
        CudaRuntimeProvisioner Provisioner,
        WhisperCudaRuntimeInstaller Installer
    );
    private string? _loadedModelId;
    private string _computeBackend = "cpu";
    private bool _runtimeLibraryOrderInitialized;

    // The RuntimeLibraryOrder actually loaded for the process ("cpu" or "cuda"), set
    // once when the native runtime first pins. Distinct from _computeBackend, which is
    // the per-factory UseGpu choice and CAN differ: a [Cuda]-pinned runtime can run CPU
    // compute (UseGpu=false) with no reload. Restart-required logic reasons about THIS
    // (the native pin), not _computeBackend — only a [Cpu]-pinned runtime genuinely
    // needs a restart to reach CUDA. Set together with _runtimeLibraryOrderInitialized
    // at the single pin site so the two can never drift.
    private string? _pinnedRuntimeBackend;

    // Why the host could not download the GPU files for the next load.
    private string? _accelerationDownloadFailure;

    // Set when WhisperFactory.FromPath throws at the native LIBRARY-load layer.
    // Whisper.net caches that failure in a process-wide static Lazy, so once it
    // happens no later FromPath (on any backend) can succeed — the only recovery is
    // an app restart. We short-circuit subsequent loads instead of re-entering
    // FromPath and re-throwing Whisper.net's cached failure.
    private bool _nativeRuntimeLoadFailed;

    private float _noSpeechThreshold = DefaultNoSpeechThreshold;

    public string PluginId => "com.typewhisper.whisper-cpp";
    public string PluginName => "whisper.cpp (Local)";
    public string PluginVersion => PluginBuildInfo.Version;

    public string ProviderId => "whisper-cpp";
    // English when no catalog is available (Loc.L would return the bare key).
    public string ProviderDisplayName => Loc is null ? "Local (whisper.cpp)" : Loc.L("Provider.DisplayName");
    public bool IsConfigured => true;

    private IPluginLocalization? _injectedLocalization;

    public void SetLocalization(IPluginLocalization localization) =>
        _injectedLocalization = localization;

    // Prefer the host's localization once activated; fall back to the catalog
    // injected at load so settings labels/validation resolve even when this
    // plugin is disabled (never activated, so _host is null).
    internal IPluginLocalization? Loc => _host?.Localization ?? _injectedLocalization;
    public string? SelectedModelId { get; private set; }

    public bool SupportsTranslation => SupportsTranslationFor(SelectedModelId);
    public LanguageSelectionSupport AutomaticDetectionSupport => LanguageSelectionSupport.Supported;
    public LanguageSelectionSupport ExplicitSelectionSupport => LanguageSelectionSupport.Supported;
    public bool SupportsModelDownload => true;
    public IReadOnlyList<string> SupportedLanguages => LanguagesFor(SelectedModelId);

    // Terms arrive with exact boundaries, so WhisperPrompt keeps or drops each one whole.
    public bool SupportsStructuredDictionaryTerms => true;
    public DictionaryTermsBudget DictionaryTermsBudget { get; } = new(MaxTotalChars: WhisperPrompt.MaxBytes);

    public IReadOnlyList<TranscriptionAccelerationBackend> SupportedAccelerationBackends { get; } =
        [TranscriptionAccelerationBackend.Cpu, TranscriptionAccelerationBackend.NvidiaCuda,
            TranscriptionAccelerationBackend.Vulkan];

    // LoadModelAsync downloads + preloads the CUDA runtime on demand and falls back to
    // CPU itself, so the host need not require a system CUDA install for explicit CUDA.
    public bool ProvisionsCudaRuntimeOnDemand => true;

    // CUDA is ready only when BOTH cudart+cuBLAS (system-or-cached) AND whisper.cpp's
    // GPU native build are present; a partial state reports false so the host keeps
    // offering the download action. Pure file/cache inspection — no driver probe.
    public bool IsCudaRuntimeProvisioned
    {
        get
        {
            try
            {
                return CurrentGpuRuntimes() is { } runtimes
                    && runtimes.Provisioner.IsProfileSatisfied(CudaRuntimeProfile.WhisperCublas)
                    && runtimes.Installer.IsInstalled;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The model storage is not available.
                return false;
            }
        }
    }

    public TranscriptionAccelerationPreference AccelerationPreference { get; private set; } = TranscriptionAccelerationPreference.Auto;

    public TranscriptionAccelerationStatus AccelerationStatus { get; private set; } = new(TranscriptionAccelerationBackend.Cpu, "Using CPU");

    public IReadOnlyList<PluginModelInfo> TranscriptionModels { get; } =
        s_models
            .Select(model => new PluginModelInfo(model.Id, model.DisplayName)
            {
                SizeDescription = model.SizeDescription,
                EstimatedSizeMB = model.EstimatedSizeMB,
                IsRecommended = model.IsRecommended,
                LanguageCount = model.LanguageCount,
                SupportsTranslation = SupportsTranslationFor(model.Id),
            })
            .ToList();

    // Whisper's languages in whisper.cpp's order ("jw" is its tag for Javanese); large-v3 adds Cantonese.
    private static readonly IReadOnlyList<string> s_multilingualLanguages =
    [
        "en", "zh", "de", "es", "ru", "ko", "fr", "ja", "pt", "tr", "pl", "ca", "nl", "ar", "sv", "it", "id", "hi",
        "fi", "vi", "he", "uk", "el", "ms", "cs", "ro", "da", "hu", "ta", "no", "th", "ur", "hr", "bg", "lt", "la",
        "mi", "ml", "cy", "sk", "te", "fa", "lv", "bn", "sr", "az", "sl", "kn", "et", "mk", "br", "eu", "is", "hy",
        "ne", "mn", "bs", "kk", "sq", "sw", "gl", "mr", "pa", "si", "km", "sn", "yo", "so", "af", "oc", "ka", "be",
        "tg", "sd", "gu", "am", "yi", "lo", "uz", "fo", "ht", "ps", "tk", "nn", "mt", "sa", "lb", "my", "bo", "tl",
        "mg", "as", "tt", "haw", "ln", "ha", "ba", "jw", "su",
    ];

    private static readonly IReadOnlyList<string> s_largeV3Languages = [.. s_multilingualLanguages, "yue"];

    // English-only models declare none: whisper.cpp ignores their language, so no saved choice fails validation.
    internal static IReadOnlyList<string> LanguagesFor(string? modelId) =>
        s_models.FirstOrDefault(model => model.Id == modelId) switch
        {
            { LanguageCount: 1 } => [],
            { Type: GgmlType.LargeV3 or GgmlType.LargeV3Turbo } => s_largeV3Languages,
            _ => s_multilingualLanguages,
        };

    // English-only and Turbo weights were not trained to translate.
    internal static bool SupportsTranslationFor(string? modelId) =>
        s_models.FirstOrDefault(model => model.Id == modelId)?.Type is { } and not (GgmlType.TinyEn
            or GgmlType.BaseEn or GgmlType.SmallEn or GgmlType.MediumEn or GgmlType.LargeV3Turbo);

    public Task ActivateAsync(IPluginHostServices host)
    {
        // Disabling and re-enabling a plugin activates the same instance again.
        if (_downloadLifetime.IsCancellationRequested)
        {
            _downloadLifetime.Dispose();
            _downloadLifetime = new CancellationTokenSource();
        }

        _host = host;
        SelectedModelId = host.GetSetting<string>("selectedModel");
        _noSpeechThreshold = ReadNoSpeechThreshold(host);

        // Create the CUDA provisioner/installer eagerly so IsCudaRuntimeProvisioned can
        // report a warm cache immediately after a restart (the host gates CUDA selection
        // on it), not only after a download has been attempted. Both are cheap to build;
        // fakes that tests injected before are kept.
        ResolveGpuRuntimes(host);
        DeleteAbandonedPartialFiles(Path.Join(host.PluginAssetDirectory, "Models"));

        host.Log(PluginLogLevel.Info, "Activated");
        return Task.CompletedTask;
    }

    private GpuRuntimes? CurrentGpuRuntimes() => _host is null ? _gpuRuntimes : ResolveGpuRuntimes(_host);

    // Also serves the not-yet-activated path, where host is null. The model storage can move while
    // the plugin is active; runtimes without a directory predate activation and are kept.
    private GpuRuntimes ResolveGpuRuntimes(IPluginHostServices? host)
    {
        var assetDirectory = host?.PluginAssetDirectory;
        if (_gpuRuntimes is { } current
            && (current.AssetDirectory is null || current.AssetDirectory == assetDirectory))
            return current;

        return _gpuRuntimes = new GpuRuntimes(
            assetDirectory,
            new CudaRuntimeProvisioner(
                CudaRuntimeProvisioner.CacheRootForPluginAssetDirectory(assetDirectory),
                _httpClient,
                msg => _host?.Log(PluginLogLevel.Info, msg),
                // Resolved per call, not captured: the provisioner outlives a disable/re-enable
                // cycle, and the first activation's process scope is retired by then.
                () => _host?.Processes
                      ?? throw new NotSupportedException(
                          "The plugin host does not provide process supervision."
                      )
            ),
            new WhisperCudaRuntimeInstaller(
                assetDirectory ?? ".",
                _httpClient,
                msg => _host?.Log(PluginLogLevel.Info, msg)
            )
        );
    }

    private static float ReadNoSpeechThreshold(IPluginHostServices host)
    {
        var raw = host.GetSetting<string>(NoSpeechThresholdKey);
        if (string.IsNullOrWhiteSpace(raw))
            return DefaultNoSpeechThreshold;

        if (
            float.TryParse(
                raw,
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var parsed
            )
            && parsed is >= 0f and <= 1f
        )
            return parsed;

        return DefaultNoSpeechThreshold;
    }

    public async Task DeactivateAsync()
    {
        // Stop and drain a running download, which holds no other gate the unload would wait for.
        // The token stays canceled until the next activation, so no download starts meanwhile.
        await _downloadLifetime.CancelAsync();
        await _downloadGate.WaitAsync();
        _downloadGate.Release();

        await UnloadModelAsync();
        _host = null;
    }

    public void SelectModel(string modelId)
    {
        _ = GetModel(modelId);
        SelectedModelId = modelId;
        _host?.SetSetting("selectedModel", modelId);
    }

    // Hop to the thread pool so a UI-thread caller doesn't block on _gate.Wait()
    // inside the sync helper that backs SetAccelerationPreference.
    public Task ConfigureComputeBackendAsync(string backend) =>
        Task.Run(() => TryConfigureComputeBackend(backend));

    private bool TryConfigureComputeBackend(string backend)
    {
        var normalized = backend.ToLowerInvariant() is "cuda" or "vulkan" ? backend.ToLowerInvariant() : "cpu";

        // Hold the same gate used by load/transcribe paths so the backend
        // swap and the factory disposal don't race a concurrent operation.
        _gate.Wait();
        try
        {
            if (_computeBackend == normalized)
                return true;

            // Reason about the NATIVE pin (_pinnedRuntimeBackend), not the effective
            // compute. The [Cuda] .so set can build a UseGpu=false factory, and the
            // [Cpu] set can never load CUDA, so:
            //   - not pinned yet   → apply the choice; the first load pins it.
            //   - pinned to "cuda" → accept CPU or CUDA; just rebuild the factory with the
            //                        new UseGpu (no RuntimeLibraryOrder change needed).
            //   - pinned to "cpu"  → CPU stays fine; CUDA genuinely needs the [Cuda] .so
            //                        set, which can't load twice — refuse (restart only).
            switch (_pinnedRuntimeBackend)
            {
                case "cpu" when normalized is "cuda" or "vulkan":
                    _host?.Log(
                        PluginLogLevel.Warning,
                        $"Cannot switch compute backend to '{normalized}': the native runtime is pinned "
                            + "to CPU. Restart the app to load the GPU runtime."
                    );
                    return false;
                case "cuda" or "vulkan" when normalized is "cuda" or "vulkan" && _pinnedRuntimeBackend != normalized:
                    _host?.Log(PluginLogLevel.Warning,
                        $"Cannot switch compute backend to '{normalized}': the native runtime is pinned to '{_pinnedRuntimeBackend}'. Restart the app to change GPU runtime.");
                    return false;
            }

            _computeBackend = normalized;
            // ReSharper disable once InvertIf -- subjective nesting-style suggestion; kept as-is.
            if (_factory is not null)
            {
                DisposeFactoryUnsafe();
                _loadedModelId = null;
            }
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void SetAccelerationPreference(TranscriptionAccelerationPreference preference)
    {
        var backend = preference switch
        {
            TranscriptionAccelerationPreference.NvidiaCuda => "cuda",
            TranscriptionAccelerationPreference.Vulkan => "vulkan",
            _ => "cpu",
        };

        // Always record the host's last requested preference so the SDK getter
        // reflects user intent, even when the runtime can't honour it yet.
        AccelerationPreference = preference;

        AccelerationStatus = TryConfigureComputeBackend(backend)
            ? CreatePendingAccelerationStatus(preference)
            // Swap was rejected because the native runtime is already pinned.
            // Report the still-active backend with RequiresRestart=true so the UI
            // surfaces the mismatch instead of silently dropping the request.
            : CreateLoadedAccelerationStatus(_computeBackend, preference);
    }

    public bool IsModelDownloaded(string modelId) => File.Exists(GetModelPath(modelId));

    public async Task DownloadModelAsync(
        string modelId,
        IProgress<double>? progress,
        CancellationToken ct
    )
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, _downloadLifetime.Token);
        ct = lifetime.Token;
        await _downloadGate.WaitAsync(ct);
        try
        {
            var model = GetModel(modelId);
            var modelPath = GetModelPath(modelId);
            var modelDirectory = Path.GetDirectoryName(modelPath)!;
            Directory.CreateDirectory(modelDirectory);

            if (File.Exists(modelPath))
            {
                progress?.Report(1.0);
                return;
            }

            // Before the space check, because leftovers take up the space this download needs.
            DeleteAbandonedPartialFiles(modelDirectory);

            // The ggml stream exposes no length, so check against the catalog size.
            var spaceDescription = $"the {model.DisplayName} model";
            DownloadSpace.EnsureAvailable(
                modelDirectory,
                model.EstimatedSizeMB * 1024L * 1024L,
                spaceDescription,
                SpaceProbe
            );

            var tempPath = Path.Join(
                modelDirectory,
                $"{Path.GetFileName(modelPath)}.{Guid.NewGuid():N}.tmp"
            );

            try
            {
                await using var modelStream = await WithStallLimitAsync(
                    token => (OpenModelDownloadAsync ?? OpenPinnedModelAsync)(GetModelDownloadUri(modelId), token),
                    ct
                );
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

                var buffer = new byte[81920];
                long bytesCopied = 0;
                var (totalBytes, expectedSha256) = ExpectedModelArtifact(modelId);

                await using (
                    var fileStream = new FileStream(
                        tempPath,
                        FileMode.CreateNew,
                        FileAccess.Write,
                        FileShare.None,
                        81920,
                        true
                    )
                )
                {
                    while (true)
                    {
                        var read = await WithStallLimitAsync(
                            token => modelStream.ReadAsync(buffer, token).AsTask(),
                            ct
                        );
                        if (read == 0)
                            break;
                        if (bytesCopied > totalBytes - read)
                            throw new InvalidDataException(
                                "The model download is larger than expected. Please retry the download."
                            );

                        await fileStream.WriteAsync(buffer.AsMemory(0, read), ct);
                        hash.AppendData(buffer, 0, read);
                        bytesCopied += read;

                        progress?.Report((double)bytesCopied / totalBytes);
                    }

                    await fileStream.FlushAsync(ct);
                }

                ValidateModelDownload(
                    bytesCopied,
                    hash.GetHashAndReset(),
                    totalBytes,
                    expectedSha256
                );

                // Atomic on the same filesystem: a crash between delete and move
                // would otherwise leave no model in place. Move(overwrite: true)
                // is implemented via rename(2) on Linux, which is atomic.
                File.Move(tempPath, modelPath, overwrite: true);
                progress?.Report(1.0);
            }
            catch (Exception ex)
            {
                TryDeleteFile(tempPath);
                if (
                    DownloadSpace.TranslateWriteFailure(ex, modelDirectory, spaceDescription)
                        is { } full
                    && !ReferenceEquals(full, ex)
                )
                    throw full;
                throw;
            }
        }
        finally
        {
            _downloadGate.Release();
        }
    }

    /// <summary>Limits one wait for the server, so slow disk writes don't count as a stall.</summary>
    private async Task<T> WithStallLimitAsync<T>(Func<CancellationToken, Task<T>> receive, CancellationToken ct)
    {
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var received = receive(stall.Token);
        try
        {
            return await received.WaitAsync(DownloadStallLimit, CancellationToken.None);
        }
        catch (TimeoutException ex)
        {
            if (received.IsCompleted)
                return await received;

            // Canceling can close the connection, so only do it once the wait has counted as a stall.
            await stall.CancelAsync();
            await ((Task)received).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            // ReSharper disable once MergeIntoPattern -- a pattern may read Result first, which throws after a cancellation.
            if (received.IsCompletedSuccessfully && received.Result is IAsyncDisposable lateResponse)
                await lateResponse.DisposeAsync();
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException(DownloadStalledMessage(), ex);
        }
    }

    private string DownloadStalledMessage()
    {
        var seconds = DownloadStallLimit.TotalSeconds;
        return Loc is null
            ? $"The server sent no data for {seconds} seconds, so the model download was stopped. Please retry the download."
            : Loc.L("Errors.DownloadStalled", seconds);
    }

    internal static Uri GetModelDownloadUri(string modelId) =>
        new($"https://huggingface.co/sandrohanea/whisper.net/resolve/{ModelRevision}/{GetModel(modelId).RemotePath}");

    // ReSharper disable ParameterOnlyUsedForPreconditionCheck.Global -- this method is the download's size and hash check.
    internal static void ValidateModelDownload(long actualBytes, byte[] actualSha256, long expectedBytes, string expectedSha256)
    {
        if (actualBytes != expectedBytes)
            throw new InvalidDataException(
                "The model download is incomplete. Please retry the download."
            );
        if (!Convert.ToHexString(actualSha256).Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(
                "The model download failed its integrity check. Please retry the download."
            );
    }
    // ReSharper restore ParameterOnlyUsedForPreconditionCheck.Global

    private async Task<Stream> OpenPinnedModelAsync(Uri uri, CancellationToken ct)
    {
        var response = await _httpClient
            .GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        try
        {
            response.EnsureSuccessStatusCode();
            // Disposing the content stream releases the connection.
            return await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    public Task LoadModelAsync(string modelId, CancellationToken ct) =>
        LoadModelAsync(modelId, null, ct);

    public async Task LoadModelAsync(string modelId, IProgress<double>? progress, CancellationToken ct)
    {
        var modelPath = GetModelPath(modelId);
        if (!File.Exists(modelPath))
            throw new FileNotFoundException($"Model files not found for: {modelId}", modelPath);

        // Snapshot the requested backend (and whether the native runtime is already
        // pinned) under the gate, then release it: provisioning the CUDA runtime can
        // download hundreds of MB on first use, and holding the load/transcribe gate
        // for that long would needlessly block a backend switch the user might make
        // mid-download.
        string desiredBackend;
        bool alreadyPinned;
        await _gate.WaitAsync(ct);
        try
        {
            desiredBackend = _computeBackend;
            alreadyPinned = _runtimeLibraryOrderInitialized;
        }
        finally
        {
            _gate.Release();
        }

        var requestedBackend = desiredBackend;

        // Set if a GPU attempt fails and we fall back to CPU, so the final status
        // can explain why rather than hard-failing an explicit acceleration request.
        string? cudaUnavailableDetail = null;
        var downgradedToCpu = false;

        if (desiredBackend == "vulkan" && !alreadyPinned
            && CheckVulkanAvailability(
                Path.GetDirectoryName(typeof(WhisperCppPlugin).Assembly.Location) ?? AppContext.BaseDirectory,
                VulkanAvailability.GetUnavailableReason) is { } vulkanUnavailableDetail)
        {
            cudaUnavailableDetail = vulkanUnavailableDetail;
            desiredBackend = "cpu";
            downgradedToCpu = true;
        }

        // Provision + download the GPU runtime before touching the factory. Skipped
        // once the native runtime is pinned: it's already loaded, so re-fetching it
        // would be pointless (and a pinned mismatch is surfaced as restart-required).
        WhisperCudaRuntimeInstaller? provisionedInstaller = null;
        if (string.Equals(desiredBackend, "cuda", StringComparison.OrdinalIgnoreCase) && !alreadyPinned)
        {
            try
            {
                if (_accelerationDownloadFailure is { } failure)
                    throw new InvalidOperationException(failure);
                provisionedInstaller = await ProvisionCudaRuntimeAsync(progress, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _host?.Log(
                    PluginLogLevel.Warning,
                    $"whisper.cpp CUDA runtime unavailable ({ex.Message}); falling back to CPU."
                        + (_gpuRuntimes?.Provisioner is { } provisioner
                            ? $" Shared CUDA runtime cache: {provisioner.CacheDirectory}."
                            : "")
                );
                cudaUnavailableDetail = ex.Message;
                desiredBackend = "cpu";
                downgradedToCpu = true;
            }
        }

        await _gate.WaitAsync(ct);
        try
        {
            // A prior native library-load failure poisoned Whisper.net's static loader
            // for this process; re-entering FromPath would just re-throw its cached
            // failure. Fail fast with a restart-required message instead.
            if (_nativeRuntimeLoadFailed)
                throw new InvalidOperationException(
                    "The whisper.cpp native runtime failed to load earlier in this session "
                        + "and cannot be reloaded. Restart TypeWhisper to try again."
                );

            if (_runtimeLibraryOrderInitialized)
            {
                // The native runtime is pinned for the process; load on whatever it
                // was pinned to. _computeBackend can't drift from it (backend swaps
                // are refused after the pin), so the factory's UseGpu flag stays
                // consistent and any unsatisfiable request already reads as
                // restart-required in the acceleration status.
                cudaUnavailableDetail = null;
            }
            else
            {
                // Not pinned yet. A user-initiated backend switch during the (possibly
                // long) download leaves _computeBackend pointing somewhere else; abort
                // the now-stale load rather than pinning the process to a backend the
                // user no longer wants. A CPU downgrade we made ourselves is expected,
                // not a user switch, so it doesn't trip this.
                if (!downgradedToCpu
                    && !string.Equals(_computeBackend, desiredBackend, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(
                        "Compute backend changed during model load; reload to apply the new backend."
                    );

                _computeBackend = desiredBackend;
            }

            // Commit the process-wide loader path only now that the backend choice has
            // survived the re-check. Setting it during provisioning (outside the gate)
            // would leave RuntimeOptions.LibraryPath pointing at the CUDA cache if the
            // user switched to CPU mid-download and we aborted the load above — a later
            // CPU load would then resolve the runtime against the wrong directory.
            // Not needed when already pinned: LibraryPath is consulted only at the one-time
            // native load.
            if (string.Equals(_computeBackend, "cuda", StringComparison.OrdinalIgnoreCase)
                && provisionedInstaller is not null)
            {
                // A model storage move during provisioning leaves the runtime in the old folder
                // or takes it along to the new one.
                var installer = provisionedInstaller.IsInstalled
                    ? provisionedInstaller
                    : ResolveGpuRuntimes(_host).Installer;
                // Whisper.net would cache the failed native load until a restart.
                if (!installer.IsInstalled)
                    throw new InvalidOperationException(
                        "The model storage moved during model load; load the model again."
                    );

                if (!File.Exists(modelPath))
                    modelPath = GetModelPath(modelId);
                RuntimeOptions.LibraryPath = installer.LibraryPath;
            }
            else if (_computeBackend == "vulkan")
                RuntimeOptions.LibraryPath = Path.Join(
                    Path.GetDirectoryName(typeof(WhisperCppPlugin).Assembly.Location) ?? AppContext.BaseDirectory,
                    "whisper"
                );

            // Whisper.net loads its runtime once per process and keeps a failure, which would block
            // the CPU as well. Loading the same files first leaves it untouched if they are damaged.
            if (_computeBackend == "cuda"
                && !_runtimeLibraryOrderInitialized
                && RuntimeOptions.LibraryPath is { } cudaLibraryPath
                && TryLoadCudaLibraries(cudaLibraryPath) is { } loadError)
            {
                _host?.Log(
                    PluginLogLevel.Warning,
                    $"whisper.cpp CUDA runtime could not be loaded ({loadError}); falling back to CPU."
                );
                cudaUnavailableDetail = Loc.L("Status.CudaLoadFailed");
                _computeBackend = "cpu";
                RuntimeOptions.LibraryPath = null;
            }

            DisposeFactoryUnsafe();
            // The order ApplyRuntimeLibraryOrderUnsafe is about to apply (it reads
            // _computeBackend) IS the native pin. Capture it now, before the GPU-context
            // fallback below can downgrade _computeBackend to "cpu", so the pin records
            // "cuda" even when this load ends up running CPU compute.
            var appliedOrder = _computeBackend is "cuda" or "vulkan" ? _computeBackend : "cpu";
            ApplyRuntimeLibraryOrderUnsafe();

            // Two distinct failure layers here, handled differently:
            //
            // 1. Native LIBRARY load (the .so set). Whisper.net does this exactly once
            //    per process via a static Lazy<LoadResult> and caches the outcome —
            //    success OR failure — so there is no in-process retry for it. The
            //    recoverable causes (CUDA libraries or the GPU backend missing,
            //    uninstallable or damaged) are handled earlier and downgrade the backend
            //    to CPU, so the order applied above is [Cpu]. A library-load failure here
            //    surfaces as a throw.
            //
            // 2. Native CONTEXT creation (whisper_init for this model). This is
            //    per-factory, NOT cached, and — critically — FromPath does NOT throw
            //    when it fails: Whisper.net stores a null context and only throws later
            //    at CreateBuilder. We must validate now so we never publish a model as
            //    "loaded" that can't actually transcribe. And because the context is
            //    per-factory, we CAN recover from a GPU context failure by rebuilding
            //    it with UseGpu=false on the already-loaded native runtime (no second
            //    library load), which yields a working CPU transcriber.
            try
            {
                _factory = OpenFactory(modelPath, CreateFactoryOptions());
            }
            catch (Exception ex)
                when (_computeBackend is "cuda" or "vulkan"
                    && RuntimeOptions.LoadedLibrary is null)
            {
                // The native library SET failed to load. Whisper.net caches this failure in
                // a process-wide static Lazy, so a CPU retry via FromPath here would read
                // the poisoned result and throw again — we can't recover the backend
                // without a restart. Record it (so the next load short-circuits), surface
                // restart-required, and fail cleanly instead of letting a raw exception
                // escape or pinning a broken runtime.
                //
                // RuntimeOptions.LoadedLibrary is set by Whisper.net only when its one-shot
                // loader successfully loaded a runtime; it stays null ONLY on a genuine
                // library-load failure. Gating on it ensures a per-model/file exception
                // (corrupt model, IO error) — where the library loaded fine — is NOT treated
                // as loader poisoning: it falls through to propagate (or, for a null GPU
                // context, to the TryValidateFactory CPU fallback below) and never blocks a
                // later CPU load.
                _nativeRuntimeLoadFailed = true;
                _host?.Log(
                    PluginLogLevel.Warning,
                    $"whisper.cpp {_computeBackend} native runtime failed to load ({ex.Message}); "
                        + "this process cannot load another one."
                );
                var message = Loc.L("Errors.GpuRuntimeLoadFailed", BackendDisplayName(_computeBackend));
                // The one-shot native loader is poisoned for the process; only a restart
                // can recover, so this is genuinely restart-required (the pin isn't even
                // set yet here — it's recorded only after a successful validation below).
                AccelerationStatus = CreateGpuUnavailableStatus(_computeBackend,
                    message,
                    requiresRestart: true
                );
                throw new InvalidOperationException(message, ex);
            }

            if (!TryValidateFactory(_factory)
                && _computeBackend is "cuda" or "vulkan")
            {
                _host?.Log(
                    PluginLogLevel.Warning,
                    "whisper.cpp GPU context could not be created; falling back to CPU compute."
                );
                cudaUnavailableDetail ??= "The GPU context could not be created; using CPU.";
                DisposeFactoryUnsafe();
                // Effective compute is now CPU — harmless to record, since the pin is
                // tracked separately in _pinnedRuntimeBackend (= "cuda" here). Rebuild
                // with an explicit UseGpu=false rather than re-reading _computeBackend, so
                // the intent is local and can't be misread as a pin change.
                _computeBackend = "cpu";
                // Same pinned native runtime; only the context is rebuilt (UseGpu=false).
                _factory = WhisperFactory.FromPath(modelPath, CreateFactoryOptions(useGpu: false));
            }

            if (!TryValidateFactory(_factory))
            {
                DisposeFactoryUnsafe();
                throw new InvalidOperationException(
                    $"Failed to load whisper model '{modelId}': the model could not be initialized."
                );
            }

            // First successful factory creation loads + pins the native runtime. Record
            // the NATIVE order that was applied (appliedOrder, captured before any
            // GPU-context fallback downgraded _computeBackend) — distinct from the
            // effective compute. From here a CPU↔GPU toggle on a [Cuda]-pinned runtime
            // needs no restart; only [Cpu]→CUDA does (see TryConfigureComputeBackend).
            _pinnedRuntimeBackend ??= appliedOrder;
            _runtimeLibraryOrderInitialized = true;
            _loadedModelId = modelId;
            SelectedModelId = modelId;
            _host?.SetSetting("selectedModel", modelId);
            // Restart is required only if the process pinned the [Cpu] .so set (a
            // provisioning-failure downgrade). A GPU-context fallback pinned [Cuda], so CUDA
            // is reachable again by a reload — no restart (matches CreateLoadedAcceleration
            // Status / TryConfigureComputeBackend).
            AccelerationStatus = cudaUnavailableDetail is null
                ? CreateLoadedAccelerationStatus(_computeBackend, AccelerationPreference)
                : CreateGpuUnavailableStatus(requestedBackend,
                    cudaUnavailableDetail,
                    requiresRestart: _pinnedRuntimeBackend == "cpu"
                );
            _host?.Log(
                PluginLogLevel.Info,
                $"Loaded model {modelId} using {_computeBackend.ToUpperInvariant()}"
            );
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
        await _gate.WaitAsync(ct);
        try
        {
            // Ahead of the load check, so an unloaded model is refused the same way.
            var taskModelId = _loadedModelId ?? SelectedModelId;
            if (translate && taskModelId is not null && !SupportsTranslationFor(taskModelId))
                throw new NotSupportedException(
                    Loc.L(
                        "Errors.TranslationUnsupported",
                        s_models.FirstOrDefault(model => model.Id == taskModelId)?.DisplayName ?? taskModelId
                    )
                );

            if (_factory is null || _loadedModelId is null)
                throw new InvalidOperationException("No model loaded. Call LoadModelAsync first.");

            var factory = _factory;
            var threshold = _noSpeechThreshold;
            return await TranscribeWithPromptAsync(
                whisperPrompt => DecodeAsync(factory, wavAudio, language, translate, whisperPrompt, threshold, ct),
                prompt,
                message => _host?.Log(PluginLogLevel.Info, message)
            );
        }
        finally
        {
            _gate.Release();
        }
    }

    // whisper.cpp reports silence as a marker such as "[BLANK_AUDIO]", which is no speech, not text.
    internal static async Task<PluginTranscriptionResult> TranscribeWithPromptAsync(
        Func<string?, Task<WhisperDecode>> decode,
        string? prompt,
        Action<string> log
    )
    {
        var result = await DecodeWithPromptAsync(decode, prompt, log);
        return DictionaryPromptEcho.IsOnlyNonSpeechMarkers(result.Text) ? result with { Text = "" } : result;
    }

    // Without speech, Whisper tends to repeat its prompt or invent a sentence. Such a transcript is decoded
    // again without the terms and dropped if that pass hears no words. An echo of the terms also needs that
    // pass to be confident; otherwise the host's silence-artifact filter sees the plain result, as it would
    // without a prompt.
    private static async Task<PluginTranscriptionResult> DecodeWithPromptAsync(
        Func<string?, Task<WhisperDecode>> decode,
        string? prompt,
        Action<string> log
    )
    {
        var whisperPrompt = WhisperPrompt.Create(prompt);
        if (whisperPrompt is null)
            return (await decode(null)).Result;

        var promptedDecode = await decode(whisperPrompt.Value);
        var prompted = promptedDecode.Result;
        if (!whisperPrompt.HasTerms)
            return prompted;

        var isEcho = DictionaryPromptEcho.IsSuspected(prompted.Text, whisperPrompt.Value);
        if (!isEcho && !DictionaryPromptEcho.MayBeInvented(promptedDecode))
            return prompted;

        var plain = (await decode(whisperPrompt.Text)).Result;
        var plainHasWords = DictionaryPromptEcho.HasWords(plain.Text);
        // A prompted result without words has no dictionary spelling worth keeping over recovered speech.
        if (plainHasWords && !DictionaryPromptEcho.HasWords(prompted.Text))
            return plain;

        if (!isEcho && plainHasWords)
            return prompted;

        // ReSharper disable once InvertIf -- subjective nesting-style suggestion; kept as-is.
        if (!plainHasWords || plain.NoSpeechProbability >= ConfidentSpeechNoSpeechProbability)
        {
            log("Discarded a transcript that the dictionary prompt produced without speech.");
            // The certain value keeps the host from recovering the same text from a live preview.
            return plainHasWords ? plain : plain with { NoSpeechProbability = 1f };
        }

        // The plain pass confirmed speech, so its confidence travels with the kept spelling.
        return prompted with { NoSpeechProbability = plain.NoSpeechProbability };
    }

    private static async Task<WhisperDecode> DecodeAsync(
        WhisperFactory factory,
        byte[] wavAudio,
        string? language,
        bool translate,
        string? prompt,
        float threshold,
        CancellationToken ct
    )
    {
        var builder = factory
            .CreateBuilder()
            .WithLanguage(string.IsNullOrWhiteSpace(language) ? "auto" : language)
            .WithNoSpeechThreshold(threshold);

        if (prompt is not null)
            builder.WithPrompt(prompt);

        if (translate)
            builder.WithTranslate();

        await using var processor = builder.Build();
        await using var audioStream = new MemoryStream(wavAudio, writable: false);
        var tokenCount = 0;
        var logProbabilitySum = 0d;

        // ReSharper disable once MoveLocalFunctionAfterJumpStatement -- local function kept near its point of use for readability.
        async IAsyncEnumerable<WhisperCppTranscriptionSegment> GetSegmentsAsync()
        {
            // AccumulateSegmentsAsync awaits this enumerable to completion before the
            // await-using scope exits, so processor/audioStream stay alive throughout.
            // ReSharper disable AccessToDisposedClosure
            await foreach (var segment in processor.ProcessAsync(audioStream, ct))
            {
                // Only the kept segments, without special tokens such as "[_BEG_]".
                if (prompt is not null && segment.NoSpeechProbability <= threshold)
                {
                    foreach (var token in segment.Tokens)
                    {
                        if (token.Text is null
                            || token.Text.StartsWith("[_", StringComparison.Ordinal)
                            || token.Text.StartsWith("<|", StringComparison.Ordinal))
                            continue;

                        tokenCount++;
                        logProbabilitySum += Math.Log(Math.Max(token.Probability, 1e-9f));
                    }
                }

                yield return new WhisperCppTranscriptionSegment(
                    segment.Text,
                    segment.Language,
                    segment.End,
                    segment.NoSpeechProbability
                );
            }
            // ReSharper restore AccessToDisposedClosure
        }

        var result = await AccumulateSegmentsAsync(
            GetSegmentsAsync(),
            threshold,
            CalculateWavDurationSeconds(wavAudio)
        );
        return new WhisperDecode(
            result,
            tokenCount,
            tokenCount > 0 ? Math.Exp(logProbabilitySum / tokenCount) : null
        );
    }

    // The last segment ends where speech ends, not where the audio does, so the measured input
    // length wins; segment ends are only the fallback for audio whose length cannot be read.
    internal static async Task<PluginTranscriptionResult> AccumulateSegmentsAsync(
        IAsyncEnumerable<WhisperCppTranscriptionSegment> segments,
        float threshold,
        double measuredDurationSeconds = 0
    )
    {
        var text = new StringBuilder();
        string? detectedLanguage = null;
        double durationSeconds = 0;
        float? noSpeechProbability = null;

        await foreach (var segment in segments)
        {
            if (
                string.IsNullOrWhiteSpace(detectedLanguage)
                && !string.IsNullOrWhiteSpace(segment.Language)
            )
                detectedLanguage = segment.Language;

            durationSeconds = Math.Max(durationSeconds, segment.End.TotalSeconds);

            // Min, so downstream silence checks trigger only when ALL segments are silent.
            noSpeechProbability = noSpeechProbability is null
                ? segment.NoSpeechProbability
                : Math.Min(noSpeechProbability.Value, segment.NoSpeechProbability);

            // whisper.cpp returns every segment, including ones it has
            // flagged as silence. Skip those so training-bias phrases like
            // "Thank you." don't leak into the output during silent gaps.
            if (segment.NoSpeechProbability > threshold)
                continue;

            var segmentText = segment.Text.Trim();
            // ReSharper disable once InvertIf -- subjective nesting-style suggestion; kept as-is.
            if (segmentText.Length > 0)
            {
                if (text.Length > 0)
                    text.Append(' ');

                text.Append(segmentText);
            }
        }

        return new PluginTranscriptionResult(
            text.ToString().Trim(),
            detectedLanguage,
            measuredDurationSeconds > 0 ? measuredDurationSeconds : durationSeconds,
            noSpeechProbability
        );
    }

    // Bounded chunk walk, so a truncated or hostile header cannot loop forever.
    internal static double CalculateWavDurationSeconds(byte[] wavAudio)
    {
        if (wavAudio.Length < 12
            || Encoding.ASCII.GetString(wavAudio, 0, 4) != "RIFF"
            || Encoding.ASCII.GetString(wavAudio, 8, 4) != "WAVE")
        {
            return 0;
        }

        var byteRate = 0;
        var dataSize = 0;
        for (var offset = 12; offset <= wavAudio.Length - 8;)
        {
            var chunkId = Encoding.ASCII.GetString(wavAudio, offset, 4);
            // Unsigned, because FFmpeg streaming to a pipe writes 0xFFFFFFFF ("unknown length")
            // for the data chunk; it is clamped to the bytes actually present below.
            var chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(wavAudio.AsSpan(offset + 4, 4));
            var dataStart = offset + 8;
            switch (chunkId)
            {
                case "fmt " when chunkSize >= 12 && dataStart <= wavAudio.Length - 12:
                    byteRate = BinaryPrimitives.ReadInt32LittleEndian(wavAudio.AsSpan(dataStart + 8, 4));
                    break;
                case "data":
                    dataSize = (int)Math.Min(chunkSize, (uint)(wavAudio.Length - dataStart));
                    break;
            }

            var paddedChunkSize = (long)chunkSize + (chunkSize & 1);
            if (paddedChunkSize > wavAudio.Length - (long)dataStart)
                break;
            offset = dataStart + (int)paddedChunkSize;
        }

        return byteRate > 0 && dataSize > 0 ? dataSize / (double)byteRate : 0;
    }

    public async Task UnloadModelAsync()
    {
        await _gate.WaitAsync();
        try
        {
            DisposeFactoryUnsafe();
            _loadedModelId = null;
            SelectedModelId = null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DeleteModelAsync(string modelId, CancellationToken ct)
    {
        var modelPath = GetModelPath(modelId);
        await _gate.WaitAsync(ct);
        try
        {
            if (_loadedModelId == modelId)
            {
                DisposeFactoryUnsafe();
                _loadedModelId = null;
            }

            File.Delete(modelPath);
            if (SelectedModelId == modelId)
            {
                SelectedModelId = null;
                _host?.SetSetting("selectedModel", "");
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        DisposeFactoryUnsafe();
        _gate.Dispose();
        _downloadGate.Dispose();
        _downloadLifetime.Dispose();
        _httpClient.Dispose();
    }

    public bool NeedsAccelerationDownload(string modelId, TranscriptionAccelerationPreference preference) =>
        preference == TranscriptionAccelerationPreference.NvidiaCuda
        && RuntimeInformation.ProcessArchitecture == Architecture.X64
        && !IsCudaRuntimeProvisioned;

    public Task DownloadAccelerationFilesAsync(
        string modelId,
        TranscriptionAccelerationPreference preference,
        IProgress<double>? progress,
        CancellationToken ct
    ) =>
        preference == TranscriptionAccelerationPreference.NvidiaCuda
            ? EnsureCudaRuntimeReadyAsync(progress, ct)
            : Task.CompletedTask;

    public void SetAccelerationDownloadFailure(string? reason) => _accelerationDownloadFailure = reason;

    // Provisions everything whisper.cpp's CUDA build needs, on demand:
    //   1. the CUDA math libraries (cudart + cuBLAS) it links against, preloaded
    //      RTLD_GLOBAL via the shared provisioner (downloaded if the host lacks them);
    //   2. the ~409 MB CUDA native build itself, fetched from nuget.org and cached
    //      rather than bundled in every package.
    // LoadModelAsync points RuntimeOptions.LibraryPath at the cache itself, but only
    // after its post-provision backend re-check confirms CUDA is still the chosen
    // backend — so a backend switch during this (slow) download can't leave that
    // process-wide path committed to a load we then abort. Throws on any failure so
    // the caller can fall back to a working CPU load.
    public Task EnsureCudaRuntimeReadyAsync(IProgress<double>? progress, CancellationToken ct) =>
        ProvisionCudaRuntimeAsync(progress, ct);

    private async Task<WhisperCudaRuntimeInstaller> ProvisionCudaRuntimeAsync(
        IProgress<double>? progress,
        CancellationToken ct
    )
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException(
                "NVIDIA CUDA acceleration for whisper.cpp is only available on Linux x64."
            );

        var (_, provisioner, installer) = ResolveGpuRuntimes(_host);

        // The two stages map to a single monotonic 0→1 bar for the host: cudart + cuBLAS
        // are the bulk on a cold host, so weight them 70% and the native build 30%. With the
        // libraries already there, the native build is the whole download.
        var librariesShare = await Task
            .Run(() => provisioner.IsProfileSatisfied(CudaRuntimeProfile.WhisperCublas), ct)
            .ConfigureAwait(false)
            ? 0.0
            : 0.7;
        // 1. Preload cudart + cuBLAS, downloading any the host doesn't provide.
        await provisioner
            .EnsureReadyAsync(
                CudaRuntimeProfile.WhisperCublas,
                ProvisionProgress("CUDA libraries", progress, 0.0, librariesShare),
                ct
            )
            .ConfigureAwait(false);

        // 2. Download + extract whisper.cpp's CUDA native build on first use.
        await installer
            .EnsureInstalledAsync(
                ProvisionProgress("whisper.cpp GPU runtime", progress, librariesShare, 1.0),
                ct
            )
            .ConfigureAwait(false);
        return installer;
    }

    public async Task ClearCudaRuntimeAsync(CancellationToken ct)
    {
        // Defensive: dispose the factory so the native runtime isn't needlessly held
        // while we delete the cache. (On Linux the .so files can be unlinked even while
        // loaded, so a restart is still required for the fresh re-download to take
        // effect — but releasing the factory first keeps the on-disk state clean.)
        // NOT UnloadModelAsync(): the host clears every provisioning engine, so this must
        // not deselect whisper.cpp's model as a side effect when it isn't the active
        // engine. Drop only the live factory and preserve _selectedModelId.
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            DisposeFactoryUnsafe();
            _loadedModelId = null;
        }
        finally
        {
            _gate.Release();
        }

        var runtimes = CurrentGpuRuntimes();

        // Clear BOTH whisper.cpp's CUDA build and the shared CUDA math-library cache, even
        // if the first delete fails — the actually-corrupt one might be the shared set
        // (the latter is shared with sherpa-onnx; deleting it again from that plugin is an
        // idempotent no-op). Aggregate non-cancel faults and throw once both attempts have
        // run; propagate cancellation immediately.
        var failures = new List<string>();

        try
        {
            if (runtimes is not null)
                await runtimes.Installer.ClearCacheAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            failures.Add($"whisper.cpp GPU runtime: {ex.Message}");
        }

        try
        {
            if (runtimes is not null)
                await runtimes.Provisioner.ClearCacheAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            failures.Add($"shared CUDA runtime: {ex.Message}");
        }

        if (failures.Count > 0)
            throw new InvalidOperationException(
                "Failed to clear whisper.cpp CUDA runtime cache: " + string.Join("; ", failures)
            );
    }

    // Logs download progress in coarse 10% steps (so a first-time multi-hundred-MB fetch
    // doesn't look hung, without flooding the log) AND forwards a fraction mapped into
    // [start, end] of the overall provisioning bar to the host's progress reporter, so
    // the UI can show a real download bar instead of a static spinner.
    private Progress<double> ProvisionProgress(
        string label,
        IProgress<double>? forward,
        double start,
        double end
    )
    {
        var lastBucket = -1;
        return new Progress<double>(p =>
        {
            var clamped = Math.Clamp(p, 0, 1);
            var bucket = (int)(clamped * 10);
            if (bucket != lastBucket)
            {
                lastBucket = bucket;
                _host?.Log(PluginLogLevel.Info, $"{label}: {clamped:P0}");
            }
            forward?.Report(start + clamped * (end - start));
        });
    }

    public IReadOnlyList<PluginSettingDefinition> GetSettingDefinitions() =>
        [
            new(
                Key: NoSpeechThresholdKey,
                Label: Loc.L("Settings.NoSpeechThreshold"),
                Placeholder: DefaultNoSpeechThreshold.ToString(CultureInfo.InvariantCulture),
                Description: Loc.L("Settings.NoSpeechThresholdDescription"),
                Kind: PluginSettingKind.Text
            ),
        ];

    public Task<string?> GetSettingValueAsync(string key, CancellationToken ct = default)
    {
        if (key != NoSpeechThresholdKey)
            return Task.FromResult<string?>(null);

        var raw = _host?.GetSetting<string>(NoSpeechThresholdKey);
        return Task.FromResult(string.IsNullOrWhiteSpace(raw) ? null : raw);
    }

    public Task SetSettingValueAsync(
        string key,
        string? value,
        CancellationToken ct = default
    )
    {
        if (key != NoSpeechThresholdKey)
            return Task.CompletedTask;

        if (string.IsNullOrWhiteSpace(value))
        {
            _host?.SetSetting(NoSpeechThresholdKey, string.Empty);
            _noSpeechThreshold = DefaultNoSpeechThreshold;
            return Task.CompletedTask;
        }

        if (
            !float.TryParse(
                value,
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var parsed
            )
            || parsed is < 0f or > 1f
        )
        {
            // Persist the attempted value so ValidateAsync can read it back and
            // surface the rejection reason to the UI. Leave _noSpeechThreshold
            // at its last valid value so transcription keeps working.
            _host?.SetSetting(NoSpeechThresholdKey, value);
            return Task.CompletedTask;
        }

        _host?.SetSetting(
            NoSpeechThresholdKey,
            parsed.ToString(CultureInfo.InvariantCulture)
        );
        _noSpeechThreshold = parsed;
        return Task.CompletedTask;
    }

    public Task<PluginSettingsValidationResult?> ValidateAsync(CancellationToken ct = default)
    {
        var raw = _host?.GetSetting<string>(NoSpeechThresholdKey);
        if (string.IsNullOrWhiteSpace(raw))
            return Task.FromResult<PluginSettingsValidationResult?>(
                new PluginSettingsValidationResult(
                    true,
                    Loc.L(
                        "Settings.UsingDefaultThreshold",
                        DefaultNoSpeechThreshold.ToString(CultureInfo.InvariantCulture)
                    )
                )
            );

        if (
            float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            && parsed is >= 0f and <= 1f
        )
            return Task.FromResult<PluginSettingsValidationResult?>(
                new PluginSettingsValidationResult(
                    true,
                    Loc.L(
                        "Settings.ThresholdSet",
                        parsed.ToString(CultureInfo.InvariantCulture)
                    )
                )
            );

        return Task.FromResult<PluginSettingsValidationResult?>(
            new PluginSettingsValidationResult(
                false,
                Loc.L("Settings.ThresholdInvalid")
            )
        );
    }

    private static ModelDefinition GetModel(string modelId) =>
        s_models.FirstOrDefault(model => model.Id == modelId)
        ?? throw new ArgumentException($"Unknown model: {modelId}");

    private string GetModelPath(string modelId)
    {
        var host = _host ?? throw new InvalidOperationException("Plugin is not activated.");
        var model = GetModel(modelId);
        return Path.Join(host.PluginAssetDirectory, "Models", model.FileName);
    }

    private void DisposeFactoryUnsafe()
    {
        _factory?.Dispose();
        _factory = null;
    }

    // FromPath returns a factory even when whisper.cpp failed to create the native
    // context (Whisper.net stores a null context and defers the throw to CreateBuilder).
    // Probe it here: CreateBuilder is the cheapest public call that surfaces a null
    // context, and it allocates no native state (that happens at Build()), so the
    // discarded builder needs no disposal.
    private static bool TryValidateFactory(WhisperFactory factory)
    {
        try
        {
            _ = factory.CreateBuilder();
            return true;
        }
        catch (WhisperModelLoadException)
        {
            return false;
        }
    }

    private static WhisperFactoryOptions CreateFactoryOptions(bool useGpu) =>
        new() { UseGpu = useGpu };

    private WhisperFactoryOptions CreateFactoryOptions() =>
        CreateFactoryOptions(
            !string.Equals(_computeBackend, "cpu", StringComparison.OrdinalIgnoreCase)
        );

    // Points Whisper.net's runtime order at the current _computeBackend. The order
    // is consulted only when the native library first loads and ignored for the
    // process lifetime afterwards, so this no-ops once the runtime is pinned.
    //
    // CUDA uses a single-entry [Cuda] order on purpose — NOT [Cuda, Cpu]. Whisper.net
    // only auto-falls-back to CPU when Cuda is the LAST entry; with Cuda last its
    // loader skips the CudaHelper.IsCudaAvailable() probe entirely (see
    // NativeLibraryLoader.IsRuntimeSupported). That probe P/Invokes the *unversioned*
    // libcudart.so, which the hosts this on-demand runtime targets do not have — they
    // only get our cached libcudart.so.12. So [Cuda, Cpu] would make IsCudaAvailable()
    // fail and silently downgrade every on-demand CUDA user to CPU. With [Cuda] the
    // probe is bypassed and our preloaded runtime loads. (We can't lean on an
    // in-process CPU fallback after a failed load anyway — see LoadModelAsync.)
    private void ApplyRuntimeLibraryOrderUnsafe()
    {
        if (_runtimeLibraryOrderInitialized)
            return;

        RuntimeOptions.RuntimeLibraryOrder = _computeBackend switch
        {
            "cuda" => [RuntimeLibrary.Cuda],
            "vulkan" => [RuntimeLibrary.Vulkan],
            _ => [RuntimeLibrary.Cpu],
        };
    }

    private static readonly string[] s_vulkanRuntimeFiles =
    [
        "libwhisper.so",
        "libggml-whisper.so",
        "libggml-vulkan-whisper.so",
        "libggml-cpu-whisper.so",
        "libggml-base-whisper.so",
    ];

    internal static string? CheckVulkanAvailability(string pluginDirectory, Func<string?> probe)
    {
        if (probe() is { } reason) return reason;
        var missing = s_vulkanRuntimeFiles
            .Select(name => Path.Join(pluginDirectory, "runtimes", "vulkan", "linux-x64", name))
            .FirstOrDefault(path => !File.Exists(path));
        return missing is null
            ? null
            : $"The Vulkan runtime file is missing: {missing}. Reinstall the whisper.cpp plugin.";
    }

    // Test seam: simulate the native runtime having loaded and pinned itself to a
    // backend, without a real model file or WhisperFactory, so the CPU↔CUDA
    // restart-required status logic can be unit-tested. effectiveCompute defaults to the
    // pin but can differ for a [Cuda]-pinned runtime running CPU compute (the first-load
    // GPU-context-failure case): MarkNativeRuntimeLoadedForTests("cuda", "cpu").
    internal void MarkNativeRuntimeLoadedForTests(
        string pinnedBackend,
        string? effectiveCompute = null
    )
    {
        var pin = pinnedBackend.ToLowerInvariant() is "cuda" or "vulkan"
            ? pinnedBackend.ToLowerInvariant()
            : "cpu";
        var effective =
            effectiveCompute is null
                ? pin
                : effectiveCompute.ToLowerInvariant() is "cuda" or "vulkan"
                    ? effectiveCompute.ToLowerInvariant()
                    : "cpu";
        _gate.Wait();
        try
        {
            _pinnedRuntimeBackend = pin;
            _computeBackend = effective;
            _runtimeLibraryOrderInitialized = true;
        }
        finally
        {
            _gate.Release();
        }
    }

    // Test seam: simulate Whisper.net's one-shot native LIBRARY load having FAILED and
    // poisoned its process-wide static loader, so the next LoadModelAsync short-circuits
    // with the restart-required message instead of re-entering FromPath.
    internal void MarkNativeRuntimeLoadFailedForTests()
    {
        _gate.Wait();
        try
        {
            _nativeRuntimeLoadFailed = true;
        }
        finally
        {
            _gate.Release();
        }
    }

    // Test seam: opens the model; the real one loads the native runtime once per process.
    internal Func<string, WhisperFactoryOptions, WhisperFactory> OpenFactory { get; set; } = WhisperFactory.FromPath;

    // Test seam: loads the CUDA runtime files and returns why they failed (null = loaded).
    internal Func<string, string?> TryLoadCudaLibraries { get; set; } = WhisperCudaRuntimeInstaller.TryLoadLibraries;

    // Test seam: free-space probe for model downloads (null = the real filesystem).
    internal Func<string, long?>? SpaceProbe { get; set; }

    internal Func<Uri, CancellationToken, Task<Stream>>? OpenModelDownloadAsync { get; set; }

    // How long a model download may wait for the server's response or its next bytes.
    internal TimeSpan DownloadStallLimit { get; set; } = TimeSpan.FromSeconds(60);

    internal Func<string, (long Bytes, string Sha256)> ExpectedModelArtifact { get; set; } =
        modelId => (GetModel(modelId).ExpectedSizeBytes, GetModel(modelId).Sha256);

    // Test seam: pre-seed the CUDA provisioner + installer with fakes before ActivateAsync
    // (whose ??= lazy-create then skips), so the LoadModelAsync provisioning/fallback state
    // machine can be driven without a network or GPU.
    internal void SetCudaDependenciesForTests(
        CudaRuntimeProvisioner provisioner,
        WhisperCudaRuntimeInstaller installer,
        string? assetDirectory = null
    )
    {
        _gpuRuntimes = new GpuRuntimes(assetDirectory, provisioner, installer);
    }

    // Test seam: exercise the same eager construction path as ActivateAsync without
    // invoking unrelated activation work.
    internal void InitializeCudaDependenciesForTests(IPluginHostServices host)
    {
        _host = host;
        ResolveGpuRuntimes(host);
    }

    internal string? CudaRuntimeCacheRootForTests =>
        _gpuRuntimes is null
            ? null
            : Directory.GetParent(_gpuRuntimes.Provisioner.CacheDirectory)?.FullName;

    private static TranscriptionAccelerationStatus CreatePendingAccelerationStatus(
        TranscriptionAccelerationPreference preference
    )
    {
        return preference switch
        {
            TranscriptionAccelerationPreference.NvidiaCuda => new TranscriptionAccelerationStatus(
                TranscriptionAccelerationBackend.NvidiaCuda,
                "Preparing NVIDIA CUDA",
                "The GPU runtime downloads on the next model load."
            ),
            TranscriptionAccelerationPreference.Vulkan => new TranscriptionAccelerationStatus(
                TranscriptionAccelerationBackend.Vulkan,
                "Preparing Vulkan",
                "The system Vulkan driver will be used on the next model load."
            ),
            TranscriptionAccelerationPreference.Cpu => new TranscriptionAccelerationStatus(
                TranscriptionAccelerationBackend.Cpu,
                "Preparing CPU",
                "Will apply on next model load."
            ),
            _ => new TranscriptionAccelerationStatus(
                TranscriptionAccelerationBackend.Cpu,
                "Preparing acceleration",
                "Will apply on next model load."
            ),
        };
    }

    // Status for the user's current EFFECTIVE compute (effectiveBackend = _computeBackend:
    // whether they're actually getting GPU speed). RequiresRestart is derived from the
    // NATIVE pin, not the effective compute: only a [Cpu]-pinned process can't reach CUDA
    // without a restart. A [Cuda]-pinned runtime currently running CPU compute therefore
    // reports ActiveBackend=Cpu with no restart flag — a CUDA preference just triggers a
    // reload, which the caller can do.
    internal TranscriptionAccelerationStatus CreateLoadedAccelerationStatus(
        string effectiveBackend,
        TranscriptionAccelerationPreference preference
    )
    {
        var active = effectiveBackend switch
        {
            "cuda" => TranscriptionAccelerationBackend.NvidiaCuda,
            "vulkan" => TranscriptionAccelerationBackend.Vulkan,
            _ => TranscriptionAccelerationBackend.Cpu,
        };

        var displayText =
            active switch
            {
                TranscriptionAccelerationBackend.NvidiaCuda => "Using NVIDIA CUDA",
                TranscriptionAccelerationBackend.Vulkan => "Using Vulkan",
                _ => "Using CPU",
            };

        // A GPU runtime is process-pinned. CPU compute can use any loaded GPU runtime,
        // but switching between CUDA and Vulkan requires a restart.
        var requestedRuntime = preference switch
        {
            TranscriptionAccelerationPreference.NvidiaCuda => "cuda",
            TranscriptionAccelerationPreference.Vulkan => "vulkan",
            _ => "cpu",
        };
        var requiresRestart = requestedRuntime != "cpu"
            && !string.Equals(_pinnedRuntimeBackend, requestedRuntime, StringComparison.OrdinalIgnoreCase);

        if (requiresRestart)
            return new TranscriptionAccelerationStatus(
                active,
                displayText,
                $"Process is pinned to {BackendDisplayName(_pinnedRuntimeBackend)}. Restart to switch to {BackendDisplayName(requestedRuntime)}.",
                true
            );

        return new TranscriptionAccelerationStatus(active, displayText);
    }

    // An explicit NVIDIA CUDA request that couldn't be honoured (no usable GPU, a failed
    // runtime download, missing CUDA libraries, or a GPU-context failure): the model still
    // loaded on CPU, so report CPU active and carry the reason for the UI. requiresRestart
    // is decided by the caller from the NATIVE pin — a [Cpu]-pinned process (provisioning
    // or library-load failure) genuinely needs a restart to reach CUDA, but a [Cuda]-pinned
    // process that merely fell back to CPU compute (GPU-context failure) can retry CUDA with
    // a reload, so it must NOT claim a restart is required (the whole point of M6).
    private static TranscriptionAccelerationStatus CreateGpuUnavailableStatus(
        string backend,
        string detail,
        bool requiresRestart
    ) =>
        new(
            TranscriptionAccelerationBackend.Cpu,
            "Using CPU",
            $"{BackendDisplayName(backend)} unavailable: {detail}",
            RequiresRestart: requiresRestart
        );

    private static string BackendDisplayName(string? backend) => backend switch
    {
        "cuda" => "NVIDIA CUDA",
        "vulkan" => "Vulkan",
        _ => "CPU",
    };

    // A killed app never reaches the download's own cleanup.
    private void DeleteAbandonedPartialFiles(string modelDirectory)
    {
        try
        {
            if (!Directory.Exists(modelDirectory))
                return;

            var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var path in Directory.EnumerateFiles(modelDirectory, "*.tmp", options))
                if (IsPartialFileName(Path.GetFileName(path)))
                    TryDeleteAbandonedPartialFile(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _host?.Log(PluginLogLevel.Warning, $"Could not look for abandoned model downloads: {ex.Message}");
        }
    }

    // <model file>.<id>.tmp, with the id as Guid.NewGuid() and the "N" format write it.
    [GeneratedRegex(@"^(.+)\.[0-9a-f]{12}4[0-9a-f]{3}[89ab][0-9a-f]{15}\.tmp\z")]
    private static partial Regex PartialFileNameRegex();

    private static bool IsPartialFileName(string name) =>
        PartialFileNameRegex().Match(name) is { Success: true } match
        && s_models.Any(model => model.FileName == match.Groups[1].Value);

    // Another running copy may be downloading. It locks its file, except for a moment before the first
    // write and before the final rename, so a file must also have been untouched for this long.
    private static readonly TimeSpan s_abandonedAfter = TimeSpan.FromDays(1);

    private static bool IsRecent(DateTime lastWriteUtc) => DateTime.UtcNow - lastWriteUtc < s_abandonedAfter;

    private void TryDeleteAbandonedPartialFile(string path)
    {
        try
        {
            // Checked before opening: the open itself could make another copy's new download fail.
            if (IsRecent(File.GetLastWriteTimeUtc(path)))
                return;

            // Fails while any process still downloads into the file.
            using var partial = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None);
            // A stalled download may have resumed and finished since the first check.
            if (IsRecent(File.GetLastWriteTimeUtc(partial.SafeFileHandle)))
                return;

            File.Delete(path);
            _host?.Log(PluginLogLevel.Info, $"Removed abandoned model download {Path.GetFileName(path)}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // In use or not deletable; the next start or download tries again.
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            //nada
        }
    }

    private sealed record ModelDefinition(
        string Id,
        string DisplayName,
        GgmlType Type,
        string FileName,
        string SizeDescription,
        // ReSharper disable once InconsistentNaming -- MB (megabyte) is the correct unit; the suggested Mb means megabit.
        long EstimatedSizeMB,
        int LanguageCount,
        bool IsRecommended,
        long ExpectedSizeBytes,
        string RemotePath,
        string Sha256
    );
}
