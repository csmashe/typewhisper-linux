// ReSharper disable MemberCanBePrivate.Global
// ReSharper disable UnusedMember.Global
// Plugin types are instantiated by the host via reflection and invoked through plugin interfaces
// and JSON settings binding; the analyzer cannot see those consumers, so these .Global inspections misfire.

using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TypeWhisper.Plugins.Shared.Net;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Helpers;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.Plugins.Shared.Catalog;

namespace TypeWhisper.Plugin.OpenRouter;

public sealed partial class OpenRouterPlugin
    : ITranscriptionEnginePlugin,
        ITranscriptionLanguageSelectionCapabilities,
        ILlmProviderPlugin,
        IPluginSettingsProvider,
        IModelCatalogProvider,
        IPluginLocalizationAware
{
    private const string BaseUrl = "https://openrouter.ai/api";
    private const string ApiKeySecretName = "api-key";
    private const string FetchedModelsSettingName = "fetchedModels";
    private const string ModelsFetchedAtSettingName = "fetchedModelsAtUtc";
    private const string FetchedTranscriptionModelsSettingName = "fetchedTranscriptionModels";
    private const string TranscriptionModelsFetchedAtSettingName = "fetchedTranscriptionModelsAtUtc";
    private const string SelectedTranscriptionModelSettingName = "selectedTranscriptionModel";
    private const string SelectedLlmModelSettingName = "selectedLlmModel";
    private const string UserSelectedLlmModelSettingName = "userSelectedLlmModel";
    private const string TemperatureModeSettingName = "llmTemperatureMode";
    private const string TemperatureValueSettingName = "llmTemperatureValue";
    private const string TemperatureModeProviderDefault = "providerDefault";
    private const string TemperatureModeCustom = "custom";
    internal const string DefaultLlmModelId = "openrouter/free";
    private const string DefaultLlmModelName = "OpenRouter: Free Models Router (free)";
    private const string LegacyFallbackDefaultLlmModelId = "openai/gpt-4o";
    internal const string DefaultTranscriptionModelId = "openai/whisper-large-v3-turbo";

    // Long enough for the app's retries and a few files; the next request may reach another provider.
    private static readonly TimeSpan s_refusedTimesMemory = TimeSpan.FromMinutes(5);

    // Room for the tokens a model's chat template adds around the prompt.
    private const int ChatTemplateTokens = 1024;

    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    private readonly HttpClient _httpClient;
    private readonly HttpClient _textClient;
    private readonly TimeSpan _catalogDeadline;
    private readonly Lock _catalogLock = new();
    private readonly ModelCatalogAutoRefresh _catalogRefresh;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _refusedTimesAt = new(StringComparer.OrdinalIgnoreCase);
    private long _catalogGeneration;
    private IPluginHostServices? _host;
    // The saved choices. While a list lacks one, its default is used instead, and the saved one applies
    // again once a list offers it.
    private string? _savedTranscriptionModelId;
    private string? _savedLlmModelId;
    private List<OpenRouterFetchedModel> _fetchedTranscriptionModels = [];
    private List<OpenRouterFetchedModel> _fetchedModels = [];
    private bool _streamResponses = true;

    // OpenAI speech-to-text documented languages; other upstreams keep automatic detection
    private static readonly IReadOnlyList<string> s_openAiLanguages =
    [
        "af", "ar", "hy", "az", "be", "bs", "bg", "ca", "zh", "hr", "cs", "da", "nl", "en",
        "et", "fi", "fr", "gl", "de", "el", "he", "hi", "hu", "is", "id", "it", "ja", "kn",
        "kk", "ko", "lv", "lt", "mk", "ms", "mi", "mr", "ne", "no", "fa", "pl", "pt", "ro",
        "ru", "sr", "sk", "sl", "es", "sw", "sv", "tl", "ta", "th", "tr", "uk", "ur", "vi", "cy",
    ];

    private static IReadOnlyList<string> LanguagesFor(string? modelId) => modelId switch
    {
        "openai/whisper-large-v3-turbo" or "openai/whisper-large-v3" or "openai/whisper-1"
            or "openai/gpt-4o-mini-transcribe" or "openai/gpt-4o-transcribe" or "openai/gpt-transcribe"
            => s_openAiLanguages,
        _ => [],
    };

    private static readonly IReadOnlyList<PluginModelInfo> s_fallbackTranscriptionModels =
    [
        new(DefaultTranscriptionModelId, "OpenAI: Whisper Large V3 Turbo")
            { IsRecommended = true, LanguageCount = LanguagesFor(DefaultTranscriptionModelId).Count },
        new("openai/whisper-large-v3", "OpenAI: Whisper Large V3")
            { LanguageCount = LanguagesFor("openai/whisper-large-v3").Count },
        new("openai/whisper-1", "OpenAI: Whisper 1")
            { LanguageCount = LanguagesFor("openai/whisper-1").Count },
        new("openai/gpt-4o-mini-transcribe", "OpenAI: GPT-4o Mini Transcribe")
            { LanguageCount = LanguagesFor("openai/gpt-4o-mini-transcribe").Count },
        new("openai/gpt-4o-transcribe", "OpenAI: GPT-4o Transcribe")
            { LanguageCount = LanguagesFor("openai/gpt-4o-transcribe").Count },
        new("google/chirp-3", "Google: Chirp 3")
            { LanguageCount = LanguagesFor("google/chirp-3").Count },
    ];

    private static readonly IReadOnlyList<PluginModelInfo> s_fallbackModels =
    [
        new(DefaultLlmModelId, DefaultLlmModelName) { IsRecommended = true },
        new(LegacyFallbackDefaultLlmModelId, "OpenAI: GPT-4o"),
        new("anthropic/claude-sonnet-4", "Anthropic: Claude Sonnet 4"),
        new("google/gemini-2.5-flash-preview", "Google: Gemini 2.5 Flash"),
        new("meta-llama/llama-3.3-70b-instruct", "Meta: Llama 3.3 70B"),
    ];

    private static readonly OpenRouterFetchedModel s_defaultFetchedModel =
        new(DefaultLlmModelId, DefaultLlmModelName, "0", "0");

    public OpenRouterPlugin()
        : this(
            NoRedirectHttp.CreateClient(TimeSpan.FromSeconds(120)),
            refreshModelsAutomatically: ModelCatalogAutoRefresh.AllowedInThisProcess,
            textClient: NoRedirectHttp.CreateTextClient())
    {
    }

    // Tests keep the background refresh off unless they opt in, so they never reach OpenRouter.
    internal OpenRouterPlugin(
        HttpClient httpClient,
        TimeSpan? catalogDeadline = null,
        bool refreshModelsAutomatically = false,
        TimeProvider? clock = null,
        HttpClient? textClient = null)
    {
        _httpClient = httpClient;
        _textClient = textClient ?? httpClient;
        _catalogRefresh = new ModelCatalogAutoRefresh(refreshModelsAutomatically, clock);
        _catalogDeadline = catalogDeadline ?? TimeSpan.FromSeconds(20);
    }

    // ITypeWhisperPlugin

    public string PluginId => "com.typewhisper.openrouter";
    public string PluginName => "OpenRouter";
    public string PluginVersion => PluginBuildInfo.Version;

    public async Task ActivateAsync(IPluginHostServices host)
    {
        _host = host;
        ApiKey = NormalizeApiKey(await host.LoadSecretAsync(ApiKeySecretName));
        _fetchedTranscriptionModels = NormalizeFetchedTranscriptionModels(
            host.GetSetting<List<OpenRouterFetchedModel>>(FetchedTranscriptionModelsSettingName) ?? []);
        TranscriptionModelsFetchedAt = host.GetSetting<DateTimeOffset?>(TranscriptionModelsFetchedAtSettingName);
        _savedTranscriptionModelId = host.GetSetting<string>(SelectedTranscriptionModelSettingName);
        _fetchedModels = NormalizeFetchedModels(
            host.GetSetting<List<OpenRouterFetchedModel>>(FetchedModelsSettingName) ?? []);
        ModelsFetchedAt = host.GetSetting<DateTimeOffset?>(ModelsFetchedAtSettingName);
        _savedLlmModelId = host.GetSetting<string>(SelectedLlmModelSettingName);
        TemperatureMode = NormalizeTemperatureMode(host.GetSetting<string>(TemperatureModeSettingName));
        TemperatureValue = NormalizeTemperatureValue(host.GetSetting<double?>(TemperatureValueSettingName));
        _streamResponses = host.GetSetting<bool?>(LlmStreamingSettings.StreamResponsesSettingKey) ?? true;
        MigrateSavedLlmModel(host);
        host.Log(PluginLogLevel.Info, $"Activated (configured={IsAvailable})");
        lock (_catalogLock)
            StartCatalogRefreshIfStale();
        // The app often runs for days without activating plugins again.
        _catalogRefresh.StartRechecks(RecheckCatalogs);
    }

    public Task DeactivateAsync()
    {
        lock (_catalogLock)
        {
            _catalogRefresh.StopRechecks();
            _catalogRefresh.Cancel();
            _catalogGeneration++;
            _host = null;
        }
        return Task.CompletedTask;
    }

    // ITranscriptionEnginePlugin

    public string ProviderId => "openrouter";
    public string ProviderDisplayName => "OpenRouter";
    public bool IsConfigured => IsAvailable;

    public IReadOnlyList<PluginModelInfo> TranscriptionModels =>
        // Read once: a refresh can replace the list meanwhile.
        _fetchedTranscriptionModels is { Count: > 0 } models
            ? models.Select(model => new PluginModelInfo(model.Id, model.Name)
                { LanguageCount = LanguagesFor(model.Id).Count }).ToList()
            : s_fallbackTranscriptionModels;

    // ReSharper disable once ReturnTypeCanBeNotNullable -- matches the interface contract, which declares this member nullable.
    public string? SelectedModelId => TranscriptionModelInUse;

    public string TranscriptionModelForUnlistedSelection(string modelId) => ResolveTranscriptionModel(modelId);

    private string TranscriptionModelInUse => ResolveTranscriptionModel(_savedTranscriptionModelId);

    private string ResolveTranscriptionModel(string? saved) =>
        ResolveSelection(saved, TranscriptionModels, DefaultTranscriptionModelId);

    public IReadOnlyList<string> SupportedLanguages => LanguagesFor(SelectedModelId);

    public bool SupportsTranslation => false;
    public LanguageSelectionSupport AutomaticDetectionSupport => LanguageSelectionSupport.Supported;
    public LanguageSelectionSupport ExplicitSelectionSupport => LanguageSelectionSupport.Supported;

    public void SelectModel(string modelId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        if (string.Equals(_savedTranscriptionModelId, modelId, StringComparison.Ordinal))
            return;

        // The app selects its own saved model before each dictation, so an unlisted one is kept, not refused.
        // An API call that names only the engine selects the model in use, which may only stand in for the saved one.
        var inUse = TranscriptionModelInUse;
        if (_savedTranscriptionModelId is not null && string.Equals(inUse, modelId, StringComparison.Ordinal))
            return;

        _savedTranscriptionModelId = modelId;
        _host?.SetSetting(SelectedTranscriptionModelSettingName, modelId);
        if (!string.Equals(TranscriptionModelInUse, inUse, StringComparison.Ordinal))
            _host?.NotifyCapabilitiesChanged();
    }

    public async Task<PluginTranscriptionResult> TranscribeAsync(
        byte[] wavAudio,
        string? language,
        bool translate,
        string? prompt,
        CancellationToken ct)
    {
        if (translate)
            throw new InvalidOperationException("OpenRouter STT does not support translation.");

        if (!IsConfigured)
            throw new PluginRequestException(Loc.L("Settings.NotConfiguredApiKeyRequired"), PluginRequestFailureKind.Configuration);

        return await SendAudioTranscriptionAsync(TranscriptionModelInUse, wavAudio, NormalizeLanguage(language), ct);
    }

    // ILlmProviderPlugin

    public string ProviderName => "OpenRouter";
    public bool IsAvailable => !string.IsNullOrEmpty(ApiKey);

    public IReadOnlyList<PluginModelInfo> SupportedModels =>
        _fetchedModels is { Count: > 0 } models
            ? models.Select(model => new PluginModelInfo(model.Id, model.Name)).ToList()
            : s_fallbackModels;

    public async Task<string> ProcessAsync(string systemPrompt, string userText, string model, CancellationToken ct)
    {
        if (!IsAvailable)
            throw new PluginRequestException(Loc.L("Settings.ApiKeyNotConfigured"), PluginRequestFailureKind.Configuration);

        var modelId = string.IsNullOrWhiteSpace(model)
            ? SelectedLlmModelId
            : model;

        return await SendChatCompletionAsync(modelId, systemPrompt, userText, ct);
    }

    public bool StreamsResponse(string model) => _streamResponses;

    public async IAsyncEnumerable<string> ProcessStreamingAsync(
        string systemPrompt,
        string userText,
        string model,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        if (!StreamsResponse(model))
        {
            yield return await ProcessAsync(systemPrompt, userText, model, ct);
            yield break;
        }

        if (!IsAvailable)
            throw new PluginRequestException(Loc.L("Settings.ApiKeyNotConfigured"), PluginRequestFailureKind.Configuration);

        var modelId = string.IsNullOrWhiteSpace(model)
            ? SelectedLlmModelId
            : model;

        var (limit, fallbackLimit) = OutputLimitsFor(modelId, systemPrompt, userText);
        // Read once, so a retry keeps the same settings.
        var apiKey = ApiKey!;
        var options = CreateChatOptions();
        if (fallbackLimit is { } smallerLimit)
        {
            await using var deltas = Stream(limit).GetAsyncEnumerator(ct);
            var refused = false;
            var hasDelta = false;
            try
            {
                hasDelta = await deltas.MoveNextAsync();
            }
            catch (PluginRequestException ex) when (SmallerLimitMayHelp(ex))
            {
                refused = true;
            }

            if (!refused)
            {
                for (; hasDelta; hasDelta = await deltas.MoveNextAsync())
                    yield return deltas.Current;
                yield break;
            }

            ct.ThrowIfCancellationRequested();
            limit = smallerLimit;
        }

        await foreach (var delta in Stream(limit))
            yield return delta;
        yield break;

        IAsyncEnumerable<string> Stream(int maxTokens) =>
            OpenAiChatHelper.SendChatCompletionStreamingAsync(
                _textClient, BaseUrl, apiKey, modelId, systemPrompt, userText,
                options with { MaxOutputTokens = maxTokens }, ct);
    }

    // API key / catalog management

    public async Task RefreshModelCatalogAsync(CancellationToken ct = default)
    {
        long generation;
        lock (_catalogLock)
        {
            generation = ++_catalogGeneration;
            // This loads the same lists, and an older background result must not replace them.
            _catalogRefresh.Cancel();
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(_catalogDeadline);
        try
        {
            // Fetches do not mutate state. WaitAsync also bounds handlers that ignore cancellation.
            var catalogs = await Task.WhenAll(
                FetchModelsAsync(deadline.Token), FetchTranscriptionModelsAsync(deadline.Token))
                .WaitAsync(deadline.Token);
            // A newer refresh, key change or deactivation owns the outcome; the caller's
            // token is still live, so this is not a fault to report.
            if (TryCommitCatalogs(catalogs[0], catalogs[1], generation, deadline.Token)
                && catalogs.All(models => models.Count == 0))
            {
                throw new InvalidOperationException("Failed to fetch models from OpenRouter.");
            }
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException("OpenRouter model discovery timed out.", ex);
        }
    }

    // Caller holds _catalogLock, under which deactivation, a key change and a manual refresh cancel it.
    private void StartCatalogRefreshIfStale()
    {
        if (_host is not { } host || !IsAvailable)
            return;

        var models = _catalogRefresh.IsStale(ModelsFetchedAt);
        var transcriptionModels = _catalogRefresh.IsStale(TranscriptionModelsFetchedAt);
        if (!models && !transcriptionModels)
            return;

        var generation = _catalogGeneration;
        _catalogRefresh.Start(
            async ct =>
            {
                var fetchedModels = models ? await FetchModelsAsync(ct) : [];
                var fetchedTranscriptionModels = transcriptionModels ? await FetchTranscriptionModelsAsync(ct) : [];
                TryCommitCatalogs(fetchedModels, fetchedTranscriptionModels, generation, ct);
                if ((models && fetchedModels.Count == 0)
                    || (transcriptionModels && fetchedTranscriptionModels.Count == 0))
                {
                    throw new InvalidDataException("OpenRouter returned no usable list.");
                }
            },
            ex => host.Log(
                PluginLogLevel.Warning,
                $"OpenRouter model list refresh failed ({ex.GetType().Name}). Keeping the current list."));
    }

    // The hourly check, on a timer thread.
    private void RecheckCatalogs()
    {
        lock (_catalogLock)
        {
            // A key change can start a refresh after the helper checked for one; that refresh keeps running.
            if (_catalogRefresh.Current.IsCompleted)
                StartCatalogRefreshIfStale();
        }
    }

    // An empty list is a failed fetch and keeps the current one with its date. False when a newer refresh, a
    // key change or deactivation came first; throws for a cancelled refresh.
    private bool TryCommitCatalogs(
        List<OpenRouterFetchedModel> models,
        List<OpenRouterFetchedModel> transcriptionModels,
        long generation,
        CancellationToken ct)
    {
        IPluginHostServices host;
        bool changed;
        lock (_catalogLock)
        {
            ct.ThrowIfCancellationRequested();
            if (_host is null || generation != _catalogGeneration)
                return false;

            host = _host;
            changed = StoreCatalogs(models, transcriptionModels);
        }

        if (changed)
            host.NotifyCapabilitiesChanged();
        return true;
    }

    internal string? ApiKey { get; private set; }

    private IPluginLocalization? _injectedLocalization;

    public void SetLocalization(IPluginLocalization localization) =>
        _injectedLocalization = localization;

    // Prefer the host's localization once activated; fall back to the catalog
    // injected at load so settings labels/validation resolve even when this
    // plugin is disabled (never activated, so _host is null).
    internal IPluginLocalization? Loc => _host?.Localization ?? _injectedLocalization;
    internal IReadOnlyList<OpenRouterFetchedModel> FetchedTranscriptionModels => _fetchedTranscriptionModels;

    /// <summary>When the text models were fetched; null without any, or for ones saved before 1.3.0.</summary>
    internal DateTimeOffset? ModelsFetchedAt { get; private set; }

    /// <summary>When the transcription models were fetched; null without any, or for ones saved before 1.3.0.</summary>
    internal DateTimeOffset? TranscriptionModelsFetchedAt { get; private set; }

    /// <summary>The running or last background refresh. Tests await it.</summary>
    internal Task CatalogRefreshTask => _catalogRefresh.Current;

    internal bool RefreshesModelsAutomatically => _catalogRefresh.Enabled;

    // Without a fetched list nothing says the saved model is gone, so it stays in use.
    internal string SelectedLlmModelId =>
        _savedLlmModelId is not null && _fetchedModels.Count == 0
            ? _savedLlmModelId
            : ResolveSelection(_savedLlmModelId, SupportedModels, DefaultLlmModelId);

    internal IReadOnlyList<OpenRouterFetchedModel> FetchedModels => _fetchedModels;
    internal string TemperatureMode { get; private set; } = TemperatureModeProviderDefault;

    internal double TemperatureValue { get; private set; } = 0.3;

    internal async Task SetApiKeyAsync(string apiKey)
    {
        var normalized = NormalizeApiKey(apiKey);
        var wasAvailable = IsAvailable;
        var changed = !string.Equals(ApiKey, normalized, StringComparison.Ordinal);

        lock (_catalogLock)
        {
            if (changed)
            {
                _catalogGeneration++;
                _catalogRefresh.Cancel();
            }
            ApiKey = normalized;
        }
        if (_host is { } host)
        {
            if (normalized is null)
                await host.DeleteSecretAsync(ApiKeySecretName);
            else
                await host.StoreSecretAsync(ApiKeySecretName, normalized);

            // Read again: the plugin may have been deactivated meanwhile.
            if (changed && wasAvailable != IsAvailable)
                _host?.NotifyCapabilitiesChanged();
        }

        if (changed)
        {
            // The lists are the same for every key, so fresh ones stay.
            lock (_catalogLock)
                StartCatalogRefreshIfStale();
        }
    }

    internal async Task<bool?> ValidateApiKeyAsync(string apiKey, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{BaseUrl}/v1/auth/key");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        return await ApiKeyValidation.CheckAsync(_httpClient, request, ct);
    }

    internal void SelectLlmModel(string modelId)
    {
        if (SupportedModels.All(model => !string.Equals(model.Id, modelId, StringComparison.Ordinal)))
            modelId = (SupportedModels.Count > 0 ? SupportedModels[0] : null)?.Id ?? modelId;

        _savedLlmModelId = modelId;
        _host?.SetSetting(SelectedLlmModelSettingName, modelId);
        _host?.SetSetting(UserSelectedLlmModelSettingName, true);
    }

    internal void SetFetchedModels(List<OpenRouterFetchedModel> models)
    {
        bool changed;
        lock (_catalogLock)
            changed = StoreCatalogs(models, []);
        if (changed)
            _host?.NotifyCapabilitiesChanged();
    }

    internal void SetFetchedTranscriptionModels(List<OpenRouterFetchedModel> models)
    {
        bool changed;
        lock (_catalogLock)
            changed = StoreCatalogs([], models);
        if (changed)
            _host?.NotifyCapabilitiesChanged();
    }

    // Caller holds _catalogLock. An empty list keeps the current one. True when a list changed.
    private bool StoreCatalogs(
        List<OpenRouterFetchedModel> fetchedModels,
        List<OpenRouterFetchedModel> fetchedTranscriptionModels)
    {
        var models = NormalizeFetchedModels(fetchedModels);
        var transcriptionModels = NormalizeFetchedTranscriptionModels(fetchedTranscriptionModels);
        var modelsChanged = models.Count > 0 && !_fetchedModels.SequenceEqual(models);
        var transcriptionModelsChanged = transcriptionModels.Count > 0
            && !_fetchedTranscriptionModels.SequenceEqual(transcriptionModels);
        var fetchedAt = _catalogRefresh.UtcNow;
        if (modelsChanged)
            _host?.SetSetting(FetchedModelsSettingName, models);
        if (models.Count > 0)
            _host?.SetSetting<DateTimeOffset?>(ModelsFetchedAtSettingName, fetchedAt);
        if (transcriptionModelsChanged)
            _host?.SetSetting(FetchedTranscriptionModelsSettingName, transcriptionModels);
        if (transcriptionModels.Count > 0)
            _host?.SetSetting<DateTimeOffset?>(TranscriptionModelsFetchedAtSettingName, fetchedAt);

        // Only after every write: if one fails, the retry must still see a change and notify the host.
        if (models.Count > 0)
        {
            _fetchedModels = models;
            ModelsFetchedAt = fetchedAt;
        }
        // ReSharper disable once InvertIf -- subjective nesting-style suggestion; kept as-is.
        if (transcriptionModels.Count > 0)
        {
            _fetchedTranscriptionModels = transcriptionModels;
            TranscriptionModelsFetchedAt = fetchedAt;
        }
        return modelsChanged || transcriptionModelsChanged;
    }

    internal void SetTemperatureMode(string? mode)
    {
        TemperatureMode = NormalizeTemperatureMode(mode);
        _host?.SetSetting(TemperatureModeSettingName, TemperatureMode);
    }

    internal void SetTemperatureValue(double value)
    {
        TemperatureValue = NormalizeTemperatureValue(value);
        _host?.SetSetting(TemperatureValueSettingName, TemperatureValue);
    }

    internal async Task<List<OpenRouterFetchedModel>> FetchModelsAsync(CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{BaseUrl}/v1/models");
        if (ApiKey is { } apiKey)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        try
        {
            using var response = await ProviderResponse.SendAsync(_httpClient, request, ct);
            if (!response.IsSuccessStatusCode)
                return [];

            var json = await response.Content.ReadAsStringAsync(ct);
            var decoded = JsonSerializer.Deserialize<OpenRouterModelsResponse>(json, s_jsonOptions);

            // System.Text.Json happily deserializes `{}` or `{"data": null}`
            // into a record whose non-nullable Data field is null — the
            // catch block below doesn't cover NullReferenceException, so an
            // un-guarded `decoded.Data.Where(...)` would crash the user's
            // Validate click on a degraded/future-shape OpenRouter response
            // instead of falling back to the cached/default catalog.
            var data = decoded?.Data ?? [];

            var models = data
                .Where(model => IsTextLlm(model.Architecture?.Modality, model.Id))
                .Select(model => new OpenRouterFetchedModel(
                    model.Id,
                    string.IsNullOrWhiteSpace(model.Name) ? model.Id : model.Name,
                    model.Pricing?.Prompt ?? "0",
                    model.Pricing?.Completion ?? "0",
                    model.Reasoning is { Mandatory: true } or { DefaultEnabled: true },
                    model.TopProvider?.MaxCompletionTokens,
                    new[] { model.ContextLength, model.TopProvider?.ContextLength }.Min()))
                .Where(model => !string.IsNullOrWhiteSpace(model.Id))
                .ToList();

            return NormalizeFetchedModels(models);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (TaskCanceledException)
        {
            return [];
        }
        catch (HttpRequestException)
        {
            return [];
        }
        catch (JsonException)
        {
            return [];
        }
        catch (InvalidOperationException)
        {
            return [];
        }
    }

    internal async Task<List<OpenRouterFetchedModel>> FetchTranscriptionModelsAsync(CancellationToken ct = default)
    {
        var abilities = FetchTimeAbilitiesAsync(ct);
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"{BaseUrl}/v1/models?output_modalities=transcription");
        if (ApiKey is { } apiKey)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        try
        {
            using var response = await ProviderResponse.SendAsync(_httpClient, request, ct);
            if (!response.IsSuccessStatusCode)
                return [];

            var json = await response.Content.ReadAsStringAsync(ct);
            var decoded = JsonSerializer.Deserialize<OpenRouterModelsResponse>(json, s_jsonOptions);
            var data = decoded?.Data ?? [];

            var models = data
                .Select(model => new OpenRouterFetchedModel(
                    model.Id,
                    string.IsNullOrWhiteSpace(model.Name) ? model.Id : model.Name,
                    model.Pricing?.Prompt ?? "0",
                    model.Pricing?.Completion ?? "0"))
                .Where(model => !string.IsNullOrWhiteSpace(model.Id))
                .ToList();

            return WithTimeAbilities(NormalizeFetchedTranscriptionModels(models), await abilities);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (TaskCanceledException)
        {
            return [];
        }
        catch (HttpRequestException)
        {
            return [];
        }
        catch (JsonException)
        {
            return [];
        }
        catch (InvalidOperationException)
        {
            return [];
        }
    }

    // A model that the list of abilities lacks keeps the ones already known.
    private List<OpenRouterFetchedModel> WithTimeAbilities(
        List<OpenRouterFetchedModel> models,
        Dictionary<string, (bool VerboseJson, bool SegmentTimes, bool WordTimes)>? abilities)
    {
        var known = _fetchedTranscriptionModels.ToDictionary(
            model => model.Id,
            model => (model.VerboseJson, model.SegmentTimes, model.WordTimes),
            StringComparer.OrdinalIgnoreCase);
        foreach (var (id, times) in abilities ?? [])
            known[id] = times;
        return models.ConvertAll(model => known.TryGetValue(model.Id, out var times)
            ? model with { VerboseJson = times.VerboseJson, SegmentTimes = times.SegmentTimes, WordTimes = times.WordTimes }
            : model);
    }

    // Only this public list says which times a model can send. Null when it can't be loaded.
    private async Task<Dictionary<string, (bool VerboseJson, bool SegmentTimes, bool WordTimes)>?> FetchTimeAbilitiesAsync(
        CancellationToken ct)
    {
        // Shorter than the whole refresh, so that a slow answer can't cost the model list.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(_catalogDeadline / 4);
        try
        {
            using var response = await _httpClient.GetAsync($"{BaseUrl}/v1/audio/transcriptions/models", deadline.Token);
            if (!response.IsSuccessStatusCode)
                return null;

            var json = await response.Content.ReadAsStringAsync(deadline.Token);
            if (JsonSerializer.Deserialize<TranscriptionAbilitiesResponse>(json, s_jsonOptions)?.Data is not { Count: > 0 } data)
                return null;

            var abilities = new Dictionary<string, (bool, bool, bool)>(StringComparer.OrdinalIgnoreCase);
            foreach (var model in data)
            {
                var parameters = model?.OutputModalities?.Find(output => output?.Type == "transcription")?.SupportedParameters;
                if (string.IsNullOrWhiteSpace(model?.Id) || parameters?.ResponseFormat?.Values is not { } formats
                    || formats.TrueForAll(string.IsNullOrWhiteSpace))
                    continue;

                var granularities = parameters.TimestampGranularities?.Items?.Values ?? [];
                if (parameters.TimestampGranularities is not null && granularities.TrueForAll(string.IsNullOrWhiteSpace))
                    continue;

                abilities[model.Id] = (
                    formats.Contains("verbose_json"),
                    granularities.Contains("segment"),
                    granularities.Contains("word"));
            }

            return abilities;
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException
            or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    internal async Task<double?> FetchCreditsAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            return null;

        using var request = new HttpRequestMessage(HttpMethod.Get, $"{BaseUrl}/v1/auth/key");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);

        try
        {
            using var response = await ProviderResponse.SendAsync(_httpClient, request, ct);
            if (!response.IsSuccessStatusCode)
                return null;

            var json = await response.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var data))
                return null;

            if (TryReadDouble(data, "limit_remaining", out var remaining))
                return remaining;

            if (TryReadDouble(data, "limit", out var limit)
                && TryReadDouble(data, "usage", out var usage))
            {
                return limit - usage;
            }

            return null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (TaskCanceledException)
        {
            return null;
        }
        catch (HttpRequestException)
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    internal static bool IsTextLlm(string? modality, string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return false;

        var lowered = id.ToLowerInvariant();
        string[] excluded =
        [
            "embed",
            "embedding",
            "tts",
            "audio",
            "image",
            "image-gen",
            "dall-e",
            "stable-diffusion",
            "midjourney",
            "whisper",
            "moderation",
        ];

        if (excluded.Any(fragment => lowered.Contains(fragment, StringComparison.Ordinal)))
            return false;

        return string.IsNullOrWhiteSpace(modality)
            || modality.EndsWith("->text", StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose()
    {
        _catalogRefresh.Dispose();
        _httpClient.Dispose();
        _textClient.Dispose();
    }

    // Network paths

    private async Task<string> SendChatCompletionAsync(
        string model,
        string systemPrompt,
        string userText,
        CancellationToken ct)
    {
        var (limit, fallbackLimit) = OutputLimitsFor(model, systemPrompt, userText);
        // Read once, so a retry keeps the same settings.
        var apiKey = ApiKey!;
        var options = CreateChatOptions();
        // ReSharper disable once InvertIf -- inverting would duplicate the plain send below.
        if (fallbackLimit is { } smallerLimit)
        {
            try
            {
                return await Send(limit);
            }
            catch (PluginRequestException ex) when (SmallerLimitMayHelp(ex))
            {
                ct.ThrowIfCancellationRequested();
                limit = smallerLimit;
            }
        }

        return await Send(limit);

        Task<string> Send(int maxTokens) =>
            OpenAiChatHelper.SendChatCompletionAsync(
                _textClient, BaseUrl, apiKey, model, systemPrompt, userText,
                options with { MaxOutputTokens = maxTokens }, ct);
    }

    private OpenAiChatRequestOptions CreateChatOptions() =>
        new()
        {
            ProviderName = "OpenRouter",
            ScaleOutputTokens = false,
            Temperature = TemperatureMode == TemperatureModeCustom ? TemperatureValue : null,
        };

    // Thinking counts against max_tokens, so models that think unasked get room for it. OpenRouter holds
    // credit for the whole limit up front, so those also have a limit without that room to fall back to.
    private (int Limit, int? Fallback) OutputLimitsFor(string modelId, string systemPrompt, string userText)
    {
        var listed = _fetchedModels.FirstOrDefault(
            model => string.Equals(model.Id, modelId, StringComparison.OrdinalIgnoreCase));
        var ceiling = listed?.MaxCompletionTokens is > 0 and var maximum ? maximum : int.MaxValue;
        var plain = Math.Min(LlmOutputTokenBudget.Calculate(systemPrompt, userText), ceiling);

        // The free router's list entry doesn't say, but it often picks a model that thinks.
        if (listed?.ThinksByDefault != true
            && !string.Equals(modelId, DefaultLlmModelId, StringComparison.OrdinalIgnoreCase))
        {
            return (plain, null);
        }

        // The prompt shares the window, and its UTF-8 bytes are never fewer than its tokens.
        var context = listed?.ContextLength is > 0 and var window ? window : int.MaxValue;
        var room = context - ChatTemplateTokens
            - Encoding.UTF8.GetByteCount(systemPrompt) - Encoding.UTF8.GetByteCount(userText);
        var reserved = Math.Min(LlmOutputTokenBudget.CalculateWithReasoningReserve(systemPrompt, userText), ceiling);
        var withReserve = Math.Max(plain, Math.Min(reserved, room));
        return (withReserve, withReserve > plain ? plain : null);
    }

    // A 402 can mean the credit or the key's own limit doesn't cover max_tokens. Only a refused request
    // carries the status, so this never matches once text has arrived.
    private static bool SmallerLimitMayHelp(PluginRequestException ex) => ex.HttpStatusCode == 402;

    // OpenAI's gpt-* transcribe models accept only json/text; verbose_json is whisper-only there
    private static bool SupportsVerboseTimestamps(string model)
    {
        if (model.Split('/', 2) is not [var provider, var name])
            return false;

        return provider switch
        {
            "groq" or "together" => true,
            "openai" => !name.StartsWith("gpt-", StringComparison.Ordinal),
            _ => false,
        };
    }

    // The granularities to ask for with verbose_json; null asks for plain json.
    private string[]? TimestampGranularitiesFor(string modelId)
    {
        if (SupportsVerboseTimestamps(modelId))
            return ["segment"];

        // A dictation has no use for times.
        if (TranscriptionRequestContext.Purpose == TranscriptionPurpose.Dictation)
            return null;

        // OpenRouter's list of abilities lacks this model, which does send segments.
        if (modelId.Split(':')[0] == "fish-audio/transcribe-2-pro")
            return [];

        var listed = _fetchedTranscriptionModels.Find(
            model => string.Equals(model.Id, modelId, StringComparison.OrdinalIgnoreCase));
        return listed switch
        {
            { VerboseJson: true, SegmentTimes: true, WordTimes: true } => ["segment", "word"],
            { VerboseJson: true, SegmentTimes: true } => ["segment"],
            { VerboseJson: true, WordTimes: true } => ["word"],
            { VerboseJson: true } => [],
            _ => null,
        };
    }

    private bool RefusedTimesLately(string modelId)
    {
        if (!_refusedTimesAt.TryGetValue(modelId, out var refusedAt))
            return false;

        // A negative age is a clock that was set back.
        var age = _catalogRefresh.UtcNow - refusedAt;
        return age >= TimeSpan.Zero && age < s_refusedTimesMemory;
    }

    private async Task<PluginTranscriptionResult> SendAudioTranscriptionAsync(
        string model,
        byte[] wavAudio,
        string? language,
        CancellationToken ct)
    {
        var body = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["input_audio"] = new Dictionary<string, string>
            {
                ["data"] = Convert.ToBase64String(wavAudio),
                ["format"] = "wav",
            },
        };

        if (!string.IsNullOrWhiteSpace(language))
            body["language"] = language;

        // Read once, so a retry keeps the same key.
        var apiKey = ApiKey;
        // Whisper's segments are always kept as they are, and a dictation has no use for times.
        var checkTimes = !SupportsVerboseTimestamps(model) && TranscriptionRequestContext.Purpose != TranscriptionPurpose.Dictation;
        var preferWords = false;
        if (!RefusedTimesLately(model) && TimestampGranularitiesFor(model) is { } granularities)
        {
            body["response_format"] = "verbose_json";
            if (granularities.Length > 0)
                body["timestamp_granularities"] = granularities;
            preferWords = granularities.Contains("word");

            try
            {
                return await Send();
            }
            catch (PluginRequestException ex) when (ex.HttpStatusCode == 400 && !SupportsVerboseTimestamps(model))
            {
                // The provider may refuse only the times; the text matters more.
                ct.ThrowIfCancellationRequested();
                body.Remove("response_format");
                body.Remove("timestamp_granularities");
            }

            try
            {
                var plain = await Send();
                _refusedTimesAt[model] = _catalogRefresh.UtcNow;
                return plain;
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or PluginRequestException { HttpStatusCode: 400 }))
            {
                // The app may send the audio again; the times would only be refused, and billed, once more.
                _refusedTimesAt[model] = _catalogRefresh.UtcNow;
                throw;
            }
        }

        return await Send();

        async Task<PluginTranscriptionResult> Send()
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/v1/audio/transcriptions");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

            using var response = await OpenAiApiHelper.SendWithErrorHandlingAsync(_httpClient, request, ct);
            var json = await response.Content.ReadAsStringAsync(ct);
            return ParseTranscriptionResponse(
                json, apiKey, FishAudioSpeakerMarkers.AppliesTo(model), checkTimes, preferWords);
        }
    }

    private static PluginTranscriptionResult ParseTranscriptionResponse(
        string json, string? apiKey, bool removeSpeakerMarkers, bool checkTimes, bool preferWords)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("text", out var textElement)
            || textElement.ValueKind != JsonValueKind.String)
        {
            throw InvalidTranscriptionResponse(root, apiKey);
        }

        var text = textElement.GetString()!.Trim();
        if (removeSpeakerMarkers)
            text = FishAudioSpeakerMarkers.Remove(text);

        var duration = Seconds(root, "duration") is > 0 and var reported
            ? reported
            : (root.TryGetProperty("usage", out var usage) ? Seconds(usage, "seconds") : null) ?? 0;

        var segments = ParseSegments(root, removeSpeakerMarkers);
        List<VocabularyTokenTiming> timings = [];
        if (checkTimes)
        {
            // A segment without any length can't be shown.
            segments.RemoveAll(segment => segment.End <= segment.Start);
            if (!TranscriptCoverage.IsComplete(text, segments.Select(segment => segment.Text))
                || (removeSpeakerMarkers && HasSplitSound(segments, text)))
                segments = [];

            // Words that were asked for come first: some models send one segment for the whole recording.
            var lengthSeconds = duration > 0 || segments.Count == 0 ? duration : segments.Max(segment => segment.End);
            (var cues, timings) = OpenRouterWords.Read(root, text, lengthSeconds, removeSpeakerMarkers);
            if (cues.Count > 0 && (preferWords || segments.Count == 0))
                segments = cues;
        }

        var reportedLanguage = root.TryGetProperty("language", out var languageElement)
            && languageElement.ValueKind == JsonValueKind.String ? languageElement.GetString()!.Trim() : null;
        var result = new PluginTranscriptionResult(text, reportedLanguage, duration, null)
        {
            Segments = segments,
            TokenTimings = timings,
        };
        // The result turns known language names into codes; any other word, such as "unknown", is no language.
        return result.DetectedLanguage is { } language && !LanguageCode().IsMatch(language)
            ? result with { DetectedLanguage = null }
            : result;
    }

    [GeneratedRegex("^[A-Za-z]{2,3}([-_][A-Za-z0-9]{2,8})*$", RegexOptions.CultureInvariant)]
    private static partial Regex LanguageCode();

    private static PluginRequestException InvalidTranscriptionResponse(JsonElement root, string? apiKey)
    {
        var message = "Invalid OpenRouter transcription response: required field 'text' must be a string.";
        if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("error", out var error)
            && error.ValueKind == JsonValueKind.Object
            && error.TryGetProperty("message", out var errorMessage)
            && errorMessage.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(errorMessage.GetString()))
        {
            message += $" Provider error: {CleanErrorText(errorMessage.GetString()!, apiKey)}";
        }

        return new PluginRequestException(message, PluginRequestFailureKind.OutputIncomplete);
    }

    // Matches the SDK's cleaning of HTTP error texts, which plugins cannot call.
    private static string CleanErrorText(string text, string? apiKey)
    {
        // Redacted before the cut, which could leave part of the key behind.
        if (!string.IsNullOrEmpty(apiKey))
            text = text.Replace(apiKey, "[redacted]", StringComparison.Ordinal);
        text = string.Join(' ', text.Split(default(char[]), StringSplitOptions.RemoveEmptyEntries));
        if (text.Length <= 300)
            return text;

        return text[..(char.IsHighSurrogate(text[298]) ? 298 : 299)] + "…";
    }

    // Providers send times as numbers or as strings.
    internal static double? Seconds(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && TryReadDouble(element, name, out var seconds)
        && double.IsFinite(seconds) && seconds >= 0 ? seconds : null;

    // A Fish Audio sound description split between segments, as in "[loud" and "noise] Hello", stays in them. The
    // text doesn't have it.
    private static bool HasSplitSound(List<PluginTranscriptionSegment> segments, string text) =>
        segments.Exists(segment =>
            segment.Text.LastIndexOf('[') is >= 0 and var start
            && segment.Text.IndexOf(']', start) < 0
            && !text.Contains(segment.Text[start..].TrimEnd(), StringComparison.Ordinal));

    private static List<PluginTranscriptionSegment> ParseSegments(JsonElement root, bool removeSpeakerMarkers)
    {
        var afterMarker = false;
        var segments = new List<PluginTranscriptionSegment>();
        if (!root.TryGetProperty("segments", out var segmentArray)
            || segmentArray.ValueKind != JsonValueKind.Array)
        {
            return segments;
        }

        foreach (var segment in segmentArray.EnumerateArray())
        {
            if (segment.ValueKind != JsonValueKind.Object
                || !segment.TryGetProperty("text", out var segmentText)
                || segmentText.ValueKind != JsonValueKind.String
                || !segment.TryGetProperty("start", out var startElement)
                || startElement.ValueKind != JsonValueKind.Number
                || !startElement.TryGetDouble(out var start) || !double.IsFinite(start) || start < 0
                || !segment.TryGetProperty("end", out var endElement)
                || endElement.ValueKind != JsonValueKind.Number
                || !endElement.TryGetDouble(out var end) || !double.IsFinite(end) || end < start)
            {
                continue;
            }

            var text = segmentText.GetString()!;
            if (removeSpeakerMarkers)
            {
                text = FishAudioSpeakerMarkers.Remove(text, ref afterMarker);
                if (text.Length == 0)
                    continue;
            }

            segments.Add(new PluginTranscriptionSegment(text, start, end)
            {
                NoSpeechProbability = segment.TryGetProperty("no_speech_prob", out var probability)
                    && probability.ValueKind == JsonValueKind.Number
                    && probability.TryGetSingle(out var value) ? value : null,
            });
        }

        return segments;
    }

    // Normalization helpers

    // The saved model while the list offers it. The list is sorted by name, so its first entry is only the
    // last resort.
    private static string ResolveSelection(string? saved, IReadOnlyList<PluginModelInfo> available, string preferredDefault)
    {
        foreach (var candidate in (string?[])[saved, preferredDefault])
        {
            if (candidate is not null && available.Any(model => string.Equals(model.Id, candidate, StringComparison.Ordinal)))
                return candidate;
        }

        return available[0].Id;
    }

    // The pane saves every field back. The model in use may only stand in for the saved one, and a refresh
    // may have dropped the shown one, so neither may replace a saved choice.
    private static bool IsNewChoice(
        string? value,
        string? saved,
        string inUse,
        IReadOnlyList<PluginModelInfo> available) =>
        value is not null
        && (saved is null || !string.Equals(value, inUse, StringComparison.Ordinal))
        && available.Any(model => string.Equals(model.Id, value, StringComparison.Ordinal));

    private void MigrateSavedLlmModel(IPluginHostServices host)
    {
        // Only a missing selection, or the pre-1.1.0 default without the user-selected marker, moves to
        // the free router. Other saved IDs may be an explicit (often paid) choice from before the marker.
        var userSelected = host.GetSetting<bool?>(UserSelectedLlmModelSettingName) == true;
        if (string.IsNullOrWhiteSpace(_savedLlmModelId)
            || (!userSelected
                && string.Equals(_savedLlmModelId, LegacyFallbackDefaultLlmModelId, StringComparison.OrdinalIgnoreCase)))
        {
            _savedLlmModelId = DefaultLlmModelId;
            host.SetSetting(SelectedLlmModelSettingName, _savedLlmModelId);
            host.SetSetting(UserSelectedLlmModelSettingName, false);
            return;
        }

        // Backfill the user-selection flag for saved selections that predate it.
        if (!userSelected)
            host.SetSetting(UserSelectedLlmModelSettingName, true);
    }

    // Only OpenRouter's Batch API serves these; every request this plugin sends for one is refused.
    private static bool IsBatchOnly(string modelId) => modelId.EndsWith(":batch", StringComparison.OrdinalIgnoreCase);

    private static List<OpenRouterFetchedModel> NormalizeFetchedModels(IEnumerable<OpenRouterFetchedModel> models)
    {
        var distinct = models
            .Where(model => !string.IsNullOrWhiteSpace(model.Id) && !IsBatchOnly(model.Id))
            .DistinctBy(model => model.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var normalized = distinct
            .Where(model => !IsFreeRouter(model))
            .OrderBy(model => model.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (normalized.Count == 0)
            return [];

        var context = distinct.Find(IsFreeRouter)?.ContextLength;
        return [s_defaultFetchedModel with { ContextLength = context }, .. normalized];

        static bool IsFreeRouter(OpenRouterFetchedModel model) =>
            string.Equals(model.Id, DefaultLlmModelId, StringComparison.OrdinalIgnoreCase);
    }

    private static List<OpenRouterFetchedModel> NormalizeFetchedTranscriptionModels(IEnumerable<OpenRouterFetchedModel> models) =>
        models
            .Where(model => !string.IsNullOrWhiteSpace(model.Id) && !IsBatchOnly(model.Id))
            .DistinctBy(model => model.Id, StringComparer.OrdinalIgnoreCase)
            .OrderBy(model => model.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static string? NormalizeApiKey(string? apiKey) =>
        string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim();

    private static string? NormalizeLanguage(string? language) =>
        string.IsNullOrWhiteSpace(language) ? null : language.Trim();

    internal static string NormalizeTemperatureMode(string? mode) =>
        string.Equals(mode, TemperatureModeCustom, StringComparison.OrdinalIgnoreCase)
            ? TemperatureModeCustom
            : TemperatureModeProviderDefault;

    internal static double NormalizeTemperatureValue(double? value)
    {
        // `Math.Clamp(double.NaN, …)` returns NaN unchanged (IEEE 754: every
        // NaN comparison is false, so the min/max checks short-circuit). A
        // persisted NaN would later throw inside System.Text.Json when the
        // chat-completion body is serialized — and re-throw on every activate
        // that loads the setting. Reject non-finite inputs up-front so a
        // corrupted config can't poison the runtime. Matches the OpenAi plugin
        // hardening landed in B5.
        if (value is null || !double.IsFinite(value.Value))
            return 0.3;

        return Math.Clamp(value.Value, 0.0, 2.0);
    }

    private static bool TryReadDouble(JsonElement element, string propertyName, out double value)
    {
        if (element.TryGetProperty(propertyName, out var property))
        {
            if (property.ValueKind == JsonValueKind.Number && property.TryGetDouble(out value))
                return true;

            if (property.ValueKind == JsonValueKind.String
                && double.TryParse(
                    property.GetString(),
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out value))
            {
                return true;
            }
        }

        value = 0;
        return false;
    }

    // IPluginSettingsProvider
    //
    // The Windows build exposed these via a WPF OpenRouterSettingsView UserControl
    // (search box, refresh button, model picker, credits read-out, temperature
    // slider). The fork renders settings generically from the metadata below.
    // The fork has no explicit "refresh" button in the generic settings UI, so
    // ValidateAsync is the user's single entry point: it both validates the key
    // and refreshes the dynamic model catalogs + credits. Same pattern as B1
    // (xAI), B3 (Smallest AI), B4/B5 (OpenAI).

    public IReadOnlyList<PluginSettingDefinition> GetSettingDefinitions() =>
        [
            new(
                Key: ApiKeySecretName,
                Label: Loc.L("Settings.ApiKey"),
                IsSecret: true,
                Placeholder: "sk-or-...",
                Description: Loc.L("Settings.ApiKeyDescription")
            ),
            new(
                Key: SelectedTranscriptionModelSettingName,
                Label: Loc.L("Settings.TranscriptionModel"),
                Description: _fetchedTranscriptionModels.Count > 0
                    ? Loc.L("Settings.TranscriptionModelFetched", _fetchedTranscriptionModels.Count)
                    : Loc.L("Settings.TranscriptionModelDefault"),
                Options: TranscriptionModels
                    .Select(m => new PluginSettingOption(m.Id, m.DisplayName))
                    .ToList(),
                Kind: PluginSettingKind.Dropdown
            ),
            new(
                Key: SelectedLlmModelSettingName,
                Label: Loc.L("Settings.LlmModel"),
                Description: _fetchedModels.Count > 0
                    ? Loc.L("Settings.LlmModelFetched", _fetchedModels.Count)
                    : Loc.L("Settings.LlmModelDefault"),
                Options: SupportedModels
                    .Select(m => new PluginSettingOption(m.Id, m.DisplayName))
                    .ToList(),
                Kind: PluginSettingKind.Dropdown
            ),
            new(
                Key: TemperatureModeSettingName,
                Label: Loc.L("Settings.Temperature"),
                Description: Loc.L("Settings.TemperatureModeDescription"),
                Options:
                [
                    new PluginSettingOption(TemperatureModeProviderDefault, Loc.L("Settings.TemperatureProviderDefault")),
                    new PluginSettingOption(TemperatureModeCustom, Loc.L("Settings.TemperatureCustom")),
                ],
                Kind: PluginSettingKind.Dropdown
            ),
            new(
                Key: TemperatureValueSettingName,
                Label: Loc.L("Settings.TemperatureValue"),
                Placeholder: "0.3",
                Description: Loc.L("Settings.TemperatureDescription"),
                Kind: PluginSettingKind.Text
            ),
            new(
                Key: LlmStreamingSettings.StreamResponsesSettingKey,
                Label: Loc.L("Settings.StreamResponses"),
                Description: Loc.L("Settings.StreamResponsesDescription"),
                Kind: PluginSettingKind.Boolean
            ),
        ];

    public Task<string?> GetSettingValueAsync(string key, CancellationToken ct = default) =>
        Task.FromResult(
            key switch
            {
                ApiKeySecretName => ApiKey,
                SelectedTranscriptionModelSettingName => SelectedModelId,
                SelectedLlmModelSettingName => SelectedLlmModelId,
                TemperatureModeSettingName => TemperatureMode,
                TemperatureValueSettingName => TemperatureValue.ToString(CultureInfo.InvariantCulture),
                LlmStreamingSettings.StreamResponsesSettingKey
                    => _streamResponses ? "true" : "false",
                _ => null,
            });

    public async Task SetSettingValueAsync(string key, string? value, CancellationToken ct = default)
    {
        switch (key)
        {
            case ApiKeySecretName:
                await SetApiKeyAsync(value ?? string.Empty);
                break;
            case SelectedTranscriptionModelSettingName:
                if (IsNewChoice(value, _savedTranscriptionModelId, TranscriptionModelInUse, TranscriptionModels))
                    SelectModel(value!);
                break;
            case SelectedLlmModelSettingName:
                if (IsNewChoice(value, _savedLlmModelId, SelectedLlmModelId, SupportedModels))
                    SelectLlmModel(value!);
                break;
            case TemperatureModeSettingName:
                SetTemperatureMode(value);
                break;
            case TemperatureValueSettingName:
                // `double.TryParse(..., NumberStyles.Float, ...)` accepts
                // "NaN" / "Infinity" / "-Infinity" — reject them before they
                // can reach the persisted setting (System.Text.Json throws on
                // non-finite doubles by default, which would break both save
                // and the next activate). Matches the OpenAi plugin guard.
                if (double.TryParse(
                        value,
                        NumberStyles.Float,
                        CultureInfo.InvariantCulture,
                        out var parsedTemperature)
                    && double.IsFinite(parsedTemperature))
                {
                    SetTemperatureValue(parsedTemperature);
                }
                break;
            case LlmStreamingSettings.StreamResponsesSettingKey:
                SetStreamResponses(ParseBool(value));
                break;
        }
    }

    private void SetStreamResponses(bool enabled)
    {
        _streamResponses = enabled;
        _host?.SetSetting(LlmStreamingSettings.StreamResponsesSettingKey, enabled);
    }

    private static bool ParseBool(string? value) =>
        string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);

    public async Task<PluginSettingsValidationResult?> ValidateAsync(CancellationToken ct = default)
    {
        if (ApiKey is not { } apiKey)
            return new PluginSettingsValidationResult(false, Loc.L("Settings.EnterApiKey"));

        var valid = await ValidateApiKeyAsync(apiKey, ct);
        if (valid != true)
            return ApiKeyValidation.Failure(Loc, valid);

        long generation;
        lock (_catalogLock)
        {
            // A key saved meanwhile has started its own refresh, which must keep running.
            if (ApiKey != apiKey)
                return new PluginSettingsValidationResult(true, Loc.L("Settings.ApiKeyValid"));

            generation = ++_catalogGeneration;
            _catalogRefresh.Cancel();
        }

        var llmModels = await FetchModelsAsync(ct);
        var transcriptionModels = await FetchTranscriptionModelsAsync(ct);
        TryCommitCatalogs(llmModels, transcriptionModels, generation, ct);

        var credits = await FetchCreditsAsync(ct);

        var parts = new List<string> { Loc.L("Settings.ApiKeyValid") };
        if (llmModels.Count > 0)
            parts.Add(Loc.L("Settings.FetchedLlmModels", llmModels.Count));
        if (transcriptionModels.Count > 0)
            parts.Add(Loc.L("Settings.FetchedTranscriptionModels", transcriptionModels.Count));
        if (credits is { } remaining)
        {
            parts.Add(Loc.L(
                "Settings.RemainingCredits",
                FormattableString.Invariant($"${remaining:0.00}")));
        }

        return new PluginSettingsValidationResult(true, string.Join(" ", parts));
    }

    private sealed record OpenRouterModelsResponse(List<OpenRouterApiModel> Data);

    // ReSharper disable ClassNeverInstantiated.Local -- these records are populated by JSON deserialization of the models response.
    private sealed record OpenRouterApiModel(
        string Id,
        string Name,
        OpenRouterPricing? Pricing,
        OpenRouterArchitecture? Architecture,
        int? ContextLength,
        OpenRouterReasoning? Reasoning,
        OpenRouterTopProvider? TopProvider);

    private sealed record TranscriptionAbilitiesResponse(List<TranscriptionAbilities?>? Data);

    private sealed record TranscriptionAbilities(string Id, List<TranscriptionOutput?>? OutputModalities);

    private sealed record TranscriptionOutput(string? Type, TranscriptionParameters? SupportedParameters);

    private sealed record TranscriptionParameters(AllowedValues? ResponseFormat, AllowedItems? TimestampGranularities);

    private sealed record AllowedItems(AllowedValues? Items);

    private sealed record AllowedValues(List<string>? Values);

    private sealed record OpenRouterPricing(string? Prompt, string? Completion);

    private sealed record OpenRouterArchitecture(string? Modality);

    private sealed record OpenRouterReasoning(bool? Mandatory, bool? DefaultEnabled);

    private sealed record OpenRouterTopProvider(int? ContextLength, int? MaxCompletionTokens);
}
