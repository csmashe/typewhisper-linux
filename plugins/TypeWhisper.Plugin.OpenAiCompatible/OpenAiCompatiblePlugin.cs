// ReSharper disable MemberCanBePrivate.Global
// ReSharper disable NotAccessedPositionalProperty.Global
// ReSharper disable UnusedMember.Global
// Plugin types are instantiated by the host via reflection and invoked through plugin interfaces
// and JSON settings binding; the analyzer cannot see those consumers, so these .Global inspections misfire.

using System.Globalization;
using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using TypeWhisper.Plugins.Shared.Net;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Helpers;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.PluginSDK.WebSockets;
using TypeWhisper.Plugins.Shared.OpenAi;

namespace TypeWhisper.Plugin.OpenAiCompatible;

public sealed class OpenAiCompatiblePlugin
    : ITranscriptionEnginePlugin,
        ITranscriptionLanguageSelectionCapabilities,
        ILlmProviderPlugin,
        ILlmProviderEndpoint,
        IPluginSettingsProvider,
        IModelCatalogProvider,
        IPluginLocalizationAware,
        IPluginCollectionSettingsProvider,
        IAdditionalTranscriptionEnginesProvider,
        IAdditionalLlmProvidersProvider
{
    // Additional named endpoints ("profiles") layered on top of the default endpoint.
    // Each becomes its own selectable transcription engine / LLM provider via the
    // role wrapper below. The default endpoint keeps using the original flat settings
    // keys (baseUrl/api-key/selectedModel/...) so existing single-endpoint setups are
    // unchanged.
    private const string LlmRequestTimeoutSettingKey = "llmRequestTimeoutSeconds";
    private int _llmRequestTimeoutSeconds = 300;

    private const string ThinkingModeSettingKey = "thinkingMode";
    private ThinkingMode _thinkingMode;

    private const string ApiVersionSettingKey = "apiVersion";
    private const string BatchEndpointSettingKey = "batchEndpoint";
    private string _apiVersion = "";
    private string _batchEndpoint = "standard";

    private const string TranscriptionModeSettingKey = "transcriptionMode";
    private const string RealtimeProtocolSettingKey = "realtimeProtocol";
    private string _transcriptionMode = "auto";
    private string _realtimeProtocol = "auto";

    private const string TextApiSettingKey = "textApi";
    private const string ReasoningEffortSettingKey = "reasoningEffort";
    private const string TemperatureModeSettingKey = "temperatureMode";
    private const string TemperatureSettingKey = "temperature";
    private string _textApi = "chat-completions";
    private string _reasoningEffort = "";
    private string _temperatureMode = "provider-default";
    private double _temperature = 0.3;

    private const string AdditionalProfilesSettingKey = "additionalProfiles";
    private const string ProfilesCollectionKey = "profiles";
    private const string ProfileIdPrefix = "openai-compatible-";

    private readonly HttpClient _httpClient;

    // A server on this computer is trusted as local (alias suggestions rely on it), so its
    // requests must not follow a redirect or go through a proxy to another machine.
    private readonly HttpClient _loopbackHttpClient;

    // Azure gets the key in its own header too, which .NET would keep on a redirect. Other servers may
    // depend on redirects and get the key only in the Authorization header.
    private readonly HttpClient _azureHttpClient;
    private readonly IWebSocketTransportFactory? _transportFactory;
    private readonly TimeSpan _nonLlmTimeout;
    private IPluginHostServices? _host;
    private List<FetchedModel> _fetchedModels = [];
    private bool _streamResponses = true;
    private readonly List<OpenAiCompatibleProfile> _additionalProfiles = [];
    // Snapshot profile endpoints and their keys together, outside a save's
    // multi-step secret/metadata commit. Never hold this gate across HTTP.
    private readonly SemaphoreSlim _profileCommit = new(1, 1);
    private long _profileRevision;
    private readonly Dictionary<string, string?> _additionalApiKeys = new(StringComparer.Ordinal);
    private readonly Dictionary<string, OpenAiCompatibleProfileRole> _profileRoles =
        new(StringComparer.Ordinal);

    // Fences fetch-then-apply work for the default endpoint. The revision is an
    // identity token rather than a value comparison, so A -> B -> A is still a
    // connection change and an older A response cannot become current again.
    private readonly Lock _defaultConnectionLock = new();
    private long _defaultConnectionRevision;

    // Guards _profileRoles: the capability getters populate it lazily (a read that
    // mutates) while model-selection, catalog refresh, and invalidation remove from it,
    // and these run on different threads (host capability rebuilds vs. UI/async paths).
    private readonly Lock _profileRolesLock = new();

    public OpenAiCompatiblePlugin()
        : this(
            new HttpClient { Timeout = Timeout.InfiniteTimeSpan },
            loopbackHttpClient: new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
            {
                Timeout = Timeout.InfiniteTimeSpan,
            },
            azureHttpClient: NoRedirectHttp.CreateClient(Timeout.InfiniteTimeSpan))
    {
    }

    internal OpenAiCompatiblePlugin(
        HttpClient httpClient, TimeSpan? nonLlmTimeout = null, IWebSocketTransportFactory? transportFactory = null,
        HttpClient? loopbackHttpClient = null, HttpClient? azureHttpClient = null)
    {
        _httpClient = httpClient;
        _loopbackHttpClient = loopbackHttpClient ?? httpClient;
        _azureHttpClient = azureHttpClient ?? httpClient;
        _transportFactory = transportFactory;
        _nonLlmTimeout = nonLlmTimeout ?? TimeSpan.FromMinutes(5);
    }

    public string PluginId => "com.typewhisper.openai-compatible";
    public string PluginName => "OpenAI Compatible";
    public string PluginVersion => PluginBuildInfo.Version;

    public async Task ActivateAsync(IPluginHostServices host)
    {
        _host = host;
        _llmRequestTimeoutSeconds = Math.Clamp(host.GetSetting<int?>(LlmRequestTimeoutSettingKey) ?? 300, 5, 3600);
        _thinkingMode = ParseThinkingMode(host.GetSetting<string>(ThinkingModeSettingKey));
        _apiVersion = (host.GetSetting<string>(ApiVersionSettingKey) ?? "").Trim();
        _batchEndpoint = NormalizeBatchEndpoint(host.GetSetting<string>(BatchEndpointSettingKey));
        _transcriptionMode = NormalizeTranscriptionMode(host.GetSetting<string>(TranscriptionModeSettingKey));
        _realtimeProtocol = NormalizeRealtimeProtocol(host.GetSetting<string>(RealtimeProtocolSettingKey));
        _textApi = NormalizeTextApi(host.GetSetting<string>(TextApiSettingKey));
        _reasoningEffort = NormalizeReasoningEffort(host.GetSetting<string>(ReasoningEffortSettingKey));
        _temperatureMode = NormalizeTemperatureMode(host.GetSetting<string>(TemperatureModeSettingKey));
        _temperature = NormalizeTemperature(host.GetSetting<double?>(TemperatureSettingKey) ?? 0.3);
        ApiKey = await host.LoadSecretAsync("api-key");
        BaseUrl = host.GetSetting<string>("baseUrl");
        SelectedModelId = host.GetSetting<string>("selectedModel");
        SelectedLlmModelId = host.GetSetting<string>("selectedLlmModel");
        _streamResponses = host.GetSetting<bool?>(LlmStreamingSettings.StreamResponsesSettingKey) ?? true;

        var modelsJson = host.GetSetting<string>("fetchedModels");
        if (!string.IsNullOrEmpty(modelsJson))
        {
            try
            {
                _fetchedModels = JsonSerializer.Deserialize<List<FetchedModel>>(modelsJson) ?? [];
            }
            catch
            {
                _fetchedModels = [];
            }
        }

        await LoadAdditionalProfilesAsync(host);

        // Don't log the raw base URL: it is user-supplied and could carry credentials
        // (userinfo or a query token) into shared log/support bundles. IsConfigured
        // already conveys whether an endpoint is set.
        host.Log(
            PluginLogLevel.Info,
            $"Activated (configured={IsConfigured}, additionalProfiles={_additionalProfiles.Count})");
    }

    public Task DeactivateAsync()
    {
        _host = null;
        return Task.CompletedTask;
    }

    public string ProviderId => "openai-compatible";
    public string ProviderDisplayName => "Custom Server";

    public bool IsConfigured => !string.IsNullOrEmpty(BaseUrl);

    public IReadOnlyList<PluginModelInfo> TranscriptionModels
    {
        get
        {
            var models = _fetchedModels.Select(m => new PluginModelInfo(m.Id, m.Id)).ToList();

            if (models.Count == 0 && !string.IsNullOrEmpty(SelectedModelId))
                return [new PluginModelInfo(SelectedModelId, SelectedModelId)];

            return models;
        }
    }

    public string? SelectedModelId { get; private set; }

    public void SelectModel(string modelId)
    {
        SelectedModelId = modelId;
        _host?.SetSetting("selectedModel", modelId);
    }

    public bool SupportsStreaming => UsesRealtime(_transcriptionMode, SelectedModelId);
    // A realtime 413 rejects the handshake before any audio is sent. Smaller chunks cannot help.
    public bool SupportsHostSplitting => !SupportsStreaming;
    public bool SupportsTranslation => !SupportsStreaming;
    public bool SupportsLanguageHints => SupportsStreaming
        && OpenAiRealtimeStreamingSession.IsLiveModel(SelectedModelId ?? "", _realtimeProtocol);
    public LanguageSelectionSupport AutomaticDetectionSupport => LanguageSelectionSupport.Supported;
    public LanguageSelectionSupport ExplicitSelectionSupport => LanguageSelectionSupport.Supported;

    public Task<PluginTranscriptionResult> TranscribeAsync(
        byte[] wavAudio,
        string? language,
        bool translate,
        string? prompt,
        CancellationToken ct
    ) => TranscribeWithLanguageHintsAsync(wavAudio, LanguageHints(language), translate, prompt, ct);

    // The SDK default would keep only the first hint; forward them all.
    public Task<PluginTranscriptionResult> TranscribeStreamingWithLanguageHintsAsync(
        byte[] wavAudio, IReadOnlyList<string> languageHints, bool translate, string? prompt,
        Func<string, bool> onProgress, CancellationToken ct) =>
        TranscribeWithLanguageHintsAsync(wavAudio, languageHints, translate, prompt, ct);

    public async Task<PluginTranscriptionResult> TranscribeWithLanguageHintsAsync(
        byte[] wavAudio,
        IReadOnlyList<string> languageHints,
        bool translate,
        string? prompt,
        CancellationToken ct
    )
    {
        var (baseUrl, apiKey) = (BaseUrl, ApiKey);
        if (string.IsNullOrEmpty(baseUrl))
            throw new PluginRequestException(Loc.L("Settings.ServerUrlNotConfigured"), PluginRequestFailureKind.Configuration);
        if (string.IsNullOrEmpty(SelectedModelId))
            throw new PluginRequestException(Loc.L("Settings.NoTranscriptionModelSelected"), PluginRequestFailureKind.Configuration);

        var hints = NormalizeLanguageHints(languageHints);
        if (SupportsStreaming)
        {
            if (translate)
                throw new PluginRequestException(Loc.L("Settings.RealtimeNoTranslation"), PluginRequestFailureKind.Configuration);
            return await TranscribeRealtimeAsync(baseUrl, _apiVersion, apiKey, SelectedModelId!, _realtimeProtocol,
                wavAudio, hints, prompt, ct);
        }

        var endpoint = BatchUri(baseUrl, _apiVersion, _batchEndpoint, SelectedModelId!, translate);
        return await RunNonLlmRequestAsync(baseUrl, apiKey, token => OpenAiTranscriptionHelper.TranscribeAsync(
            ClientFor(baseUrl),
            baseUrl,
            "",
            SelectedModelId!,
            wavAudio,
            hints.Count > 0 ? hints[0] : null,
            translate,
            _batchEndpoint == "deployment-scoped" || _apiVersion.Length > 0 ? "json" : "verbose_json",
            prompt,
            endpointOverride: endpoint,
            requestHeaders: AuthenticationHeaders(endpoint, apiKey),
            ct: token
        ), ct);
    }

    public Task<IStreamingSession> StartStreamingAsync(string? language, CancellationToken ct) =>
        StartStreamingWithLanguageHintsAsync(LanguageHints(language), ct);

    public Task<IStreamingSession> StartStreamingWithLanguageHintsAsync(
        IReadOnlyList<string> languageHints, CancellationToken ct) =>
        StartStreamingWithLanguageHintsAndPromptAsync(languageHints, null, ct);

    public Task<IStreamingSession> StartStreamingWithLanguageHintsAndPromptAsync(
        IReadOnlyList<string> languageHints, string? prompt, CancellationToken ct) =>
        StartStreamingForEndpointAsync(BaseUrl, _apiVersion, ApiKey, SelectedModelId,
            _transcriptionMode, _realtimeProtocol, languageHints, prompt, ct);

    private async Task<IStreamingSession> StartStreamingForEndpointAsync(
        string? baseUrl, string apiVersion, string? apiKey, string? modelId,
        string transcriptionMode, string realtimeProtocol,
        IReadOnlyList<string> languageHints, string? prompt, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(modelId))
            throw new PluginRequestException(Loc.L("Settings.NoTranscriptionModelSelected"), PluginRequestFailureKind.Configuration);
        if (!UsesRealtime(transcriptionMode, modelId))
            throw new NotSupportedException();
        if (string.IsNullOrEmpty(baseUrl))
            throw new PluginRequestException(Loc.L("Settings.ServerUrlNotConfigured"), PluginRequestFailureKind.Configuration);

        var endpoint = RealtimeUri(baseUrl, apiVersion);
        // Server VAD commits per utterance so live partials arrive before the user stops.
        try
        {
            return await OpenAiRealtimeStreamingSession.ConnectAsync(
                endpoint, AuthenticationHeaders(endpoint, apiKey), modelId, languageHints, prompt,
                useServerVad: true, realtimeProtocol, ct, _transportFactory);
        }
        catch (Exception ex) when (RequestRejection(baseUrl, apiKey, ex) is { } rejection)
        {
            throw rejection;
        }
    }

    // Recorded audio on a realtime endpoint goes over the same WebSocket; there is no batch route.
    private Task<PluginTranscriptionResult> TranscribeRealtimeAsync(
        string baseUrl, string apiVersion, string? apiKey, string modelId, string realtimeProtocol,
        byte[] wavAudio, IReadOnlyList<string> languageHints, string? prompt, CancellationToken ct)
    {
        var endpoint = RealtimeUri(baseUrl, apiVersion);
        return RunNonLlmRequestAsync(baseUrl, apiKey, token => OpenAiRealtimeStreamingSession.TranscribeWavAsync(
            endpoint, AuthenticationHeaders(endpoint, apiKey), modelId, wavAudio, languageHints,
            prompt, realtimeProtocol, token, _transportFactory), ct);
    }

    private static List<string> LanguageHints(string? language) =>
        language is null ? [] : NormalizeLanguageHints([language]);

    private static List<string> NormalizeLanguageHints(IReadOnlyList<string> languageHints)
    {
        var hints = new List<string>();
        foreach (var hint in languageHints)
        {
            var trimmed = hint.Trim();
            if (string.IsNullOrEmpty(trimmed)
                || trimmed.Equals("auto", StringComparison.OrdinalIgnoreCase)
                || hints.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                continue;
            hints.Add(trimmed);
        }
        return hints;
    }

    public string ProviderName => "OpenAI Compatible";

    public bool IsAvailable => IsConfigured && !string.IsNullOrEmpty(SelectedLlmModelId);

    public Uri? LlmEndpoint => EndpointUri(BaseUrl);

    public IReadOnlyList<PluginModelInfo> SupportedModels
    {
        get
        {
            var models = _fetchedModels.Select(m => new PluginModelInfo(m.Id, m.Id)).ToList();

            if (models.Count == 0 && !string.IsNullOrEmpty(SelectedLlmModelId))
                return [new PluginModelInfo(SelectedLlmModelId, SelectedLlmModelId)];

            return models;
        }
    }

    public async Task<string> ProcessAsync(
        string systemPrompt,
        string userText,
        string model,
        CancellationToken ct
    )
    {
        var (baseUrl, apiKey) = (BaseUrl, ApiKey);
        if (string.IsNullOrEmpty(baseUrl))
            throw new PluginRequestException(Loc.L("Settings.ServerUrlNotConfigured"), PluginRequestFailureKind.Configuration);

        var modelId = !string.IsNullOrEmpty(model) ? model : SelectedLlmModelId ?? "";
        if (string.IsNullOrEmpty(modelId))
            throw new PluginRequestException(Loc.L("Settings.NoLlmModelSelected"), PluginRequestFailureKind.Configuration);

        using var timeout = CreateLlmTimeout(_llmRequestTimeoutSeconds, ct);
        try
        {
            if (_textApi == "responses")
                return StripThinking(await CreateResponsesClient(baseUrl, _apiVersion, apiKey, ProviderName).ProcessAsync(
                    systemPrompt, userText, modelId, NullIfWhiteSpace(_reasoningEffort), timeout.Token,
                    _temperatureMode == "custom" && _reasoningEffort.Length == 0 ? _temperature : null));

            return await OpenAiChatHelper.SendChatCompletionAsync(
                ClientFor(baseUrl),
                baseUrl,
                "",
                modelId,
                systemPrompt,
                userText,
                BuildRequestOptions(baseUrl, _thinkingMode, _temperatureMode, _temperature, _apiVersion, apiKey),
                timeout.Token
            );
        }
        catch (Exception ex) when (RequestRejection(baseUrl, apiKey, ex) is { } rejection)
        {
            throw rejection;
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            throw new TimeoutException(Loc.L("Settings.LlmRequestTimedOut"), ex);
        }
    }

    public bool StreamsResponse(string model) => _streamResponses && _textApi != "responses";

    public async IAsyncEnumerable<string> ProcessStreamingAsync(
        string systemPrompt,
        string userText,
        string model,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct
    )
    {
        if (!StreamsResponse(model))
        {
            yield return await ProcessAsync(systemPrompt, userText, model, ct);
            yield break;
        }

        var (baseUrl, apiKey) = (BaseUrl, ApiKey);
        if (string.IsNullOrEmpty(baseUrl))
            throw new PluginRequestException(Loc.L("Settings.ServerUrlNotConfigured"), PluginRequestFailureKind.Configuration);

        var modelId = !string.IsNullOrEmpty(model) ? model : SelectedLlmModelId ?? "";
        if (string.IsNullOrEmpty(modelId))
            throw new PluginRequestException(Loc.L("Settings.NoLlmModelSelected"), PluginRequestFailureKind.Configuration);

        using var timeout = CreateLlmTimeout(_llmRequestTimeoutSeconds, ct);
        var source = OpenAiChatHelper.SendChatCompletionStreamingAsync(
            ClientFor(baseUrl),
            baseUrl,
            "",
            modelId,
            systemPrompt,
            userText,
            BuildRequestOptions(baseUrl, _thinkingMode, _temperatureMode, _temperature, _apiVersion, apiKey),
            timeout.Token
        );

        await using var enumerator = source.GetAsyncEnumerator(timeout.Token);
        while (true)
        {
            bool hasNext;
            try
            {
                hasNext = await enumerator.MoveNextAsync();
            }
            catch (Exception ex) when (RequestRejection(baseUrl, apiKey, ex) is { } rejection)
            {
                throw rejection;
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested)
            {
                throw new TimeoutException(Loc.L("Settings.LlmRequestTimedOut"), ex);
            }
            if (!hasNext)
                yield break;
            yield return enumerator.Current;
        }
    }

    internal string? BaseUrl { get; private set; }

    internal string? ApiKey { get; private set; }

    private IPluginLocalization? _injectedLocalization;

    public void SetLocalization(IPluginLocalization localization) =>
        _injectedLocalization = localization;

    // Prefer the host's localization once activated; fall back to the catalog
    // injected at load so settings labels/validation resolve even when this
    // plugin is disabled (never activated, so _host is null).
    internal IPluginLocalization? Loc => _host?.Localization ?? _injectedLocalization;
    internal string? SelectedTranscriptionModelId => SelectedModelId;
    internal string? SelectedLlmModelId { get; private set; }

    internal IReadOnlyList<FetchedModel> FetchedModels => _fetchedModels;

    internal void SetBaseUrl(string url)
    {
        // Helpers append "/v1/..." themselves; pasted URLs often already
        // include "/v1", so strip a trailing "/v1" segment to avoid building
        // "/v1/v1/models" and similar paths.
        var normalized = NormalizeBaseUrl(url);
        lock (_defaultConnectionLock)
        {
            var changed = !string.Equals(BaseUrl, normalized, StringComparison.Ordinal);
            BaseUrl = normalized;
            if (changed)
            {
                // Bump and invalidate before the host persist: if the settings write
                // throws, the new URL must not stay live at the old revision with the
                // old catalog still applied.
                _defaultConnectionRevision++;
                SetFetchedModels([], notifyCapabilitiesChanged: false);
            }

            _host?.SetSetting("baseUrl", normalized);
        }

        _host?.NotifyCapabilitiesChanged();
    }

    internal async Task SetApiKeyAsync(string key)
    {
        var apiKey = string.IsNullOrWhiteSpace(key) ? null : key;

        if (_host is not null)
        {
            if (apiKey is null)
                await _host.DeleteSecretAsync("api-key");
            else
                await _host.StoreSecretAsync("api-key", apiKey);
        }

        lock (_defaultConnectionLock)
        {
            var changed = !string.Equals(ApiKey, apiKey, StringComparison.Ordinal);
            ApiKey = apiKey;
            if (changed)
            {
                _defaultConnectionRevision++;
                SetFetchedModels([], notifyCapabilitiesChanged: false);
            }
        }

        _host?.NotifyCapabilitiesChanged();
    }

    internal void SelectLlmModel(string modelId)
    {
        SelectedLlmModelId = modelId;
        _host?.SetSetting("selectedLlmModel", modelId);
    }

    internal void SetStreamResponses(bool enabled)
    {
        _streamResponses = enabled;
        _host?.SetSetting(LlmStreamingSettings.StreamResponsesSettingKey, enabled);
    }

    private static bool ParseBool(string? value) =>
        string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);

    internal void SetFetchedModels(List<FetchedModel> models, bool notifyCapabilitiesChanged)
    {
        var selectedModelId = NormalizeModelSelection(SelectedModelId, models);
        var selectedLlmModelId = NormalizeModelSelection(SelectedLlmModelId, models);

        _fetchedModels = models;
        SelectedModelId = selectedModelId;
        SelectedLlmModelId = selectedLlmModelId;

        try
        {
            var json = JsonSerializer.Serialize(models);
            _host?.SetSetting("fetchedModels", json);
        }
        catch
        { /* best effort */
        }

        _host?.SetSetting("selectedModel", selectedModelId);
        _host?.SetSetting("selectedLlmModel", selectedLlmModelId);

        if (notifyCapabilitiesChanged)
            _host?.NotifyCapabilitiesChanged();
    }

    // Returns null on a fetch/parse failure (so callers can keep their cached
    // list), and a (possibly empty) list on a successful /v1/models response —
    // an empty list is a valid "this server has zero models" answer, distinct
    // from "couldn't reach/parse the server."
    internal async Task<List<FetchedModel>?> FetchModelsAsync(CancellationToken ct = default)
    {
        var connection = CaptureDefaultConnection();
        return await FetchModelsForAsync(connection.BaseUrl, connection.ApiKey, connection.ApiVersion, ct);
    }

    internal async Task<bool> ValidateConnectionAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(BaseUrl))
            return false;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_nonLlmTimeout);
        try
        {
            var endpoint = RequestUri(BaseUrl, _apiVersion, "/v1/models");
            using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
            foreach (var (name, value) in AuthenticationHeaders(endpoint, ApiKey))
                request.Headers.TryAddWithoutValidation(name, value);

            using var response = await ClientFor(BaseUrl).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            return response.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (OperationCanceledException ex) when (timeout.IsCancellationRequested)
        {
            throw new TimeoutException(Loc.L("Settings.RequestTimedOut"), ex);
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        _httpClient.Dispose();
        if (!ReferenceEquals(_loopbackHttpClient, _httpClient))
            _loopbackHttpClient.Dispose();
        if (!ReferenceEquals(_azureHttpClient, _httpClient))
            _azureHttpClient.Dispose();
    }

    private HttpClient ClientFor(string? baseUrl)
    {
        var uri = EndpointUri(baseUrl);
        if (LoopbackEndpoint.IsLoopback(uri))
            return _loopbackHttpClient;
        return uri is not null && IsAzure(uri) ? _azureHttpClient : _httpClient;
    }

    public IReadOnlyList<PluginSettingDefinition> GetSettingDefinitions() =>
        [
            new(
                "baseUrl",
                Loc.L("Settings.BaseUrl"),
                false,
                "http://localhost:8000",
                Loc.L("Settings.BaseUrlDescription")
            ),
            new(
                "api-key",
                Loc.L("Settings.ApiKey"),
                true,
                null,
                Loc.L("Settings.ApiKeyDescription")
            ),
            new(
                "selectedModel",
                Loc.L("Settings.TranscriptionModel"),
                Description: _fetchedModels.Count > 0
                    ? Loc.L("Settings.ModelsFetched", _fetchedModels.Count)
                    : Loc.L("Settings.ValidateToFetchModels"),
                Options: BuildModelOptions()
            ),
            new(
                "selectedLlmModel",
                Loc.L("Settings.LlmModel"),
                Description: _fetchedModels.Count > 0
                    ? Loc.L("Settings.ModelsFetched", _fetchedModels.Count)
                    : Loc.L("Settings.ValidateToFetchModels"),
                Options: BuildModelOptions()
            ),
            new(
                Key: LlmStreamingSettings.StreamResponsesSettingKey,
                Label: Loc.L("Settings.StreamResponses"),
                Description: Loc.L("Settings.StreamResponsesDescription"),
                Kind: PluginSettingKind.Boolean
            ),
            BuildLlmRequestTimeoutDefinition(),
            BuildThinkingModeDefinition(),
            BuildApiVersionDefinition(),
            BuildBatchEndpointDefinition(),
            BuildTranscriptionModeDefinition(),
            BuildRealtimeProtocolDefinition(),
            BuildTextApiDefinition(),
            BuildReasoningEffortDefinition(),
            BuildTemperatureModeDefinition(),
            BuildTemperatureDefinition(),
        ];

    public Task<string?> GetSettingValueAsync(string key, CancellationToken ct = default) =>
        Task.FromResult(
            key switch
            {
                LlmRequestTimeoutSettingKey => _llmRequestTimeoutSeconds.ToString(CultureInfo.InvariantCulture),
                ThinkingModeSettingKey => FormatThinkingMode(_thinkingMode),
                ApiVersionSettingKey => _apiVersion,
                BatchEndpointSettingKey => _batchEndpoint,
                TranscriptionModeSettingKey => _transcriptionMode,
                RealtimeProtocolSettingKey => _realtimeProtocol,
                TextApiSettingKey => _textApi,
                ReasoningEffortSettingKey => _reasoningEffort,
                TemperatureModeSettingKey => _temperatureMode,
                TemperatureSettingKey => _temperature.ToString(CultureInfo.InvariantCulture),
                "baseUrl" => BaseUrl,
                "api-key" => ApiKey,
                "selectedModel" => SelectedModelId,
                "selectedLlmModel" => SelectedLlmModelId,
                LlmStreamingSettings.StreamResponsesSettingKey
                    => _streamResponses ? "true" : "false",
                _ => null,
            }
        );

    public async Task SetSettingValueAsync(
        string key,
        string? value,
        CancellationToken ct = default
    )
    {
        switch (key)
        {
            case LlmRequestTimeoutSettingKey:
                if (!int.TryParse(value, out var seconds))
                    throw new ArgumentException(Loc.L("Settings.LlmRequestTimeoutInvalid", 5, 3600));
                _llmRequestTimeoutSeconds = Math.Clamp(seconds, 5, 3600);
                _host?.SetSetting(LlmRequestTimeoutSettingKey, _llmRequestTimeoutSeconds);
                break;
            case ApiVersionSettingKey:
            case BatchEndpointSettingKey:
                SetEndpointOption(key, value);
                break;
            case TranscriptionModeSettingKey:
                _transcriptionMode = NormalizeTranscriptionMode(value);
                _host?.SetSetting(TranscriptionModeSettingKey, _transcriptionMode);
                _host?.NotifyCapabilitiesChanged();
                break;
            case RealtimeProtocolSettingKey:
                _realtimeProtocol = NormalizeRealtimeProtocol(value);
                _host?.SetSetting(RealtimeProtocolSettingKey, _realtimeProtocol);
                _host?.NotifyCapabilitiesChanged();
                break;
            case TextApiSettingKey:
                _textApi = NormalizeTextApi(value);
                _host?.SetSetting(TextApiSettingKey, _textApi);
                break;
            case ReasoningEffortSettingKey:
                _reasoningEffort = NormalizeReasoningEffort(value);
                _host?.SetSetting(ReasoningEffortSettingKey, _reasoningEffort);
                break;
            case TemperatureModeSettingKey:
                _temperatureMode = NormalizeTemperatureMode(value);
                _host?.SetSetting(TemperatureModeSettingKey, _temperatureMode);
                break;
            case TemperatureSettingKey:
                if (!TryParseTemperature(value, out var temperature))
                    throw new ArgumentException(Loc.L("Settings.TemperatureInvalid"));
                _temperature = temperature;
                _host?.SetSetting(TemperatureSettingKey, _temperature);
                break;
            case ThinkingModeSettingKey:
                _thinkingMode = ParseThinkingMode(value);
                _host?.SetSetting(ThinkingModeSettingKey, FormatThinkingMode(_thinkingMode));
                break;
            case "baseUrl":
                SetBaseUrl(value ?? string.Empty);
                break;
            case "api-key":
                await SetApiKeyAsync(value ?? string.Empty);
                break;
            // Only honor a selection that exists in the authoritative catalog. On the
            // host's full-form save, an earlier baseUrl/api-key change clears the catalog
            // and both selections, but the form still carries the previous selection in
            // these later fields; restoring it unconditionally would re-pair the new
            // endpoint with a stale model. A genuine dropdown pick is always in-catalog.
            case "selectedModel":
                if (IsKnownModel(value))
                    SelectModel(value!);
                break;
            case "selectedLlmModel":
                if (IsKnownModel(value))
                    SelectLlmModel(value!);
                break;
            case LlmStreamingSettings.StreamResponsesSettingKey:
                SetStreamResponses(ParseBool(value));
                break;
        }
    }

    internal enum ThinkingMode { ProviderDefault, Off, On }

    internal static ThinkingMode ParseThinkingMode(string? value) => value switch
    {
        "off" => ThinkingMode.Off,
        "on" => ThinkingMode.On,
        _ => ThinkingMode.ProviderDefault,
    };

    internal static string FormatThinkingMode(ThinkingMode mode) => mode switch
    {
        ThinkingMode.Off => "off",
        ThinkingMode.On => "on",
        _ => "default",
    };

    private async Task<T> RunNonLlmRequestAsync<T>(
        string baseUrl, string? apiKey, Func<CancellationToken, Task<T>> request, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_nonLlmTimeout);
        try
        {
            return await request(timeout.Token);
        }
        catch (Exception ex) when (RequestRejection(baseUrl, apiKey, ex) is { } rejection)
        {
            throw rejection;
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            throw new TimeoutException(Loc.L("Settings.RequestTimedOut"), ex);
        }
    }

    private static CancellationTokenSource CreateLlmTimeout(int seconds, CancellationToken ct)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(ct);
        source.CancelAfter(TimeSpan.FromSeconds(seconds));
        return source;
    }

    private PluginSettingDefinition BuildLlmRequestTimeoutDefinition() => new(
        Key: LlmRequestTimeoutSettingKey,
        Label: Loc.L("Settings.LlmRequestTimeout"),
        Description: Loc.L("Settings.LlmRequestTimeoutHelp", 5, 3600, 300),
        Placeholder: "300",
        Kind: PluginSettingKind.Text);

    private PluginSettingDefinition BuildThinkingModeDefinition() => new(
        Key: ThinkingModeSettingKey,
        Label: Loc.L("Settings.ThinkingMode"),
        Description: Loc.L("Settings.ThinkingModeDescription"),
        Kind: PluginSettingKind.Dropdown,
        Options:
        [
            new PluginSettingOption("default", Loc.L("Settings.ThinkingModeDefault")),
            new PluginSettingOption("off", Loc.L("Settings.ThinkingModeOff")),
            new PluginSettingOption("on", Loc.L("Settings.ThinkingModeOn")),
        ]);

    internal static bool UsesRealtime(string transcriptionMode, string? modelId) => transcriptionMode switch
    {
        "realtime" => true,
        "batch" => false,
        _ => IsModelFamily(modelId, OpenAiRealtimeStreamingSession.LiveModelId)
            || IsModelFamily(modelId, OpenAiRealtimeStreamingSession.LegacyModelId),
    };

    private static bool IsModelFamily(string? modelId, string family) =>
        modelId is not null && (modelId.Equals(family, StringComparison.OrdinalIgnoreCase)
            || modelId.StartsWith(family + "-", StringComparison.OrdinalIgnoreCase));

    internal static Uri RealtimeUri(string baseUrl, string apiVersion)
    {
        var endpoint = RequestUri(baseUrl, apiVersion, "/v1/realtime");
        var builder = new UriBuilder(endpoint)
        {
            Scheme = endpoint.Scheme == Uri.UriSchemeHttps ? "wss" : "ws",
            Port = endpoint.IsDefaultPort ? -1 : endpoint.Port,
            Query = endpoint.Query.Length > 0
                ? endpoint.Query[1..] + "&intent=transcription"
                : "intent=transcription",
        };
        return builder.Uri;
    }

    private static string NormalizeTranscriptionMode(string? value) =>
        value is "batch" or "realtime" ? value : "auto";

    private static string NormalizeRealtimeProtocol(string? value) =>
        value is "live" or "whisper" ? value : "auto";

    private PluginSettingDefinition BuildTranscriptionModeDefinition() => new(
        Key: TranscriptionModeSettingKey,
        Label: Loc.L("Settings.TranscriptionMode"),
        Description: Loc.L("Settings.TranscriptionModeDescription"),
        Kind: PluginSettingKind.Dropdown,
        Options:
        [
            new PluginSettingOption("auto", Loc.L("Settings.TranscriptionModeAuto")),
            new PluginSettingOption("batch", Loc.L("Settings.TranscriptionModeBatch")),
            new PluginSettingOption("realtime", Loc.L("Settings.TranscriptionModeRealtime")),
        ]);

    private PluginSettingDefinition BuildRealtimeProtocolDefinition() => new(
        Key: RealtimeProtocolSettingKey,
        Label: Loc.L("Settings.RealtimeProtocol"),
        Description: Loc.L("Settings.RealtimeProtocolDescription"),
        Kind: PluginSettingKind.Dropdown,
        Options:
        [
            new PluginSettingOption("auto", Loc.L("Settings.RealtimeProtocolAuto")),
            new PluginSettingOption("live", Loc.L("Settings.RealtimeProtocolLive")),
            new PluginSettingOption("whisper", Loc.L("Settings.RealtimeProtocolWhisper")),
        ]);

    internal static Uri RequestUri(string baseUrl, string apiVersion, string path)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new PluginRequestException("Base URL must be an absolute http:// or https:// URL.", PluginRequestFailureKind.Configuration);

        var endpoint = baseUrl.TrimEnd('/') + "/" + path.TrimStart('/');
        var version = apiVersion.Trim();
        if (version.Length > 0)
            endpoint += "?api-version=" + Uri.EscapeDataString(version);
        return new Uri(endpoint);
    }

    internal static bool IsDatedApiVersion(string apiVersion) =>
        apiVersion.Length >= 10
        && DateOnly.TryParseExact(apiVersion.AsSpan(0, 10), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    internal static Uri BatchUri(string baseUrl, string apiVersion, string batchEndpoint, string modelId, bool translate)
    {
        var route = translate ? "translations" : "transcriptions";
        if (batchEndpoint != "deployment-scoped")
            return RequestUri(baseUrl, apiVersion, $"/v1/audio/{route}");
        if (!IsDatedApiVersion(apiVersion))
            throw new PluginRequestException(
                "Deployment-scoped transcription requires a dated API version, such as 2025-03-01-preview.",
                PluginRequestFailureKind.Configuration);
        return RequestUri(baseUrl, apiVersion, $"/deployments/{Uri.EscapeDataString(modelId)}/audio/{route}");
    }

    // The key goes only over TLS or to this computer; a plain-HTTP server elsewhere gets requests without it.
    internal static bool SendsApiKeyTo(Uri uri) =>
        uri.Scheme is "https" or "wss" || (uri.Scheme is "http" or "ws" && uri.IsLoopback);

    internal static bool WithholdsApiKey(Uri uri, string? key) =>
        !string.IsNullOrWhiteSpace(key) && !SendsApiKeyTo(uri);

    private PluginRequestException? RequestRejection(string baseUrl, string? apiKey, Exception failure)
    {
        var status = failure switch
        {
            PluginRequestException request => request.HttpStatusCode,
            WebSocketException { InnerException: HttpRequestException handshake } => (int?)handshake.StatusCode,
            _ => null,
        };
        // A server that rejects a request without the withheld key says nothing about the key itself.
        if (status is 401 or 403 && WithholdsApiKey(new Uri(baseUrl), apiKey))
            return new PluginRequestException(
                Loc.L("Settings.ApiKeyWithheldRejected"),
                status == 401 ? PluginRequestFailureKind.Authentication : PluginRequestFailureKind.Permission,
                status,
                innerException: failure as PluginRequestException);

        return failure is WebSocketException && status is { } code
            ? RealtimeRejection(code, !string.IsNullOrWhiteSpace(apiKey))
            : null;
    }

    private static PluginRequestException RealtimeRejection(int status, bool hasApiKey)
    {
        // The refused upgrade has no usable response body. Match the batch HTTP failure kinds
        // without exposing the raw WebSocket error or the server's reason phrase.
        var (kind, message) = status switch
        {
            401 when !hasApiKey => (PluginRequestFailureKind.Authentication, "No API key configured for this server."),
            401 => (PluginRequestFailureKind.Authentication, "Invalid API key"),
            403 => (PluginRequestFailureKind.Permission, "API error 403: Forbidden"),
            404 => (PluginRequestFailureKind.InvalidRequest, "API error 404: Realtime endpoint not found"),
            408 => (PluginRequestFailureKind.Timeout, "API error 408: Realtime request timed out"),
            413 => (PluginRequestFailureKind.RequestTooLarge, "API error 413: Realtime request too large"),
            429 => (PluginRequestFailureKind.RateLimit, "Rate limit reached, please wait"),
            503 => (PluginRequestFailureKind.ServerError, "API error 503: Service unavailable"),
            >= 500 and <= 599 => (PluginRequestFailureKind.ServerError, $"API error {status}: Realtime server error"),
            >= 400 and <= 499 => (PluginRequestFailureKind.InvalidRequest, $"API error {status}: Realtime request rejected"),
            _ => (PluginRequestFailureKind.Unknown, $"API error {status}"),
        };
        return new PluginRequestException(message, kind, status);
    }

    // The shared helpers get an empty key: they add "Bearer <key>" whenever these headers carry no
    // Authorization, which would send a withheld key anyway.
    internal static IReadOnlyDictionary<string, string> AuthenticationHeaders(Uri uri, string? key)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(key) || !SendsApiKeyTo(uri))
            return headers;
        headers["Authorization"] = $"Bearer {key}";
        if (IsAzure(uri))
            headers["api-key"] = key;
        return headers;
    }

    private static bool IsAzure(Uri uri) =>
        uri.Host.EndsWith(".openai.azure.com", StringComparison.OrdinalIgnoreCase)
        || uri.Host.EndsWith(".openai.azure.us", StringComparison.OrdinalIgnoreCase)
        || uri.Host.EndsWith(".services.ai.azure.com", StringComparison.OrdinalIgnoreCase);

    private OpenAiResponsesClient CreateResponsesClient(string baseUrl, string apiVersion, string? apiKey, string providerName)
    {
        var endpoint = RequestUri(baseUrl, apiVersion, "/v1/responses");
        return new OpenAiResponsesClient(ClientFor(baseUrl), endpoint, AuthenticationHeaders(endpoint, apiKey), providerName);
    }

    private static string NormalizeBatchEndpoint(string? value) =>
        value == "deployment-scoped" ? "deployment-scoped" : "standard";

    private void SetEndpointOption(string key, string? value)
    {
        lock (_defaultConnectionLock)
        {
            var apiVersion = key == ApiVersionSettingKey ? (value ?? "").Trim() : _apiVersion;
            var batchEndpoint = key == BatchEndpointSettingKey ? NormalizeBatchEndpoint(value) : _batchEndpoint;
            // The host saves apiVersion before batchEndpoint, so the pair is checked once the
            // later field arrives; ValidateAsync and BatchUri still catch a stale partial state.
            if (key == BatchEndpointSettingKey && batchEndpoint == "deployment-scoped" && !IsDatedApiVersion(apiVersion))
                throw new ArgumentException(Loc.L("Settings.ApiVersionRequired"));
            var changed = apiVersion != _apiVersion || batchEndpoint != _batchEndpoint;
            _apiVersion = apiVersion;
            _batchEndpoint = batchEndpoint;
            if (changed)
            {
                _defaultConnectionRevision++;
                SetFetchedModels([], notifyCapabilitiesChanged: false);
            }
            _host?.SetSetting(key, key == ApiVersionSettingKey ? _apiVersion : _batchEndpoint);
        }
        _host?.NotifyCapabilitiesChanged();
    }

    private PluginSettingDefinition BuildApiVersionDefinition() => new(
        Key: ApiVersionSettingKey,
        Label: Loc.L("Settings.ApiVersion"),
        Description: Loc.L("Settings.ApiVersionDescription"),
        Kind: PluginSettingKind.Text);

    private PluginSettingDefinition BuildBatchEndpointDefinition() => new(
        Key: BatchEndpointSettingKey,
        Label: Loc.L("Settings.BatchEndpoint"),
        Description: Loc.L("Settings.BatchEndpointDescription"),
        Kind: PluginSettingKind.Dropdown,
        Options:
        [
            new PluginSettingOption("standard", Loc.L("Settings.BatchEndpointStandard")),
            new PluginSettingOption("deployment-scoped", Loc.L("Settings.BatchEndpointDeployment")),
        ]);

    private static string NormalizeTextApi(string? value) =>
        value == "responses" ? "responses" : "chat-completions";

    // Compatible servers may inline <think> blocks; the chat path strips them inside OpenAiChatHelper.
    private static string StripThinking(string text)
    {
        var stripped = ThinkingBlockFilter.Strip(text).Trim();
        if (stripped.Length == 0)
            throw new PluginRequestException(
                "The provider returned only reasoning content and no final answer.",
                PluginRequestFailureKind.EmptyResponse);
        return stripped;
    }

    private static string NormalizeReasoningEffort(string? value) => value switch
    {
        "low" or "medium" or "high" or "xhigh" or "max" => value,
        _ => "",
    };

    private static string NormalizeTemperatureMode(string? value) =>
        value == "custom" ? "custom" : "provider-default";

    private static double NormalizeTemperature(double value) =>
        double.IsFinite(value) && value is >= 0 and <= 2 ? value : 0.3;

    private static bool TryParseTemperature(string? value, out double temperature) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out temperature)
        && double.IsFinite(temperature) && temperature is >= 0 and <= 2;

    private PluginSettingDefinition BuildTextApiDefinition() => new(
        Key: TextApiSettingKey,
        Label: Loc.L("Settings.TextApi"),
        Description: Loc.L("Settings.TextApiDescription"),
        Kind: PluginSettingKind.Dropdown,
        Options:
        [
            new PluginSettingOption("chat-completions", Loc.L("Settings.TextApiChatCompletions")),
            new PluginSettingOption("responses", Loc.L("Settings.TextApiResponses")),
        ]);

    private PluginSettingDefinition BuildReasoningEffortDefinition() => new(
        Key: ReasoningEffortSettingKey,
        Label: Loc.L("Settings.ReasoningEffort"),
        Description: Loc.L("Settings.ReasoningEffortDescription"),
        Kind: PluginSettingKind.Dropdown,
        Options:
        [
            new PluginSettingOption("", Loc.L("Settings.ReasoningEffortDefault")),
            new PluginSettingOption("low", Loc.L("Settings.ReasoningEffortLow")),
            new PluginSettingOption("medium", Loc.L("Settings.ReasoningEffortMedium")),
            new PluginSettingOption("high", Loc.L("Settings.ReasoningEffortHigh")),
            new PluginSettingOption("xhigh", Loc.L("Settings.ReasoningEffortXHigh")),
            new PluginSettingOption("max", Loc.L("Settings.ReasoningEffortMax")),
        ]);

    private PluginSettingDefinition BuildTemperatureModeDefinition() => new(
        Key: TemperatureModeSettingKey,
        Label: Loc.L("Settings.TemperatureMode"),
        Description: Loc.L("Settings.TemperatureModeDescription"),
        Kind: PluginSettingKind.Dropdown,
        Options:
        [
            new PluginSettingOption("provider-default", Loc.L("Settings.TemperatureProviderDefault")),
            new PluginSettingOption("custom", Loc.L("Settings.TemperatureCustom")),
        ]);

    private PluginSettingDefinition BuildTemperatureDefinition() => new(
        Key: TemperatureSettingKey,
        Label: Loc.L("Settings.TemperatureValue"),
        Description: Loc.L("Settings.TemperatureValueDescription"),
        Placeholder: "0.3",
        Kind: PluginSettingKind.Text);

    private static OpenAiChatRequestOptions BuildRequestOptions(
        string baseUrl, ThinkingMode mode, string temperatureMode, double temperature, string apiVersion, string? apiKey)
    {
        // The endpoint's context window is unknown (often a small self-hosted model), so keep
        // the fixed output cap; a cut-off answer now surfaces as a truncation error instead.
        var endpoint = RequestUri(baseUrl, apiVersion, "/v1/chat/completions");
        var baseOptions = new OpenAiChatRequestOptions
        {
            RequestUri = endpoint,
            RequestHeaders = AuthenticationHeaders(endpoint, apiKey),
            ProviderName = "OpenAI Compatible",
            ScaleOutputTokens = false,
            Temperature = temperatureMode == "custom" ? temperature : null,
        };

        if (mode == ThinkingMode.ProviderDefault)
            return baseOptions;

        if (Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
            && string.Equals(uri.Host, "api.deepinfra.com", StringComparison.OrdinalIgnoreCase))
            return baseOptions with { ReasoningEffort = mode == ThinkingMode.On ? "high" : "none" };

        // No single control is universal: cloud endpoints read `thinking`, while vLLM and
        // llama.cpp read `chat_template_kwargs.enable_thinking`. Local servers ignore the other.
        var enabled = mode == ThinkingMode.On;
        return baseOptions with
        {
            AdditionalBodyFields = new Dictionary<string, object?>
            {
                ["thinking"] = new { type = enabled ? "enabled" : "disabled" },
                ["chat_template_kwargs"] = new { enable_thinking = enabled },
            },
        };
    }

    private bool IsKnownModel(string? modelId) =>
        !string.IsNullOrWhiteSpace(modelId)
        && _fetchedModels.Any(m => string.Equals(m.Id, modelId, StringComparison.Ordinal));

    public async Task<PluginSettingsValidationResult?> ValidateAsync(CancellationToken ct = default)
    {
        var report = await RefreshCatalogsAsync(validate: true, ct);
        if (report.Failures.Count > 0)
            return new PluginSettingsValidationResult(false, report.Message);

        var message = (report.KeyWithheld, report.KeySent) switch
        {
            (true, true) => "Settings.ConnectionOkMixed",
            (true, false) => "Settings.ConnectionOkWithoutKey",
            _ => "Settings.ConnectionOk",
        };
        return new PluginSettingsValidationResult(true, Loc.L(message, report.Count));
    }

    // The host reports "Models refreshed" on normal completion. Report errors only
    // after giving the other servers a chance to update their own lists.
    public async Task RefreshModelCatalogAsync(CancellationToken ct = default)
    {
        var report = await RefreshCatalogsAsync(validate: false, ct);
        if (report.TimedOut)
            throw new TimeoutException(report.Message);
        if (report.Failures.Count > 0)
            throw new InvalidOperationException(report.Message);
    }

    private sealed class CatalogReport
    {
        public int Count { get; set; }
        public bool KeyWithheld { get; set; }
        public bool KeySent { get; set; }
        public bool TimedOut { get; set; }
        public List<string> Failures { get; } = [];
        public string Message => string.Join(Environment.NewLine, Failures);
    }

    private async Task<CatalogReport> RefreshCatalogsAsync(bool validate, CancellationToken ct)
    {
        var report = new CatalogReport();
        var connection = CaptureDefaultConnection();
        (OpenAiCompatibleProfile Profile, string? Key)[] profiles;
        long profileRevision;
        await _profileCommit.WaitAsync(ct);
        try
        {
            profileRevision = _profileRevision;
            profiles = _additionalProfiles.Where(p => !string.IsNullOrWhiteSpace(p.BaseUrl))
                .Select(p => (p, GetProfileApiKey(p.Id))).ToArray();
        }
        finally
        {
            _profileCommit.Release();
        }

        var changed = false;
        if (string.IsNullOrWhiteSpace(connection.BaseUrl))
        {
            if (profiles.Length == 0)
                report.Failures.Add(Loc.L("Settings.EnterBaseUrl"));
        }
        else if (connection.BatchEndpoint == "deployment-scoped" && !IsDatedApiVersion(connection.ApiVersion))
        {
            report.Failures.Add(Loc.L("Settings.ApiVersionRequired"));
        }
        else
        {
            var models = await CheckCatalogAsync(connection.BaseUrl, connection.ApiKey, connection.ApiVersion,
                null, report, ct);
            changed = TryApplyDefaultCatalog(connection, models, onlyIfChanged: !validate);
        }

        var profileReport = await CheckProfileCatalogsAsync(profiles, profileRevision, changed, ct);
        var defaultCurrent = CaptureDefaultConnection().Revision == connection.Revision;
        var profilesCurrent = Interlocked.Read(ref _profileRevision) == profileRevision;
        if (validate && (!defaultCurrent || !profilesCurrent))
        {
            // A rejection for old credentials says nothing about the newly saved key.
            return new CatalogReport { Failures = { Loc.L("Settings.ConnectionChanged") } };
        }

        // Preserve a current default failure even if a profile save raced the refresh.
        if (!defaultCurrent)
            report = new CatalogReport();
        if (!profilesCurrent)
            return report;

        report.Count += profileReport.Count;
        report.KeyWithheld |= profileReport.KeyWithheld;
        report.KeySent |= profileReport.KeySent;
        report.TimedOut |= profileReport.TimedOut;
        report.Failures.AddRange(profileReport.Failures);
        return report;
    }

    private async Task<CatalogReport> CheckProfileCatalogsAsync(
        (OpenAiCompatibleProfile Profile, string? Key)[] profiles,
        long revision,
        bool notify,
        CancellationToken ct
    )
    {
        var report = new CatalogReport();
        var fetched = new List<(OpenAiCompatibleProfile Profile, List<FetchedModel> Models)>();
        try
        {
            foreach (var (profile, key) in profiles)
            {
                if (Interlocked.Read(ref _profileRevision) != revision)
                    break;
                var models = await CheckCatalogAsync(profile.BaseUrl, key, profile.ApiVersion,
                    profile.DisplayName, report, ct);
                if (models is not null)
                    fetched.Add((profile, models));
            }
        }
        finally
        {
            // No HTTP under the gate. Keep earlier successes if a later server
            // was interrupted, but never apply them over a newer profile save.
            if (!await _profileCommit.WaitAsync(0, CancellationToken.None))
                await _profileCommit.WaitAsync(ct);
            try
            {
                if (_profileRevision == revision)
                {
                    var changed = false;
                    foreach (var (profile, models) in fetched)
                    {
                        if (!ProfileCatalogStateChanged(profile, models))
                            continue;
                        ApplyProfileCatalog(profile, models);
                        lock (_profileRolesLock)
                            _profileRoles.Remove(profile.Id);
                        changed = true;
                    }

                    if (changed)
                    {
                        PersistAdditionalProfiles(notify: false);
                        notify = true;
                    }
                }
            }
            finally
            {
                _profileCommit.Release();
            }

            if (notify)
                _host?.NotifyCapabilitiesChanged();
        }

        ct.ThrowIfCancellationRequested();
        return report;
    }

    private static bool CatalogChanged(List<FetchedModel> fetched, List<FetchedModel> current) =>
        !fetched.SequenceEqual(current);

    private DefaultConnectionSnapshot CaptureDefaultConnection()
    {
        lock (_defaultConnectionLock)
        {
            return new DefaultConnectionSnapshot(BaseUrl, ApiKey, _apiVersion, _batchEndpoint, _defaultConnectionRevision);
        }
    }

    // Only a current, successful catalog can change the default endpoint.
    private bool TryApplyDefaultCatalog(
        DefaultConnectionSnapshot connection,
        List<FetchedModel>? models,
        bool onlyIfChanged
    )
    {
        lock (_defaultConnectionLock)
        {
            if (connection.Revision != _defaultConnectionRevision || models is null
                || (onlyIfChanged && !DefaultCatalogStateChanged(models)))
                return false;

            SetFetchedModels(models, notifyCapabilitiesChanged: false);
            return true;
        }
    }

    private bool DefaultCatalogStateChanged(List<FetchedModel> models) =>
        CatalogChanged(models, _fetchedModels)
        || !string.Equals(
            SelectedModelId,
            NormalizeModelSelection(SelectedModelId, models),
            StringComparison.Ordinal
        )
        || !string.Equals(
            SelectedLlmModelId,
            NormalizeModelSelection(SelectedLlmModelId, models),
            StringComparison.Ordinal
        );

    private static bool ProfileCatalogStateChanged(
        OpenAiCompatibleProfile profile,
        List<FetchedModel> models
    ) =>
        CatalogChanged(models, profile.FetchedModels)
        || !string.Equals(
            profile.SelectedModelId,
            NormalizeModelSelection(profile.SelectedModelId, models),
            StringComparison.Ordinal
        )
        || !string.Equals(
            profile.SelectedLlmModelId,
            NormalizeModelSelection(profile.SelectedLlmModelId, models),
            StringComparison.Ordinal
        );

    private static void ApplyProfileCatalog(
        OpenAiCompatibleProfile profile,
        List<FetchedModel> models
    )
    {
        profile.SelectedModelId = NormalizeModelSelection(profile.SelectedModelId, models);
        profile.SelectedLlmModelId = NormalizeModelSelection(profile.SelectedLlmModelId, models);
        profile.FetchedModels = models;
    }

    private static string? NormalizeModelSelection(
        string? selectedModelId,
        List<FetchedModel> models
    )
    {
        if (models.Count == 0)
            return null;

        return !string.IsNullOrWhiteSpace(selectedModelId)
            && models.Any(m => string.Equals(m.Id, selectedModelId, StringComparison.Ordinal))
                ? selectedModelId
                : models[0].Id;
    }

    private List<PluginSettingOption>? BuildModelOptions()
    {
        var models = _fetchedModels.Select(m => new PluginSettingOption(m.Id, m.Id)).ToList();

        // ReSharper disable once InvertIf -- subjective nesting-style suggestion; kept as-is.
        if (models.Count == 0)
        {
            if (!string.IsNullOrWhiteSpace(SelectedModelId))
                models.Add(new PluginSettingOption(SelectedModelId, SelectedModelId));
            if (
                !string.IsNullOrWhiteSpace(SelectedLlmModelId)
                && models.All(m => m.Value != SelectedLlmModelId)
            )
                models.Add(new PluginSettingOption(SelectedLlmModelId, SelectedLlmModelId));
        }

        return models.Count > 0 ? models : null;
    }

    // ---- Additional provider profiles ----------------------------------------
    // The default endpoint above is untouched. Everything below adds extra named
    // endpoints, each surfaced as its own selectable transcription engine / LLM
    // provider via OpenAiCompatibleProfileRole and the selection-identity scheme.

    public IReadOnlyList<ITranscriptionEngineRole> AdditionalTranscriptionEngines =>
        _additionalProfiles
            .Select(ITranscriptionEngineRole (profile) => GetProfileRole(profile.Id))
            .ToList();

    public IReadOnlyList<ILlmProviderRole> AdditionalLlmProviders =>
        _additionalProfiles
            .Select(ILlmProviderRole (profile) => GetProfileRole(profile.Id))
            .ToList();

    public IReadOnlyList<PluginCollectionDefinition> GetCollectionDefinitions() =>
        [
            new(
                Key: ProfilesCollectionKey,
                Label: Loc.L("Settings.ProfilesLabel"),
                Description: Loc.L("Settings.ProfilesDescription"),
                ItemFields:
                [
                    new PluginSettingDefinition(
                        "name", Loc.L("Settings.ProfileName"),
                        Placeholder: Loc.L("Settings.ProfileNamePlaceholder"),
                        Kind: PluginSettingKind.Text),
                    new PluginSettingDefinition(
                        "baseUrl", Loc.L("Settings.BaseUrl"), Placeholder: "http://localhost:11434",
                        Kind: PluginSettingKind.Text),
                    new PluginSettingDefinition(
                        "api-key", Loc.L("Settings.ApiKey"), IsSecret: true,
                        Description: Loc.L("Settings.ProfileApiKeyDescription"),
                        Kind: PluginSettingKind.Secret),
                    new PluginSettingDefinition(
                        "selectedModel", Loc.L("Settings.TranscriptionModel"),
                        Description: Loc.L("Settings.ProfileTranscriptionModelDescription"),
                        Kind: PluginSettingKind.Text),
                    new PluginSettingDefinition(
                        "selectedLlmModel", Loc.L("Settings.LlmModel"),
                        Description: Loc.L("Settings.ProfileLlmModelDescription"),
                        Kind: PluginSettingKind.Text),
                    BuildLlmRequestTimeoutDefinition(),
                    BuildThinkingModeDefinition(),
                    BuildApiVersionDefinition(),
                    BuildBatchEndpointDefinition(),
                    BuildTranscriptionModeDefinition(),
                    BuildRealtimeProtocolDefinition(),
                    BuildTextApiDefinition(),
                    BuildReasoningEffortDefinition(),
                    BuildTemperatureModeDefinition(),
                    BuildTemperatureDefinition(),
                    new PluginSettingDefinition("__id", "__id", Kind: PluginSettingKind.Text),
                ],
                ItemLabelFieldKey: "name",
                AddButtonLabel: Loc.L("Settings.AddProfile")
            ),
        ];

    public Task<IReadOnlyList<PluginCollectionItem>> GetItemsAsync(
        string collectionKey,
        CancellationToken ct = default
    )
    {
        if (collectionKey != ProfilesCollectionKey)
            return Task.FromResult<IReadOnlyList<PluginCollectionItem>>([]);

        IReadOnlyList<PluginCollectionItem> items = _additionalProfiles
            .Select(p => new PluginCollectionItem(
                new Dictionary<string, string?>
                {
                    ["name"] = p.Name,
                    ["baseUrl"] = p.BaseUrl,
                    // Secrets are never echoed back to the UI.
                    ["api-key"] = null,
                    ["selectedModel"] = p.SelectedModelId,
                    ["selectedLlmModel"] = p.SelectedLlmModelId,
                    [LlmRequestTimeoutSettingKey] = p.LlmRequestTimeoutSeconds.ToString(CultureInfo.InvariantCulture),
                    [ThinkingModeSettingKey] = FormatThinkingMode(ParseThinkingMode(p.ThinkingMode)),
                    [ApiVersionSettingKey] = p.ApiVersion,
                    [BatchEndpointSettingKey] = p.BatchEndpoint,
                    [TranscriptionModeSettingKey] = p.TranscriptionMode,
                    [RealtimeProtocolSettingKey] = p.RealtimeProtocol,
                    [TextApiSettingKey] = p.TextApi,
                    [ReasoningEffortSettingKey] = p.ReasoningEffort,
                    [TemperatureModeSettingKey] = p.TemperatureMode,
                    [TemperatureSettingKey] = p.Temperature.ToString(CultureInfo.InvariantCulture),
                    ["__id"] = p.Id,
                }
            ))
            .ToList();

        return Task.FromResult(items);
    }

    public async Task<PluginSettingsValidationResult> SetItemsAsync(
        string collectionKey,
        IReadOnlyList<PluginCollectionItem> items,
        CancellationToken ct = default
    )
    {
        if (collectionKey != ProfilesCollectionKey)
            return new PluginSettingsValidationResult(false, Loc.L("Settings.UnknownCollection"));

        // Secrets and profile metadata are separate writes and the host store has no multi-key
        // transaction. Persisting a rotated key but not the endpoint it belongs to would, after a
        // restart, send the new credential to the profile's previous URL — so every committed step
        // records its inverse and any failure replays them in reverse. Compensation goes through
        // the same store, so a persistent failure (read-only mount, disk full) can still leave the
        // two out of step; that is logged, and closing it needs an atomic multi-key host API.
        var undo = new List<Func<Task>>();
        (OpenAiCompatibleProfile Profile, string? Key)[] pending;
        long revision;
        await _profileCommit.WaitAsync(ct);
        try
        {
            // Decide which secrets to retain, replace or delete against the
            // same committed state we will roll back to if a write fails.
            var previousProfiles = _additionalProfiles.ToList();
            var previousById = previousProfiles.ToDictionary(p => p.Id, StringComparer.Ordinal);
            var newProfiles = new List<OpenAiCompatibleProfile>(items.Count);
            var keyUpdates = new Dictionary<string, string?>(StringComparer.Ordinal);
            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            var error = PrepareProfiles(items, previousById, newProfiles, keyUpdates, seenIds);
            if (error is not null)
                return error;

            if (_host is not null)
            {
                foreach (var removedId in previousById.Keys.Where(k => !seenIds.Contains(k)))
                {
                    ct.ThrowIfCancellationRequested();
                    await ApplyProfileSecretAsync(removedId, null, undo);
                }

                foreach (var (id, key) in keyUpdates)
                {
                    ct.ThrowIfCancellationRequested();
                    await ApplyProfileSecretAsync(id, key, undo);
                }
            }

            ct.ThrowIfCancellationRequested();
            _additionalProfiles.Clear();
            _additionalProfiles.AddRange(newProfiles);
            undo.Add(() =>
            {
                _additionalProfiles.Clear();
                _additionalProfiles.AddRange(previousProfiles);
                PersistAdditionalProfiles(notify: false);
                return Task.CompletedTask;
            });

            // State is now persisted; the best-effort model fetch below may fail or be
            // cancelled, but that must not revert the saved profiles.
            PersistAdditionalProfiles(notify: false);
            pending = newProfiles.Where(p => p.FetchedModels.Count == 0)
                .Select(p => (p, GetProfileApiKey(p.Id))).ToArray();
            InvalidateChangedProfileRoles(previousById, keyUpdates.Keys);
            revision = Interlocked.Increment(ref _profileRevision);
        }
        catch
        {
            for (var i = undo.Count - 1; i >= 0; i--)
            {
                try
                {
                    await undo[i]();
                }
                catch (Exception rollbackFailure)
                {
                    // Nothing better to try: report the original failure, not this one.
                    _host?.Log(
                        PluginLogLevel.Error,
                        $"Could not roll back a profile save: {rollbackFailure.Message}"
                    );
                }
            }

            throw;
        }
        finally
        {
            _profileCommit.Release();
        }

        // The metadata is saved even if a new endpoint cannot provide a list.
        var report = await CheckProfileCatalogsAsync(pending, revision, notify: true, ct);
        return new PluginSettingsValidationResult(true,
            revision != Interlocked.Read(ref _profileRevision) || report.Failures.Count == 0
                ? string.Empty : Loc.L("Settings.ProfilesSavedWithWarnings", report.Message));
    }

    private PluginSettingsValidationResult? PrepareProfiles(
        IReadOnlyList<PluginCollectionItem> items,
        Dictionary<string, OpenAiCompatibleProfile> previousById,
        List<OpenAiCompatibleProfile> newProfiles,
        Dictionary<string, string?> keyUpdates,
        HashSet<string> seenIds
    )
    {
        foreach (var item in items)
        {
            var name = (Get(item, "name") ?? "").Trim();
            var label = name.Length == 0 ? "(unnamed)" : name;

            var rawUrl = (Get(item, "baseUrl") ?? "").Trim();
            if (rawUrl.Length == 0)
                return new PluginSettingsValidationResult(false, $"Profile '{label}': base URL is required.");

            var baseUrl = NormalizeBaseUrl(rawUrl);
            if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var parsed)
                || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps))
            {
                return new PluginSettingsValidationResult(
                    false, $"Profile '{label}': base URL must be an absolute http:// or https:// URL.");
            }

            var apiVersion = (Get(item, ApiVersionSettingKey) ?? "").Trim();
            var batchEndpoint = NormalizeBatchEndpoint(Get(item, BatchEndpointSettingKey));
            if (batchEndpoint == "deployment-scoped" && !IsDatedApiVersion(apiVersion))
                return new PluginSettingsValidationResult(false, Loc.L("Settings.ApiVersionRequired"));

            var id = NormalizeProfileId(Get(item, "__id"), seenIds);

            var submittedKey = Get(item, "api-key");
            var key = NullIfWhiteSpace(submittedKey);
            var storedKey = GetProfileApiKey(id);
            var keyChanged = false;
            if (submittedKey is not null)
            {
                if (key is null)
                {
                    if (storedKey is not null)
                    {
                        keyUpdates[id] = null;
                        keyChanged = true;
                    }
                }
                else if (!string.Equals(storedKey, key, StringComparison.Ordinal))
                {
                    keyUpdates[id] = key;
                    keyChanged = true;
                }
            }

            // A changed endpoint (base URL or credentials) may point at a different
            // server, so drop the stale catalog and this save's submitted selections
            // rather than pair the new endpoint with the previous server's model IDs.
            var hadProfile = previousById.TryGetValue(id, out var prev);
            // An untouched password field means "keep this server's key". A
            // queued draft can describe a different server after another save.
            if (submittedKey is null && storedKey is not null
                && !string.Equals(prev?.BaseUrl, baseUrl, StringComparison.Ordinal))
                return new PluginSettingsValidationResult(false, Loc.L("Settings.ProfileKeyForNewServer", label));

            var endpointChanged = hadProfile
                && (keyChanged
                    || !string.Equals(prev!.BaseUrl, baseUrl, StringComparison.Ordinal)
                    || !string.Equals(prev.ApiVersion, apiVersion, StringComparison.Ordinal)
                    || !string.Equals(prev.BatchEndpoint, batchEndpoint, StringComparison.Ordinal));
            var preserveCatalog = hadProfile && !endpointChanged;
            var selectedModelId = endpointChanged
                ? null
                : NullIfWhiteSpace(Get(item, "selectedModel"));
            var selectedLlmModelId = endpointChanged
                ? null
                : NullIfWhiteSpace(Get(item, "selectedLlmModel"));

            var timeoutValue = Get(item, LlmRequestTimeoutSettingKey);
            var timeoutSeconds = prev?.LlmRequestTimeoutSeconds ?? 300;
            if (!string.IsNullOrWhiteSpace(timeoutValue) && !int.TryParse(timeoutValue, out timeoutSeconds))
                return new PluginSettingsValidationResult(false, Loc.L("Settings.LlmRequestTimeoutInvalid", 5, 3600));

            var temperatureValue = Get(item, TemperatureSettingKey);
            var temperature = prev?.Temperature ?? 0.3;
            if (!string.IsNullOrWhiteSpace(temperatureValue) && !TryParseTemperature(temperatureValue, out temperature))
                return new PluginSettingsValidationResult(false, Loc.L("Settings.TemperatureInvalid"));

            newProfiles.Add(new OpenAiCompatibleProfile
            {
                Id = id,
                Name = name.Length == 0 ? "Custom Server" : name,
                BaseUrl = baseUrl,
                ApiVersion = apiVersion,
                BatchEndpoint = batchEndpoint,
                TranscriptionMode = NormalizeTranscriptionMode(Get(item, TranscriptionModeSettingKey)),
                RealtimeProtocol = NormalizeRealtimeProtocol(Get(item, RealtimeProtocolSettingKey)),
                SelectedModelId = selectedModelId,
                SelectedLlmModelId = selectedLlmModelId,
                LlmRequestTimeoutSeconds = timeoutSeconds,
                ThinkingMode = FormatThinkingMode(ParseThinkingMode(Get(item, ThinkingModeSettingKey))),
                TextApi = NormalizeTextApi(Get(item, TextApiSettingKey)),
                ReasoningEffort = NormalizeReasoningEffort(Get(item, ReasoningEffortSettingKey)),
                TemperatureMode = NormalizeTemperatureMode(Get(item, TemperatureModeSettingKey)),
                Temperature = temperature,
                FetchedModels = preserveCatalog ? prev!.FetchedModels : [],
            });
        }

        return null;
    }

    /// <summary>
    ///     Writes one profile's API key (<paramref name="key" /> null deletes it) and appends the
    ///     inverse operation to <paramref name="undo" />. The cache mutation stays paired with the
    ///     host op so the two can never disagree, in either direction.
    /// </summary>
    private async Task ApplyProfileSecretAsync(
        string id,
        string? key,
        List<Func<Task>> undo)
    {
        var host = _host!;
        var secretKey = SecretKeyFor(id);
        var hadPrevious = _additionalApiKeys.TryGetValue(id, out var previous);

        if (key is null)
        {
            await host.DeleteSecretAsync(secretKey);
            _additionalApiKeys.Remove(id);
        }
        else
        {
            await host.StoreSecretAsync(secretKey, key);
            _additionalApiKeys[id] = key;
        }

        undo.Add(async () =>
        {
            if (hadPrevious && previous is not null)
            {
                await host.StoreSecretAsync(secretKey, previous);
                _additionalApiKeys[id] = previous;
            }
            else
            {
                await host.DeleteSecretAsync(secretKey);
                if (hadPrevious)
                    _additionalApiKeys[id] = null;
                else
                    _additionalApiKeys.Remove(id);
            }
        });
    }

    internal string ProfileDisplayName(string id) => FindAdditional(id)?.DisplayName ?? "Custom Server";

    internal bool ProfileConfigured(string id) => !string.IsNullOrEmpty(FindAdditional(id)?.BaseUrl);

    internal bool ProfileLlmAvailable(string id) => ProfileConfigured(id) && ProfileLlmModels(id).Count > 0;

    internal Uri? ProfileLlmEndpoint(string id) => EndpointUri(FindAdditional(id)?.BaseUrl);

    private static Uri? EndpointUri(string? baseUrl) =>
        Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) ? uri : null;

    internal string? ProfileSelectedModel(string id) => FindAdditional(id)?.SelectedModelId;

    internal IReadOnlyList<PluginModelInfo> ProfileTranscriptionModels(string id)
    {
        var profile = FindAdditional(id);
        if (profile is null)
            return [];

        var models = profile.FetchedModels.Select(m => new PluginModelInfo(m.Id, m.Id)).ToList();
        if (models.Count == 0 && !string.IsNullOrWhiteSpace(profile.SelectedModelId))
            return [new PluginModelInfo(profile.SelectedModelId!, profile.SelectedModelId!)];

        return models;
    }

    internal IReadOnlyList<PluginModelInfo> ProfileLlmModels(string id)
    {
        var profile = FindAdditional(id);
        if (profile is null)
            return [];

        var models = profile.FetchedModels.Select(m => new PluginModelInfo(m.Id, m.Id)).ToList();
        if (models.Count == 0 && !string.IsNullOrWhiteSpace(profile.SelectedLlmModelId))
            return [new PluginModelInfo(profile.SelectedLlmModelId!, profile.SelectedLlmModelId!)];

        return models;
    }

    internal void SelectProfileModel(string id, string modelId)
    {
        var profile = FindAdditional(id);
        if (profile is null)
            return;

        var selectedModelId = string.IsNullOrWhiteSpace(modelId) ? null : modelId.Trim();
        if (string.Equals(profile.SelectedModelId, selectedModelId, StringComparison.Ordinal))
            return;

        profile.SelectedModelId = selectedModelId;
        lock (_profileRolesLock)
        {
            _profileRoles.Remove(id);
        }

        PersistAdditionalProfiles(notify: false);
    }

    internal bool ProfileSupportsStreaming(string id) => FindAdditional(id) is { } profile
        && UsesRealtime(profile.TranscriptionMode, profile.SelectedModelId);

    internal bool ProfileSupportsLanguageHints(string id) => FindAdditional(id) is { } profile
        && UsesRealtime(profile.TranscriptionMode, profile.SelectedModelId)
        && OpenAiRealtimeStreamingSession.IsLiveModel(profile.SelectedModelId ?? "", profile.RealtimeProtocol);

    // A save can rotate multiple secrets before replacing the profiles.
    // Requests must see either the old pair or the fully committed new pair.
    private async Task<(OpenAiCompatibleProfile Profile, string? Key)> CaptureProfileConnectionAsync(
        string id, CancellationToken ct)
    {
        await _profileCommit.WaitAsync(ct);
        try
        {
            return (RequireAdditional(id), GetProfileApiKey(id));
        }
        finally
        {
            _profileCommit.Release();
        }
    }

    internal async Task<IStreamingSession> StartStreamingForProfileAsync(
        string id, IReadOnlyList<string> languageHints, string? prompt, CancellationToken ct)
    {
        var (profile, apiKey) = await CaptureProfileConnectionAsync(id, ct);
        return await StartStreamingForEndpointAsync(profile.BaseUrl, profile.ApiVersion, apiKey,
            profile.SelectedModelId, profile.TranscriptionMode, profile.RealtimeProtocol, languageHints, prompt, ct);
    }

    internal async Task<PluginTranscriptionResult> TranscribeForProfileAsync(
        string id,
        byte[] wavAudio,
        IReadOnlyList<string> languageHints,
        bool translate,
        string? prompt,
        CancellationToken ct
    )
    {
        var (profile, apiKey) = await CaptureProfileConnectionAsync(id, ct);
        if (string.IsNullOrEmpty(profile.BaseUrl))
            throw new PluginRequestException(Loc.L("Settings.ServerUrlNotConfigured"), PluginRequestFailureKind.Configuration);
        if (string.IsNullOrEmpty(profile.SelectedModelId))
            throw new PluginRequestException(Loc.L("Settings.NoTranscriptionModelSelected"), PluginRequestFailureKind.Configuration);

        var hints = NormalizeLanguageHints(languageHints);
        if (UsesRealtime(profile.TranscriptionMode, profile.SelectedModelId))
        {
            if (translate)
                throw new PluginRequestException(Loc.L("Settings.RealtimeNoTranslation"), PluginRequestFailureKind.Configuration);
            return await TranscribeRealtimeAsync(profile.BaseUrl, profile.ApiVersion, apiKey,
                profile.SelectedModelId!, profile.RealtimeProtocol, wavAudio, hints, prompt, ct);
        }

        var endpoint = BatchUri(profile.BaseUrl, profile.ApiVersion, profile.BatchEndpoint, profile.SelectedModelId!, translate);
        return await RunNonLlmRequestAsync(profile.BaseUrl, apiKey, token => OpenAiTranscriptionHelper.TranscribeAsync(
            ClientFor(profile.BaseUrl),
            profile.BaseUrl,
            "",
            profile.SelectedModelId!,
            wavAudio,
            hints.Count > 0 ? hints[0] : null,
            translate,
            profile.BatchEndpoint == "deployment-scoped" || profile.ApiVersion.Length > 0 ? "json" : "verbose_json",
            prompt,
            endpointOverride: endpoint,
            requestHeaders: AuthenticationHeaders(endpoint, apiKey),
            ct: token
        ), ct);
    }

    internal async Task<string> ProcessForProfileAsync(
        string id,
        string systemPrompt,
        string userText,
        string model,
        CancellationToken ct
    )
    {
        var (profile, apiKey) = await CaptureProfileConnectionAsync(id, ct);
        if (string.IsNullOrEmpty(profile.BaseUrl))
            throw new PluginRequestException(Loc.L("Settings.ServerUrlNotConfigured"), PluginRequestFailureKind.Configuration);

        var modelId = !string.IsNullOrEmpty(model) ? model : profile.SelectedLlmModelId ?? "";
        if (string.IsNullOrEmpty(modelId))
            throw new PluginRequestException(Loc.L("Settings.NoLlmModelSelected"), PluginRequestFailureKind.Configuration);

        using var timeout = CreateLlmTimeout(profile.LlmRequestTimeoutSeconds, ct);
        try
        {
            if (profile.TextApi == "responses")
                return StripThinking(await CreateResponsesClient(profile.BaseUrl, profile.ApiVersion, apiKey, profile.DisplayName).ProcessAsync(
                    systemPrompt, userText, modelId, NullIfWhiteSpace(profile.ReasoningEffort), timeout.Token,
                    profile is { TemperatureMode: "custom", ReasoningEffort.Length: 0 } ? profile.Temperature : null));

            return await OpenAiChatHelper.SendChatCompletionAsync(
                ClientFor(profile.BaseUrl),
                profile.BaseUrl,
                "",
                modelId,
                systemPrompt,
                userText,
                BuildRequestOptions(profile.BaseUrl, ParseThinkingMode(profile.ThinkingMode), profile.TemperatureMode, profile.Temperature, profile.ApiVersion, apiKey),
                timeout.Token
            );
        }
        catch (Exception ex) when (RequestRejection(profile.BaseUrl, apiKey, ex) is { } rejection)
        {
            throw rejection;
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            throw new TimeoutException(Loc.L("Settings.LlmRequestTimedOut"), ex);
        }
    }

    internal bool StreamsResponseForProfile(string id) =>
        _streamResponses && RequireAdditional(id).TextApi != "responses";

    // Mirrors the default endpoint's streaming behavior for an additional profile:
    // honors the shared streamResponses toggle and streams token deltas via the
    // OpenAI chat helper, so prompt actions through a profile don't silently
    // regress to a single bulk chunk.
    internal async IAsyncEnumerable<string> ProcessStreamingForProfileAsync(
        string id,
        string systemPrompt,
        string userText,
        string model,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct
    )
    {
        var (profile, apiKey) = await CaptureProfileConnectionAsync(id, ct);
        if (!_streamResponses || profile.TextApi == "responses")
        {
            yield return await ProcessForProfileAsync(id, systemPrompt, userText, model, ct);
            yield break;
        }

        if (string.IsNullOrEmpty(profile.BaseUrl))
            throw new PluginRequestException(Loc.L("Settings.ServerUrlNotConfigured"), PluginRequestFailureKind.Configuration);

        var modelId = !string.IsNullOrEmpty(model) ? model : profile.SelectedLlmModelId ?? "";
        if (string.IsNullOrEmpty(modelId))
            throw new PluginRequestException(Loc.L("Settings.NoLlmModelSelected"), PluginRequestFailureKind.Configuration);

        using var timeout = CreateLlmTimeout(profile.LlmRequestTimeoutSeconds, ct);
        var source = OpenAiChatHelper.SendChatCompletionStreamingAsync(
            ClientFor(profile.BaseUrl),
            profile.BaseUrl,
            "",
            modelId,
            systemPrompt,
            userText,
            BuildRequestOptions(profile.BaseUrl, ParseThinkingMode(profile.ThinkingMode), profile.TemperatureMode, profile.Temperature, profile.ApiVersion, apiKey),
            timeout.Token
        );

        await using var enumerator = source.GetAsyncEnumerator(timeout.Token);
        while (true)
        {
            bool hasNext;
            try
            {
                hasNext = await enumerator.MoveNextAsync();
            }
            catch (Exception ex) when (RequestRejection(profile.BaseUrl, apiKey, ex) is { } rejection)
            {
                throw rejection;
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested)
            {
                throw new TimeoutException(Loc.L("Settings.LlmRequestTimedOut"), ex);
            }
            if (!hasNext)
                yield break;
            yield return enumerator.Current;
        }
    }

    private async Task LoadAdditionalProfilesAsync(IPluginHostServices host)
    {
        var previousById = _additionalProfiles.ToDictionary(p => p.Id, StringComparer.Ordinal);
        var previousApiKeys = new Dictionary<string, string?>(_additionalApiKeys, StringComparer.Ordinal);
        _additionalProfiles.Clear();
        _additionalApiKeys.Clear();

        // Nullable elements deliberately: the persisted JSON is user-editable and the deserializer
        // ignores the declared types, so nulls reach us — and an NRE here fails activation with no
        // way back through the UI.
        var stored = host.GetSetting<List<OpenAiCompatibleProfile?>>(AdditionalProfilesSettingKey) ?? [];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var repaired = false;
        var secretMigrations = new List<(string OldId, string NewId)>();
        var claimedLegacyIds = new HashSet<string>(StringComparer.Ordinal);
        var assignedIds = new string?[stored.Count];

        // Reserve IDs that are already stored in their final form for the profiles
        // holding them, before repairing anything else. A padded or malformed
        // neighbour would otherwise normalize onto an ID another profile owns
        // outright and inherit its secret, sending that credential to a different
        // endpoint. Order within the file must not decide who keeps an exact ID.
        for (var i = 0; i < stored.Count; i++)
        {
            var storedId = stored[i]?.Id;
            // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract -- profiles are JSON-deserialized from persisted settings, so Id arrives null despite its non-nullable annotation.
            if (storedId is not null
                && string.Equals(storedId, storedId.Trim(), StringComparison.Ordinal)
                && IsValidProfileId(storedId)
                && seen.Add(storedId))
            {
                assignedIds[i] = storedId;
            }
        }

        for (var i = 0; i < stored.Count; i++)
        {
            // A null element is dropped below, so it must not consume an ID another
            // profile could keep.
            if (stored[i] is not null)
                assignedIds[i] ??= NormalizeProfileId(stored[i]!.Id, seen);
        }

        for (var i = 0; i < stored.Count; i++)
        {
            var profile = stored[i];
            if (profile is null)
                continue;

            var oldRawId = profile.Id;
            var normalizedId = assignedIds[i]!;

            // A missing ID addresses the same secret key as an empty one, so both
            // legacy forms share a single claim. Secrets are addressed by the exact
            // stored ID, so a duplicate shares a key with the profile that kept the ID
            // only when the raw IDs match; a padded or malformed variant addresses a
            // key of its own.
            // ReSharper disable once NullCoalescingConditionIsAlwaysNotNullAccordingToAPIContract -- same JSON-deserialized null as above; the fallback is what makes a missing ID share the empty ID's secret key.
            var legacyId = oldRawId ?? "";
            var sharesKeeperSecretKey = IsValidProfileId(legacyId) && seen.Contains(legacyId);
            if (!string.Equals(oldRawId, normalizedId, StringComparison.Ordinal))
            {
                repaired = true;

                // Exactly one profile may claim a legacy key: the keeper owns a shared
                // one, and a repeated raw ID is ambiguous, so only its first claimant
                // migrates. Copying it again would hand one credential to a second,
                // possibly unrelated, base URL. Every other legacy key is orphaned by
                // the repair, so move its secret before retiring the old key.
                if (!sharesKeeperSecretKey && claimedLegacyIds.Add(legacyId))
                    secretMigrations.Add((legacyId, normalizedId));
            }

            profile.Id = normalizedId;

            profile.Name = string.IsNullOrWhiteSpace(profile.Name) ? "Custom Server" : profile.Name.Trim();
            // ReSharper disable once NullCoalescingConditionIsAlwaysNotNullAccordingToAPIContract -- the annotation states the C# contract; the deserializer that produced this value ignores it.
            profile.BaseUrl = NormalizeBaseUrl(profile.BaseUrl ?? "");

            // ReSharper disable once NullCoalescingConditionIsAlwaysNotNullAccordingToAPIContract -- the deserializer that produced this value ignores the annotation.
            var apiVersion = (profile.ApiVersion ?? "").Trim();
            var batchEndpoint = NormalizeBatchEndpoint(profile.BatchEndpoint);
            repaired |= profile.ApiVersion != apiVersion || profile.BatchEndpoint != batchEndpoint;
            profile.ApiVersion = apiVersion;
            profile.BatchEndpoint = batchEndpoint;

            var transcriptionMode = NormalizeTranscriptionMode(profile.TranscriptionMode);
            var realtimeProtocol = NormalizeRealtimeProtocol(profile.RealtimeProtocol);
            repaired |= profile.TranscriptionMode != transcriptionMode || profile.RealtimeProtocol != realtimeProtocol;
            profile.TranscriptionMode = transcriptionMode;
            profile.RealtimeProtocol = realtimeProtocol;

            var textApi = NormalizeTextApi(profile.TextApi);
            var reasoningEffort = NormalizeReasoningEffort(profile.ReasoningEffort);
            var temperatureMode = NormalizeTemperatureMode(profile.TemperatureMode);
            var temperature = NormalizeTemperature(profile.Temperature);
            // ReSharper disable once CompareOfFloatsByEqualityOperator -- exact stored value; any difference means a repair.
            repaired |= profile.TextApi != textApi || profile.ReasoningEffort != reasoningEffort
                || profile.TemperatureMode != temperatureMode || profile.Temperature != temperature;
            profile.TextApi = textApi;
            profile.ReasoningEffort = reasoningEffort;
            profile.TemperatureMode = temperatureMode;
            profile.Temperature = temperature;

            profile.SelectedModelId = NullIfWhiteSpace(profile.SelectedModelId);
            profile.SelectedLlmModelId = NullIfWhiteSpace(profile.SelectedLlmModelId);

            // ReSharper disable once NullCoalescingConditionIsAlwaysNotNullAccordingToAPIContract -- same reason as BaseUrl above.
            IEnumerable<FetchedModel?> fetched = profile.FetchedModels ?? [];
            profile.FetchedModels = fetched
                .Where(m => !string.IsNullOrWhiteSpace(m?.Id))
                .Select(m => m!)
                .ToList();

            _additionalProfiles.Add(profile);
        }

        var migratedOldSecretKeys = new List<string>();
        foreach (var (oldId, newId) in secretMigrations)
        {
            var oldSecretKey = SecretKeyFor(oldId);
            var keyToMigrate = await host.LoadSecretAsync(oldSecretKey);
            if (string.IsNullOrEmpty(keyToMigrate))
                continue;

            // A destination that already holds a secret is the credential the
            // repaired ID has been using, and the legacy entry is the stale copy.
            // Overwriting it and then retiring the old key would destroy the
            // working credential, so leave both entries alone.
            var newSecretKey = SecretKeyFor(newId);
            if (!string.IsNullOrEmpty(await host.LoadSecretAsync(newSecretKey)))
                continue;

            // Keep every old key until all fallible stores and the repaired
            // profile-list write succeed. A later failure then leaves every
            // legacy credential addressable through the still-persisted IDs.
            await host.StoreSecretAsync(newSecretKey, keyToMigrate);
            migratedOldSecretKeys.Add(oldSecretKey);
        }

        foreach (var profile in _additionalProfiles)
        {
            var key = await host.LoadSecretAsync(SecretKeyFor(profile.Id));
            if (!string.IsNullOrEmpty(key))
                _additionalApiKeys[profile.Id] = key;
        }

        if (repaired)
            host.SetSetting(AdditionalProfilesSettingKey, _additionalProfiles);

        // The migration is durable once the repaired list is written, so retiring the
        // legacy keys is cleanup: a failure here must not fail activation, and the
        // next activation sees valid IDs with nothing left to migrate.
        foreach (var oldSecretKey in migratedOldSecretKeys)
        {
            try
            {
                await host.DeleteSecretAsync(oldSecretKey);
            }
            catch (Exception ex)
            {
                host.Log(
                    PluginLogLevel.Warning,
                    $"Failed to retire a migrated legacy secret: {ex.Message}");
            }
        }

        var changedApiKeyIds = previousApiKeys
            .Keys.Union(_additionalApiKeys.Keys, StringComparer.Ordinal)
            .Where(id =>
                !string.Equals(
                    previousApiKeys.GetValueOrDefault(id),
                    _additionalApiKeys.GetValueOrDefault(id),
                    StringComparison.Ordinal
                )
            );
        InvalidateChangedProfileRoles(previousById, changedApiKeyIds);
    }

    private void PersistAdditionalProfiles(bool notify)
    {
        _host?.SetSetting(AdditionalProfilesSettingKey, _additionalProfiles);
        if (notify)
            _host?.NotifyCapabilitiesChanged();
    }

    private async Task<List<FetchedModel>?> CheckCatalogAsync(
        string baseUrl, string? apiKey, string apiVersion, string? profileName, CatalogReport report, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        HttpStatusCode? status = null;
        var withheld = EndpointUri(baseUrl) is { } endpoint && WithholdsApiKey(endpoint, apiKey);
        string reason;
        try
        {
            var models = await FetchModelsForAsync(baseUrl, apiKey, apiVersion, ct, code => status = code);
            ct.ThrowIfCancellationRequested();
            if (models is not null)
            {
                report.KeyWithheld |= withheld;
                report.KeySent |= !withheld && !string.IsNullOrWhiteSpace(apiKey);
                report.Count += models.Count;
                return models;
            }

            reason = status switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden when withheld =>
                    Loc.L("Settings.ApiKeyWithheldRejected"),
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden when !string.IsNullOrWhiteSpace(apiKey) =>
                    Loc.L("Settings.ApiKeyRejected"),
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => Loc.L("Settings.ApiKeyRequired"),
                not null => Loc.L("Settings.CatalogHttpError", (int)status.Value),
                _ => Loc.L("Settings.CouldNotConnect"),
            };
        }
        catch (TimeoutException)
        {
            ct.ThrowIfCancellationRequested();
            report.TimedOut = true;
            reason = Loc.L("Settings.RequestTimedOut");
        }

        // Neither the URL, a provider response nor the bearer token belongs in the UI or logs.
        report.Failures.Add(profileName is null ? reason : Loc.L("Settings.ProfileCatalogFailed", profileName, reason));
        return null;
    }

    private async Task<List<FetchedModel>?> FetchModelsForAsync(
        string? baseUrl,
        string? apiKey,
        string apiVersion,
        CancellationToken ct,
        Action<HttpStatusCode>? onFailureStatus = null
    )
    {
        if (string.IsNullOrEmpty(baseUrl))
            return null;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_nonLlmTimeout);
        try
        {
            var endpoint = RequestUri(baseUrl, apiVersion, "/v1/models");
            using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
            foreach (var (name, value) in AuthenticationHeaders(endpoint, apiKey))
                request.Headers.TryAddWithoutValidation(name, value);

            using var response = await ClientFor(baseUrl).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                onFailureStatus?.Invoke(response.StatusCode);
                return null;
            }

            var json = await response.Content.ReadAsStringAsync(timeout.Token);
            using var doc = JsonDocument.Parse(json);

            if (!doc.RootElement.TryGetProperty("data", out var data))
                return null;

            var models = new List<FetchedModel>();
            foreach (var entry in data.EnumerateArray())
            {
                // An explicit empty list is authoritative. A malformed entry
                // must not turn a partial response into an empty replacement.
                var id = entry.GetProperty("id").GetString();
                if (string.IsNullOrWhiteSpace(id))
                    return null;
                models.Add(new FetchedModel(id, entry.TryGetProperty("owned_by", out var owner) ? owner.GetString() : null));
            }
            return models.OrderBy(m => m.Id, StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (OperationCanceledException ex) when (timeout.IsCancellationRequested)
        {
            throw new TimeoutException(Loc.L("Settings.RequestTimedOut"), ex);
        }
        catch (PluginRequestException ex) when (ex.HttpStatusCode is { } status)
        {
            onFailureStatus?.Invoke((HttpStatusCode)status);
            return null;
        }
        catch
        {
            return null;
        }
    }

    private static string? Get(PluginCollectionItem item, string key) =>
        item.Values.GetValueOrDefault(key);

    private static string SecretKeyFor(string profileId) => $"api-key.{profileId}";

    private string? GetProfileApiKey(string id) =>
        _additionalApiKeys.GetValueOrDefault(id);

    private OpenAiCompatibleProfileRole GetProfileRole(string id)
    {
        lock (_profileRolesLock)
        {
            // ReSharper disable once InvertIf -- standard get-or-add shape; inverting would duplicate the return.
            if (!_profileRoles.TryGetValue(id, out var role))
            {
                role = new OpenAiCompatibleProfileRole(this, id);
                _profileRoles.Add(id, role);
            }

            return role;
        }
    }

    private void InvalidateChangedProfileRoles(
        Dictionary<string, OpenAiCompatibleProfile> previousById,
        IEnumerable<string> changedSecretIds
    )
    {
        var changedSecrets = changedSecretIds.ToHashSet(StringComparer.Ordinal);
        var currentById = _additionalProfiles.ToDictionary(p => p.Id, StringComparer.Ordinal);

        lock (_profileRolesLock)
        {
            foreach (var id in _profileRoles.Keys.ToList())
            {
                if (
                    !previousById.TryGetValue(id, out var previous)
                    || !currentById.TryGetValue(id, out var current)
                    || changedSecrets.Contains(id)
                    || !ProfilesEqual(previous, current)
                )
                {
                    _profileRoles.Remove(id);
                }
            }
        }
    }

    private static bool ProfilesEqual(
        OpenAiCompatibleProfile left,
        OpenAiCompatibleProfile right
    )
    {
        return string.Equals(left.Name, right.Name, StringComparison.Ordinal)
            && string.Equals(left.BaseUrl, right.BaseUrl, StringComparison.Ordinal)
            && string.Equals(left.SelectedModelId, right.SelectedModelId, StringComparison.Ordinal)
            && string.Equals(
                left.SelectedLlmModelId,
                right.SelectedLlmModelId,
                StringComparison.Ordinal
            )
            && left.LlmRequestTimeoutSeconds == right.LlmRequestTimeoutSeconds
            && ParseThinkingMode(left.ThinkingMode) == ParseThinkingMode(right.ThinkingMode)
            && string.Equals(left.ApiVersion, right.ApiVersion, StringComparison.Ordinal)
            && string.Equals(left.BatchEndpoint, right.BatchEndpoint, StringComparison.Ordinal)
            && string.Equals(left.TranscriptionMode, right.TranscriptionMode, StringComparison.Ordinal)
            && string.Equals(left.RealtimeProtocol, right.RealtimeProtocol, StringComparison.Ordinal)
            && string.Equals(left.TextApi, right.TextApi, StringComparison.Ordinal)
            && string.Equals(left.ReasoningEffort, right.ReasoningEffort, StringComparison.Ordinal)
            && string.Equals(left.TemperatureMode, right.TemperatureMode, StringComparison.Ordinal)
            // ReSharper disable once CompareOfFloatsByEqualityOperator -- exact stored values; any difference must invalidate the cached role.
            && left.Temperature == right.Temperature
            && left.FetchedModels.SequenceEqual(right.FetchedModels);
    }

    private OpenAiCompatibleProfile? FindAdditional(string id) =>
        _additionalProfiles.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.Ordinal));

    private OpenAiCompatibleProfile RequireAdditional(string id) =>
        FindAdditional(id) ?? throw new ArgumentException($"Unknown OpenAI-compatible profile: {id}", nameof(id));

    private static string NormalizeBaseUrl(string url)
    {
        var normalized = url.Trim().TrimEnd('/');
        if (normalized.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            normalized = normalized[..^3];
        return normalized;
    }

    // Validates a profile id and adds it to taken. A trimmed id is kept only when
    // it is non-empty, colon-free (so it round-trips inside plugin:{id}:{model}),
    // carries the profile prefix, and is not already taken; otherwise a fresh id is
    // generated. Centralizes the SetItemsAsync and LoadAdditionalProfilesAsync sites
    // so repaired/normalized ids replace invalid or duplicate ones.
    private string NormalizeProfileId(string? rawId, HashSet<string> taken)
    {
        var id = (rawId ?? "").Trim();
        if (!IsValidProfileId(id) || taken.Contains(id))
        {
            id = CreateProfileId(taken);
        }

        taken.Add(id);
        return id;
    }

    private static bool IsValidProfileId(string id) =>
        id.Length > 0
        && !id.Contains(':')
        && id.StartsWith(ProfileIdPrefix, StringComparison.Ordinal);

    private string CreateProfileId(HashSet<string> taken)
    {
        string id;
        do
        {
            id = $"{ProfileIdPrefix}{Guid.NewGuid():N}";
        }
        while (taken.Contains(id)
            || _additionalProfiles.Any(p => string.Equals(p.Id, id, StringComparison.Ordinal)));

        return id;
    }

    private static string? NullIfWhiteSpace(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private readonly record struct DefaultConnectionSnapshot(
        string? BaseUrl,
        string? ApiKey,
        string ApiVersion,
        string BatchEndpoint,
        long Revision
    );

    // Cached wrapper that presents one additional profile as a standalone
    // transcription engine / LLM provider. Its selection identity is the profile
    // ID; PluginId stays the owner's so host lookups (enable-state, settings)
    // still resolve to the real plugin. The owner is its only lifetime authority.
    private sealed class OpenAiCompatibleProfileRole(OpenAiCompatiblePlugin owner, string profileId)
        : ITranscriptionEngineRole,
            ITranscriptionLanguageSelectionCapabilities,
            ILlmProviderRole,
            ILlmProviderEndpoint,
            ITranscriptionEngineSelectionIdentity,
            ILlmProviderSelectionIdentity
    {
        public string PluginId => owner.PluginId;
        public string TranscriptionSelectionId => profileId;
        public string LlmSelectionId => profileId;
        public string ProviderId => profileId;
        public string ProviderDisplayName => owner.ProfileDisplayName(profileId);
        public bool IsConfigured => owner.ProfileConfigured(profileId);
        public IReadOnlyList<PluginModelInfo> TranscriptionModels => owner.ProfileTranscriptionModels(profileId);
        public string? SelectedModelId => owner.ProfileSelectedModel(profileId);
        public bool SupportsStreaming => owner.ProfileSupportsStreaming(profileId);
        public bool SupportsHostSplitting => !SupportsStreaming;
        public bool SupportsTranslation => !SupportsStreaming;
        public bool SupportsLanguageHints => owner.ProfileSupportsLanguageHints(profileId);

        public Task<IStreamingSession> StartStreamingAsync(string? language, CancellationToken ct) =>
            owner.StartStreamingForProfileAsync(profileId, LanguageHints(language), null, ct);

        public Task<IStreamingSession> StartStreamingWithLanguageHintsAsync(
            IReadOnlyList<string> languageHints, CancellationToken ct) =>
            owner.StartStreamingForProfileAsync(profileId, languageHints, null, ct);

        public Task<IStreamingSession> StartStreamingWithLanguageHintsAndPromptAsync(
            IReadOnlyList<string> languageHints, string? prompt, CancellationToken ct) =>
            owner.StartStreamingForProfileAsync(profileId, languageHints, prompt, ct);
        public LanguageSelectionSupport AutomaticDetectionSupport => LanguageSelectionSupport.Supported;
        public LanguageSelectionSupport ExplicitSelectionSupport => LanguageSelectionSupport.Supported;
        public string ProviderName => owner.ProfileDisplayName(profileId);
        public bool IsAvailable => owner.ProfileLlmAvailable(profileId);
        public Uri? LlmEndpoint => owner.ProfileLlmEndpoint(profileId);
        public IReadOnlyList<PluginModelInfo> SupportedModels => owner.ProfileLlmModels(profileId);

        public void SelectModel(string modelId) => owner.SelectProfileModel(profileId, modelId);

        public Task<PluginTranscriptionResult> TranscribeAsync(
            byte[] wavAudio,
            string? language,
            bool translate,
            string? prompt,
            CancellationToken ct
        ) => owner.TranscribeForProfileAsync(profileId, wavAudio, LanguageHints(language), translate, prompt, ct);

        public Task<PluginTranscriptionResult> TranscribeWithLanguageHintsAsync(
            byte[] wavAudio,
            IReadOnlyList<string> languageHints,
            bool translate,
            string? prompt,
            CancellationToken ct
        ) => owner.TranscribeForProfileAsync(profileId, wavAudio, languageHints, translate, prompt, ct);

        public Task<PluginTranscriptionResult> TranscribeStreamingWithLanguageHintsAsync(
            byte[] wavAudio, IReadOnlyList<string> languageHints, bool translate, string? prompt,
            Func<string, bool> onProgress, CancellationToken ct) =>
            owner.TranscribeForProfileAsync(profileId, wavAudio, languageHints, translate, prompt, ct);

        public Task<string> ProcessAsync(
            string systemPrompt,
            string userText,
            string model,
            CancellationToken ct
        ) => owner.ProcessForProfileAsync(profileId, systemPrompt, userText, model, ct);

        public bool StreamsResponse(string model) => owner.StreamsResponseForProfile(profileId);

        public IAsyncEnumerable<string> ProcessStreamingAsync(
            string systemPrompt,
            string userText,
            string model,
            CancellationToken ct
        ) => owner.ProcessStreamingForProfileAsync(profileId, systemPrompt, userText, model, ct);

    }
}

/// <summary>Persisted OpenAI-compatible provider profile. API keys are stored separately as secrets.</summary>
public sealed class OpenAiCompatibleProfile
{
    /// <summary>Stable profile identifier (no colons, so it round-trips in plugin model IDs).</summary>
    public string Id { get; set; } = "";

    /// <summary>Human-readable profile name.</summary>
    public string Name { get; set; } = "";

    /// <summary>Base server URL without a trailing /v1 suffix.</summary>
    public string BaseUrl { get; set; } = "";

    /// <summary>Optional API version query parameter.</summary>
    public string ApiVersion { get; set; } = "";

    /// <summary>Batch route: "standard" or "deployment-scoped".</summary>
    public string BatchEndpoint { get; set; } = "standard";

    /// <summary>Transcription transport: "auto", "batch", or "realtime".</summary>
    public string TranscriptionMode { get; set; } = "auto";

    /// <summary>Realtime protocol: "auto", "live", or "whisper".</summary>
    public string RealtimeProtocol { get; set; } = "auto";

    /// <summary>Optional default transcription model ID.</summary>
    public string? SelectedModelId { get; set; }

    /// <summary>Optional default LLM model ID.</summary>
    public string? SelectedLlmModelId { get; set; }

    /// <summary>LLM request timeout in seconds; defaults to 300 and is clamped to 5–3600.</summary>
    public int LlmRequestTimeoutSeconds
    {
        get;
        set => field = Math.Clamp(value, 5, 3600);
    } = 300;

    /// <summary>Thinking mode for this profile ("default", "off", "on"); null means provider default.</summary>
    public string? ThinkingMode { get; init; }

    /// <summary>Text API: "chat-completions" (default) or "responses".</summary>
    public string TextApi { get; set; } = "chat-completions";

    /// <summary>Responses reasoning effort; empty uses the provider default.</summary>
    public string ReasoningEffort { get; set; } = "";

    /// <summary>Temperature mode: "provider-default" (omit) or "custom".</summary>
    public string TemperatureMode { get; set; } = "provider-default";

    /// <summary>Custom temperature from 0 to 2.</summary>
    public double Temperature { get; set; } = 0.3;

    /// <summary>Models fetched from the provider. API keys are never stored here.</summary>
    public List<FetchedModel> FetchedModels { get; set; } = [];

    /// <summary>Display name with a fallback for unnamed profiles.</summary>
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? "Custom Server" : Name.Trim();
}

public sealed record FetchedModel(string Id, string? OwnedBy);
