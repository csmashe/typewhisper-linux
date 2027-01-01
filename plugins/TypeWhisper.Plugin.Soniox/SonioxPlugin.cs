// ReSharper disable MemberCanBePrivate.Global
// Plugin types are instantiated by the host via reflection and invoked through plugin interfaces
// and JSON settings binding; the analyzer cannot see those consumers, so these .Global inspections misfire.

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Helpers;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.Plugins.Shared.Catalog;
using TypeWhisper.Plugins.Shared.Net;

namespace TypeWhisper.Plugin.Soniox;

public sealed class SonioxPlugin
    : ITranscriptionEnginePlugin,
        ITranscriptionLanguageSelectionCapabilities,
        IPluginSettingsProvider,
        IPluginSettingsActions,
        IPluginLocalizationAware
{
    internal const string DefaultModelId = "default";

    internal const string DefaultRegionId = "us";
    private const string RegionSettingKey = "region";
    internal const string ModelSettingKey = "model";
    internal const string CatalogSettingKey = "model-catalog";
    internal const string RefreshModelsActionId = "refresh-models";
    internal const string ContextSettingKey = "transcriptionContext";

    // Soniox rejects a context above 8,000 tokens (about 10,000 English characters). Capping
    // characters at the token count leaves headroom for scripts that need about a token per
    // character. The free text leaves half for the terms.
    internal const int MaximumContextCharacters = 8_000;
    internal const int MaximumContextTextCharacters = 4_000;
    private const string ApiKeySecretName = "api-key";
    private const int MaxSubtitleSegmentCharacters = 84;
    private const int MinSentenceSegmentCharacters = 20;
    private const int MaximumErrorCharacters = 300;
    private const double MaxSubtitleSegmentDurationSeconds = 6.0;
    private const double SubtitleSegmentPauseSplitSeconds = 0.75;

    private static readonly TimeSpan s_pollLimit = TimeSpan.FromHours(2);

    // Short first delay so brief clips return fast; back off toward a cap so long
    // recordings do not hammer the API.
    private static readonly TimeSpan s_defaultInitialPollDelay = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan s_defaultMaxPollDelay = TimeSpan.FromSeconds(2);
    // Below the 5 s the host gives plugins to deactivate at quit.
    private static readonly TimeSpan s_defaultCleanupBudget = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan s_initialCleanupRetryDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan s_maxCleanupRetryDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan s_cleanupRetryWindow = TimeSpan.FromMinutes(30);
    // After a failed background refresh, wait before trying again so an offline machine does not
    // retry on every dictation.
    internal static readonly TimeSpan s_catalogRetryDelay = TimeSpan.FromMinutes(10);

    private static readonly IReadOnlyList<PluginModelInfo> s_models =
    [
        new(DefaultModelId, "Soniox Async")
        {
            IsRecommended = true,
        },
    ];

    // Keep complete: the host refuses any language missing here.
    // https://docs.soniox.com/stt/concepts/supported-languages
    private static readonly IReadOnlyList<string> s_languages =
    [
        "af", "ar", "az", "be", "bg", "bn", "bs", "ca", "cs", "cy", "da", "de", "el", "en", "es", "et",
        "eu", "fa", "fi", "fr", "gl", "gu", "he", "hi", "hr", "hu", "id", "is", "it", "ja", "kk", "kn",
        "ko", "lt", "lv", "mk", "ml", "mr", "ms", "nl", "no", "pa", "pl", "pt", "ro", "ru", "sk", "sl",
        "sq", "sr", "su", "sv", "sw", "ta", "te", "th", "tl", "tr", "uk", "ur", "uz", "vi", "zh",
    ];

    // Keys are issued per regional project and both REST and realtime hosts are regional.
    // https://soniox.com/docs/stt/data-residency
    internal static IReadOnlyList<SonioxRegion> AvailableRegions { get; } =
    [
        new(DefaultRegionId, "Settings.RegionUs", "https://api.soniox.com", "wss://stt-rt.soniox.com/transcribe-websocket"),
        new("eu", "Settings.RegionEu", "https://api.eu.soniox.com", "wss://stt-rt.eu.soniox.com/transcribe-websocket"),
        new("jp", "Settings.RegionJp", "https://api.jp.soniox.com", "wss://stt-rt.jp.soniox.com/transcribe-websocket"),
        new("in", "Settings.RegionIn", "https://api.in.soniox.com", "wss://stt-rt.in.soniox.com/transcribe-websocket"),
    ];

    private readonly HttpClient _httpClient;
    private readonly TimeSpan _initialPollDelay;
    private readonly TimeSpan _maxPollDelay;
    // Only tests set this; the app is bound by s_pollLimit.
    private readonly int _maxPollAttempts;
    private readonly TimeSpan _cleanupBudget;
    private readonly TimeSpan _regionProbeTimeout;
    private readonly SemaphoreSlim _apiKeyWriteLock = new(1, 1);
    private readonly Lock _cleanupChainLock = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly TimeProvider _clock;
    private readonly Lock _settingsLock = new();
    private readonly ModelCatalogAutoRefresh _catalogRefresh;
    private long _settingsVersion;
    private string _modelSelection = SonioxModels.Automatic;
    private string _transcriptionContext = "";
    private SonioxCatalog? _catalog;
    // True while the plugin is active, so a dictation, a settings change or the hourly check may start
    // a background refresh. Guarded by _settingsLock; deactivation clears it before it cancels the refresh.
    private bool _catalogRefreshActive;
    private int _manualRefreshes;
    // The retry deadline and the settings version it belongs to; both guarded by _settingsLock.
    private long _catalogRetryAfterTicks;
    private long _catalogRetryVersion;

    private IPluginHostServices? _host;
    private string _selectedModelId = DefaultModelId;

    public SonioxPlugin()
        : this(CreateHttpClient(), backgroundCatalogRefresh: ModelCatalogAutoRefresh.AllowedInThisProcess)
    {
    }

    internal SonioxPlugin(
        HttpClient httpClient,
        TimeSpan? pollDelay = null,
        int maxPollAttempts = int.MaxValue,
        TimeSpan? cleanupBudget = null,
        TimeSpan? regionProbeTimeout = null,
        TimeProvider? timeProvider = null,
        bool backgroundCatalogRefresh = false)
    {
        if (maxPollAttempts <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxPollAttempts), "Poll attempts must be positive.");

        var resolvedCleanupBudget = cleanupBudget ?? s_defaultCleanupBudget;
        if (resolvedCleanupBudget <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(cleanupBudget), "Cleanup budget must be positive.");

        var resolvedRegionProbeTimeout = regionProbeTimeout ?? TimeSpan.FromSeconds(10);
        if (resolvedRegionProbeTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(regionProbeTimeout), "Region probe timeout must be positive.");

        _regionProbeTimeout = resolvedRegionProbeTimeout;
        _httpClient = httpClient;
        _initialPollDelay = pollDelay ?? s_defaultInitialPollDelay;
        _maxPollDelay = pollDelay ?? s_defaultMaxPollDelay;
        _maxPollAttempts = maxPollAttempts;
        _cleanupBudget = resolvedCleanupBudget;
        _clock = timeProvider ?? TimeProvider.System;
        _catalogRefresh = new ModelCatalogAutoRefresh(backgroundCatalogRefresh, timeProvider);
    }

    // ITypeWhisperPlugin

    public string PluginId => "com.typewhisper.soniox";
    public string PluginName => "Soniox";
    public string PluginVersion => PluginBuildInfo.Version;

    public async Task ActivateAsync(IPluginHostServices host)
    {
        _host = host;
        ApiKey = NormalizeApiKey(await host.LoadSecretAsync(ApiKeySecretName));
        _selectedModelId = DefaultModelId;
        RegionId = NormalizeRegionId(host.GetSetting<string>(RegionSettingKey));
        _modelSelection = SonioxModels.NormalizeSelection(ReadSetting<string>(host, ModelSettingKey));
        _transcriptionContext = NormalizeContextText(ReadSetting<string>(host, ContextSettingKey)) ?? "";
        Volatile.Write(ref _catalog, SonioxModels.Sanitize(ReadSetting<SonioxCatalog>(host, CatalogSettingKey)));
        host.Log(PluginLogLevel.Info, $"Activated (configured={IsConfigured}, region={RegionId}, model={_modelSelection})");

        lock (_settingsLock)
            _catalogRefreshActive = true;
        // Loading at start drops a retired model before the first dictation; the hourly check covers an
        // app that runs for days without one.
        RefreshCatalogInBackgroundIfStale();
        _catalogRefresh.StartRechecks(RefreshCatalogInBackgroundIfStale);
    }

    // A damaged or outdated settings value must not keep the plugin from activating.
    private static T? ReadSetting<T>(IPluginHostServices host, string key)
    {
        try
        {
            return host.GetSetting<T>(key);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            return default;
        }
    }

    public async Task DeactivateAsync()
    {
        // Finish the first deletion attempts before the host (and then the HttpClient) go away.
        // CleanupAsync bounds them, and its background retries are not awaited here. A
        // transcription finishing mid-drain appends to the chain, so loop until it stops growing.
        await StopCatalogRefreshAsync();

        Task pending;
        do
        {
            lock (_cleanupChainLock)
            {
                pending = LastCleanupTask;
            }

            await pending;
        } while (!IsCleanupChainAt(pending));

        _host = null;
    }

    // ITranscriptionEnginePlugin

    public string ProviderId => "soniox";
    public string ProviderDisplayName => "Soniox";
    public bool IsConfigured => !string.IsNullOrEmpty(ApiKey);

    public IReadOnlyList<PluginModelInfo> TranscriptionModels => s_models;

    // ReSharper disable once ReturnTypeCanBeNotNullable -- matches the interface contract, which declares this member nullable.
    public string? SelectedModelId => _selectedModelId;

    public bool SupportsTranslation => false;
    // A batch call uploads, creates a remote job and polls it, so a host replay would bill a second job.
    public bool SupportsHostRetry => false;

    public bool SupportsStreaming => true;
    public bool SupportsLanguageHints => true;
    public IReadOnlyList<string> SupportedLanguages => s_languages;

    // Terms arrive as a list, so a term with a comma stays one Soniox context term.
    public bool SupportsStructuredDictionaryTerms => true;

    // The terms share Soniox's context allowance with the transcription context text.
    public DictionaryTermsBudget DictionaryTermsBudget =>
        new(MaxTotalChars: MaximumContextCharacters - TranscriptionContext.Length);
    public LanguageSelectionSupport AutomaticDetectionSupport => LanguageSelectionSupport.Supported;
    public LanguageSelectionSupport ExplicitSelectionSupport => LanguageSelectionSupport.Supported;

    public Task<IStreamingSession> StartStreamingAsync(string? language, CancellationToken ct) =>
        StartStreamingWithLanguageHintsAndPromptAsync(
            NormalizeLanguage(language) is { } l ? [l] : [], prompt: null, ct);

    public Task<IStreamingSession> StartStreamingWithLanguageHintsAsync(
        IReadOnlyList<string> languageHints, CancellationToken ct) =>
        StartStreamingWithLanguageHintsAndPromptAsync(languageHints, prompt: null, ct);

    public async Task<IStreamingSession> StartStreamingWithLanguageHintsAndPromptAsync(
        IReadOnlyList<string> languageHints, string? prompt, CancellationToken ct)
    {
        var settings = CaptureSettings();
        if (string.IsNullOrEmpty(settings.ApiKey))
            throw new PluginRequestException(Loc.L("Settings.NotConfiguredApiKeyRequired"), PluginRequestFailureKind.Configuration);

        RefreshCatalogInBackgroundIfStale();
        return await ConnectStreaming(
            settings.ApiKey,
            new Uri(settings.Region.RealtimeUrl),
            settings.RealtimeModelId,
            languageHints,
            CreateRequestContext(prompt, settings.ContextText),
            ct);
    }

    public void SelectModel(string modelId)
    {
        if (!string.Equals(modelId, DefaultModelId, StringComparison.Ordinal))
            throw new ArgumentException($"Unknown model: {modelId}");

        _selectedModelId = DefaultModelId;
    }

    public async Task<PluginTranscriptionResult> TranscribeAsync(
        byte[] wavAudio,
        string? language,
        bool translate,
        string? prompt,
        CancellationToken ct)
    {
        if (translate)
            throw new InvalidOperationException("Soniox does not support translation.");

        return await TranscribeCoreAsync(
            wavAudio, NormalizeLanguage(language) is { } l ? [l] : [], fallbackLanguage: NormalizeLanguage(language), prompt, ct);
    }

    // Soniox has no progress callback, so the polling preview is the batch call with every hint.
    public Task<PluginTranscriptionResult> TranscribeStreamingWithLanguageHintsAsync(
        byte[] wavAudio, IReadOnlyList<string> languageHints, bool translate, string? prompt,
        Func<string, bool> onProgress, CancellationToken ct) =>
        TranscribeWithLanguageHintsAsync(wavAudio, languageHints, translate, prompt, ct);

    // Hints are advisory, so none of them is claimed as the detected language when the
    // transcript itself carries no language; only an explicit single language is.
    public async Task<PluginTranscriptionResult> TranscribeWithLanguageHintsAsync(
        byte[] wavAudio, IReadOnlyList<string> languageHints, bool translate, string? prompt,
        CancellationToken ct)
    {
        if (translate)
            throw new InvalidOperationException("Soniox does not support translation.");

        return await TranscribeCoreAsync(wavAudio, languageHints, fallbackLanguage: null, prompt, ct);
    }

    private async Task<PluginTranscriptionResult> TranscribeCoreAsync(
        byte[] wavAudio, IReadOnlyList<string> languageHints, string? fallbackLanguage, string? prompt,
        CancellationToken ct)
    {
        // Snapshot the key and region once so a concurrent settings change can't swap the key
        // or the region out partway through the multi-request async flow below.
        var (apiKey, region, _, asyncModelId, _, contextText) = CaptureSettings();
        if (string.IsNullOrEmpty(apiKey))
            throw new PluginRequestException(Loc.L("Settings.NotConfiguredApiKeyRequired"), PluginRequestFailureKind.Configuration);

        RefreshCatalogInBackgroundIfStale();

        string? fileId = null;
        string? transcriptionId = null;

        try
        {
            fileId = await UploadFileAsync(wavAudio, region.BaseUrl, apiKey, ct);
            var normalizedLanguageHints = languageHints
                .Select(NormalizeLanguage)
                .Where(static language => language is not null)
                .Select(static language => language!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            transcriptionId = await CreateTranscriptionAsync(
                fileId, asyncModelId, normalizedLanguageHints, CreateRequestContext(prompt, contextText),
                region.BaseUrl, apiKey, ct);
            using var polling = new ProviderJobPolling(
                "Soniox", s_pollLimit, PollTimeoutMessage(transcriptionId), _clock, ct);
            var completedDetails = await WaitUntilCompletedAsync(polling, transcriptionId, region.BaseUrl, apiKey);
            var transcriptJson = await FetchTranscriptAsync(polling, transcriptionId, region.BaseUrl, apiKey);
            return ParseTranscript(transcriptJson, completedDetails, fallbackLanguage);
        }
        finally
        {
            StartCleanup(transcriptionId, fileId, region.BaseUrl, apiKey);
        }
    }

    // IPluginSettingsProvider

    public IReadOnlyList<PluginSettingDefinition> GetSettingDefinitions() =>
        [
            new(
                "api-key",
                Loc.L("Settings.ApiKey"),
                IsSecret: true,
                Description: Loc.L("Settings.ApiKeyDescription")),
            new(
                RegionSettingKey,
                Loc.L("Settings.Region"),
                Description: Loc.L("Settings.RegionDescription"),
                Options: AvailableRegions.Select(r => new PluginSettingOption(r.Id, Loc.L(r.LabelKey))).ToList(),
                Kind: PluginSettingKind.Dropdown),
            new(
                ModelSettingKey,
                Loc.L("Settings.Model"),
                Description: Loc.L("Settings.ModelDescription"),
                Options: ModelOptions(),
                Kind: PluginSettingKind.Dropdown),
            new(
                ContextSettingKey,
                Loc.L("Settings.TranscriptionContext"),
                Placeholder: Loc.L("Settings.TranscriptionContextPlaceholder"),
                Description: Loc.L("Settings.TranscriptionContextDescription", MaximumContextTextCharacters),
                Kind: PluginSettingKind.Multiline),
        ];

    private List<PluginSettingOption> ModelOptions()
    {
        var models = CurrentCatalog?.SttModels;
        var automatic = SonioxModels.VersionKey(SonioxModels.PreferredSttModelId(models, SonioxModels.RealtimeMode));
        var versions = SonioxModels.SelectableVersions(models).ToList();
        // Without a cached list, v6 is the one version known to exist. The host's dropdown still
        // shows a saved pin that the list no longer offers.
        if (models is null)
            versions.Add(SonioxModels.VersionKey(SonioxModels.FallbackRealtimeModelId)!);

        return
        [
            new PluginSettingOption(SonioxModels.Automatic, Loc.L("Settings.ModelAutomatic", automatic ?? "")),
            .. versions.Select(version => new PluginSettingOption(version, version)),
        ];
    }

    public Task<string?> GetSettingValueAsync(string key, CancellationToken ct = default) =>
        Task.FromResult(
            key switch
            {
                "api-key" => ApiKey,
                RegionSettingKey => RegionId,
                ModelSettingKey => ModelSelection,
                ContextSettingKey => TranscriptionContext,
                _ => null,
            });

    public async Task SetSettingValueAsync(string key, string? value, CancellationToken ct = default)
    {
        switch (key)
        {
            case "api-key":
                await SetApiKeyAsync(value ?? string.Empty);
                break;
            case RegionSettingKey:
                SetRegion(value);
                break;
            case ModelSettingKey:
                SetModelSelection(value);
                break;
            case ContextSettingKey:
                SetTranscriptionContext(value);
                break;
        }
    }

    public async Task<PluginSettingsValidationResult?> ValidateAsync(CancellationToken ct = default)
    {
        var probed = CaptureSettings();
        if (string.IsNullOrEmpty(probed.ApiKey))
            return new PluginSettingsValidationResult(false, Loc.L("Settings.ApiKeyRequired"));

        var (failure, detected, modelsJson) = await DetectRegionAsync(probed.ApiKey, probed.Region, ct);
        if (detected is null || modelsJson is null)
            return new PluginSettingsValidationResult(false, Loc.L(failure switch
            {
                KeyCheckFailure.Rejected => "Settings.ApiKeyRejected",
                KeyCheckFailure.Unavailable => "Settings.ApiKeyUnavailable",
                KeyCheckFailure.MissingPermission => "Settings.ApiKeyMissingModelListing",
                _ => "Settings.ApiKeyInvalid",
            }));

        var detectedLabel = Loc.L(ResolveRegion(detected).LabelKey);
        // The probe already fetched the model list. One that doesn't parse leaves the cache alone;
        // the key is still valid.
        var catalog = TryParseCatalog(detected, modelsJson);
        lock (_settingsLock)
        {
            // The probes can take a while; if the key or region was saved again meanwhile (even
            // back to the same values), the result belongs to the settings that were probed and
            // must neither be reported nor persisted.
            if (_settingsVersion != probed.Version)
                return new PluginSettingsValidationResult(false, Loc.L("Settings.SettingsChangedDuringProbe"));

            var switched = detected != probed.Region.Id;
            if (switched)
                SetRegionLocked(detected);

            if (catalog is not null)
                CommitCatalogLocked(catalog);

            return switched
                ? new PluginSettingsValidationResult(true, Loc.L("Settings.ApiKeyValidRegionSwitched", detectedLabel))
                : new PluginSettingsValidationResult(true, Loc.L("Settings.ApiKeyValidRegion", detectedLabel));
        }
    }

    // IPluginSettingsActions

    public IReadOnlyList<PluginSettingsAction> GetSettingsActions() =>
    [
        new(
            RefreshModelsActionId,
            Loc.L("Settings.RefreshModels"),
            Loc.L("Settings.RefreshModelsDescription"),
            IsEnabled: IsConfigured),
    ];

    public async Task<PluginSettingsValidationResult> ExecuteSettingsActionAsync(string actionId, CancellationToken ct)
    {
        if (actionId != RefreshModelsActionId)
            throw new ArgumentException($"Unknown settings action: {actionId}", nameof(actionId));

        if (!IsConfigured)
            return new PluginSettingsValidationResult(false, Loc.L("Settings.ApiKeyRequired"));

        SonioxCatalog catalog;
        try
        {
            catalog = await RefreshCatalogAsync(ct);
        }
        catch (PluginRequestException ex)
        {
            return new PluginSettingsValidationResult(false, ex.Message);
        }
        catch (JsonException)
        {
            return new PluginSettingsValidationResult(false, Loc.L("Settings.ModelListInvalid"));
        }
        catch (TimeoutException)
        {
            return new PluginSettingsValidationResult(false, Loc.L("Settings.ModelListTimeout"));
        }
        catch (SettingsChangedException)
        {
            return new PluginSettingsValidationResult(false, Loc.L("Settings.SettingsChangedDuringProbe"));
        }

        return new PluginSettingsValidationResult(
            true,
            Loc.L(
                "Settings.ModelsRefreshed",
                SonioxModels.PreferredSttModelId(catalog.SttModels, SonioxModels.RealtimeMode),
                SonioxModels.PreferredSttModelId(catalog.SttModels, SonioxModels.AsyncMode)));
    }

    // Settings support

    internal string? ApiKey { get; private set; }

    /// <summary>Tests await this task to observe background cleanup deterministically.</summary>
    internal Task LastCleanupTask { get; private set; } = Task.CompletedTask;

    private IPluginLocalization? _injectedLocalization;

    public void SetLocalization(IPluginLocalization localization) =>
        _injectedLocalization = localization;

    // Prefer the host's localization once activated; fall back to the catalog
    // injected at load so settings labels/validation resolve even when this
    // plugin is disabled (never activated, so _host is null).
    internal IPluginLocalization? Loc => _host?.Localization ?? _injectedLocalization;

    internal sealed record SonioxRegion(string Id, string LabelKey, string BaseUrl, string RealtimeUrl);

    internal string RegionId { get; private set; } = DefaultRegionId;
    internal SonioxRegion Region => ResolveRegion(RegionId);

    /// <summary>
    /// The key, region and resolved models at one instant, plus the settings version. Request flows
    /// use one snapshot so a save can't mix a new key with an old region; validation and catalog
    /// refreshes commit only while the version is unchanged.
    /// </summary>
    internal readonly record struct SettingsSnapshot(
        string? ApiKey, SonioxRegion Region, long Version, string AsyncModelId, string RealtimeModelId,
        string ContextText);

    internal SettingsSnapshot CaptureSettings()
    {
        lock (_settingsLock)
        {
            var models = CurrentCatalog?.SttModels;
            return new SettingsSnapshot(
                ApiKey,
                Region,
                _settingsVersion,
                SonioxModels.ResolveSttModelId(_modelSelection, models, SonioxModels.AsyncMode),
                SonioxModels.ResolveSttModelId(_modelSelection, models, SonioxModels.RealtimeMode),
                _transcriptionContext);
        }
    }

    internal string ModelSelection
    {
        get
        {
            lock (_settingsLock)
            {
                return _modelSelection;
            }
        }
    }

    internal string TranscriptionContext
    {
        get
        {
            lock (_settingsLock)
            {
                return _transcriptionContext;
            }
        }
    }

    internal void SetTranscriptionContext(string? text)
    {
        lock (_settingsLock)
        {
            var normalized = NormalizeContextText(text) ?? "";
            if (_transcriptionContext == normalized)
                return;

            _host?.SetSetting(ContextSettingKey, normalized);
            _transcriptionContext = normalized;
        }
    }

    internal static string? NormalizeContextText(string? text)
    {
        var trimmed = text?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return null;

        return trimmed.Length <= MaximumContextTextCharacters
            ? trimmed
            : trimmed[..MaximumContextTextCharacters].TrimEnd();
    }

    /// <summary>
    /// Builds Soniox's <c>context</c> from the prompt's dictionary terms and the context text. Prompt
    /// text is not sent: on the API path it can be the host's language-hint sentence, already in
    /// <c>language_hints</c>. Terms are clipped again because the context text may have grown since
    /// the host applied the budget.
    /// </summary>
    internal static IReadOnlyDictionary<string, object>? CreateRequestContext(string? prompt, string? contextText)
    {
        var text = NormalizeContextText(contextText);
        var terms = PluginDictionaryTerms.Clip(
            PluginTranscriptionPrompt.Parse(prompt).DictionaryTerms,
            new DictionaryTermsBudget(MaxTotalChars: MaximumContextCharacters - (text?.Length ?? 0)));

        var context = new Dictionary<string, object>(StringComparer.Ordinal);
        if (terms.Count > 0)
            context["terms"] = terms.ToArray();
        if (text is not null)
            context["text"] = text;
        return context.Count == 0 ? null : context;
    }

    /// <summary>The cached model list, but only for the region it was loaded from.</summary>
    internal SonioxCatalog? CurrentCatalog =>
        Volatile.Read(ref _catalog) is { } catalog && catalog.Region == RegionId ? catalog : null;

    internal void SetModelSelection(string? selection)
    {
        lock (_settingsLock)
        {
            var normalized = SonioxModels.NormalizeSelection(selection);
            if (_modelSelection == normalized)
                return;

            _host?.SetSetting(ModelSettingKey, normalized);
            _modelSelection = normalized;
        }
    }

    private static SonioxRegion ResolveRegion(string? id) =>
        AvailableRegions.FirstOrDefault(region =>
            string.Equals(region.Id, id?.Trim(), StringComparison.OrdinalIgnoreCase))
        ?? AvailableRegions[0];

    private static string NormalizeRegionId(string? id) => ResolveRegion(id).Id;

    internal void SetRegion(string? regionId)
    {
        bool changed;
        lock (_settingsLock)
        {
            changed = SetRegionLocked(regionId);
        }

        // The cached list belongs to the previous region, so the new region's list loads right away.
        if (changed)
            StartCatalogRefresh(onlyIfStale: false);
    }

    private bool SetRegionLocked(string? regionId)
    {
        var normalized = NormalizeRegionId(regionId);
        if (RegionId == normalized)
            return false;

        // Persist first so a failing settings store leaves the live region untouched and the
        // same value can be saved again.
        _host?.SetSetting(RegionSettingKey, normalized);
        RegionId = normalized;
        _settingsVersion++;
        // A refresh still loading the previous region's list could not save it anyway.
        _catalogRefresh.Cancel();
        return true;
    }

    /// <summary>Opens the realtime session; tests replace it to observe the endpoint and model the plugin picks.</summary>
    internal Func<string, Uri, string, IReadOnlyList<string>, IReadOnlyDictionary<string, object>?, CancellationToken, Task<IStreamingSession>> ConnectStreaming { get; set; } =
        static async (apiKey, realtimeUri, model, languageHints, context, ct) =>
            await SonioxStreamingSession.ConnectAsync(apiKey, realtimeUri, model, languageHints, context, ct);

    internal async Task<string?> DetectRegionAsync(string apiKey, CancellationToken ct = default) =>
        (await DetectRegionAsync(apiKey, Region, ct)).RegionId;

    // Ordered: when no region accepts the key, the highest value of all regions is reported.
    private enum KeyCheckFailure
    {
        Rejected,
        Other,
        Unavailable,
        MissingPermission,
    }

    /// <summary>The region whose model list accepted the key, with that list's JSON, or why none did.</summary>
    private async Task<(KeyCheckFailure Failure, string? RegionId, string? ModelsJson)> DetectRegionAsync(
        string apiKey, SonioxRegion selected, CancellationToken ct)
    {
        var normalized = NormalizeApiKey(apiKey);
        if (normalized is null)
            return (KeyCheckFailure.Other, null, null);

        var failure = KeyCheckFailure.Rejected;
        // The selected region answers in one request normally; a key only works in its own
        // region, so the fallback sweep is a correction, not a guess.
        foreach (var region in AvailableRegions.Where(r => r.Id != selected.Id).Prepend(selected))
        {
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            probeCts.CancelAfter(_regionProbeTimeout);
            try
            {
                var (regionFailure, modelsJson) = await ProbeModelsAsync(region.BaseUrl, normalized, probeCts.Token);
                if (modelsJson is not null)
                    return (default, region.Id, modelsJson);
                failure = Worse(failure, regionFailure);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // This region's probe timed out; the next one may still answer.
                failure = Worse(failure, KeyCheckFailure.Unavailable);
            }
        }

        return (failure, null, null);

        static KeyCheckFailure Worse(KeyCheckFailure a, KeyCheckFailure b) => a > b ? a : b;
    }

    internal async Task SetApiKeyAsync(string apiKey)
    {
        var normalized = NormalizeApiKey(apiKey);
        IPluginHostServices? hostToNotify = null;

        await _apiKeyWriteLock.WaitAsync();
        try
        {
            var wasConfigured = IsConfigured;
            var changed = !string.Equals(ApiKey, normalized, StringComparison.Ordinal);

            if (!changed)
                return;

            if (_host is not null)
            {
                if (normalized is null)
                    await _host.DeleteSecretAsync(ApiKeySecretName);
                else
                    await _host.StoreSecretAsync(ApiKeySecretName, normalized);

                hostToNotify = _host;
            }

            // Update in-memory state after the persistence call succeeds so a
            // failing secret store leaves the live key untouched. The write shares the region's
            // lock so snapshots never pair a new key with an old region.
            lock (_settingsLock)
            {
                ApiKey = normalized;
                _settingsVersion++;
                // A refresh started with the previous key could not save its list anyway.
                _catalogRefresh.Cancel();
            }

            if (wasConfigured == IsConfigured)
                hostToNotify = null;
        }
        finally
        {
            _apiKeyWriteLock.Release();
        }

        hostToNotify?.NotifyCapabilitiesChanged();
        // Soniox lists the same models for every key of a region, so the cached list stays until the
        // new key's list arrives.
        StartCatalogRefresh(onlyIfStale: false);
    }

    internal async Task<bool> ValidateApiKeyAsync(string apiKey, CancellationToken ct = default)
    {
        var normalized = NormalizeApiKey(apiKey);
        if (normalized is null)
            return false;

        return (await ProbeModelsAsync(Region.BaseUrl, normalized, ct)).ModelsJson is not null;
    }

    /// <summary>Returns the region's model list JSON when the key authenticates there, otherwise why not.</summary>
    private async Task<(KeyCheckFailure Failure, string? ModelsJson)> ProbeModelsAsync(string baseUrl, string apiKey, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/v1/models");
            AddAuthorization(request, apiKey);
            using var response = await _httpClient.SendAsync(request, ct);
            if (response.IsSuccessStatusCode)
                return (default, await response.Content.ReadAsStringAsync(ct));

            return ((int)response.StatusCode switch
            {
                401 => KeyCheckFailure.Rejected,
                403 when IsPermissionDenied(await response.Content.ReadAsByteArrayAsync(ct)) => KeyCheckFailure.MissingPermission,
                408 or 429 or >= 500 and <= 599 => KeyCheckFailure.Unavailable,
                _ => KeyCheckFailure.Other,
            }, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or PluginRequestException)
        {
            return (KeyCheckFailure.Unavailable, null);
        }
        catch (TaskCanceledException)
        {
            return (KeyCheckFailure.Unavailable, null);
        }
        catch (FormatException)
        {
            return (KeyCheckFailure.Other, null);
        }
    }

    private static bool IsPermissionDenied(byte[] body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("error_type", out var type)
                && type.ValueKind == JsonValueKind.String
                && type.ValueEquals("permission_denied");
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // Model catalog

    /// <summary>Loads the selected region's model list and caches it for that region.</summary>
    internal async Task<SonioxCatalog> RefreshCatalogAsync(CancellationToken ct)
    {
        // Keep hourly checks and dictations from starting another refresh after cancellation
        // but before the manual request has saved its list.
        lock (_settingsLock)
            _manualRefreshes++;

        try
        {
            _catalogRefresh.Cancel();
            return await RefreshCatalogAsync(automatic: false, ct);
        }
        finally
        {
            lock (_settingsLock)
                _manualRefreshes--;
        }
    }

    private async Task<SonioxCatalog> RefreshCatalogAsync(bool automatic, CancellationToken ct)
    {
        var settings = CaptureSettings();
        if (string.IsNullOrEmpty(settings.ApiKey))
            throw new PluginRequestException(Loc.L("Settings.NotConfiguredApiKeyRequired"), PluginRequestFailureKind.Configuration);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(_regionProbeTimeout);
        string json;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{settings.Region.BaseUrl}/v1/models");
            AddAuthorization(request, settings.ApiKey);
            json = await SendJsonAsync(request, "Soniox model list", timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("Soniox did not return its model list in time.");
        }

        var models = SonioxModels.ParseSttModels(json);
        if (models.Count == 0)
            throw new JsonException("Soniox returned no transcription models.");

        var catalog = new SonioxCatalog(settings.Region.Id, _catalogRefresh.UtcNow, models);
        lock (_settingsLock)
        {
            // A list fetched with a key or region the user has since replaced must not be cached.
            if (_settingsVersion != settings.Version)
                throw new SettingsChangedException();

            // Deactivation clears the flag and cancels the background refresh under this lock, so a
            // cancelled result arrived too late.
            if (automatic && (!_catalogRefreshActive || ct.IsCancellationRequested))
                throw new OperationCanceledException(ct);

            CommitCatalogLocked(catalog);
        }

        return catalog;
    }

    private SonioxCatalog? TryParseCatalog(string regionId, string modelsJson)
    {
        try
        {
            var models = SonioxModels.ParseSttModels(modelsJson);
            return models.Count == 0 ? null : new SonioxCatalog(regionId, _catalogRefresh.UtcNow, models);
        }
        catch (JsonException ex)
        {
            _host?.Log(PluginLogLevel.Warning, $"Soniox model list could not be read: {ex.Message}");
            return null;
        }
    }

    private void CommitCatalogLocked(SonioxCatalog catalog)
    {
        _host?.SetSetting(CatalogSettingKey, catalog);
        Volatile.Write(ref _catalog, catalog);
        _catalogRetryAfterTicks = 0;
    }

    /// <summary>
    /// Starts a background refresh when no list is cached for this region, the cached one is a day
    /// old or its date lies in the future. Runs on activation, every hour while the plugin is active
    /// and whenever Soniox is used; the current request keeps the cached list or the built-in v6
    /// fallback.
    /// </summary>
    private void RefreshCatalogInBackgroundIfStale() => StartCatalogRefresh(onlyIfStale: true);

    /// <summary>
    /// Starts a background refresh. <paramref name="onlyIfStale" /> is false after a key or region
    /// change, which replaces a running refresh and skips the pause after a failure.
    /// </summary>
    private void StartCatalogRefresh(bool onlyIfStale)
    {
        var host = _host;
        if (host is null || !_catalogRefresh.Enabled)
            return;

        // Under the lock deactivation takes to stop the refreshes: this either starts its refresh
        // before deactivation cancels it, or starts none.
        lock (_settingsLock)
        {
            if (!_catalogRefreshActive || !IsConfigured)
                return;

            var version = _settingsVersion;
            if (onlyIfStale)
            {
                if (_manualRefreshes > 0 || !_catalogRefresh.IsStale(CurrentCatalog?.FetchedAt))
                    return;

                // One refresh at a time, and after a failure a pause, so a dictation never waits for
                // or repeats one. A failure backs off only the key and region it failed with.
                if (!_catalogRefresh.Current.IsCompleted
                    || (_catalogRetryVersion == version
                        && _catalogRefresh.UtcNow.UtcTicks < _catalogRetryAfterTicks))
                    return;
            }

            _catalogRefresh.Start(
                async ct =>
                {
                    await RefreshCatalogAsync(automatic: true, ct);
                    // An open settings panel reloads so the Automatic label and versions match the new list.
                    host.NotifyCapabilitiesChanged();
                },
                ex => OnCatalogRefreshFailed(host, version, ex));
        }
    }

    private void OnCatalogRefreshFailed(IPluginHostServices host, long version, Exception ex)
    {
        lock (_settingsLock)
        {
            // Versions only grow, so this also skips a refresh that failed because the settings
            // changed under it.
            if (_settingsVersion == version)
            {
                _catalogRetryVersion = version;
                _catalogRetryAfterTicks = (_catalogRefresh.UtcNow + s_catalogRetryDelay).UtcTicks;
            }
        }

        host.Log(PluginLogLevel.Warning, $"Soniox model list refresh failed: {ex.Message}");
    }

    /// <summary>Stops the hourly checks, cancels a running refresh and waits for it to end.</summary>
    private Task StopCatalogRefreshAsync()
    {
        lock (_settingsLock)
            _catalogRefreshActive = false;

        _catalogRefresh.StopRechecks();
        _catalogRefresh.Cancel();
        return _catalogRefresh.Current;
    }

    /// <summary>Tests await this task to observe the background catalog refresh deterministically.</summary>
    internal Task CatalogRefreshTask => _catalogRefresh.Current;

    private sealed class SettingsChangedException() : Exception("Soniox settings changed while the model list was loading.");

    private async Task<string> UploadFileAsync(byte[] wavAudio, string baseUrl, string apiKey, CancellationToken ct)
    {
        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(wavAudio);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(fileContent, "file", "audio.wav");

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1/files");
        AddAuthorization(request, apiKey);
        request.Content = form;

        var json = await SendJsonAsync(request, "Soniox file upload", ct);
        using var doc = JsonDocument.Parse(json);
        return GetString(doc.RootElement, "id")
            ?? throw new InvalidOperationException("Soniox file upload response did not include a file id.");
    }

    private async Task<string> CreateTranscriptionAsync(
        string fileId,
        string model,
        List<string> languageHints,
        IReadOnlyDictionary<string, object>? context,
        string baseUrl,
        string apiKey,
        CancellationToken ct)
    {
        var payload = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["file_id"] = fileId,
            // Tokens carry a language only when identification is on.
            ["enable_language_identification"] = true,
        };

        if (languageHints.Count > 0)
            payload["language_hints"] = languageHints;

        if (context is not null)
            payload["context"] = context;

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1/transcriptions");
        AddAuthorization(request, apiKey);
        request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

        var json = await SendJsonAsync(request, "Soniox transcription creation", ct);
        using var doc = JsonDocument.Parse(json);
        return GetString(doc.RootElement, "id")
            ?? throw new InvalidOperationException("Soniox transcription response did not include a transcription id.");
    }

    private async Task<JsonElement> WaitUntilCompletedAsync(
        ProviderJobPolling polling, string transcriptionId, string baseUrl, string apiKey)
    {
        var delay = _initialPollDelay;
        for (var attempt = 0; attempt < _maxPollAttempts; attempt++)
        {
            var json = await polling.GetJsonAsync(async token =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/v1/transcriptions/{transcriptionId}");
                AddAuthorization(request, apiKey);
                return await SendJsonAsync(request, "Soniox transcription status", token);
            });
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var status = GetString(root, "status");

            if (string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase))
                return root.Clone();

            // Soniox's documentation names both.
            if (string.Equals(status, "error", StringComparison.OrdinalIgnoreCase)
                || string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase))
                throw JobFailed(root, apiKey);

            if (attempt >= _maxPollAttempts - 1 || delay <= TimeSpan.Zero)
                continue;

            await polling.DelayAsync(delay);
            delay = NextPollDelay(delay, _maxPollDelay);
        }

        throw new TimeoutException(PollTimeoutMessage(transcriptionId));
    }

    private static string PollTimeoutMessage(string transcriptionId) =>
        $"Soniox transcription {transcriptionId} did not complete within the configured polling window.";

    internal static TimeSpan NextPollDelay(TimeSpan current, TimeSpan max) =>
        TimeSpan.FromTicks((long)Math.Min(current.Ticks * 1.5, max.Ticks));

    private Task<string> FetchTranscriptAsync(
        ProviderJobPolling polling, string transcriptionId, string baseUrl, string apiKey) =>
        polling.GetJsonAsync(async token =>
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                $"{baseUrl}/v1/transcriptions/{transcriptionId}/transcript");
            AddAuthorization(request, apiKey);

            return await SendJsonAsync(request, "Soniox transcript retrieval", token);
        });

    private async Task<string> SendJsonAsync(HttpRequestMessage request, string operation, CancellationToken ct)
    {
        using var response = await OpenAiApiHelper.SendWithErrorHandlingAsync(
            _httpClient, request, HttpCompletionOption.ResponseContentRead, ct,
            (errorResponse, errorBody) => $"{operation} error {(int)errorResponse.StatusCode}: {ExtractApiError(errorBody)}");
        var json = await response.Content.ReadAsStringAsync(ct);

        return json;
    }

    private bool IsCleanupChainAt(Task task)
    {
        lock (_cleanupChainLock)
        {
            return ReferenceEquals(LastCleanupTask, task);
        }
    }

    private void StartCleanup(string? transcriptionId, string? fileId, string baseUrl, string apiKey)
    {
        List<RemoteItem> items = [];
        if (transcriptionId is not null)
            items.Add(new RemoteItem("transcription", $"{baseUrl}/v1/transcriptions/{transcriptionId}", apiKey));
        if (fileId is not null)
            items.Add(new RemoteItem("file", $"{baseUrl}/v1/files/{fileId}", apiKey));
        if (items.Count == 0)
            return;

        // Captured because the retries can outlive the activation.
        var host = _host;
        var cleanup = Task.Run(() => CleanupAsync(items, host));
        // Chain rather than replace so an overlapping transcription's cleanup is never lost
        // and DeactivateAsync can drain every pending deletion.
        lock (_cleanupChainLock)
        {
            LastCleanupTask = Task.WhenAll(LastCleanupTask, cleanup);
        }
    }

    private async Task CleanupAsync(List<RemoteItem> items, IPluginHostServices? host)
    {
        try
        {
            var remaining = await DeleteAsync(items, host, logRetryable: true, _disposeCts.Token);
            // Not awaited: DeactivateAsync waits for this task without a limit of its own.
            if (remaining.Count > 0)
                _ = RetryCleanupAsync(remaining, host).ContinueWith(
                    static faulted => _ = faulted.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted,
                    TaskScheduler.Default);
        }
        catch (OperationCanceledException)
        {
            // Disposed.
        }
    }

    private async Task RetryCleanupAsync(List<RemoteItem> remaining, IPluginHostServices? host)
    {
        using var windowCts = new CancellationTokenSource(s_cleanupRetryWindow, _clock);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(windowCts.Token, _disposeCts.Token);
        var delay = s_initialCleanupRetryDelay;

        try
        {
            while (remaining.Count > 0)
            {
                await Task.Delay(delay, _clock, linkedCts.Token);
                remaining = await DeleteAsync(remaining, host, logRetryable: false, linkedCts.Token);
                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, s_maxCleanupRetryDelay.Ticks));
            }
        }
        catch (OperationCanceledException)
        {
            var names = string.Join(" and ", remaining.Select(static item => item.Name));
            if (_disposeCts.IsCancellationRequested)
                host?.Log(PluginLogLevel.Info, $"Soniox cleanup stopped with the plugin before deleting {names}.");
            else
                host?.Log(
                    PluginLogLevel.Warning,
                    $"Soniox cleanup gave up on deleting {names} after {s_cleanupRetryWindow.TotalMinutes:0} minutes.");
        }
    }

    /// <summary>Tries to delete every item at once and returns those worth another attempt.</summary>
    private async Task<List<RemoteItem>> DeleteAsync(
        List<RemoteItem> items, IPluginHostServices? host, bool logRetryable, CancellationToken ct)
    {
        var retry = await Task.WhenAll(items.Select(item => ShouldRetryDeleteAsync(item, host, logRetryable, ct)));
        return items.Where((_, index) => retry[index]).ToList();
    }

    // Logs only status codes and error kinds: a response or exception message could echo the key or transcript text.
    private async Task<bool> ShouldRetryDeleteAsync(
        RemoteItem item, IPluginHostServices? host, bool logRetryable, CancellationToken ct)
    {
        using var budgetCts = new CancellationTokenSource(_cleanupBudget, _clock);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(budgetCts.Token, ct);
        string reason;
        var retry = true;

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Delete, item.Uri);
            AddAuthorization(request, item.ApiKey);
            // The status is enough; a stalled body must not turn it into a retry.
            using var response = await _httpClient.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token);
            if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotFound)
                return false;

            // 409 means the job is still running.
            retry = response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.TooManyRequests
                || (int)response.StatusCode >= 500;
            reason = $"HTTP {(int)response.StatusCode}";
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // Disposal also closes the HttpClient, which can surface as another exception type.
            throw new OperationCanceledException(ct);
        }
        catch (HttpRequestException ex)
        {
            reason = $"network error ({ex.HttpRequestError})";
        }
        catch (OperationCanceledException)
        {
            reason = "the request timed out";
        }
        catch (Exception ex)
        {
            retry = false;
            reason = ex.GetType().Name;
        }

        if (!retry)
            host?.Log(PluginLogLevel.Warning, $"Soniox cleanup could not delete {item.Name}: {reason}.");
        else if (logRetryable)
            host?.Log(PluginLogLevel.Warning, $"Soniox cleanup could not delete {item.Name} yet, retrying: {reason}.");

        return retry;
    }

    internal static PluginTranscriptionResult ParseTranscript(
        string transcriptJson,
        JsonElement completedDetails,
        string? fallbackLanguage)
    {
        using var doc = JsonDocument.Parse(transcriptJson);
        var root = doc.RootElement;
        var text = GetString(root, "text")?.Trim() ?? "";
        var duration = TryGetDouble(completedDetails, "audio_duration_ms", out var durationMs)
            ? durationMs / 1000.0
            : 0.0;

        var segmentTokens = new List<SonioxTimedToken>();
        string? detectedLanguage = null;
        var transcriptCursor = 0;

        // ReSharper disable once InvertIf -- subjective nesting-style suggestion; kept as-is.
        if (root.TryGetProperty("tokens", out var tokens)
            && tokens.ValueKind == JsonValueKind.Array)
        {
            foreach (var token in tokens.EnumerateArray())
            {
                var tokenText = GetString(token, "text");
                if (string.IsNullOrWhiteSpace(tokenText))
                    continue;

                detectedLanguage ??= GetString(token, "language");

                var hasDuration = TryGetDouble(token, "start_ms", out var startMs)
                    & TryGetDouble(token, "end_ms", out var endMs)
                    && endMs > startMs;
                var previousCursor = transcriptCursor;
                var displayText = ResolveDisplayText(text, tokenText, ref transcriptCursor);

                // Soniox occasionally emits zero/inverted ranges that would corrupt subtitle
                // timing. Such a token keeps its text, if the transcript has it, but not its times.
                if (!hasDuration)
                {
                    if (transcriptCursor > previousCursor)
                        segmentTokens.Add(new SonioxTimedToken(displayText, 0, 0));
                    continue;
                }

                var start = startMs / 1000.0;
                var end = endMs / 1000.0;
                if (!string.IsNullOrWhiteSpace(displayText))
                    segmentTokens.Add(new SonioxTimedToken(displayText, start, end));

                duration = Math.Max(duration, end);
            }
        }

        return new PluginTranscriptionResult(text, detectedLanguage ?? fallbackLanguage, duration, NoSpeechProbability: null)
        {
            Segments = BuildSubtitleSegments(
                SonioxWords.Join(segmentTokens, MaxSubtitleSegmentCharacters, MaxSubtitleSegmentDurationSeconds)),
        };
    }

    // Groups whole words into subtitle-sized segments: breaks on a
    // pause, at a sentence terminator (once long enough), or when a segment grows
    // past the character/duration caps. Without this each word would become its
    // own one-word subtitle cue.
    private static List<PluginTranscriptionSegment> BuildSubtitleSegments(IReadOnlyList<SonioxTimedToken> words)
    {
        var segments = new List<PluginTranscriptionSegment>();
        var text = new StringBuilder();
        var start = 0.0;
        var end = 0.0;
        var hasSegment = false;

        foreach (var word in words)
        {
            if (hasSegment && ShouldStartNewSubtitleSegment(word, text, start, end))
                FlushSegment();

            if (!hasSegment)
            {
                text.Clear();
                start = word.Start;
                hasSegment = true;
            }

            text.Append(word.Text);
            end = word.End;

            if (ShouldEndSubtitleSegment(text, start, end))
                FlushSegment();
        }

        FlushSegment();
        return segments;

        void FlushSegment()
        {
            if (!hasSegment)
                return;

            var normalizedText = NormalizeSubtitleText(text.ToString());
            if (!normalizedText.All(ch => char.IsPunctuation(ch) || ch == ' '))
                segments.Add(new PluginTranscriptionSegment(normalizedText, start, end));

            text.Clear();
            hasSegment = false;
        }
    }

    private static bool ShouldStartNewSubtitleSegment(
        SonioxTimedToken token,
        StringBuilder currentText,
        double currentStart,
        double currentEnd)
    {
        if (token.Start - currentEnd > SubtitleSegmentPauseSplitSeconds)
            return true;

        if (token.End - currentStart > MaxSubtitleSegmentDurationSeconds)
            return true;

        var combinedNormalizedLength = NormalizeSubtitleText(currentText + token.Text).Length;
        return combinedNormalizedLength > MaxSubtitleSegmentCharacters;
    }

    private static bool ShouldEndSubtitleSegment(StringBuilder currentText, double start, double end)
    {
        var normalizedText = NormalizeSubtitleText(currentText.ToString());
        if (normalizedText.Length >= MinSentenceSegmentCharacters
            && SonioxWords.EndsSentence(normalizedText))
        {
            return true;
        }

        return end - start >= MaxSubtitleSegmentDurationSeconds;
    }

    // Slices the spacing/casing from the full transcript text so grouped segments
    // keep the original spacing between tokens; falls back to the token itself.
    private static string ResolveDisplayText(string transcriptText, string tokenText, ref int transcriptCursor)
    {
        var trimmedToken = tokenText.Trim();
        if (trimmedToken.Length == 0)
            return "";

        // ReSharper disable once InvertIf -- subjective nesting-style suggestion; kept as-is.
        if (transcriptText.Length > 0 && transcriptCursor <= transcriptText.Length)
        {
            var match = transcriptText.IndexOf(trimmedToken, transcriptCursor, StringComparison.Ordinal);
            // ReSharper disable once InvertIf -- subjective nesting-style suggestion; kept as-is.
            if (match >= 0)
            {
                var end = match + trimmedToken.Length;
                var displayText = transcriptText[transcriptCursor..end];
                transcriptCursor = end;
                return displayText;
            }
        }

        return tokenText;
    }

    private static string NormalizeSubtitleText(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0)
            return "";

        var sb = new StringBuilder(trimmed.Length);
        var previousWasWhitespace = false;

        foreach (var ch in trimmed)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!previousWasWhitespace)
                    sb.Append(' ');

                previousWasWhitespace = true;
                continue;
            }

            sb.Append(ch);
            previousWasWhitespace = false;
        }

        return sb.ToString();
    }

    private static void AddAuthorization(HttpRequestMessage request, string apiKey) =>
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

    private static string ExtractApiError(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            // Reading a field from anything but an object throws.
            return doc.RootElement.ValueKind == JsonValueKind.Object ? ExtractApiError(doc.RootElement) : json;
        }
        catch (JsonException)
        {
            return string.IsNullOrWhiteSpace(json) ? "Unknown error" : json;
        }
    }

    private static string ExtractApiError(JsonElement root)
    {
        var errorType = GetString(root, "error_type");
        var message = GetString(root, "error_message")
            ?? GetString(root, "message")
            ?? GetNestedErrorMessage(root)
            ?? "Unknown error";
        var requestId = GetString(root, "request_id");

        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(errorType))
            sb.Append(errorType).Append(": ");

        sb.Append(message);

        if (!string.IsNullOrWhiteSpace(requestId))
            sb.Append(" (request_id: ").Append(requestId).Append(')');

        return sb.ToString();
    }

    private static string? GetNestedErrorMessage(JsonElement root)
    {
        if (!root.TryGetProperty("error", out var error))
            return null;

        return error.ValueKind switch
        {
            JsonValueKind.String => error.GetString(),
            JsonValueKind.Object => GetString(error, "message") ?? GetString(error, "detail"),
            _ => null,
        };
    }

    // The answer itself is a 200, so the shared helper does not clean this text.
    private static PluginRequestException JobFailed(JsonElement job, string apiKey)
    {
        var message = $"Soniox transcription failed: {ExtractApiError(job)}"
            .Replace(apiKey, "[redacted]", StringComparison.Ordinal);
        message = string.Join(' ', message.Split(default(char[]), StringSplitOptions.RemoveEmptyEntries));
        return new PluginRequestException(
            message.Length > MaximumErrorCharacters ? message[..(MaximumErrorCharacters - 1)] + "…" : message,
            PluginRequestFailureKind.InvalidRequest);
    }

    private static string? NormalizeApiKey(string? apiKey) =>
        string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim();

    private static string? NormalizeLanguage(string? language)
    {
        var trimmed = language?.Trim();
        return string.IsNullOrWhiteSpace(trimmed) ? null : trimmed;
    }

    private static string? GetString(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var property)
        && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private static bool TryGetDouble(JsonElement element, string propertyName, out double value)
    {
        if (element.TryGetProperty(propertyName, out var property)
            && property.ValueKind == JsonValueKind.Number
            && property.TryGetDouble(out value))
        {
            return true;
        }

        value = 0;
        return false;
    }

    private static HttpClient CreateHttpClient() => NoRedirectHttp.CreateClient(TimeSpan.FromMinutes(5));

    internal sealed record SonioxTimedToken(string Text, double Start, double End)
    {
        internal bool HasDuration => End > Start;
    }

    private sealed record RemoteItem(string Name, string Uri, string ApiKey);

    public void Dispose()
    {
        lock (_settingsLock)
            _catalogRefreshActive = false;
        _catalogRefresh.Dispose();
        // Not disposed: running cleanups still hold this token.
        _disposeCts.Cancel();
        _httpClient.Dispose();
        _apiKeyWriteLock.Dispose();
    }
}
