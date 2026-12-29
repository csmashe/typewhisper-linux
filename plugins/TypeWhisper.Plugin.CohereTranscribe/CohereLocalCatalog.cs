using System.Runtime.Intrinsics.X86;

namespace TypeWhisper.Plugin.CohereTranscribe;

internal enum CrispAsrBackend
{
    Cpu,
    Cuda,
    Vulkan,
}

/// <summary>A download pinned to its size and SHA-256; nothing unpinned is ever fetched.</summary>
internal sealed record RemoteArtifact(string FileName, string Url, long Size, string Sha256);

/// <summary>The Cohere model generation, which decides the CrispASR backend and its pipeline.</summary>
internal enum CohereModelFamily
{
    /// <summary>Cohere Transcribe 03-2026: the <c>cohere</c> backend with VAD and ECAPA language detection.</summary>
    // ReSharper disable once InconsistentNaming -- 03-2026 is the model's release name; "032026" would hide it.
    Transcribe03_2026,

    /// <summary>Cohere Transcribe 2 and 2 Nano: the <c>cohere_v2</c> backend, which detects the language itself.</summary>
    Transcribe2,
}

internal sealed record CohereModelDefinition(
    string Id,
    string DisplayName,
    long SizeMb,
    bool IsRecommended,
    CohereModelFamily Family,
    RemoteArtifact Weights
)
{
    /// <summary>Whether the model needs the shared VAD and language-ID files next to its weights.</summary>
    internal bool UsesAuxiliaryModels => Family == CohereModelFamily.Transcribe03_2026;
}

/// <summary>One CrispASR release archive for one backend.</summary>
internal sealed record RuntimePackage(string Id, RemoteArtifact Archive);

internal static class CohereModelCatalog
{
    // Hugging Face commits, so the same URL always serves the same bytes.
    private const string Transcribe03Repository = "cstr/cohere-transcribe-03-2026-GGUF";
    private const string Transcribe03Revision = "2242638d5dfecc6f1dbe6c3a8713b97deb2e150f";
    private const string Transcribe2Repository = "cstr/cohere-transcribe-2.0-GGUF";
    private const string Transcribe2Revision = "2965d8452a2b9f951439f66bc287ec469a4118af";
    private const string Transcribe2NanoRepository = "cstr/cohere-transcribe-2.0-nano-GGUF";
    private const string Transcribe2NanoRevision = "9a191d6b52e9f34aeb69411cb801c0ec4931f857";

    internal const string Transcribe2Q5KModelId = "cohere-transcribe-2-q5_k";
    private const string Transcribe2Q8ModelId = "cohere-transcribe-2-q8_0";
    internal const string Transcribe2NanoQ8ModelId = "cohere-transcribe-2-nano-q8_0";
    internal const string Q4KModelId = "cohere-transcribe-03-2026-q4_k";
    internal const string Q5ModelId = "cohere-transcribe-03-2026-q5_0";
    private const string Q6KModelId = "cohere-transcribe-03-2026-q6_k";
    internal const string Q8ModelId = "cohere-transcribe-03-2026-q8_0";

    internal static IReadOnlyList<string> Languages { get; } =
        ["en", "de", "fr", "it", "es", "pt", "el", "nl", "pl", "vi", "zh", "ar", "ja", "ko"];

    internal static IReadOnlyList<CohereModelDefinition> All { get; } =
    [
        Create(Transcribe2Q5KModelId, "Cohere Transcribe 2 (Q5_K)", true, CohereModelFamily.Transcribe2,
            Transcribe2Repository, Transcribe2Revision, "cohere-transcribe-2-q5_k.gguf", 1_517_371_360,
            "f13ebce25f139a2cff7055b185a54238bc63f47f849ca41cedc5592a9761bb41"),
        Create(Transcribe2Q8ModelId, "Cohere Transcribe 2 (Q8_0)", false, CohereModelFamily.Transcribe2,
            Transcribe2Repository, Transcribe2Revision, "cohere-transcribe-2-q8_0.gguf", 2_313_732_064,
            "4f9e7fa9b5af1f4f993d6984f2218ffa38502a8578dc821f99aecefbea561820"),
        Create(Transcribe2NanoQ8ModelId, "Cohere Transcribe 2 Nano (Q8_0)", false, CohereModelFamily.Transcribe2,
            Transcribe2NanoRepository, Transcribe2NanoRevision, "cohere-transcribe-2-nano-q8_0.gguf", 504_498_240,
            "190d17c4cc5eb57cea55d4b8dae41ec1c033c6f7e8a7bd1efcd526d0cc4e9037"),
        Create(Q4KModelId, "Cohere Transcribe 03-2026 (Q4_K)", false, CohereModelFamily.Transcribe03_2026,
            Transcribe03Repository, Transcribe03Revision, "cohere-transcribe-q4_k.gguf", 1_510_362_752,
            "2931fc0ac6d6708eef5389aadf1ebd5eec7b8e764bac385be585e910c0e7b410"),
        Create(Q5ModelId, "Cohere Transcribe 03-2026 (Q5_0)", false, CohereModelFamily.Transcribe03_2026,
            Transcribe03Repository, Transcribe03Revision, "cohere-transcribe-q5_0.gguf", 1_738_722_944,
            "a09696c5cc2ed5052bf290c4f2beb35abc69c0d6986842042d92bebb22c9184e"),
        Create(Q6KModelId, "Cohere Transcribe 03-2026 (Q6_K)", false, CohereModelFamily.Transcribe03_2026,
            Transcribe03Repository, Transcribe03Revision, "cohere-transcribe-q6_k.gguf", 1_981_355_648,
            "0ad2634e0ba34efa38a47d4fd4cf34d7a2d738d8486d83b8d5a178f823109c52"),
        Create(Q8ModelId, "Cohere Transcribe 03-2026 (Q8_0)", false, CohereModelFamily.Transcribe03_2026,
            Transcribe03Repository, Transcribe03Revision, "cohere-transcribe-q8_0.gguf", 2_423_803_520,
            "c8620cb182a7c04e311e6c24e478b94f7ecd7f1b5230bf39fffa8daf94644f51"),
    ];

    // Shared by every 03-2026 quantization.
    internal static RemoteArtifact VadModel { get; } = new(
        "ggml-silero-v6.2.0.bin",
        "https://huggingface.co/ggml-org/whisper-vad/resolve/9ffd54a1e1ee413ddf265af9913beaf518d1639b/ggml-silero-v6.2.0.bin",
        885_098,
        "2aa269b785eeb53a82983a20501ddf7c1d9c48e33ab63a41391ac6c9f7fb6987");

    internal static RemoteArtifact LanguageIdModel { get; } = new(
        "ecapa-lid-107-f16.gguf",
        "https://huggingface.co/cstr/ecapa-lid-107-GGUF/resolve/95fb0613bf78c6e48305fccd9ce023ac15f0b5a6/ecapa-lid-107-f16.gguf",
        42_838_944,
        "59db30ba67cec2f36304f794420779c181124332246f75fc66c349f184110340");

    internal static bool Contains(string? modelId) => All.Any(model => model.Id == modelId);

    internal static CohereModelDefinition Resolve(string modelId) =>
        All.FirstOrDefault(model => model.Id == modelId)
        ?? throw new ArgumentException($"Unknown model: {modelId}", nameof(modelId));

    private static CohereModelDefinition Create(
        string id,
        string displayName,
        bool isRecommended,
        CohereModelFamily family,
        string repository,
        string revision,
        string fileName,
        long size,
        string sha256
    ) =>
        new(id, displayName, (long)Math.Round(size / 1_000_000d), isRecommended, family,
            new RemoteArtifact(fileName, $"https://huggingface.co/{repository}/resolve/{revision}/{fileName}", size, sha256));
}

internal static class CrispAsrRuntimeCatalog
{
    /// <summary>
    ///     Every model runs on this release. Upstream keeps 03-2026 on 0.8.24 for existing Windows installs, but the
    ///     0.8.24 Linux archives leave out libopenblas, so they don't start on a system without it.
    /// </summary>
    internal const string Version = "0.8.57";

    internal static RuntimePackage Cpu { get; } = Create("cpu",
        "crispasr-linux-x86_64.tar.gz", 45_770_855,
        "fbe7f34ce647eb0c76e020bc2295c37d17ae8f166a3a9f009c16877aaec838d4");

    /// <summary>The CPU build for processors without AVX2, FMA or BMI2, which the default build requires.</summary>
    internal static RuntimePackage CpuLegacy { get; } = Create("cpu-legacy",
        "crispasr-linux-x86_64-cpu-legacy.tar.gz", 45_449_041,
        "8ea2cea21b1f14d39b0b4762485d643cf8a86a214dbd40ce4232d4ddd73891bc");

    /// <summary>Links the system CUDA 12 cudart and cuBLAS, which the shared CUDA provisioner supplies when missing.</summary>
    internal static RuntimePackage Cuda { get; } = Create("cuda",
        "crispasr-linux-x86_64-cuda.tar.gz", 277_324_425,
        "b2a7798c8c4215c3c69fbea1a3680c4bd41dbc3523c554e006a8af2dfc3a711b");

    internal static RuntimePackage Vulkan { get; } = Create("vulkan",
        "crispasr-linux-x86_64-vulkan.tar.gz", 73_138_387,
        "91b77cb22ad0f9a5a6ec292655525c7a0181dbc8c192957a5655279217ef0f60");

    internal static IReadOnlyList<RuntimePackage> All { get; } = [Cpu, CpuLegacy, Cuda, Vulkan];

    internal static RuntimePackage For(CrispAsrBackend backend) =>
        For(backend, X86Base.IsSupported && Avx2.IsSupported && Fma.IsSupported && Bmi2.IsSupported);

    internal static RuntimePackage For(CrispAsrBackend backend, bool hasAvx2) =>
        backend switch
        {
            CrispAsrBackend.Cuda => Cuda,
            CrispAsrBackend.Vulkan => Vulkan,
            _ => hasAvx2 ? Cpu : CpuLegacy,
        };

    private static RuntimePackage Create(string id, string fileName, long size, string sha256) =>
        new(id, new RemoteArtifact(fileName,
            $"https://github.com/CrispStrobe/CrispASR/releases/download/v{Version}/{fileName}", size, sha256));
}
