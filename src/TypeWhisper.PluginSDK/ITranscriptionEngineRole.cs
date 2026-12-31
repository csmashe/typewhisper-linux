// ReSharper disable UnusedMemberInSuper.Global
// PluginSDK contract members are implemented by out-of-solution plugin projects and invoked by
// the host; the analyzer sees no in-solution caller, so these .Global inspections misfire.

// Public plugin-SDK surface. The per-item `disable once` directives below mark members
// ReSharper/Qodana cannot see used from this project (they are consumed by external plugins/
// the host). Per-item, not file-level, so a genuinely-unused member added later still surfaces.
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.PluginSDK;

/// <summary>
///     Non-owning role that provides audio transcription capabilities via a cloud or
///     local engine. The owner is responsible for this role's lifetime; hosts consume
///     only the capability surface exposed here.
/// </summary>
/// <remarks>
///     Async members use the SDK cancellation-origin contract: success uses the existing
///     return/stream terminal; caller cancellation throws <see cref="OperationCanceledException" />
///     only when the supplied token is requested; private deadlines throw <see cref="TimeoutException" />
///     (or a provider-specific subclass); every other exception, including an OCE while the
///     supplied token is live, is a dependency fault. At catch time caller cancellation wins
///     over a private timeout, which wins over a dependency fault; if both tokens are requested,
///     caller cancellation wins.
/// </remarks>
// ReSharper disable once UnusedType.Global
public interface ITranscriptionEngineRole
{
    /// <summary>
    ///     Identifier of the owning plugin. Additional roles use their selection identity
    ///     to distinguish selectable engines while retaining the owner's plugin ID.
    /// </summary>
    string PluginId { get; }

    /// <summary>Unique provider identifier (e.g. "openai", "groq").</summary>
    string ProviderId { get; }

    /// <summary>Human-readable provider name for the UI.</summary>
    string ProviderDisplayName { get; }

    /// <summary>Whether the provider is configured and ready (API key set, etc.).</summary>
    bool IsConfigured { get; }

    /// <summary>Available transcription models for this provider.</summary>
    IReadOnlyList<PluginModelInfo> TranscriptionModels { get; }

    /// <summary>Currently selected model ID, or null if none selected.</summary>
    string? SelectedModelId { get; }

    /// <summary>
    ///     The <see cref="TranscriptionModels" /> entry this engine uses in place of a saved model ID the
    ///     list lacks, for the host to show; the saved selection stays. Null when there is no substitute.
    /// </summary>
    // ReSharper disable once UnusedParameter.Global
    string? TranscriptionModelForUnlistedSelection(string modelId) => null;

    /// <summary>Whether this provider supports translation (audio to English).</summary>
    bool SupportsTranslation { get; }

    /// <summary>Whether this engine supports downloading and managing local model files.</summary>
    bool SupportsModelDownload => false;

    /// <summary>Whether this engine supports real-time streaming transcription via <see cref="IStreamingSession" />.</summary>
    bool SupportsStreaming => false;

    /// <summary>
    ///     Whether a streaming session opened with this dictation <paramref name="prompt" /> keeps everything in it, so
    ///     the stream may supply the final text. The host asks at recording start, only when
    ///     <see cref="SupportsStreaming" /> is true. Default: <see cref="SupportsStreaming" />.
    /// </summary>
    // ReSharper disable once UnusedParameter.Global
    bool SupportsStreamingForPrompt(string? prompt) => SupportsStreaming;

    /// <summary>
    ///     Whether the host may stream a dictation whose prompt <see cref="SupportsStreamingForPrompt" /> rejects, only
    ///     for live preview text. The host then opens the stream without the prompt and transcribes the complete
    ///     recording with the prompt for the final text. Default false: such a dictation gets no streaming
    ///     session. Hosts that predate this member never call it.
    /// </summary>
    // ReSharper disable once UnusedParameter.Global
    bool SupportsStreamingPreviewForPrompt(string? prompt) => false;

    /// <summary>Limits for dictionary terms added by the host; null uses the SDK default budget.</summary>
    DictionaryTermsBudget? DictionaryTermsBudget => null;

    /// <summary>
    ///     Whether the engine reads its <c>prompt</c> argument with <see cref="PluginTranscriptionPrompt.Parse" />.
    ///     When true, the host sends enabled dictionary terms, clipped to <see cref="DictionaryTermsBudget" />,
    ///     as an envelope on every transcription path, and opens streaming sessions with a prompt through
    ///     <see cref="StartStreamingWithLanguageHintsAndPromptAsync" />, where a single hint may be an
    ///     explicitly selected language. Default false: comma-separated terms, from the HTTP API only.
    /// </summary>
    // ReSharper disable once UnusedMember.Global
    bool SupportsStructuredDictionaryTerms => false;

    /// <summary>Whether the engine consumes every ordered language hint natively; otherwise the host sends the first hint only.</summary>
    // ReSharper disable once UnusedMember.Global
    bool SupportsLanguageHints => false;

    /// <summary>
    ///     Whether the host may send a whole batch transcription again after a transient failure (a rate limit,
    ///     server error or network blip). Engines that create a remote job and then poll it return false: replaying
    ///     the call would create, and bill, a second job. Default true.
    /// </summary>
    // ReSharper disable once UnusedMember.Global
    bool SupportsHostRetry => true;

    /// <summary>
    ///     Whether the host may split a recording the provider rejected as too large into chunks, transcribe each
    ///     separately and join their text. Return false while the output depends on the whole recording, for
    ///     example speaker labels that each request numbers afresh. Default true.
    /// </summary>
    // ReSharper disable once UnusedMember.Global
    bool SupportsHostSplitting => true;

    /// <summary>ISO language codes supported by this engine, or empty for all.</summary>
    IReadOnlyList<string> SupportedLanguages => [];

    /// <summary>Acceleration backends this engine can run on. Default: CPU only.</summary>
    IReadOnlyList<TranscriptionAccelerationBackend> SupportedAccelerationBackends =>
        [TranscriptionAccelerationBackend.Cpu];

    /// <summary>
    ///     Whether this engine downloads and preloads its own CUDA runtime on demand
    ///     during <see cref="LoadModelAsync(string, CancellationToken)" />, and falls back to CPU itself
    ///     (surfacing the reason via <see cref="AccelerationStatus" />) when the GPU
    ///     path can't be honored. When <c>true</c>, the host must not reject an
    ///     explicit <see cref="TranscriptionAccelerationBackend.NvidiaCuda" /> load
    ///     just because the CUDA runtime libraries aren't already installed on the
    ///     host — the plugin provisions them. Default: <c>false</c> (the engine relies
    ///     on a host-provided CUDA runtime).
    /// </summary>
    bool ProvisionsCudaRuntimeOnDemand => false;

    /// <summary>
    ///     For a self-provisioning engine (<see cref="ProvisionsCudaRuntimeOnDemand" />),
    ///     whether the CUDA runtime it needs is already fully available — every
    ///     required library either provided by the host system or already downloaded
    ///     into the cache. Pure inspection (no driver probe, no download), so the host
    ///     can poll it to decide whether CUDA can be selected now (<c>true</c>) or the
    ///     runtime still needs fetching (<c>false</c>, including the partial-install
    ///     case where only some libraries are present). Default: <c>false</c>.
    /// </summary>
    bool IsCudaRuntimeProvisioned => false;

    /// <summary>
    ///     Downloads and preloads only the CUDA runtime libraries this engine is still
    ///     missing (a no-op when <see cref="IsCudaRuntimeProvisioned" /> is already
    ///     <c>true</c>), reporting progress 0.0–1.0. Lets the host offer an explicit
    ///     "download CUDA runtime" action on a driver-only host instead of waiting for
    ///     the lazy <see cref="LoadModelAsync(string, IProgress{double}, CancellationToken)" />
    ///     path. Throws if the NVIDIA driver is unusable or the download fails — the
    ///     host surfaces the message. Default: no-op (engines that rely on a
    ///     host-provided runtime have nothing to fetch).
    /// </summary>
    // ReSharper disable UnusedParameter.Global
    Task EnsureCudaRuntimeReadyAsync(IProgress<double>? progress, CancellationToken ct)
        // ReSharper restore UnusedParameter.Global
    {
        return Task.CompletedTask;
    }

    /// <summary>
    ///     Deletes this engine's provisioned CUDA runtime caches (the shared CUDA math
    ///     libraries plus any per-engine GPU build) so the next CUDA load re-provisions
    ///     from scratch. Best-effort. Note: libraries already dlopen'd this session are
    ///     held until process exit, so a restart is required for a fresh re-download to
    ///     take effect. Default: no-op for engines that rely on a host-provided runtime
    ///     (nothing to clear); a self-provisioning engine
    ///     (<see cref="ProvisionsCudaRuntimeOnDemand" />) MUST override this — the default
    ///     throws rather than silently report a clear that never happened (which would
    ///     leave a corrupt cache in place and defeat the host's failure aggregation).
    /// </summary>
    // ReSharper disable once UnusedParameter.Global
    Task ClearCudaRuntimeAsync(CancellationToken ct)
    {
        if (ProvisionsCudaRuntimeOnDemand)
        {
            throw new NotSupportedException(
                $"{ProviderId} provisions its CUDA runtime on demand and must override "
                    + $"{nameof(ClearCudaRuntimeAsync)}."
            );
        }

        return Task.CompletedTask;
    }

    /// <summary>
    ///     Whether loading <paramref name="modelId" /> with <paramref name="preference" /> (never <c>Auto</c>)
    ///     would first download GPU files. The host then calls <see cref="DownloadAccelerationFilesAsync" />
    ///     before the load, so other models keep working and the user sees progress and can cancel. Only
    ///     inspects files: no download and no driver probe. Default: <c>false</c>.
    /// </summary>
    // ReSharper disable UnusedParameter.Global
    bool NeedsAccelerationDownload(string modelId, TranscriptionAccelerationPreference preference) => false;

    /// <summary>
    ///     Downloads the GPU files that <see cref="NeedsAccelerationDownload" /> reported missing, reporting
    ///     progress 0.0–1.0. Throws when the GPU can't be used or the download fails. May run while this
    ///     engine transcribes with another model.
    /// </summary>
    Task DownloadAccelerationFilesAsync(
        string modelId,
        TranscriptionAccelerationPreference preference,
        IProgress<double>? progress,
        CancellationToken ct
    ) => Task.CompletedTask;

    /// <summary>
    ///     Called before each load of a downloadable model. A non-null <paramref name="reason" /> says why
    ///     <see cref="DownloadAccelerationFilesAsync" /> just failed: the load must use the CPU and report it
    ///     in <see cref="AccelerationStatus" /> instead of trying the download again. Null clears it.
    /// </summary>
    void SetAccelerationDownloadFailure(string? reason) { }
    // ReSharper restore UnusedParameter.Global

    /// <summary>Acceleration preference last requested by the host. Default: Auto.</summary>
    // ReSharper disable once UnusedMember.Global
    TranscriptionAccelerationPreference AccelerationPreference =>
        TranscriptionAccelerationPreference.Auto;

    /// <summary>Reports what acceleration the engine actually loaded with.</summary>
    TranscriptionAccelerationStatus AccelerationStatus =>
        new(TranscriptionAccelerationBackend.Cpu, "Using CPU");

    /// <summary>Selects a transcription model by ID.</summary>
    void SelectModel(string modelId);

    /// <summary>Configures the preferred compute backend. Common values: "cpu", "cuda".</summary>
    // ReSharper disable once UnusedMember.Global
    // ReSharper disable once UnusedParameter.Global
    Task ConfigureComputeBackendAsync(string backend)
    {
        return Task.CompletedTask;
    }

    /// <summary>
    ///     Sets the resolved acceleration preference. The host resolves <c>Auto</c>
    ///     before calling, so plugins only ever see <c>Cpu</c> or <c>NvidiaCuda</c>.
    /// </summary>
    void SetAccelerationPreference(TranscriptionAccelerationPreference preference) { }

    /// <summary>Transcribes WAV audio data and returns the result.</summary>
    Task<PluginTranscriptionResult> TranscribeAsync(
        // ReSharper disable UnusedParameter.Global
        byte[] wavAudio,
        string? language,
        bool translate,
        string? prompt,
        CancellationToken ct
        // ReSharper restore UnusedParameter.Global
    );

    /// <summary>Transcribes WAV audio with ordered language hints.</summary>
    // ReSharper disable once UnusedMember.Global
    Task<PluginTranscriptionResult> TranscribeWithLanguageHintsAsync(
        byte[] wavAudio, IReadOnlyList<string> languageHints, bool translate, string? prompt, CancellationToken ct) =>
        TranscribeAsync(wavAudio, FirstLanguageHint(languageHints), translate, prompt, ct);

    /// <summary>Whether the given model's files are downloaded and ready to use.</summary>
    // ReSharper disable once UnusedParameter.Global
    bool IsModelDownloaded(string modelId)
    {
        return true;
    }

    /// <summary>Downloads model files for the given model ID, reporting progress 0.0–1.0.</summary>
    // ReSharper disable UnusedParameter.Global
    Task DownloadModelAsync(string modelId, IProgress<double>? progress, CancellationToken ct)
        // ReSharper restore UnusedParameter.Global
    {
        return Task.CompletedTask;
    }

    /// <summary>Loads a downloaded model into memory, preparing it for transcription.</summary>
    Task LoadModelAsync(string modelId, CancellationToken ct)
    {
        return Task.CompletedTask;
    }

    /// <summary>
    ///     Loads a downloaded model into memory, reporting provisioning/download
    ///     progress 0.0–1.0 via <paramref name="progress" /> — e.g. when a
    ///     self-provisioning engine fetches its CUDA runtime on first GPU use (see
    ///     <see cref="ProvisionsCudaRuntimeOnDemand" />). The host surfaces this as a
    ///     download progress bar instead of a static spinner. Default delegates to
    ///     <see cref="LoadModelAsync(string, CancellationToken)" /> (no progress), so
    ///     engines with nothing slow to provision need not override it.
    /// </summary>
    // ReSharper disable once UnusedParameter.Global
    Task LoadModelAsync(string modelId, IProgress<double>? progress, CancellationToken ct)
    {
        return LoadModelAsync(modelId, ct);
    }

    /// <summary>Deletes downloaded model files for the given model ID.</summary>
    // ReSharper disable UnusedParameter.Global
    Task DeleteModelAsync(string modelId, CancellationToken ct)
        // ReSharper restore UnusedParameter.Global
    {
        return Task.CompletedTask;
    }

    /// <summary>Opens a real-time streaming session; the host feeds PCM16 audio into it.
    ///     Only called when <see cref="SupportsStreaming" /> is true.</summary>
    // ReSharper disable once UnusedParameter.Global
    Task<IStreamingSession> StartStreamingAsync(string? language, CancellationToken ct)
    {
        throw new NotSupportedException();
    }

    /// <summary>Opens a real-time streaming session with ordered language hints.</summary>
    // ReSharper disable once UnusedMember.Global
    Task<IStreamingSession> StartStreamingWithLanguageHintsAsync(
        IReadOnlyList<string> languageHints, CancellationToken ct) =>
        StartStreamingAsync(FirstLanguageHint(languageHints), ct);

    /// <summary>
    /// Opens a real-time streaming session with ordered language hints and provider-specific
    /// prompt context. The default implementation preserves compatibility with plugins whose
    /// streaming transport does not consume prompt context.
    /// </summary>
    Task<IStreamingSession> StartStreamingWithLanguageHintsAndPromptAsync(
        IReadOnlyList<string> languageHints,
        string? prompt,
        CancellationToken ct) =>
        StartStreamingWithLanguageHintsAsync(languageHints, ct);

    /// <summary>Unloads the currently loaded model from memory to free resources.</summary>
    Task UnloadModelAsync()
    {
        return Task.CompletedTask;
    }

    /// <summary>
    ///     Transcribes audio with streaming progress updates via <paramref name="onProgress" />,
    ///     which receives partial transcription text and returns <c>false</c> to cancel.
    ///     Default delegates to <see cref="TranscribeAsync" />.
    /// </summary>
    Task<PluginTranscriptionResult> TranscribeStreamingAsync(
        byte[] wavAudio,
        string? language,
        bool translate,
        string? prompt,
        // ReSharper disable once UnusedParameter.Global
        Func<string, bool> onProgress,
        CancellationToken ct
    )
    {
        return TranscribeAsync(wavAudio, language, translate, prompt, ct);
    }

    /// <summary>Transcribes audio with progress updates and ordered language hints.</summary>
    // ReSharper disable once UnusedMember.Global
    Task<PluginTranscriptionResult> TranscribeStreamingWithLanguageHintsAsync(
        byte[] wavAudio, IReadOnlyList<string> languageHints, bool translate, string? prompt,
        Func<string, bool> onProgress, CancellationToken ct) =>
        TranscribeStreamingAsync(wavAudio, FirstLanguageHint(languageHints), translate, prompt, onProgress, ct);

    private static string? FirstLanguageHint(IReadOnlyList<string> languageHints) =>
        languageHints.FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value))?.Trim();
}
