using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SherpaOnnx;
using TypeWhisper.Plugins.Shared.Cuda;
using TypeWhisper.Plugins.Shared.Net;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Plugin.SherpaOnnx;

public sealed partial class SherpaOnnxPlugin
    : ITranscriptionEnginePlugin,
        ITranscriptionLanguageSelectionCapabilities,
        IPluginLocalizationAware
{
    // csukuangfj's sherpa-onnx exports, pinned to a commit (main on 2026-10-10) and each file to its
    // size and SHA-256 (the LFS oids; tokens.txt, not in LFS, hashed from a download).
    private const string ParakeetRepo =
        "https://huggingface.co/csukuangfj/sherpa-onnx-nemo-parakeet-tdt-0.6b-v3-int8/resolve/2bda32ec70b097a55adaa07d9a7173915b43cc78";
    private const string CanaryRepo =
        "https://huggingface.co/csukuangfj/sherpa-onnx-nemo-canary-180m-flash-en-es-de-fr-int8/resolve/9077164e0d3dd1d5353743e89ceaa1d3a770838c";

    // Upstream TypeWhisper's export of moondream/parakeet-ultra (retrained parakeet-tdt-0.6b-v3)
    // with the sherpa-onnx v3 script, mirrored unchanged; it shares the TDT tokenizer. v2 quantizes
    // only the encoder's MatMuls and keeps its convolutions in float, which lowered upstream's FLEURS
    // word error rate from 14.9 % to 11.5 %; its decoder, joiner and tokens.txt are v1's.
    private const string ParakeetUltraRepo =
        "https://github.com/csmashe/typewhisper-linux/releases/download/model-parakeet-ultra-int8-v2";

    // Upstream TypeWhisper's int8 quantization of FluidVoice-Labs/fluid-speech-pro-onnx at commit fa588e9f
    // (a fine-tune of Parakeet v3 and Ultra; its encoder's convolutions stay in float), mirrored unchanged.
    private const string FluidSpeechProRepo =
        "https://github.com/csmashe/typewhisper-linux/releases/download/model-fluid-speech-pro-int8-v1";

    // Q8_0 GGUFs for the Vulkan path, pinned by size and SHA-256 like the ONNX files. The transcribe.cpp
    // project's conversion of nvidia/parakeet-tdt-0.6b-v3 at commit 90f08245, and upstream TypeWhisper's
    // conversion of the same Parakeet Ultra checkpoint as the ONNX export.
    private const string ParakeetGgufUrl =
        "https://huggingface.co/handy-computer/parakeet-tdt-0.6b-v3-gguf/resolve/90f082450fcbacdb54e5900c44ef697c9ea59622/parakeet-tdt-0.6b-v3-Q8_0.gguf";
    private const string ParakeetUltraGgufUrl =
        "https://github.com/TypeWhisper/typewhisper-win/releases/download/model-parakeet-ultra-gguf-v1/parakeet-ultra-Q8_0.gguf";

    // The sherpa-onnx author's per-file upload of the official 0.6B release archive, pinned to a
    // commit; each file's size and SHA-256 match that archive's contents.
    private const string Qwen06BRepo =
        "https://huggingface.co/csukuangfj2/sherpa-onnx-qwen3-asr-0.6B-int8-2026-03-25/resolve/68818b2313fe77bd06f6a7c5068ff3ef59d02b8a";

    // No official 1.7B build exists. This community export uses the 0.6B archive's converter;
    // upstream TypeWhisper ships the same revision and file hashes.
    private const string Qwen17BRepo =
        "https://huggingface.co/thieunv-asilla/sherpa-onnx-qwen3-asr-1.7B-int8/resolve/69eb686fd94a4a865bb5340a3d6ac0d7f1fec0d5";

    // Reson8's Rumble-2-Flash, a fine-tune of Qwen3-ASR 0.6B with a 14-layer decoder, exported by
    // upstream TypeWhisper with the 1.7B build's converter.
    private const string RumbleRepo =
        "https://huggingface.co/TypeWhisper/Rumble-2-Flash-sherpa-onnx-int8/resolve/a8128305e8e8c4aa5bf6fcd0a8454347ff80d6d1";

    internal const string Qwen06BModelId = "qwen3-asr-0.6b";
    internal const string Qwen17BModelId = "qwen3-asr-1.7b";
    internal const string RumbleModelId = "rumble-2-flash";

    private static readonly IReadOnlyList<string> s_canarySupportedLanguages =
    [
        "en",
        "de",
        "fr",
        "es",
    ];

    // Qwen3-ASR takes the language as its English name.
    private static readonly Dictionary<string, string> s_qwenLanguageNames = new(StringComparer.Ordinal)
    {
        ["zh"] = "Chinese",
        ["en"] = "English",
        ["yue"] = "Cantonese",
        ["ar"] = "Arabic",
        ["de"] = "German",
        ["fr"] = "French",
        ["es"] = "Spanish",
        ["pt"] = "Portuguese",
        ["id"] = "Indonesian",
        ["it"] = "Italian",
        ["ko"] = "Korean",
        ["ru"] = "Russian",
        ["th"] = "Thai",
        ["vi"] = "Vietnamese",
        ["ja"] = "Japanese",
        ["tr"] = "Turkish",
        ["hi"] = "Hindi",
        ["ms"] = "Malay",
        ["nl"] = "Dutch",
        ["sv"] = "Swedish",
        ["da"] = "Danish",
        ["fi"] = "Finnish",
        ["pl"] = "Polish",
        ["cs"] = "Czech",
        ["fil"] = "Filipino",
        ["fa"] = "Persian",
        ["el"] = "Greek",
        ["hu"] = "Hungarian",
        ["mk"] = "Macedonian",
        ["ro"] = "Romanian",
    };

    private static readonly IReadOnlyList<string> s_qwenSupportedLanguages = [.. s_qwenLanguageNames.Keys];

    // Every Qwen export shares one file layout.
    private static readonly string[] s_qwenFileNames =
    [
        "conv_frontend.onnx",
        "encoder.int8.onnx",
        "decoder.int8.onnx",
        "tokenizer/merges.txt",
        "tokenizer/vocab.json",
        "tokenizer/tokenizer_config.json",
    ];

    // Native-library parse diagnostics from org.k2fsa.sherpa.onnx 1.12.23. Match only
    // these artifact-specific signatures; generic InvalidOperationException failures
    // (CUDA/provider/runtime setup) must leave the downloaded model intact.
    private static readonly string[] s_invalidModelLoadMessageFragments =
    [
        "INVALID_PROTOBUF",
        "INVALID_GRAPH",
        "Failed to load model because protobuf parsing failed",
        "Protobuf parsing failed",
        "ModelProto does not have a graph",
        "model format error",
        "Missing opset in the model",
        "number of lines in tokens.txt",
        "tokens.txt does not include the blank token",
        "We expect that tokens.txt contains the symbol",
        "Error when reading tokens",
        "tokens.size()",
        " != output_size:",
    ];

    private static readonly IReadOnlyList<ModelDefinition> s_models =
    [
        new(
            "parakeet-ultra-0.6b",
            "Parakeet Ultra 0.6B",
            "~900 MB",
            900,
            25,
            true,
            false,
            true,
            [
                new ModelFileDefinition(
                    "encoder.int8.onnx",
                    $"{ParakeetUltraRepo}/encoder.int8.onnx",
                    879_747_336,
                    "04f2c974fddac63b39620d4c834d3a99c4270aec7d16725e9a4081a70b105bc9",
                    // v1's encoder was 652,282,332 bytes.
                    ReplacesOlderDownload: true
                ),
                new ModelFileDefinition(
                    "decoder.int8.onnx",
                    $"{ParakeetUltraRepo}/decoder.int8.onnx",
                    11_845_274,
                    "1fab98fe6c12aded87d2da66272cc9e148d0a0044ce3850a12fe56302ec4a922"
                ),
                new ModelFileDefinition(
                    "joiner.int8.onnx",
                    $"{ParakeetUltraRepo}/joiner.int8.onnx",
                    6_355_277,
                    "8a71aaccfdba3d451775507a889afd2257d2e754463fd81095a8c8f290f924c2"
                ),
                new ModelFileDefinition(
                    "tokens.txt",
                    $"{ParakeetUltraRepo}/tokens.txt",
                    93_939,
                    "d58544679ea4bc6ac563d1f545eb7d474bd6cfa467f0a6e2c1dc1c7d37e3c35d"
                ),
            ],
            GpuFile: new ModelFileDefinition(
                "parakeet-ultra-Q8_0.gguf",
                ParakeetUltraGgufUrl,
                739_508_704,
                "b8752062d51d5d24f6e1355a0b5973d9a47f0d9cd6db8c29385c191ff6f5dcd9"
            ),
            RecoverMissingSpeech: true
        ),
        // No GGUF of it exists, so it stays on sherpa-onnx.
        new(
            "fluid-speech-pro",
            "Fluid Speech Pro",
            "~900 MB",
            900,
            25,
            false,
            false,
            true,
            [
                new ModelFileDefinition(
                    "encoder.int8.onnx",
                    $"{FluidSpeechProRepo}/encoder.int8.onnx",
                    881_939_749,
                    "44a0312c54cc9b337ec72f78216df26720c107a9f14d41bd6062255fcde35a0a"
                ),
                new ModelFileDefinition(
                    "decoder.int8.onnx",
                    $"{FluidSpeechProRepo}/decoder.int8.onnx",
                    11_845_274,
                    "ce5cb0576d3c072d12188944a29737d7b81f329a29d1c9f636669e9b9d4672bf"
                ),
                new ModelFileDefinition(
                    "joiner.int8.onnx",
                    $"{FluidSpeechProRepo}/joiner.int8.onnx",
                    6_355_277,
                    "231442707e1850d53a7d66dea6a4b5264ae9f38d2468980cfe8ee8b7847097ab"
                ),
                new ModelFileDefinition(
                    "tokens.txt",
                    $"{FluidSpeechProRepo}/tokens.txt",
                    93_939,
                    "d58544679ea4bc6ac563d1f545eb7d474bd6cfa467f0a6e2c1dc1c7d37e3c35d"
                ),
            ]
        ),
        new(
            "parakeet-tdt-0.6b",
            "Parakeet TDT 0.6B",
            "~670 MB",
            670,
            25,
            false,
            false,
            true,
            [
                new ModelFileDefinition(
                    "encoder.int8.onnx",
                    $"{ParakeetRepo}/encoder.int8.onnx",
                    652_184_281,
                    "acfc2b4456377e15d04f0243af540b7fe7c992f8d898d751cf134c3a55fd2247"
                ),
                new ModelFileDefinition(
                    "decoder.int8.onnx",
                    $"{ParakeetRepo}/decoder.int8.onnx",
                    11_845_275,
                    "179e50c43d1a9de79c8a24149a2f9bac6eb5981823f2a2ed88d655b24248db4e"
                ),
                new ModelFileDefinition(
                    "joiner.int8.onnx",
                    $"{ParakeetRepo}/joiner.int8.onnx",
                    6_355_277,
                    "3164c13fc2821009440d20fcb5fdc78bff28b4db2f8d0f0b329101719c0948b3"
                ),
                new ModelFileDefinition(
                    "tokens.txt",
                    $"{ParakeetRepo}/tokens.txt",
                    93_939,
                    "d58544679ea4bc6ac563d1f545eb7d474bd6cfa467f0a6e2c1dc1c7d37e3c35d"
                ),
            ],
            GpuFile: new ModelFileDefinition(
                "parakeet-tdt-0.6b-v3-Q8_0.gguf",
                ParakeetGgufUrl,
                739_508_576,
                "5859f77944efcd8eafa23a6350731960b2b55b2203df51f319665c807d802cc7"
            ),
            RecoverMissingSpeech: true
        ),
        new(
            "canary-180m-flash",
            "Canary 180M Flash",
            "~198 MB",
            198,
            4,
            false,
            true,
            false,
            [
                new ModelFileDefinition(
                    "encoder.int8.onnx",
                    $"{CanaryRepo}/encoder.int8.onnx",
                    132_678_643,
                    "7a75b4e2a5857a6dcc0819503bbe3fad66943db4a3ccf21d3f27c633667d303f"
                ),
                new ModelFileDefinition(
                    "decoder.int8.onnx",
                    $"{CanaryRepo}/decoder.int8.onnx",
                    74_437_848,
                    "e41a2ab9c0c2fe81a1e8ade5a45fb02a74bc4db7d1f91b89a54a25e2cf79cba2"
                ),
                new ModelFileDefinition(
                    "tokens.txt",
                    $"{CanaryRepo}/tokens.txt",
                    53_555,
                    "2dae6fc7815f9640645e0c765522b278ee0cef49b482d91f6913e334628d3e77"
                ),
            ],
            SherpaModelFamily.Canary
        ),
        new(
            Qwen06BModelId,
            "Qwen3-ASR 0.6B",
            "~990 MB",
            987,
            s_qwenLanguageNames.Count,
            false,
            false,
            false,
            QwenFiles(
                Qwen06BRepo,
                (44_148_281, "d22dc4423e0940e49884e903d2ea2f7e5567c14fc1aed97e4e26d6b8f208ef9e"),
                (182_491_662, "60748d3e6744a57c9c91e1b17424a6c2990567e8adceb0783940c03ed98fa9d9"),
                (755_914_231, "4f6885be5959ae26af3089d38ee7972c5fafbeeb1cf8d5e76eab6d8b61ca5771"),
                (1_671_853, "8831e4f1a044471340f7c0a83d7bd71306a5b867e95fd870f74d0c5308a904d5"),
                (2_776_833, "ca10d7e9fb3ed18575dd1e277a2579c16d108e32f27439684afa0e10b1440910"),
                (12_487, "4942d005604266809309cabc9f4e9cb89ce855d59b14681fdc0e1cc62ea26c4c")
            ),
            SherpaModelFamily.Qwen3Asr
        ),
        new(
            Qwen17BModelId,
            "Qwen3-ASR 1.7B",
            "~2.4 GB",
            2404,
            s_qwenLanguageNames.Count,
            false,
            false,
            false,
            QwenFiles(
                Qwen17BRepo,
                (48_080_441, "3cb27a9fe94d95c938e476f2012b21aba2ec0bfceef33b0e58acd208946bafdd"),
                (314_222_162, "a5deedae034ece715de8ed204378d8c77f889af3a60c2566581135e84cced7cd"),
                (2_037_458_645, "c43c853fa6e97d08365cb8a5502b360b595cd43c00dc60e4d8ca7cc18cad460b"),
                (1_671_853, "8831e4f1a044471340f7c0a83d7bd71306a5b867e95fd870f74d0c5308a904d5"),
                (2_776_833, "ca10d7e9fb3ed18575dd1e277a2579c16d108e32f27439684afa0e10b1440910"),
                (12_487, "4942d005604266809309cabc9f4e9cb89ce855d59b14681fdc0e1cc62ea26c4c")
            ),
            SherpaModelFamily.Qwen3Asr,
            // Detecting the language itself, it transcribed some windows of English speech
            // as a single unrelated word ("instrument", "大量"); with the language given, none.
            RequiresExplicitLanguage: true
        ),
        new(
            RumbleModelId,
            "Rumble-2-Flash",
            "~660 MB",
            656,
            s_qwenLanguageNames.Count,
            false,
            false,
            false,
            QwenFiles(
                RumbleRepo,
                (44_148_280, "00c48c47db2937884636a3d99f23166390088e8c939ff7e9e803e69b8af4c0b5"),
                (182_491_662, "e6b4847992553dfa57bffda161b8c62d0af79c952c73269e6a2f6dc887f3e5dd"),
                (426_507_858, "e9be29023d0d52518e75cc4b77abbfc569564c7453ad1f546e50174c9a8b426c"),
                (1_075_910, "ca57770275b525f8766ed68bf4b2d1d66b85adc41b06d8b5686cc3ca2b808aa9"),
                (1_961_918, "c5e356c0638515539c196bca5da724fcf35a91fceaf1a2204c2a7193adc21059"),
                (13_585, "c812aa17410d17b1b8c12f499d5359d6d9bd7395729bc7a7e1742aaa21f2b7df")
            ),
            SherpaModelFamily.Qwen3Asr,
            WritesLanguageTag: true
        ),
    ];

    private static ModelFileDefinition[] QwenFiles(string repo, params (long Size, string Sha256)[] pins) =>
        [.. s_qwenFileNames.Zip(pins, (name, pin) => new ModelFileDefinition(name, $"{repo}/{name}", pin.Size, pin.Sha256))];

    private readonly Lock _sync = new();

    // The background replacement of the loaded model's older files, if one runs.
    private readonly Lock _replacementSync = new();
    private (CancellationTokenSource Source, Task Task)? _replacement;

    // Bumped on deactivation, so a load that finishes afterwards starts no replacement.
    private int _replacementGeneration;

    // Drives the model-file downloads and the on-demand CUDA runtime fetches (the
    // ~224 MB sherpa tarball plus CUDA wheels up to ~685 MB). HttpClient.Timeout bounds
    // the WHOLE request including the streamed body, so a short ceiling would cancel these
    // large fetches mid-stream; use a generous 2 h ceiling and rely on the per-call token
    // for cancellation. ConnectTimeout bounds a socket that never establishes, and
    // ResilientDownloader's idle watchdog bounds a half-open socket mid-body to seconds.
    private HttpClient _httpClient =
        new(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(30) })
        {
            Timeout = TimeSpan.FromHours(2),
        };
    private IReadOnlyList<ModelDefinition> _models = s_models;
    private IPluginHostServices? _host;
    private IPluginLocalization? _injectedLocalization;
    private OfflineRecognizer? _recognizer;
    private Func<string, string, OfflineRecognizer> _parakeetRecognizerFactory =
        CreateParakeetRecognizer;
    private Func<string, string, OfflineRecognizer> _qwenRecognizerFactory = CreateQwenRecognizer;
    private Func<string, string, string, string, OfflineRecognizer> _canaryRecognizerFactory =
        CreateCanaryRecognizer;
    private GpuRuntimes _gpuRuntimes = new(null, null, null, null);

    /// <summary>The installers for one asset directory; an operation uses the same ones throughout.</summary>
    private sealed record GpuRuntimes(
        string? AssetDirectory,
        CudaRuntimeProvisioner? Provisioner,
        SherpaCudaRuntimeInstaller? Installer,
        TranscribeCppRuntimeInstaller? VulkanInstaller
    );

    // Parakeet on the graphics card: transcribe.cpp runs the model's GGUF in place of the sherpa
    // recognizer. Exactly one of _recognizer and _gpuSession is set while a model is loaded.
    private IParakeetGpuSession? _gpuSession;
    private Func<string, string, IParakeetGpuSession>? _vulkanSessionFactory;
    private Func<string?>? _vulkanProbe;
    private string? _loadedModelId;
    private string? _loadedModelDir;
    private string _computeBackend = "cpu";

    // The WIRED ORT native runtime, pinned to whichever loads first in the process
    // ("cuda" once the CUDA ORT runtime is wired in, else "cpu"). It can't be
    // hot-swapped, so reaching CUDA from a CPU-only-wired runtime requires a restart.
    // Distinct from the recognizer's active provider (_computeBackend): a CUDA-wired
    // runtime can still run a CPU recognizer, and swapping between them needs no restart.
    private string? _loadedNativeProvider;

    // True once ConfigureCudaRuntime has wired the CUDA ORT runtime into the process (a
    // second libonnxruntime.so dlopen'd RTLD_GLOBAL + the import resolver redirected).
    // Lets a first-load CUDA-recognizer failure pin "cuda" (the runtime is CUDA-capable)
    // rather than "cpu", so a later CPU↔CUDA recognizer swap doesn't read as restart-required.
    private bool _cudaOrtRuntimeWired;

    // Why the host could not download the GPU files for the next load.
    private string? _accelerationDownloadFailure;

    private string _canarySrcLang = "en";
    private string _canaryTgtLang = "en";

    public string PluginId => "com.typewhisper.sherpa-onnx";
    public string PluginName => "Local Models (sherpa-onnx)";
    public string PluginVersion => PluginBuildInfo.Version;

    public string ProviderId => "sherpa-onnx";
    // English when no catalog is available (Loc.L would return the bare key).
    public string ProviderDisplayName => Loc is null ? "Local (sherpa-onnx)" : Loc.L("Provider.DisplayName");
    public bool IsConfigured => true;

    public void SetLocalization(IPluginLocalization localization) =>
        _injectedLocalization = localization;

    // The host's catalog once activated, else the one injected at load.
    private IPluginLocalization? Loc => _host?.Localization ?? _injectedLocalization;

    public string? SelectedModelId { get; private set; }

    public bool SupportsTranslation => SelectedModelId == "canary-180m-flash";
    public bool SupportsModelDownload => true;
    public LanguageSelectionSupport AutomaticDetectionSupport =>
        SelectedModelId == "canary-180m-flash" || SelectedModel?.RequiresExplicitLanguage == true
            ? LanguageSelectionSupport.Unsupported
            : LanguageSelectionSupport.Supported;
    public LanguageSelectionSupport ExplicitSelectionSupport =>
        SelectedModelId == "canary-180m-flash" || IsQwenSelected
            ? LanguageSelectionSupport.Supported
            : LanguageSelectionSupport.Unsupported;

    private ModelDefinition? SelectedModel => _models.FirstOrDefault(m => m.Id == SelectedModelId);

    private bool IsQwenSelected => SelectedModel?.Family == SherpaModelFamily.Qwen3Asr;

    public IReadOnlyList<TranscriptionAccelerationBackend> SupportedAccelerationBackends { get; } =
    [
        TranscriptionAccelerationBackend.Cpu,
        TranscriptionAccelerationBackend.NvidiaCuda,
        TranscriptionAccelerationBackend.Vulkan,
    ];

    // LoadModelAsync downloads + preloads the CUDA runtime on demand and falls back to
    // CPU itself, so the host need not require a system CUDA install for explicit CUDA.
    public bool ProvisionsCudaRuntimeOnDemand => true;

    // CUDA is ready only when BOTH the math libraries (system-or-cached) AND the
    // sherpa-onnx GPU native build are present. A partial state (e.g. math libs cached
    // but the GPU tarball not yet extracted) reports false so the host keeps offering
    // the download action. Pure file/cache inspection — no driver probe, no download.
    public bool IsCudaRuntimeProvisioned
    {
        get
        {
            try
            {
                var runtimes = CurrentGpuRuntimes();
                return runtimes.Provisioner?.IsProfileSatisfied(CudaRuntimeProfile.OnnxRuntimeCuda) == true
                    && runtimes.Installer?.IsInstalled == true;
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
            .Select(m => new PluginModelInfo(m.Id, m.DisplayName)
            {
                SizeDescription = m.SizeDescription,
                EstimatedSizeMB = m.EstimatedSizeMB,
                IsRecommended = m.IsRecommended,
                LanguageCount = m.LanguageCount,
                // The host then refuses a translate task before loading the model.
                SupportsTranslation = m.Family == SherpaModelFamily.Qwen3Asr ? false : null,
            })
            .ToList();

    public IReadOnlyList<string> SupportedLanguages =>
        SelectedModelId == "canary-180m-flash" ? s_canarySupportedLanguages
        : IsQwenSelected ? s_qwenSupportedLanguages
        : [];

    public Task ActivateAsync(IPluginHostServices host)
    {
        _host = host;

        // Lazily provisioned on demand; fakes that tests injected before are kept.
        ResolveGpuRuntimes(host);

        // Register the import resolver now; until CUDA is configured it defers to
        // the default loader, which picks up the CPU runtime from the managed nuget.
        SherpaOnnxNativeRuntime.RegisterResolver();

        MigrateModelFiles();
        return Task.CompletedTask;
    }

    private GpuRuntimes CurrentGpuRuntimes() => _host is null ? _gpuRuntimes : ResolveGpuRuntimes(_host);

    // The model storage can move while the plugin is active.
    private GpuRuntimes ResolveGpuRuntimes(IPluginHostServices host)
    {
        var assetDirectory = host.PluginAssetDirectory;
        var current = _gpuRuntimes;
        if (current.AssetDirectory == assetDirectory)
            return current;

        var injected = current.AssetDirectory is null ? current : null;
        return _gpuRuntimes = new GpuRuntimes(
            assetDirectory,
            injected?.Provisioner
                ?? new CudaRuntimeProvisioner(
                    CudaRuntimeProvisioner.CacheRootForPluginAssetDirectory(assetDirectory),
                    _httpClient,
                    msg => host.Log(PluginLogLevel.Info, msg),
                    // Resolved per call, not captured: the provisioner outlives a disable/re-enable
                    // cycle, and the first activation's process scope is retired by then.
                    () => _host?.Processes
                          ?? throw new NotSupportedException(
                              "The plugin host does not provide process supervision."
                          )
                ),
            injected?.Installer
                ?? new SherpaCudaRuntimeInstaller(
                    assetDirectory,
                    _httpClient,
                    msg => host.Log(PluginLogLevel.Info, msg)
                ),
            injected?.VulkanInstaller
                ?? new TranscribeCppRuntimeInstaller(
                    assetDirectory,
                    _httpClient,
                    msg => host.Log(PluginLogLevel.Info, msg)
                )
        );
    }

    public async Task DeactivateAsync()
    {
        lock (_replacementSync)
            _replacementGeneration++;
        await StopReplacingOlderDownloads().ConfigureAwait(false);
        UnloadRecognizer();
    }

    public void SelectModel(string modelId)
    {
        _ = GetModelDefinition(modelId);
        SelectedModelId = modelId;
    }

    public Task ConfigureComputeBackendAsync(string backend)
    {
        var normalized = backend.ToLowerInvariant() is "cuda" or "vulkan" ? backend.ToLowerInvariant() : "cpu";

        // Serialize backend switches with model load/unload: without the lock,
        // a LoadModelAsync running on another thread could observe the old
        // backend, pass its check, and then load against a recognizer that's
        // been unloaded mid-flight.
        lock (_sync)
        {
            if (_computeBackend == normalized)
                return Task.CompletedTask;

            // Reason about the WIRED native runtime (_loadedNativeProvider), not the
            // recognizer's active provider. A CUDA-wired runtime accepts CPU↔CUDA
            // recognizer swaps with no restart; only a CPU-only-wired runtime needs a
            // restart to reach CUDA. Refuse just that one case so it surfaces as
            // restart-required via the acceleration status (and a reload can't silently
            // rebuild on a backend the runtime can't provide).
            if (
                string.Equals(_loadedNativeProvider, "cpu", StringComparison.Ordinal)
                && string.Equals(normalized, "cuda", StringComparison.Ordinal)
            )
                return Task.CompletedTask;

            _computeBackend = normalized;
            // Drop the active recognizer so the next load rebuilds on the new backend.
            UnloadRecognizerUnsafe();
        }

        return Task.CompletedTask;
    }

    public void SetAccelerationPreference(TranscriptionAccelerationPreference preference)
    {
        AccelerationPreference = preference;

        var desired = preference switch
        {
            TranscriptionAccelerationPreference.NvidiaCuda => "cuda",
            TranscriptionAccelerationPreference.Vulkan => "vulkan",
            _ => "cpu",
        };

        // ConfigureComputeBackendAsync completes synchronously for SherpaOnnx (no
        // awaits in the body) and refuses to switch once the native provider is
        // pinned. Derive the status from the saved preference so a pinned mismatch
        // reads as restart-required and survives a subsequent reload (which would
        // otherwise overwrite it). The CUDA runtime is provisioned lazily on the
        // next LoadModelAsync.
        _ = ConfigureComputeBackendAsync(desired);
        AccelerationStatus = _loadedNativeProvider is null
            ? CreatePendingAccelerationStatus(preference)
            // Pass the EFFECTIVE provider (_computeBackend) for the "active backend"; the
            // restart flag is derived from the wired runtime inside the helper.
            : CreateLoadedStatusForModel(
                _models.FirstOrDefault(model => model.Id == _loadedModelId),
                _computeBackend,
                preference
            );
    }

    public bool IsModelDownloaded(string modelId)
    {
        var model = GetModelDefinition(modelId);
        var dir = GetModelDirectory(modelId);
        return model.Files.All(f => File.Exists(Path.Join(dir, f.FileName)));
    }

    public async Task DeleteModelAsync(string modelId, CancellationToken ct)
    {
        _ = GetModelDefinition(modelId);
        var dir = GetModelDirectory(modelId);
        // It would recreate the file being deleted.
        await StopReplacingOlderDownloads().ConfigureAwait(false);

        lock (_sync)
        {
            if (_loadedModelId == modelId)
                UnloadRecognizerUnsafe();

            if (SelectedModelId == modelId)
                SelectedModelId = null;
        }

        if (Directory.Exists(dir))
            Directory.Delete(dir, recursive: true);
    }

    public async Task DownloadModelAsync(
        string modelId,
        IProgress<double>? progress,
        CancellationToken ct
    )
    {
        var model = GetModelDefinition(modelId);
        var dir = GetModelDirectory(modelId);
        Directory.CreateDirectory(dir);

        // Another app or CLI process would append to the same resumable partials.
        await using var lease = await InterProcessFileLock
            .AcquireAsync(Path.Join(Path.GetDirectoryName(dir), $".{modelId}.download.lock"), ct)
            .ConfigureAwait(false);
        PrepareDownloadPartials(model, dir);

        var totalBytes = model.Files.Sum(f => f.SizeBytes);
        long cumulativeBytesRead = 0;
        // Single throttle across all files (MinValue so the first report always fires).
        var lastReport = DateTime.MinValue;

        // Checked before any request; each file re-checks its declared remainder.
        var spaceDescription = $"the {model.DisplayName} model";
        var missingBytes = model.Files
            .Where(f => NeedsDownload(Path.Join(dir, f.FileName), f))
            .Sum(f => RemainingBytes(f, Path.Join(dir, f.FileName)));
        DownloadSpace.EnsureAvailable(dir, missingBytes, spaceDescription, SpaceProbe);

        try
        {
            foreach (var file in model.Files)
            {
                var filePath = Path.Join(dir, file.FileName);
                if (!NeedsDownload(filePath, file))
                {
                    // Kept whichever version downloaded it; the load still checks its structure.
                    cumulativeBytesRead += new FileInfo(filePath).Length;
                    continue;
                }

                missingBytes -= RemainingBytes(file, filePath);
                // Qwen keeps its tokenizer in a subdirectory.
                Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);

                long fileOnDisk = 0;
                await ResilientDownloader.DownloadToFileAsync(
                    _httpClient,
                    file.DownloadUrl,
                    filePath,
                    approxTotalBytes: file.SizeBytes,
                    idleTimeout: TimeSpan.FromSeconds(60),
                    allowResume: true,
                    onBytesOnDisk: onDisk =>
                    {
                        fileOnDisk = onDisk;
                        var now = DateTime.UtcNow;
                        // ReSharper disable once InvertIf -- subjective nesting-style suggestion; kept as-is.
                        if ((now - lastReport).TotalMilliseconds > 250 && totalBytes > 0)
                        {
                            progress?.Report(
                                Math.Min(1.0, (double)(cumulativeBytesRead + onDisk) / totalBytes)
                            );
                            lastReport = now;
                        }
                    },
                    verifyComplete: path =>
                    {
                        VerifyPinnedFile(path, file);
                        VerifyModelArtifact(path, file.FileName, model.RequiresBlankToken);
                    },
                    ct,
                    // Leave room for the files after this one as well.
                    new DownloadSpaceRequirement(spaceDescription, missingBytes, SpaceProbe),
                    resumePath: DownloadPartialPath(filePath, file)
                );

                cumulativeBytesRead += fileOnDisk;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // A dropped connection keeps its partials to resume; a user who cancels gets the
            // space back, since the app offers no delete until a model is complete.
            foreach (var file in model.Files)
                TryDeleteFile(DownloadPartialPath(Path.Join(dir, file.FileName), file));
            throw;
        }

        progress?.Report(1.0);
    }

    private static bool NeedsDownload(string path, ModelFileDefinition file) =>
        !File.Exists(path) || IsOlderDownload(path, file);

    // Every file at its final name matched the pin of the version that downloaded it, so a size
    // other than the current pin's marks an earlier version, with no need to hash it.
    private static bool IsOlderDownload(string path, ModelFileDefinition file) =>
        file.ReplacesOlderDownload && new FileInfo(path) is { Exists: true } info && info.Length != file.SizeBytes;

    // The older file keeps working until its replacement is verified and moved over it, so this runs
    // after a load instead of making the user wait for it. A failure is retried on the next load.
    private void StartReplacingOlderDownloads(ModelDefinition model, string dir, int generation)
    {
        if (!model.Files.Any(f => IsOlderDownload(Path.Join(dir, f.FileName), f)))
            return;

        var source = new CancellationTokenSource();
        lock (_replacementSync)
        {
            if (_replacement is not null || generation != _replacementGeneration)
            {
                source.Dispose();
                return;
            }

            // Not started with its own token: a task cancelled before it runs would skip the cleanup
            // below and throw at the awaits in StopReplacingOlderDownloads' callers.
            _replacement = (source, Task.Run(async () =>
            {
                try
                {
                    await ReplaceOlderDownloadsAsync(model, dir, source.Token).ConfigureAwait(false);
                }
                finally
                {
                    lock (_replacementSync)
                    {
                        if (_replacement?.Source == source)
                            _replacement = null;
                    }

                    source.Dispose();
                }
            }, CancellationToken.None));
        }
    }

    private Task StopReplacingOlderDownloads()
    {
        (CancellationTokenSource Source, Task Task)? running;
        lock (_replacementSync)
        {
            running = _replacement;
            _replacement = null;
        }

        if (running is not var (source, task))
            return Task.CompletedTask;

        try
        {
            source.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // It finished first.
        }

        return task;
    }

    private async Task ReplaceOlderDownloadsAsync(ModelDefinition model, string dir, CancellationToken ct)
    {
        try
        {
            await using var lease = await InterProcessFileLock
                .AcquireAsync(Path.Join(Path.GetDirectoryName(dir), $".{model.Id}.download.lock"), ct)
                .ConfigureAwait(false);
            foreach (var file in model.Files)
            {
                var path = Path.Join(dir, file.FileName);
                // Another process may have replaced it while this waited for the lock.
                if (!IsOlderDownload(path, file))
                    continue;

                _host?.Log(
                    PluginLogLevel.Info,
                    $"sherpa-onnx: downloading the newer {file.FileName} of {model.DisplayName} in the background"
                );
                await ResilientDownloader.DownloadToFileAsync(
                    _httpClient,
                    file.DownloadUrl,
                    path,
                    approxTotalBytes: file.SizeBytes,
                    idleTimeout: TimeSpan.FromSeconds(60),
                    allowResume: true,
                    onBytesOnDisk: null,
                    verifyComplete: downloaded =>
                    {
                        VerifyPinnedFile(downloaded, file);
                        VerifyModelArtifact(downloaded, file.FileName, model.RequiresBlankToken);
                    },
                    ct,
                    new DownloadSpaceRequirement($"the newer {file.FileName} of {model.DisplayName}", 0, SpaceProbe)
                ).ConfigureAwait(false);
                _host?.Log(
                    PluginLogLevel.Info,
                    $"sherpa-onnx: replaced {file.FileName} of {model.DisplayName}; the next load uses it"
                );
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The partial stays for the next load to resume.
        }
        catch (Exception ex)
        {
            _host?.Log(
                PluginLogLevel.Warning,
                $"sherpa-onnx: keeping the older {model.DisplayName} files until the next load ({ex.Message})"
            );
        }
    }

    private static long RemainingBytes(ModelFileDefinition file, string filePath)
    {
        var partial = new FileInfo(DownloadPartialPath(filePath, file));
        return Math.Max(0, file.SizeBytes - (partial.Exists ? partial.Length : 0));
    }

    private const string PinPrefix = "sha256-";

    private static bool IsUltraEncoder(string filePath) =>
        Path.GetFileName(filePath) == "encoder.int8.onnx"
        && Path.GetFileName(Path.GetDirectoryName(filePath)) == "parakeet-ultra-0.6b";

    internal static string DownloadPartialPath(string filePath, ModelFileDefinition file) =>
        IsUltraEncoder(filePath) ? $"{filePath}.{PinPrefix}{file.Sha256}.partial" : filePath + ".partial";

    // Under the model lock, before counting any partial toward available space.
    private static void PrepareDownloadPartials(ModelDefinition model, string dir)
    {
        foreach (var file in model.Files)
        {
            var filePath = Path.Join(dir, file.FileName);
            var fileDir = Path.GetDirectoryName(filePath)!;
            if (!Directory.Exists(fileDir))
                continue;
            var ultraEncoder = IsUltraEncoder(filePath);
            var current = DownloadPartialPath(filePath, file);
            if (ultraEncoder)
            {
                // Only v1 used the unmarked encoder name. Keep its progress on the same pin.
                const string v1 = "b42621d3c0f40fe0236a629fd6c3fad13575e5f9d22ed1a5addba14091931211";
                var legacy = new FileInfo(filePath + ".partial");
                if (new FileInfo(current).LinkTarget is not null)
                    File.Delete(current);
                if (legacy is { Exists: true, LinkTarget: null } && file.Sha256 == v1 && !File.Exists(current))
                    File.Move(legacy.FullName, current);
                else
                    TryDeleteFile(legacy.FullName);
            }

            var name = Path.GetFileName(file.FileName);
            foreach (var path in Directory.EnumerateFiles(fileDir, name + ".*.partial"))
            {
                // Older non-resumable downloads used <file>.<guid>.partial.
                var tag = Path.GetFileName(path)[(name.Length + 1)..^".partial".Length];
                if (Guid.TryParseExact(tag, "N", out _)
                    || (ultraEncoder && path != current && tag.StartsWith(PinPrefix, StringComparison.Ordinal)
                        && tag.Length == PinPrefix.Length + 64 && tag[PinPrefix.Length..].All(char.IsAsciiHexDigitLower)))
                    TryDeleteFile(path);
            }
        }
    }

    // A file that cannot be deleted now is retried on the next download.
    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void VerifyPinnedFile(string path, ModelFileDefinition file)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length != file.SizeBytes)
            throw new InvalidDataException(
                $"The downloaded {file.FileName} is {stream.Length} bytes; expected {file.SizeBytes}."
            );
        var actual = Convert.ToHexStringLower(SHA256.HashData(stream));
        if (!string.Equals(actual, file.Sha256, StringComparison.Ordinal))
            throw new InvalidDataException(
                $"The downloaded {file.FileName} does not match its pinned SHA-256."
            );
    }

    public Task LoadModelAsync(string modelId, CancellationToken ct) =>
        LoadModelAsync(modelId, null, ct);

    public async Task LoadModelAsync(string modelId, IProgress<double>? progress, CancellationToken ct)
    {
        var model = GetModelDefinition(modelId);
        var dir = GetModelDirectory(modelId);
        int generation;
        lock (_replacementSync)
            generation = _replacementGeneration;
        // It holds the model's download lock, which the Vulkan download below may need.
        await StopReplacingOlderDownloads().ConfigureAwait(false);

        if (!model.Files.All(f => File.Exists(Path.Join(dir, f.FileName))))
            throw new FileNotFoundException($"Model files not found for: {modelId}");

        string desiredProvider;
        lock (_sync)
            desiredProvider = _computeBackend;

        // Set if a CUDA attempt fails and we fall back to CPU, so the final status
        // can explain why. We can't tell whether the user's saved setting was Auto
        // (the host resolves it before calling us and never passes Auto), so rather
        // than hard-fail an explicit CUDA request we always fall back to a working
        // CPU load and surface the reason in the acceleration status.
        string? cudaUnavailableDetail = null;

        // Provision + wire the GPU runtime before touching the recognizer. Done
        // outside the lock because it may download hundreds of MB on first use.
        if (string.Equals(desiredProvider, "cuda", StringComparison.Ordinal))
        {
            try
            {
                ThrowIfAccelerationDownloadFailed();
                await EnsureCudaRuntimeReadyAsync(progress, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _host?.Log(
                    PluginLogLevel.Warning,
                    $"sherpa-onnx CUDA runtime unavailable ({ex.Message}); falling back to CPU."
                        + (_gpuRuntimes.Provisioner is { } provisioner
                            ? $" Shared CUDA runtime cache: {provisioner.CacheDirectory}."
                            : "")
                );
                cudaUnavailableDetail = ex.Message;
                desiredProvider = "cpu";
                lock (_sync)
                    _computeBackend = "cpu";
            }
        }

        // Parakeet's GGUF and the transcribe.cpp runtime download on the first Vulkan load, outside the
        // lock like the CUDA runtime. Models without a GGUF run on sherpa-onnx's CPU path instead.
        string? vulkanUnavailableDetail = null;
        var vulkanNeedsRestart = false;
        if (string.Equals(desiredProvider, "vulkan", StringComparison.Ordinal) && model.GpuFile is { } gpuFile)
        {
            try
            {
                ThrowIfAccelerationDownloadFailed();
                await EnsureVulkanFilesAsync(model, gpuFile, dir, progress, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _host?.Log(
                    PluginLogLevel.Warning,
                    $"sherpa-onnx Vulkan files unavailable ({ex.Message}); falling back to CPU."
                );
                // Only this load falls back: the worker keeps its preference, so the next load retries.
                vulkanUnavailableDetail = ex.Message;
            }
        }

        try
        {
            await Task.Run(
                () =>
                {
                    lock (_sync)
                    {
                        // Provisioning can take minutes; the backend may have been
                        // switched out from under us in that window. Abort the stale
                        // load rather than pinning the process to a runtime the user
                        // no longer wants (and possibly after downloading it for nothing).
                        if (!string.Equals(_computeBackend, desiredProvider, StringComparison.Ordinal))
                            throw new InvalidOperationException(
                                "Compute backend changed during model load; reload to apply the new backend."
                            );

                        // Revalidate cached/pre-fix artifacts before the native loader
                        // (guarantees below, at VerifyModelArtifact).
                        UnloadRecognizerUnsafe();
                        VerifyModelArtifacts(model, dir);

                        // Qwen stays on the CPU even when CUDA is wired: on an RTX 3090 it ran no
                        // faster there.
                        var activeProvider = model.Family == SherpaModelFamily.Qwen3Asr ? "cpu" : desiredProvider;
                        if (string.Equals(activeProvider, "vulkan", StringComparison.Ordinal))
                        {
                            if (vulkanUnavailableDetail is null && model.GpuFile is { } file)
                            {
                                IParakeetGpuSession? opened = null;
                                try
                                {
                                    opened = OpenGpuSession(file, dir);
                                }
                                catch (Exception ex)
                                {
                                    _host?.Log(
                                        PluginLogLevel.Warning,
                                        $"sherpa-onnx Vulkan load failed ({ex.Message}); falling back to CPU."
                                    );
                                    vulkanUnavailableDetail = ex.Message;
                                    vulkanNeedsRestart = ex is TranscribeCppNoVulkanDeviceException;
                                }

                                // Opening can take seconds; a load cancelled meanwhile publishes nothing.
                                if (ct.IsCancellationRequested)
                                {
                                    opened?.Dispose();
                                    ct.ThrowIfCancellationRequested();
                                }

                                _gpuSession = opened;
                            }

                            if (_gpuSession is null)
                                activeProvider = "cpu";
                        }

                        if (_gpuSession is null)
                        {
                            try
                            {
                                _recognizer = CreateRecognizer(model, dir, activeProvider);
                            }
                            catch (Exception ex)
                                when (string.Equals(activeProvider, "cuda", StringComparison.Ordinal))
                            {
                                // Recreate with the CPU execution provider. The GPU ONNX
                                // Runtime is already wired in by ConfigureCudaRuntime and runs
                                // the CPU provider correctly, so this yields working CPU
                                // transcription rather than failing the load outright.
                                _host?.Log(
                                    PluginLogLevel.Warning,
                                    $"sherpa-onnx CUDA recognizer creation failed ({ex.Message}); falling back to CPU."
                                );
                                cudaUnavailableDetail = ex.Message;
                                activeProvider = "cpu";
                                _computeBackend = "cpu";
                                _recognizer = CreateRecognizer(model, dir, activeProvider);
                            }

                            // First successful load pins the native runtime for the process.
                            // Record the WIRED runtime (CUDA-capable vs CPU-only), not the
                            // recognizer's active provider: a CUDA-wired runtime whose recognizer
                            // fell back to CPU is still CUDA-capable, so it pins "cuda" and a later
                            // CPU↔CUDA swap needs no restart. transcribe.cpp loads no ONNX Runtime.
                            _loadedNativeProvider ??= _cudaOrtRuntimeWired ? "cuda" : activeProvider;
                        }

                        _loadedModelId = modelId;
                        _loadedModelDir = dir;
                        SelectedModelId = modelId;
                        _canarySrcLang = "en";
                        _canaryTgtLang = "en";
                        // Restart is required only if the wired runtime is CPU-only (a
                        // provisioning failure). A CUDA-wired runtime whose recognizer fell back
                        // to CPU pins "cuda" above, so CUDA is reachable again by a reload — no
                        // restart (matches CreateLoadedAccelerationStatus / the swap logic).
                        AccelerationStatus = vulkanUnavailableDetail is not null
                            ? CreateVulkanUnavailableStatus(vulkanUnavailableDetail, vulkanNeedsRestart)
                            : cudaUnavailableDetail is null
                            ? CreateLoadedStatusForModel(model, activeProvider, AccelerationPreference)
                            : CreateCudaUnavailableStatus(
                                cudaUnavailableDetail,
                                requiresRestart: string.Equals(
                                    _loadedNativeProvider,
                                    "cpu",
                                    StringComparison.Ordinal
                                )
                            );

                        Debug.WriteLine(
                            $"[SherpaOnnx] Model {modelId} loaded from {dir} ({activeProvider})"
                        );
                    }
                },
                ct
            )
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (IsArtifactInvalidLoadFailure(ex))
        {
            DeleteInvalidModelArtifacts(model, dir, ex);
            throw;
        }

        StartReplacingOlderDownloads(model, dir, generation);
    }

    public bool NeedsAccelerationDownload(string modelId, TranscriptionAccelerationPreference preference) =>
        RuntimeInformation.ProcessArchitecture == Architecture.X64
        && preference switch
        {
            TranscriptionAccelerationPreference.NvidiaCuda => !IsCudaRuntimeProvisioned,
            // Models without a GGUF run on the CPU, so they need nothing for Vulkan.
            TranscriptionAccelerationPreference.Vulkan =>
                GetModelDefinition(modelId).GpuFile is { } gpuFile
                && (CurrentGpuRuntimes().VulkanInstaller?.IsInstalled != true
                    || !IsGpuFileComplete(Path.Join(GetModelDirectory(modelId), gpuFile.FileName), gpuFile)),
            _ => false,
        };

    public Task DownloadAccelerationFilesAsync(
        string modelId,
        TranscriptionAccelerationPreference preference,
        IProgress<double>? progress,
        CancellationToken ct
    )
    {
        var model = GetModelDefinition(modelId);
        return preference switch
        {
            TranscriptionAccelerationPreference.NvidiaCuda => EnsureCudaRuntimeReadyAsync(progress, ct),
            TranscriptionAccelerationPreference.Vulkan when model.GpuFile is { } gpuFile =>
                EnsureVulkanFilesAsync(model, gpuFile, GetModelDirectory(modelId), progress, ct),
            _ => Task.CompletedTask,
        };
    }

    public void SetAccelerationDownloadFailure(string? reason) => _accelerationDownloadFailure = reason;

    private void ThrowIfAccelerationDownloadFailed()
    {
        if (_accelerationDownloadFailure is { } reason)
            throw new InvalidOperationException(reason);
    }

    public async Task EnsureCudaRuntimeReadyAsync(IProgress<double>? progress, CancellationToken ct)
    {
        EnsureCudaPlatformSupported();
        var runtimes = CurrentGpuRuntimes();

        var provisioner =
            runtimes.Provisioner
            ?? throw new InvalidOperationException("CUDA provisioner is not initialized.");
        var installer =
            runtimes.Installer
            ?? throw new InvalidOperationException("CUDA runtime installer is not initialized.");

        // The two download stages map to a single monotonic 0→1 bar for the host: the
        // math libs (cuDNN alone is ~1.7 GB unpacked) are the bulk, so weight them 60%
        // and the sherpa GPU build 40%. With the libraries already there, the GPU build is
        // the whole download.
        var librariesShare = await Task
            .Run(() => provisioner.IsProfileSatisfied(CudaRuntimeProfile.OnnxRuntimeCuda), ct)
            .ConfigureAwait(false)
            ? 0.0
            : 0.6;
        // Preload the CUDA math libraries (cudart/cublas/cufft/curand/nvrtc/cuDNN),
        // downloading any the host doesn't already provide.
        await provisioner
            .EnsureReadyAsync(
                CudaRuntimeProfile.OnnxRuntimeCuda,
                ProvisionProgress("CUDA libraries", progress, 0.0, librariesShare),
                ct
            )
            .ConfigureAwait(false);

        // Download + extract the sherpa-onnx GPU native build.
        await installer
            .EnsureInstalledAsync(
                ProvisionProgress("sherpa-onnx GPU runtime", progress, librariesShare, 1.0),
                ct
            )
            .ConfigureAwait(false);

        // Route the managed bindings to the GPU dir and preload its ORT deps — but only
        // while it is still safe to do so. ConfigureCudaRuntime dlopens a second
        // libonnxruntime.so RTLD_GLOBAL and redirects the import resolver, which must
        // happen "before the first recognizer is created" (see SherpaOnnxNativeRuntime).
        // Don't wire the GPU ORT into a process that no longer wants CUDA — it would leave
        // a mixed CPU/GPU native state until restart. Two cases this guards against:
        //   1. A recognizer already pinned the process to CPU (the host's "download CUDA
        //      runtime" button, clicked while running on CPU).
        //   2. The user switched to CPU during the (slow) download, so the desired backend
        //      (_computeBackend) is no longer "cuda" — the LoadModelAsync re-check would
        //      abort the load anyway. Revalidate _computeBackend HERE, under _sync, right
        //      before wiring, since the check happens after a long unlocked download.
        // In both cases the files are now on disk and the host's restart prompt lets a fresh
        // process wire the GPU runtime cleanly. _cudaOrtRuntimeWired is set only after this
        // revalidation passes and ConfigureCudaRuntime actually wires the runtime.
        bool canWireIntoProcess;
        lock (_sync)
            canWireIntoProcess =
                (_loadedNativeProvider is null
                    || string.Equals(_loadedNativeProvider, "cuda", StringComparison.Ordinal))
                && string.Equals(_computeBackend, "cuda", StringComparison.Ordinal);

        if (canWireIntoProcess)
        {
            SherpaOnnxNativeRuntime.ConfigureCudaRuntime(installer.RuntimeDirectory);
            // The CUDA ORT runtime is now wired into the process. Record it so a later
            // recognizer that falls back to CPU still pins "cuda" (the runtime stays
            // CUDA-capable) and a CPU↔CUDA swap isn't misreported as restart-required.
            lock (_sync)
                _cudaOrtRuntimeWired = true;
        }
    }

    public async Task ClearCudaRuntimeAsync(CancellationToken ct)
    {
        // Defensive: drop any live recognizer so its native handles aren't needlessly
        // held while we delete the cache. (On Linux the .so files can be unlinked even
        // while mapped, so a restart is still required for the fresh re-download to take
        // effect — but releasing the recognizer first keeps the on-disk state clean.)
        // UnloadRecognizer does NOT touch _selectedModelId, so cache repair leaves the
        // user's model selection intact.
        UnloadRecognizer();
        var runtimes = CurrentGpuRuntimes();

        // Clear BOTH the sherpa-onnx GPU build and the shared CUDA math-library cache,
        // even if the first delete fails — the actually-corrupt one might be the shared
        // set (the latter is shared with whisper.cpp; deleting it again from that plugin
        // is an idempotent no-op). Aggregate non-cancel faults and throw once both
        // attempts have run; propagate cancellation immediately.
        var failures = new List<string>();

        try
        {
            if (runtimes.Installer is not null)
                await runtimes.Installer.ClearCacheAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            failures.Add($"sherpa-onnx GPU runtime: {ex.Message}");
        }

        try
        {
            if (runtimes.Provisioner is not null)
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
                "Failed to clear sherpa-onnx CUDA runtime cache: " + string.Join("; ", failures)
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

    // The runtime is a small share of the bar; the 740 MB GGUF is the rest. Reports are forwarded on the
    // download's own thread, so none can arrive after the final 1.0 and flip the host back to downloading.
    private async Task EnsureVulkanFilesAsync(
        ModelDefinition model,
        ModelFileDefinition gpuFile,
        string dir,
        IProgress<double>? progress,
        CancellationToken ct
    )
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("Vulkan acceleration for Parakeet is only available on Linux x64.");
        // The probe loads every Vulkan driver; it is needed only before the first start. Running it
        // first keeps a machine without a usable driver from downloading 760 MB it cannot run.
        var unavailable = _vulkanProbe is { } probe ? probe()
            : TranscribeCppRuntime.IsInitialized ? null
            : VulkanAvailability.GetUnavailableReason();
        if (unavailable is not null)
            throw new InvalidOperationException(unavailable);
        var installer =
            CurrentGpuRuntimes().VulkanInstaller
            ?? throw new InvalidOperationException("The transcribe.cpp runtime installer is not initialized.");
        var runtimeShare =
            (double)TranscribeCppRuntimeInstaller.AssetSize
            / (TranscribeCppRuntimeInstaller.AssetSize + gpuFile.SizeBytes);
        await installer
            .EnsureInstalledAsync(new ScaledProgress(progress, 0.0, runtimeShare), ct)
            .ConfigureAwait(false);

        var path = Path.Join(dir, gpuFile.FileName);
        if (!await MatchesGpuPinAsync(path, gpuFile, ct).ConfigureAwait(false))
        {
            // The same lock as the model's ONNX download, which may share this directory.
            await using var lease = await InterProcessFileLock
                .AcquireAsync(Path.Join(Path.GetDirectoryName(dir), $".{model.Id}.download.lock"), ct)
                .ConfigureAwait(false);
            // Another process may have repaired the file while we waited.
            if (!await MatchesGpuPinAsync(path, gpuFile, ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                TryDeleteFile(path);
                _host?.Log(PluginLogLevel.Info, $"sherpa-onnx: downloading the {model.DisplayName} GPU model");
                IProgress<double> forward = new ScaledProgress(progress, runtimeShare, 1.0);
                var lastReport = DateTime.MinValue;
                await ResilientDownloader.DownloadToFileAsync(
                    _httpClient,
                    gpuFile.DownloadUrl,
                    path,
                    approxTotalBytes: gpuFile.SizeBytes,
                    idleTimeout: TimeSpan.FromSeconds(60),
                    allowResume: true,
                    onBytesOnDisk: onDisk =>
                    {
                        var now = DateTime.UtcNow;
                        if ((now - lastReport).TotalMilliseconds <= 250)
                            return;
                        forward.Report(Math.Min(1.0, (double)onDisk / gpuFile.SizeBytes));
                        lastReport = now;
                    },
                    verifyComplete: downloaded =>
                    {
                        VerifyPinnedFile(downloaded, gpuFile);
                        VerifyGgufHeader(downloaded);
                    },
                    ct,
                    new DownloadSpaceRequirement($"the {model.DisplayName} GPU model", 0, SpaceProbe)
                ).ConfigureAwait(false);
            }
        }

        progress?.Report(1.0);
    }

    private sealed class ScaledProgress(IProgress<double>? forward, double start, double end) : IProgress<double>
    {
        public void Report(double value) => forward?.Report(start + Math.Clamp(value, 0, 1) * (end - start));
    }

    // A damaged tensor can still have the expected size, header and timestamp and
    // open successfully. Check the pin on Vulkan load, never in the model list.
    private static async Task<bool> MatchesGpuPinAsync(string path, ModelFileDefinition file, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsGpuFileComplete(path, file))
            return false;

        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var digest = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
            return string.Equals(Convert.ToHexStringLower(digest), file.Sha256, StringComparison.Ordinal);
        }
        catch (FileNotFoundException)
        {
            // A competing repair removed the damaged file. Other read errors must
            // leave the user's copy alone and fall back to the CPU.
            return false;
        }
    }

    private static bool IsGpuFileComplete(string path, ModelFileDefinition file) =>
        new FileInfo(path) is { Exists: true } info && info.Length == file.SizeBytes;

    private static void VerifyGgufHeader(string path)
    {
        Span<byte> magic = stackalloc byte[4];
        using var stream = File.OpenRead(path);
        if (stream.Read(magic) != 4 || !magic.SequenceEqual("GGUF"u8))
            throw new InvalidDataException($"{Path.GetFileName(path)} is not a GGUF file.");
    }

    // Called under _sync after the pin check. A device failure does not invalidate the file.
    private IParakeetGpuSession OpenGpuSession(ModelFileDefinition file, string dir)
    {
        var path = Path.Join(dir, file.FileName);
        if (!IsGpuFileComplete(path, file))
            throw new InvalidDataException($"{file.FileName} is missing or incomplete.");
        VerifyGgufHeader(path);

        var runtime =
            _gpuRuntimes.VulkanInstaller?.RuntimeDirectory
            ?? throw new InvalidOperationException("The transcribe.cpp runtime installer is not initialized.");
        return (_vulkanSessionFactory ?? CreateVulkanSession)(runtime, path);
    }

    private TranscribeCppSession CreateVulkanSession(string runtimeDirectory, string modelPath)
    {
        TranscribeCppRuntime.Initialize(
            runtimeDirectory,
            (level, message) =>
            {
                // transcribe_log_level: 2 = warning, 3 = error; info and debug lines are per decode.
                if (level is 2 or 3 && message.Length > 0)
                    _host?.Log(level == 3 ? PluginLogLevel.Error : PluginLogLevel.Warning, "transcribe.cpp: " + message);
            }
        );
        var device =
            TranscribeCppRuntime.PreferredVulkanDevice(TranscribeCppRuntime.Devices())
            ?? throw new TranscribeCppNoVulkanDeviceException();
        return TranscribeCppSession.Open(modelPath, device, Math.Max(1, Environment.ProcessorCount / 2));
    }

    // transcribe.cpp marks a word start with a leading space where sherpa uses '▁'; the coordinator
    // accepts both. Token end minus start is the duration the rescorer and chunk merge use.
    internal static SherpaDecodeChunk ToDecodeChunk(TranscribeCppResult result) =>
        new(
            result.Text,
            [.. result.Tokens.Select(token => token.Text)],
            [.. result.Tokens.Select(token => (float)token.StartSeconds)],
            [.. result.Tokens.Select(token => (float)Math.Max(0, token.EndSeconds - token.StartSeconds))]
        );

    private static void EnsureCudaPlatformSupported()
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException(
                "NVIDIA CUDA acceleration for sherpa-onnx is only available on Linux x64."
            );
    }

    // Idle/API unload. _sync makes it wait for an in-flight decode, so hop off the caller's
    // thread like ConfigureComputeBackendAsync does.
    public Task UnloadModelAsync() => Task.Run(UnloadRecognizer);

    public Task<PluginTranscriptionResult> TranscribeAsync(
        byte[] wavAudio,
        string? language,
        bool translate,
        string? prompt,
        CancellationToken ct
    )
    {
        return Task.Run(
            () =>
            {
                ct.ThrowIfCancellationRequested();
                var audioSamples = DecodeWav(wavAudio);
                var audioDuration = audioSamples.Length / 16000.0;
                ct.ThrowIfCancellationRequested();

                lock (_sync)
                {
                    if ((_recognizer is null && _gpuSession is null) || _loadedModelId is null)
                        throw new InvalidOperationException(
                            "Kein Modell geladen. LoadModelAsync zuerst aufrufen."
                        );

                    var model = GetModelDefinition(_loadedModelId);

                    if (model.Family == SherpaModelFamily.Qwen3Asr)
                        return translate
                            ? throw new NotSupportedException("Qwen3-ASR transcribes speech; it cannot translate it.")
                            : TranscribeQwen(model, _recognizer!, audioSamples, language, ct);

                    if (model.SupportsTranslation)
                        EnsureCanaryLanguage(language, translate);

                    SherpaDecodeResult decoded;
                    try
                    {
                        decoded = DecodeLoaded(model, audioSamples, ct);
                    }
                    catch (TranscribeCppBackendException ex) when (_gpuSession is not null && !ct.IsCancellationRequested)
                    {
                        // transcribe.h: a run's backend error is recoverable; redo the whole recording on the CPU.
                        SwitchGpuSessionToCpu(model, ex.Message);
                        decoded = DecodeLoaded(model, audioSamples, ct);
                    }

                    ct.ThrowIfCancellationRequested();
                    return new PluginTranscriptionResult(
                        model.SupportsTranslation ? FormatCanaryText(decoded.Text, _canaryTgtLang) : decoded.Text,
                        decoded.DetectedLanguage,
                        audioDuration,
                        NoSpeechProbability: null
                    )
                    {
                        TokenTimings = decoded.TokenTimings,
                    };
                }
            },
            ct
        );
    }

    // Called under _sync with the loaded recognizer or GPU session.
    private SherpaDecodeResult DecodeLoaded(ModelDefinition model, float[] audioSamples, CancellationToken ct)
    {
        var recognizer = _recognizer;
        var gpu = _gpuSession;
        return new SherpaDecodeCoordinator(
            chunk =>
            {
                if (gpu is not null)
                    return ToDecodeChunk(gpu.Transcribe(chunk, ct));
                using var stream = recognizer!.CreateStream();
                stream.AcceptWaveform(SherpaDecodeCoordinator.SampleRate, chunk);
                ct.ThrowIfCancellationRequested();
                recognizer.Decode(stream);
                ct.ThrowIfCancellationRequested();
                var result = stream.Result;
                // result.Durations is garbage in this binding; see SherpaNativeDurations.
                return new SherpaDecodeChunk(
                    result.Text,
                    result.Tokens,
                    result.Timestamps,
                    SherpaNativeDurations.Read(stream, result.Timestamps)
                );
            },
            message => _host?.Log(PluginLogLevel.Warning, message),
            model.RecoverMissingSpeech
        ).Decode(audioSamples, model.SupportsTranslation, ct);
    }

    // Called under _sync. Replaces the failed GPU session with the sherpa CPU recognizer for this load;
    // the next load tries the graphics card again.
    private void SwitchGpuSessionToCpu(ModelDefinition model, string detail)
    {
        _host?.Log(
            PluginLogLevel.Warning,
            $"sherpa-onnx Vulkan decode failed ({detail}); decoding the recording again on the CPU."
        );
        _gpuSession?.Dispose();
        _gpuSession = null;
        try
        {
            _recognizer = CreateRecognizer(model, _loadedModelDir!, "cpu");
        }
        catch
        {
            UnloadRecognizerUnsafe();
            throw;
        }

        _loadedNativeProvider ??= _cudaOrtRuntimeWired ? "cuda" : "cpu";
        AccelerationStatus = CreateVulkanUnavailableStatus(detail);
    }

    // Called under _sync with the loaded Qwen recognizer.
    private PluginTranscriptionResult TranscribeQwen(
        ModelDefinition model,
        OfflineRecognizer recognizer,
        float[] audioSamples,
        string? language,
        CancellationToken ct
    )
    {
        var languageName = QwenLanguageName(language);
        if (languageName is null && model.RequiresExplicitLanguage)
            throw new NotSupportedException($"{model.DisplayName} needs the spoken language to be set.");
        var decoded = new SherpaDecodeCoordinator(
            chunk => new SherpaDecodeChunk(DecodeQwenWithLanguageRetry(
                hint =>
                {
                    using var stream = recognizer.CreateStream();
                    if (hint is not null)
                        stream.SetOption("language", hint);
                    stream.AcceptWaveform(SherpaDecodeCoordinator.SampleRate, chunk);
                    ct.ThrowIfCancellationRequested();
                    recognizer.Decode(stream);
                    ct.ThrowIfCancellationRequested();
                    return stream.Result.Text;
                },
                languageName,
                model.WritesLanguageTag,
                retryLanguage => _host?.Log(
                    PluginLogLevel.Info,
                    $"[SherpaOnnx] A window held only the \"language {retryLanguage}\" marker; decoded it again in {retryLanguage}."
                )
            )),
            message => _host?.Log(PluginLogLevel.Warning, message)
        ).DecodeQwen(audioSamples, ct);

        return new PluginTranscriptionResult(
            decoded.Text,
            null,
            audioSamples.Length / (double)SherpaDecodeCoordinator.SampleRate,
            NoSpeechProbability: null
        );
    }

    // The host passes one of SupportedLanguages, or null for automatic detection.
    internal static string? QwenLanguageName(string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
            return null;
        return s_qwenLanguageNames.TryGetValue(language.Trim().ToLowerInvariant(), out var name)
            ? name
            : throw new NotSupportedException($"Qwen3-ASR does not support the language '{language}'.");
    }

    // With no language set, Rumble-2-Flash sometimes stops right after its language tag
    // ("language German", "language Croatian"). Decoding with that language as a hint is stable,
    // so such a window is decoded once more with it. "language None" is its tag for no speech.
    internal static string DecodeQwenWithLanguageRetry(
        Func<string?, string> decode,
        string? languageName,
        bool writesLanguageTag,
        Action<string>? onRetry = null
    )
    {
        var raw = decode(languageName);
        // With a language set, Rumble writes no tag either, so a spoken "language English." stays.
        if (languageName is not null || !writesLanguageTag)
            return QwenLanguageMarker().Replace(raw, "").Trim();
        if (s_rumbleTagOnly.Match(raw) is not { Success: true } tagOnly)
            return StripRumbleLanguageTags(raw);
        var hint = tagOnly.Groups["name"].Value;
        if (hint == NoSpeechName)
            return "";
        onRetry?.Invoke(hint);
        var retried = decode(hint);
        // The hinted text can itself start with a spoken "language Python", so only a repeat of the tag goes.
        if (s_rumbleTagOnly.Match(retried).Groups["name"].Value is var repeated
            && (repeated == hint || repeated == NoSpeechName))
            return "";
        return RumbleLeadingTag().Match(retried).Groups["name"].Value == hint
            ? StripRumbleLanguageTags(retried)
            : QwenLanguageMarker().Replace(retried, "").Trim();
    }

    // Rumble-2-Flash runs without its control tokens, so its tag is plain text. The one that opens
    // the window goes whatever language it names; mid-window, where the words could be spoken, only
    // "language German." with a listed name goes, and only where a sentence starts.
    internal static string StripRumbleLanguageTags(string text) =>
        s_rumbleSentenceTag.Replace(QwenLanguageMarker().Replace(RumbleLeadingTag().Replace(text, ""), ""), "").Trim();

    // sherpa-onnx removes the "language X<asr_text>" prefix the 0.6B model writes, but the 1.7B
    // export leaves it in some windows, sometimes mid-window.
    [GeneratedRegex(@"(?:language\s+[A-Za-z]+(?:\s[A-Za-z]+)?\s*)?<asr_text>", RegexOptions.CultureInvariant)]
    private static partial Regex QwenLanguageMarker();

    private const string NoSpeechName = "None";

    private static readonly string s_qwenLanguageNamePattern =
        string.Join("|", s_qwenLanguageNames.Values.Select(Regex.Escape));

    // What Rumble attaches to the name: "Hebrew-speaking Hebrew", a stray vowel sign ("Arabicَ،"),
    // the Korean ending of "in Korean" ("Korean어로"), then one separator. An opening quote, "¿" or
    // "¡" belongs to the words.
    private const string RumbleTagEnd =
        @"(?:-speaking(?:\s+\k<name>)?)?\p{M}*(?:언?어로?(?!\p{L}))?(?:[.。]+|[,،，!！?？:：;；।-])?";

    [GeneratedRegex(
        @"^\s*(?:language\s+[A-Za-z]+(?:\s[A-Za-z]+)?\s*<asr_text>|language\s+(?<name>[A-Z][a-z]+)" + RumbleTagEnd + @")\s*",
        RegexOptions.CultureInvariant
    )]
    private static partial Regex RumbleLeadingTag();

    private static readonly Regex s_rumbleSentenceTag = new(
        @"(?<=^\s*|[.!?]\s+|[。！？]\s*)language\s+(?:" + s_qwenLanguageNamePattern + @")[.。]\s*",
        RegexOptions.CultureInvariant
    );

    // A window that holds nothing but the tag, which Rumble sometimes repeats
    // ("language English language English") or follows with the Korean word for "language".
    private static readonly Regex s_rumbleTagOnly = new(
        @"^\s*language\s+(?<name>[A-Z][a-z]+)" + RumbleTagEnd + @"(?:\s*언어[.。]?)?\s*(?:<asr_text>)?"
        + @"(?:\s*language\s+(?:\k<name>|" + NoSpeechName + "|" + s_qwenLanguageNamePattern + ")" + RumbleTagEnd
        + @"\s*(?:<asr_text>)?)*\s*$",
        RegexOptions.CultureInvariant
    );

    public void Dispose()
    {
        _ = StopReplacingOlderDownloads();
        UnloadRecognizer();
        _httpClient.Dispose();
    }

    private string GetModelDirectory(string modelId)
    {
        // Defense in depth: callers validate modelId against the known model list
        // first, but a model ID flows into a filesystem path here, so strip any path
        // separators and reject empty/relative segments before joining.
        var safeModelId = Path.GetFileName(modelId);
        if (string.IsNullOrWhiteSpace(safeModelId) || safeModelId is "." or "..")
            throw new ArgumentException("Model ID must not be empty.", nameof(modelId));

        return Path.Join(_host?.PluginAssetDirectory ?? ".", "Models", safeModelId);
    }

    // Test seam: simulate the process having wired its native ORT runtime, without
    // creating a real recognizer, so the CPU↔CUDA restart-required status logic can be
    // unit-tested. effectiveProvider defaults to the wired runtime but can differ for a
    // CUDA-wired runtime running a CPU recognizer (the first-load CUDA-recognizer-failure
    // case): MarkNativeRuntimeLoadedForTests("cuda", effectiveProvider: "cpu").
    // loadedModelId marks that model's recognizer as loaded.
    internal void MarkNativeRuntimeLoadedForTests(
        string wiredRuntime,
        string? effectiveProvider = null,
        string? loadedModelId = null
    )
    {
        var wired = string.Equals(wiredRuntime, "cuda", StringComparison.OrdinalIgnoreCase)
            ? "cuda"
            : "cpu";
        var effective =
            effectiveProvider is null
                ? wired
                : string.Equals(effectiveProvider, "cuda", StringComparison.OrdinalIgnoreCase)
                    ? "cuda"
                    : "cpu";
        lock (_sync)
        {
            _loadedNativeProvider = wired;
            _cudaOrtRuntimeWired = wired == "cuda";
            _computeBackend = effective;
            _loadedModelId = loadedModelId;
        }
    }

    // Test seam: pre-seed the CUDA provisioner + installer with fakes before ActivateAsync
    // (whose ??= lazy-create then skips), so the LoadModelAsync provisioning/fallback state
    // machine can be driven without a network or GPU.
    internal void SetCudaDependenciesForTests(
        CudaRuntimeProvisioner provisioner,
        SherpaCudaRuntimeInstaller installer
    )
    {
        _gpuRuntimes = _gpuRuntimes with { Provisioner = provisioner, Installer = installer };
    }

    // Test seam: drive the Vulkan load path without a GPU, a runtime download or native code.
    internal void SetVulkanDependenciesForTests(
        TranscribeCppRuntimeInstaller installer,
        Func<string, string, IParakeetGpuSession>? sessionFactory,
        Func<string?>? probe = null
    )
    {
        _gpuRuntimes = _gpuRuntimes with { VulkanInstaller = installer };
        _vulkanSessionFactory = sessionFactory;
        _vulkanProbe = probe ?? (() => null);
    }

    // Test seam: exercise the same eager construction path as ActivateAsync without
    // running the legacy model-file migration against a real per-user directory.
    internal void InitializeCudaDependenciesForTests(IPluginHostServices host)
    {
        _host = host;
        ResolveGpuRuntimes(host);
    }

    // Test seam: free-space probe for model downloads (null = the real filesystem).
    internal Func<string, long?>? SpaceProbe { get; set; }

    // ReSharper disable once ConvertToAutoPropertyWithPrivateSetter -- test seam over the lock-guarded field; the plugin keeps the field.
    internal string? LoadedModelIdForTests => _loadedModelId;

    internal string? CudaRuntimeCacheRootForTests =>
        _gpuRuntimes.Provisioner is null
            ? null
            : Directory.GetParent(_gpuRuntimes.Provisioner.CacheDirectory)?.FullName;

    // Test seam: inject a throwing recognizer factory so native-load-failure
    // classification can be exercised without a real model, native runtime, or GPU.
    internal void SetParakeetRecognizerFactoryForTests(
        Func<string, string, OfflineRecognizer> factory
    )
    {
        ArgumentNullException.ThrowIfNull(factory);
        _parakeetRecognizerFactory = factory;
    }

    // Test seam: observe the provider a Qwen recognizer is created with, without a native runtime.
    internal void SetQwenRecognizerFactoryForTests(Func<string, string, OfflineRecognizer> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        _qwenRecognizerFactory = factory;
    }

    // Test seam: fail or observe a Canary recognizer creation without a native runtime.
    internal void SetCanaryRecognizerFactoryForTests(
        Func<string, string, string, string, OfflineRecognizer> factory
    )
    {
        ArgumentNullException.ThrowIfNull(factory);
        _canaryRecognizerFactory = factory;
    }

    // Avoid ActivateAsync's one-shot migration probe in filesystem-isolated load tests.
    internal void SetHostForTests(IPluginHostServices host)
    {
        ArgumentNullException.ThrowIfNull(host);
        _host = host;
    }

    // Test seam: run the structural preflight without the native loader, so per-model
    // token/ONNX acceptance (e.g. Canary carries no blank token) is testable in isolation.
    internal static void RunArtifactPreflightForTests(string modelId, string modelDir) =>
        VerifyModelArtifacts(s_models.First(m => m.Id == modelId), modelDir);

    // ReSharper disable once ConvertToAutoPropertyWhenPossible -- a test-only view; the catalog stays a private field beside the other static data.
    internal static IReadOnlyList<ModelDefinition> DefaultModelsForTests => s_models;

    internal Task OlderDownloadReplacementForTests
    {
        get
        {
            lock (_replacementSync)
                return _replacement?.Task ?? Task.CompletedTask;
        }
    }

    // Test seam: download a catalog whose hashes the test controls from a fake server.
    internal void SetDownloadSourceForTests(
        HttpMessageHandler handler,
        IReadOnlyList<ModelDefinition> models
    )
    {
        _httpClient.Dispose();
        _httpClient = new HttpClient(handler);
        _models = models;
    }

    internal string ComputeBackendForTests
    {
        get
        {
            lock (_sync)
                return _computeBackend;
        }
    }

    // Test seam: exercise the production lock boundary with a managed delegate, so
    // cancellation and lock release need no native runtime.
    internal SherpaDecodeResult RunDecodeTransactionForTests(
        float[] audioSamples,
        bool parseCanaryPayload,
        SherpaDecodeDelegate decode,
        CancellationToken ct
    )
    {
        lock (_sync)
            return new SherpaDecodeCoordinator(decode).Decode(
                audioSamples,
                parseCanaryPayload,
                ct
            );
    }

    private ModelDefinition GetModelDefinition(string modelId) =>
        _models.FirstOrDefault(m => m.Id == modelId)
        ?? throw new ArgumentException($"Unknown model: {modelId}");

    private void UnloadRecognizer()
    {
        lock (_sync)
            UnloadRecognizerUnsafe();
    }

    private void UnloadRecognizerUnsafe()
    {
        _recognizer?.Dispose();
        _recognizer = null;
        _gpuSession?.Dispose();
        _gpuSession = null;
        _loadedModelId = null;
        _loadedModelDir = null;
        _canarySrcLang = "en";
        _canaryTgtLang = "en";
    }

    private static void VerifyModelArtifacts(ModelDefinition model, string modelDir)
    {
        foreach (var file in model.Files)
            VerifyModelArtifact(
                Path.Join(modelDir, file.FileName),
                file.FileName,
                model.RequiresBlankToken
            );
    }

    // Artifact guarantees:
    //   *.onnx     — non-empty, well-framed top-level protobuf with a positive ONNX
    //                IR version and a non-empty GraphProto field. The graph's declared
    //                byte range must fit inside the file, which detects clean-EOF
    //                truncation without hashing or parsing hundreds of MB of tensors.
    //   tokens.txt — non-empty, strict UTF-8 token/id rows with non-negative unique IDs;
    //                transducer models (requireBlankToken) must also carry sherpa's blank
    //                symbol, which attention encoder-decoder models (Canary) do not use.
    // These are structural gates for files on disk; new downloads are also pinned by hash.
    private static void VerifyModelArtifact(string path, string fileName, bool requireBlankToken)
    {
        if (fileName.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase))
        {
            VerifyOnnxProtobuf(path, fileName);
            return;
        }

        if (string.Equals(fileName, "tokens.txt", StringComparison.OrdinalIgnoreCase))
        {
            VerifyTokensFile(path, fileName, requireBlankToken);
            return;
        }

        if (string.Equals(fileName, "tokenizer/merges.txt", StringComparison.Ordinal))
        {
            VerifyMergesFile(path, fileName);
            return;
        }

        // ReSharper disable once InvertIf -- matches the shape of the preceding per-artifact dispatch block.
        if (fileName is "tokenizer/vocab.json" or "tokenizer/tokenizer_config.json")
        {
            VerifyJsonObjectFile(path, fileName);
            return;
        }

        throw new InvalidDataException(
            $"No structural verification is defined for model artifact '{fileName}'."
        );
    }

    private static void VerifyOnnxProtobuf(string path, string fileName)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length == 0)
            throw new InvalidDataException($"Model artifact '{fileName}' is empty.");

        var hasPositiveIrVersion = false;
        var hasNonEmptyGraph = false;

        while (stream.Position < stream.Length)
        {
            var key = ReadProtobufVarint(stream, fileName);
            var fieldNumber = key >> 3;
            var wireType = key & 7;
            if (fieldNumber == 0)
                throw new InvalidDataException(
                    $"Model artifact '{fileName}' has an invalid protobuf field number."
                );

            switch (wireType)
            {
                case 0:
                {
                    var value = ReadProtobufVarint(stream, fileName);
                    if (fieldNumber == 1 && value > 0)
                        hasPositiveIrVersion = true;
                    break;
                }
                case 1:
                    SkipProtobufBytes(stream, 8, fileName);
                    break;
                case 2:
                {
                    var length = ReadProtobufVarint(stream, fileName);
                    if (fieldNumber == 7 && length > 0)
                        hasNonEmptyGraph = true;
                    SkipProtobufBytes(stream, length, fileName);
                    break;
                }
                case 5:
                    SkipProtobufBytes(stream, 4, fileName);
                    break;
                default:
                    throw new InvalidDataException(
                        $"Model artifact '{fileName}' uses an invalid top-level protobuf wire type."
                    );
            }
        }

        if (!hasPositiveIrVersion || !hasNonEmptyGraph)
            throw new InvalidDataException(
                $"Model artifact '{fileName}' is not a structurally valid ONNX ModelProto."
            );
    }

    private static ulong ReadProtobufVarint(Stream stream, string fileName)
    {
        ulong value = 0;
        for (var i = 0; i < 10; i++)
        {
            var next = stream.ReadByte();
            if (next < 0)
                throw new InvalidDataException(
                    $"Model artifact '{fileName}' ends inside a protobuf varint."
                );

            if (i == 9 && (next & 0xfe) != 0)
                throw new InvalidDataException(
                    $"Model artifact '{fileName}' contains an oversized protobuf varint."
                );

            value |= (ulong)(next & 0x7f) << (i * 7);
            if ((next & 0x80) == 0)
                return value;
        }

        throw new InvalidDataException(
            $"Model artifact '{fileName}' contains an unterminated protobuf varint."
        );
    }

    private static void SkipProtobufBytes(FileStream stream, ulong count, string fileName)
    {
        var remaining = stream.Length - stream.Position;
        if (count > (ulong)remaining)
            throw new InvalidDataException(
                $"Model artifact '{fileName}' ends before its declared protobuf field length."
            );

        stream.Position += (long)count;
    }

    private static void VerifyTokensFile(string path, string fileName, bool requireBlankToken)
    {
        if (new FileInfo(path).Length == 0)
            throw new InvalidDataException($"Model artifact '{fileName}' is empty.");

        var ids = new HashSet<int>();
        var rowCount = 0;
        var hasBlankSymbol = false;
        try
        {
            using var reader = new StreamReader(
                path,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true),
                detectEncodingFromByteOrderMarks: true
            );

            while (reader.ReadLine() is { } line)
            {
                if (line.Contains('\0'))
                    throw new InvalidDataException(
                        $"Model artifact '{fileName}' contains a null character."
                    );

                if (string.IsNullOrWhiteSpace(line))
                    continue;

                var columns = line.Split(
                    (char[]?)null,
                    StringSplitOptions.RemoveEmptyEntries
                );
                if (
                    columns.Length != 2
                    || !int.TryParse(
                        columns[^1],
                        NumberStyles.None,
                        CultureInfo.InvariantCulture,
                        out var id
                    )
                    || id < 0
                    || !ids.Add(id)
                )
                    throw new InvalidDataException(
                        $"Model artifact '{fileName}' has an invalid token/id row."
                    );

                hasBlankSymbol |= columns[0] is "<blk>" or "<eps>" or "<blank>";
                rowCount++;
            }
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException(
                $"Model artifact '{fileName}' is not valid UTF-8.",
                ex
            );
        }

        if (rowCount == 0)
            throw new InvalidDataException(
                $"Model artifact '{fileName}' contains no token/id rows."
            );

        if (requireBlankToken && !hasBlankSymbol)
            throw new InvalidDataException(
                $"Model artifact '{fileName}' does not contain a required blank token."
            );
    }

    // BPE merges: an optional "#version" header, then one "left right" pair per row.
    private static void VerifyMergesFile(string path, string fileName)
    {
        var rows = 0;
        try
        {
            using var reader = new StreamReader(
                path,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
            );
            while (reader.ReadLine() is { } line)
            {
                if (line.Length == 0 || (rows == 0 && line.StartsWith("#version", StringComparison.Ordinal)))
                    continue;
                if (line.Contains('\0') || line.Split(' ').Length != 2)
                    throw new InvalidDataException($"Model artifact '{fileName}' has an invalid merge row.");
                rows++;
            }
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException($"Model artifact '{fileName}' is not valid UTF-8.", ex);
        }

        if (rows == 0)
            throw new InvalidDataException($"Model artifact '{fileName}' contains no merge rows.");
    }

    // A truncated or damaged file no longer parses.
    private static void VerifyJsonObjectFile(string path, string fileName)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var document = JsonDocument.Parse(stream);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.EnumerateObject().Any())
                throw new InvalidDataException($"Model artifact '{fileName}' is not a non-empty JSON object.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Model artifact '{fileName}' is not valid JSON.", ex);
        }
    }

    private static bool IsArtifactInvalidLoadFailure(Exception exception)
    {
        // ReSharper disable once SuggestVarOrType_SimpleTypes -- var would infer non-nullable Exception, so assigning InnerException in the iterator would warn.
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            // ReSharper disable once ConvertIfStatementToSwitchStatement -- two independent type guards in a walk-the-chain loop; a switch would hide that both just return true.
            if (current is InvalidDataException)
                return true;

            if (
                current is InvalidOperationException
                && s_invalidModelLoadMessageFragments.Any(
                    fragment => current.Message.Contains(
                        fragment,
                        StringComparison.OrdinalIgnoreCase
                    )
                )
            )
                return true;
        }

        return false;
    }

    private void DeleteInvalidModelArtifacts(
        ModelDefinition model,
        string modelDir,
        Exception failure
    )
    {
        var deleteFailures = new List<string>();
        foreach (var file in model.Files)
        {
            var path = Path.Join(modelDir, file.FileName);
            try
            {
                File.Delete(path);
            }
            catch (Exception ex)
            {
                deleteFailures.Add($"{file.FileName}: {ex.Message}");
            }
        }

        // Qwen's tokenizer subdirectory is left empty otherwise.
        foreach (var subdirectory in model.Files.Select(f => Path.GetDirectoryName(f.FileName)).Distinct())
        {
            if (string.IsNullOrEmpty(subdirectory))
                continue;
            var path = Path.Join(modelDir, subdirectory);
            try
            {
                if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
                    Directory.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        _host?.Log(
            PluginLogLevel.Warning,
            $"sherpa-onnx rejected model '{model.Id}' as invalid ({failure.Message}); "
                + "deleted its artifacts so it can be downloaded again."
        );
        if (deleteFailures.Count > 0)
            _host?.Log(
                PluginLogLevel.Warning,
                "Some invalid model artifacts could not be deleted: "
                    + string.Join("; ", deleteFailures)
            );
    }

    private OfflineRecognizer CreateRecognizer(ModelDefinition model, string modelDir, string provider) =>
        model.Family switch
        {
            SherpaModelFamily.Canary => _canaryRecognizerFactory(modelDir, "en", "en", provider),
            SherpaModelFamily.Qwen3Asr => _qwenRecognizerFactory(modelDir, provider),
            _ => _parakeetRecognizerFactory(modelDir, provider),
        };

    private static OfflineRecognizer CreateQwenRecognizer(string modelDir, string provider)
    {
        var config = new OfflineRecognizerConfig();
        config.ModelConfig.Qwen3Asr.ConvFrontend = Path.Join(modelDir, "conv_frontend.onnx");
        config.ModelConfig.Qwen3Asr.Encoder = Path.Join(modelDir, "encoder.int8.onnx");
        config.ModelConfig.Qwen3Asr.Decoder = Path.Join(modelDir, "decoder.int8.onnx");
        config.ModelConfig.Qwen3Asr.Tokenizer = Path.Join(modelDir, "tokenizer");
        // Room for a full decode window's audio plus its text.
        config.ModelConfig.Qwen3Asr.MaxTotalLen = 512;
        config.ModelConfig.Qwen3Asr.MaxNewTokens = 256;
        config.ModelConfig.Tokens = "";
        config.ModelConfig.NumThreads = Math.Max(1, Environment.ProcessorCount / 2);
        config.ModelConfig.Provider = provider;
        config.ModelConfig.Debug = 0;
        return new OfflineRecognizer(config);
    }

    private static OfflineRecognizer CreateParakeetRecognizer(string modelDir, string provider)
    {
        var config = new OfflineRecognizerConfig();
        config.ModelConfig.Transducer.Encoder = Path.Join(modelDir, "encoder.int8.onnx");
        config.ModelConfig.Transducer.Decoder = Path.Join(modelDir, "decoder.int8.onnx");
        config.ModelConfig.Transducer.Joiner = Path.Join(modelDir, "joiner.int8.onnx");
        config.ModelConfig.Tokens = Path.Join(modelDir, "tokens.txt");
        config.ModelConfig.NumThreads = Math.Max(1, Environment.ProcessorCount / 2);
        config.ModelConfig.Provider = provider;
        config.ModelConfig.Debug = 0;
        config.DecodingMethod = "greedy_search";
        return new OfflineRecognizer(config);
    }

    private static OfflineRecognizer CreateCanaryRecognizer(
        string modelDir,
        string srcLang,
        string tgtLang,
        string provider
    )
    {
        var config = new OfflineRecognizerConfig();
        config.ModelConfig.Canary.Encoder = Path.Join(modelDir, "encoder.int8.onnx");
        config.ModelConfig.Canary.Decoder = Path.Join(modelDir, "decoder.int8.onnx");
        config.ModelConfig.Canary.SrcLang = srcLang;
        config.ModelConfig.Canary.TgtLang = tgtLang;
        config.ModelConfig.Canary.UsePnc = 1;
        config.ModelConfig.Tokens = Path.Join(modelDir, "tokens.txt");
        config.ModelConfig.NumThreads = Math.Max(1, Environment.ProcessorCount / 2);
        config.ModelConfig.Provider = provider;
        config.ModelConfig.Debug = 0;
        config.DecodingMethod = "greedy_search";
        return new OfflineRecognizer(config);
    }

    // Status for the user's current EFFECTIVE provider (effectiveProvider: whether the
    // active recognizer runs on GPU). RequiresRestart is derived from the WIRED native
    // runtime (_loadedNativeProvider), not the effective provider: only a CPU-only-wired
    // runtime can't reach CUDA without a restart. A CUDA-wired runtime running a CPU
    // recognizer reports ActiveBackend=Cpu with no restart flag — a CUDA preference simply
    // triggers a reload. Instance (not static) so it can read the wired-runtime pin.
    private TranscriptionAccelerationStatus CreateLoadedAccelerationStatus(
        string effectiveProvider,
        TranscriptionAccelerationPreference preference
    )
    {
        var active = string.Equals(effectiveProvider, "cuda", StringComparison.Ordinal)
            ? TranscriptionAccelerationBackend.NvidiaCuda
            : TranscriptionAccelerationBackend.Cpu;
        var displayText =
            active == TranscriptionAccelerationBackend.NvidiaCuda ? "Using NVIDIA CUDA" : "Using CPU";

        // The only toggle that needs a restart is reaching CUDA on a CPU-only-wired
        // runtime. CPU↔CUDA on a CUDA-wired runtime is a reload, not a restart.
        var requiresRestart =
            string.Equals(_loadedNativeProvider, "cpu", StringComparison.Ordinal)
            && preference == TranscriptionAccelerationPreference.NvidiaCuda;

        if (requiresRestart)
            return new TranscriptionAccelerationStatus(
                active,
                displayText,
                "Restart TypeWhisper to switch sherpa-onnx to NVIDIA CUDA.",
                true
            );

        return new TranscriptionAccelerationStatus(active, displayText);
    }

    private TranscriptionAccelerationStatus CreateLoadedStatusForModel(
        ModelDefinition? model,
        string effectiveProvider,
        TranscriptionAccelerationPreference preference
    ) =>
        model is { GpuFile: null, Family: not SherpaModelFamily.Qwen3Asr }
        && preference == TranscriptionAccelerationPreference.Vulkan
            ? new TranscriptionAccelerationStatus(
                TranscriptionAccelerationBackend.Cpu,
                "Using CPU",
                $"Vulkan has no build of {model.DisplayName}, so it uses the CPU."
            )
        : string.Equals(effectiveProvider, "vulkan", StringComparison.Ordinal) && _gpuSession is not null
            ? new TranscriptionAccelerationStatus(
                TranscriptionAccelerationBackend.Vulkan,
                "Using Vulkan",
                _gpuSession.DeviceName,
                // Vulkan loads no ONNX Runtime, so a CPU-only pin still blocks a later CUDA choice.
                CreateLoadedAccelerationStatus("cpu", preference).RequiresRestart
            )
        : model?.Family == SherpaModelFamily.Qwen3Asr
            ? new TranscriptionAccelerationStatus(
                TranscriptionAccelerationBackend.Cpu,
                "Using CPU",
                "Qwen3-ASR always runs on the CPU; a graphics card does not make it faster.",
                // The other models still need the restart to reach CUDA.
                CreateLoadedAccelerationStatus("cpu", preference).RequiresRestart
            )
            : CreateLoadedAccelerationStatus(effectiveProvider, preference);

    private static TranscriptionAccelerationStatus CreatePendingAccelerationStatus(
        TranscriptionAccelerationPreference preference
    ) =>
        preference switch
        {
            TranscriptionAccelerationPreference.NvidiaCuda => new TranscriptionAccelerationStatus(
                TranscriptionAccelerationBackend.NvidiaCuda,
                "Preparing NVIDIA CUDA",
                "The GPU runtime downloads on the next model load."
            ),
            TranscriptionAccelerationPreference.Vulkan => new TranscriptionAccelerationStatus(
                TranscriptionAccelerationBackend.Vulkan,
                "Preparing Vulkan",
                "Parakeet downloads its graphics card model on the next model load."
            ),
            _ => new TranscriptionAccelerationStatus(
                TranscriptionAccelerationBackend.Cpu,
                "Preparing CPU",
                "Will apply on next model load."
            ),
        };

    // The CUDA request fell back to CPU. requiresRestart is decided by the caller from the
    // WIRED runtime: if provisioning failed the runtime is CPU-only-wired and reaching CUDA
    // needs a restart, but if the CUDA ORT runtime was wired and only the recognizer fell
    // back, CUDA is reachable again by a reload — no restart (the point of M6).
    private static TranscriptionAccelerationStatus CreateCudaUnavailableStatus(
        string detail,
        bool requiresRestart
    ) =>
        new(
            TranscriptionAccelerationBackend.Cpu,
            "Using CPU",
            $"CUDA unavailable: {detail}",
            RequiresRestart: requiresRestart
        );

    // A failed transcribe.cpp start, or one that registered no Vulkan device, stays that way in this
    // process; only a new worker retries it.
    private static TranscriptionAccelerationStatus CreateVulkanUnavailableStatus(string detail, bool noVulkanDevice = false) =>
        new(
            TranscriptionAccelerationBackend.Cpu,
            "Using CPU",
            $"Vulkan unavailable: {detail}",
            RequiresRestart: TranscribeCppRuntime.HasFailed || noVulkanDevice
        );

    private void EnsureCanaryLanguage(string? language, bool translate)
    {
        if (_loadedModelDir is null)
            return;

        var srcLang = NormalizeCanaryLanguage(language);
        var tgtLang = translate ? "en" : srcLang;

        if (srcLang == _canarySrcLang && tgtLang == _canaryTgtLang)
            return;

        // Canary bakes src/tgt language into the recognizer config, so a language or
        // translation change requires recreating the recognizer. Reuse the EFFECTIVE
        // provider the recognizer actually runs on (_computeBackend), NOT the wired
        // runtime (_loadedNativeProvider): a CUDA-wired runtime whose recognizer fell back
        // to CPU must rebuild on CPU, or this would re-trigger the same CUDA failure.
        // Create first so a failed recreate (e.g. CUDA out of memory) keeps the working recognizer.
        // Canary has no GGUF, so a Vulkan choice runs it on the CPU provider.
        var replacement = _canaryRecognizerFactory(
            _loadedModelDir,
            srcLang,
            tgtLang,
            _computeBackend == "cuda" ? "cuda" : "cpu"
        );
        _recognizer?.Dispose();
        _recognizer = replacement;
        _canarySrcLang = srcLang;
        _canaryTgtLang = tgtLang;
    }

    // Canary inserts spaces before punctuation in German. Translations target English,
    // and French deliberately keeps its spaces before some punctuation marks.
    internal static string FormatCanaryText(string text, string target) =>
        target == "de" ? GermanPunctuationSpacing().Replace(text, "$1") : text;

    [GeneratedRegex("(?<! ) +([,.?!:;])", RegexOptions.CultureInvariant)]
    private static partial Regex GermanPunctuationSpacing();

    internal static string NormalizeCanaryLanguage(string? language)
    {
        var normalized = language?.Trim();
        if (string.IsNullOrWhiteSpace(normalized))
        {
            throw new NotSupportedException(
                "Sherpa ONNX Canary requires an explicit source language from the supported set: en, de, fr, es."
            );
        }

        normalized = normalized.ToLowerInvariant();
        if (!s_canarySupportedLanguages.Contains(normalized))
        {
            throw new NotSupportedException(
                "Sherpa ONNX Canary requires an explicit source language from the supported set: en, de, fr, es."
            );
        }

        return normalized;
    }

    private static float[] DecodeWav(byte[] wavData)
    {
        if (wavData.Length < 44)
            throw new ArgumentException("Invalid WAV data: too short");

        var pos = 12; // skip the leading RIFF/WAVE header
        while (pos + 8 < wavData.Length)
        {
            var chunkId = Encoding.ASCII.GetString(wavData, pos, 4);
            var chunkSize = BitConverter.ToInt32(wavData, pos + 4);

            // chunkSize comes from untrusted WAV bytes — reject anything
            // negative or larger than the remaining buffer before we use it
            // for allocation or indexing. Except the data chunk: streaming
            // writers (ffmpeg on pipe:1, as AudioFileService uses it) cannot
            // seek back and leave -1 there, meaning "to end of stream".
            var remaining = wavData.Length - (pos + 8);
            if (chunkSize < 0 || chunkSize > remaining)
            {
                if (chunkId != "data")
                    throw new ArgumentException("Invalid WAV data: chunk size out of range");
                chunkSize = remaining;
            }

            if (chunkId == "data")
            {
                var dataStart = pos + 8;
                // Clamp to actual buffer length so a header that lies about
                // chunk size (truncated download, malformed file) can't lead
                // to an over-read.
                var usableBytes = Math.Min(chunkSize, wavData.Length - dataStart);
                var sampleCount = usableBytes / 2; // 16-bit samples
                var samples = new float[sampleCount];
                for (var i = 0; i < sampleCount; i++)
                {
                    var sample = BitConverter.ToInt16(wavData, dataStart + i * 2);
                    samples[i] = sample / 32768f;
                }
                return samples;
            }

            pos += 8 + chunkSize;
            // RIFF chunks are 2-byte aligned; odd-sized chunks have a pad byte.
            if (chunkSize % 2 != 0 && pos < wavData.Length)
                pos++;
        }

        throw new ArgumentException("Invalid WAV data: no data chunk found");
    }

    /// <summary>
    ///     One-shot migration from the pre-plugin layout
    ///     (<c>%LocalAppData%/TypeWhisper/Models/</c>) into the per-plugin data
    ///     directory. Best-effort: failures are logged and a stale source
    ///     directory is left alone rather than blocking activation.
    /// </summary>
    private void MigrateModelFiles()
    {
        if (_host is null)
            return;

        var localAppData = Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify
        );
        var oldModelsDir = Path.Join(localAppData, "TypeWhisper", "Models");

        if (!Directory.Exists(oldModelsDir))
            return;

        foreach (var model in _models)
        {
            var oldDir = Path.Join(oldModelsDir, model.Id);
            if (!Directory.Exists(oldDir))
                continue;

            var newDir = GetModelDirectory(model.Id);
            if (
                Directory.Exists(newDir)
                && model.Files.All(f => File.Exists(Path.Join(newDir, f.FileName)))
            )
                continue; // Already migrated

            Directory.CreateDirectory(newDir);

            foreach (var file in model.Files)
            {
                var oldPath = Path.Join(oldDir, file.FileName);
                var newPath = Path.Join(newDir, file.FileName);

                // ReSharper disable once InvertIf -- subjective nesting-style suggestion; kept as-is.
                if (File.Exists(oldPath) && !File.Exists(newPath))
                {
                    try
                    {
                        File.Move(oldPath, newPath);
                        Debug.WriteLine($"[SherpaOnnx] Migrated {file.FileName} for {model.Id}");
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine(
                            $"[SherpaOnnx] Failed to migrate {file.FileName}: {ex.Message}"
                        );
                    }
                }
            }

            // Clean up old directory if empty
            try
            {
                if (Directory.Exists(oldDir) && !Directory.EnumerateFileSystemEntries(oldDir).Any())
                    Directory.Delete(oldDir);
            }
            catch
            { /* ignore */
            }
        }
    }

    internal sealed record ModelDefinition(
        string Id,
        string DisplayName,
        string SizeDescription,
        // ReSharper disable once InconsistentNaming -- MB (megabyte) is the correct unit; the suggested Mb means megabit.
        int EstimatedSizeMB,
        int LanguageCount,
        bool IsRecommended,
        bool SupportsTranslation,
        // Transducer/CTC models (Parakeet) carry a blank token in tokens.txt and sherpa's
        // native reader requires it; attention encoder-decoder models (Canary) do not, so
        // the token verifier must only demand a blank symbol when this is set.
        bool RequiresBlankToken,
        IReadOnlyList<ModelFileDefinition> Files,
        SherpaModelFamily Family = SherpaModelFamily.Transducer,
        // Automatic detection is unreliable for this model, so the host asks for a language.
        bool RequiresExplicitLanguage = false,
        // With no language set, this model opens each window with "language <Name>" as plain text.
        bool WritesLanguageTag = false,
        // The transcribe.cpp GGUF the Vulkan path runs; null for models that stay on sherpa-onnx.
        ModelFileDefinition? GpuFile = null,
        // Decodes in the longer chunks measured for this model and looks for speech it left out.
        bool RecoverMissingSpeech = false
    );

    internal enum SherpaModelFamily
    {
        Transducer,
        Canary,
        Qwen3Asr,
    }

    // A file is published only when it has exactly this size and SHA-256 (lowercase hex).
    internal sealed record ModelFileDefinition(
        string FileName,
        string DownloadUrl,
        long SizeBytes,
        string Sha256,
        // A download of an earlier pin is replaced instead of kept; see IsOlderDownload.
        bool ReplacesOlderDownload = false
    );
}
