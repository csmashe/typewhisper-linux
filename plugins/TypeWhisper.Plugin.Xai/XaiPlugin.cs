// ReSharper disable MemberCanBePrivate.Global
// ReSharper disable NotAccessedPositionalProperty.Global
// ReSharper disable UnusedMember.Global
// Plugin types are instantiated by the host via reflection and invoked through plugin interfaces
// and JSON settings binding; the analyzer cannot see those consumers, so these .Global inspections misfire.

using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TypeWhisper.Plugins.Shared.Net;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Helpers;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.Plugins.Shared.Catalog;

namespace TypeWhisper.Plugin.Xai;

internal enum ApiKeyCheck { Valid, Invalid, NoTeamAccess, Forbidden, Unavailable }

public sealed class XaiPlugin
    : ITranscriptionEnginePlugin,
        ITranscriptionLanguageSelectionCapabilities,
        ILlmProviderPlugin,
        ITtsProviderPlugin,
        IPluginSettingsProvider,
        IPluginLocalizationAware
{
    private const string BaseUrl = "https://api.x.ai";
    private const string ApiKeySecretName = "api-key";
    private const string SelectedModelSettingName = "selectedModel";
    private const string SelectedLlmModelSettingName = "selectedLlmModel";
    private const string FetchedLlmModelsSettingName = "fetchedLlmModels";
    private const string LlmModelsFetchSettingName = "fetchedLlmModelsFetch";
    private const string SelectedVoiceSettingName = "selectedVoice";
    private const string FetchedVoicesSettingName = "fetchedVoices";
    private const string VoicesFetchSettingName = "fetchedVoicesFetch";
    private const string CustomVoiceIdSettingName = "customVoiceId";
    private const string TtsLowLatencySettingName = "ttsLowLatency";
    private const string TtsTextNormalizationSettingName = "ttsTextNormalization";

    internal const string DefaultLlmModelId = "grok-4.3";
    // The catalog ID predates xAI's model slugs and stays so saved selections keep resolving.
    internal const string DefaultSttModelId = "grok-stt";
    internal const string SttApiModelId = "grok-voice-transcribe-2.0";

    private static readonly IReadOnlyList<PluginModelInfo> s_sttModels =
    [
        new(DefaultSttModelId, "Grok Voice Transcribe 2.0"),
    ];

    private static readonly DictionaryTermsBudget s_keytermBudget = new(MaxTerms: 100, MaxCharsPerTerm: 50);
    internal const int MaxStreamingKeytermsQueryLength = 6000;

    private static readonly IReadOnlyList<PluginModelInfo> s_fallbackLlmModels =
    [
        new(DefaultLlmModelId, "Grok 4.3"),
    ];

    private static readonly IReadOnlyList<string> s_languages =
    [
        "ar", "cs", "da", "de", "en", "es", "fa", "fil", "fr", "hi",
        "id", "it", "ja", "ko", "mk", "ms", "nl", "pl", "pt", "ro",
        "ru", "sv", "th", "tr", "vi",
    ];

    private readonly HttpClient _httpClient;
    private readonly HttpClient _textClient;
    private readonly ModelCatalogAutoRefresh _catalogRefresh;
    private readonly Lock _catalogLock = new();
    // Bumped on key change or deactivation so an in-flight refresh cannot commit.
    private long _catalogGeneration;
    private IPluginHostServices? _host;
    // The saved choices. While a list lacks one, its default is used instead, and the saved one applies
    // again once a list offers it.
    private string? _savedLlmModelId;
    private string? _savedVoiceId;
    private List<XaiFetchedModel> _fetchedLlmModels = [];
    private List<XaiFetchedVoice> _fetchedVoices = [];
    private bool _streamResponses = true;

    public XaiPlugin()
        : this(
            CreateHttpClient(),
            refreshCatalogsAutomatically: ModelCatalogAutoRefresh.AllowedInThisProcess,
            textClient: NoRedirectHttp.CreateTextClient())
    {
    }

    // Tests keep the background refresh off unless they opt in, so they never reach xAI.
    internal XaiPlugin(
        HttpClient httpClient, bool refreshCatalogsAutomatically = false, TimeProvider? clock = null, HttpClient? textClient = null)
    {
        _httpClient = httpClient;
        _textClient = textClient ?? httpClient;
        _catalogRefresh = new ModelCatalogAutoRefresh(refreshCatalogsAutomatically, clock);
    }

    // ITypeWhisperPlugin

    public string PluginId => "com.typewhisper.xai";
    public string PluginName => "xAI / Grok";
    public string PluginVersion => PluginBuildInfo.Version;

    public async Task ActivateAsync(IPluginHostServices host)
    {
        _host = host;
        ApiKey = NormalizeApiKey(await host.LoadSecretAsync(ApiKeySecretName));
        SelectedModelId = NormalizeSttModelId(host.GetSetting<string>(SelectedModelSettingName));
        _savedLlmModelId = host.GetSetting<string>(SelectedLlmModelSettingName);
        _savedVoiceId = host.GetSetting<string>(SelectedVoiceSettingName);
        // A list fetched with another key belongs to another account. One saved before 1.3.0 has no fetch
        // record and stays until the refresh replaces it.
        var owner = Fingerprint(ApiKey);
        var modelsFetch = host.GetSetting<XaiCatalogFetch>(LlmModelsFetchSettingName);
        _fetchedLlmModels = modelsFetch is null || modelsFetch.Owner == owner
            ? NormalizeFetchedLlmModels(host.GetSetting<List<XaiFetchedModel>>(FetchedLlmModelsSettingName) ?? [])
            : [];
        LlmModelsFetchedAt = modelsFetch?.Owner == owner ? modelsFetch.FetchedAt : null;
        var voicesFetch = host.GetSetting<XaiCatalogFetch>(VoicesFetchSettingName);
        _fetchedVoices = voicesFetch is null || voicesFetch.Owner == owner
            ? NormalizeFetchedVoices(host.GetSetting<List<XaiFetchedVoice>>(FetchedVoicesSettingName) ?? [])
            : [];
        VoicesFetchedAt = voicesFetch?.Owner == owner ? voicesFetch.FetchedAt : null;
        CustomVoiceId = host.GetSetting<string>(CustomVoiceIdSettingName)?.Trim() ?? "";
        TtsLowLatency = host.GetSetting<bool?>(TtsLowLatencySettingName) ?? false;
        TtsTextNormalization = host.GetSetting<bool?>(TtsTextNormalizationSettingName) ?? false;
        _streamResponses = host.GetSetting<bool?>(LlmStreamingSettings.StreamResponsesSettingKey) ?? true;

        host.Log(PluginLogLevel.Info, $"Activated (configured={IsConfigured})");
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

    public string ProviderId => "xai";
    public string ProviderDisplayName => "xAI / Grok";
    public bool IsConfigured => !string.IsNullOrEmpty(ApiKey);
    public IReadOnlyList<PluginModelInfo> TranscriptionModels => s_sttModels;
    public string? SelectedModelId { get; private set; }

    public string TranscriptionModelForUnlistedSelection(string modelId) => NormalizeSttModelId(modelId);

    public bool SupportsTranslation => false;
    public bool SupportsStreaming => true;
    public bool SupportsStructuredDictionaryTerms => true;
    public DictionaryTermsBudget DictionaryTermsBudget => s_keytermBudget;
    public LanguageSelectionSupport AutomaticDetectionSupport => LanguageSelectionSupport.Supported;
    public LanguageSelectionSupport ExplicitSelectionSupport => LanguageSelectionSupport.Supported;
    public IReadOnlyList<string> SupportedLanguages => s_languages;

    public void SelectModel(string modelId)
    {
        SelectedModelId = NormalizeSttModelId(modelId);
        _host?.SetSetting(SelectedModelSettingName, SelectedModelId);
    }

    public async Task<PluginTranscriptionResult> TranscribeAsync(
        byte[] wavAudio,
        string? language,
        bool translate,
        string? prompt,
        CancellationToken ct)
    {
        if (translate)
            throw new InvalidOperationException("xAI STT does not support translation.");

        if (!IsConfigured)
            throw new PluginRequestException(Loc.L("Settings.NotConfiguredApiKeyRequired"), PluginRequestFailureKind.Configuration);

        var keyterms = ParseKeyterms(prompt);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(SttApiModelId), "model");
        foreach (var keyterm in keyterms)
            form.Add(new StringContent(keyterm), "keyterm");

        var normalizedLanguage = NormalizeLanguage(language);
        if (normalizedLanguage is not null)
        {
            form.Add(new StringContent("true"), "format");
            form.Add(new StringContent(normalizedLanguage), "language");
        }

        var fileContent = new ByteArrayContent(wavAudio);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(fileContent, "file", "audio.wav");

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/v1/stt");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
        request.Content = form;

        var response = await OpenAiApiHelper.SendWithErrorHandlingAsync(_httpClient, request, ct);
        var json = await response.Content.ReadAsStringAsync(ct);
        return ParseSttResponse(json, normalizedLanguage);
    }

    public Task<IStreamingSession> StartStreamingAsync(string? language, CancellationToken ct) =>
        StartStreamingAsync(language, [], ct);

    public Task<IStreamingSession> StartStreamingWithLanguageHintsAndPromptAsync(
        IReadOnlyList<string> languageHints,
        string? prompt,
        CancellationToken ct) =>
        StartStreamingAsync(
            languageHints.FirstOrDefault(static hint => !string.IsNullOrWhiteSpace(hint))?.Trim(),
            StreamingKeyterms(ParseKeyterms(prompt)),
            ct);

    private async Task<IStreamingSession> StartStreamingAsync(
        string? language,
        IReadOnlyList<string> keyterms,
        CancellationToken ct)
    {
        if (!IsConfigured)
            throw new PluginRequestException(Loc.L("Settings.NotConfiguredApiKeyRequired"), PluginRequestFailureKind.Configuration);

        return await XaiStreamingSession.ConnectAsync(ApiKey!, NormalizeLanguage(language), keyterms, ct);
    }

    // xAI has no free-text prompt, so only the dictionary terms are used.
    internal static IReadOnlyList<string> ParseKeyterms(string? prompt) =>
        PluginDictionaryTerms.Clip(PluginTranscriptionPrompt.Parse(prompt).DictionaryTerms, s_keytermBudget);

    // Live keyterms go in the WebSocket URL; this keeps it inside common request-line limits.
    internal static IReadOnlyList<string> StreamingKeyterms(IReadOnlyList<string> keyterms)
    {
        var limited = new List<string>(keyterms.Count);
        var length = 0;
        foreach (var keyterm in keyterms)
        {
            length += "&keyterm=".Length + Uri.EscapeDataString(keyterm).Length;
            if (length > MaxStreamingKeytermsQueryLength)
                break;
            limited.Add(keyterm);
        }

        return limited;
    }

    // ILlmProviderPlugin

    public string ProviderName => "xAI / Grok";
    public bool IsAvailable => IsConfigured;

    public IReadOnlyList<PluginModelInfo> SupportedModels =>
        // Read once: a refresh can replace the list meanwhile.
        _fetchedLlmModels is { Count: > 0 } models
            ? models.Select(m => new PluginModelInfo(m.Id, m.Id)).ToList()
            : s_fallbackLlmModels;

    public async Task<string> ProcessAsync(string systemPrompt, string userText, string model, CancellationToken ct)
    {
        if (!IsConfigured)
            throw new PluginRequestException(Loc.L("Settings.ApiKeyNotConfigured"), PluginRequestFailureKind.Configuration);

        var modelId = string.IsNullOrWhiteSpace(model)
            ? SelectedLlmModelId
            : model;
        var client = new XaiResponsesClient(_textClient, BaseUrl, ApiKey!);
        return await client.ProcessAsync(systemPrompt, userText, modelId, ct);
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

        if (!IsConfigured)
            throw new PluginRequestException(Loc.L("Settings.ApiKeyNotConfigured"), PluginRequestFailureKind.Configuration);

        var modelId = string.IsNullOrWhiteSpace(model)
            ? SelectedLlmModelId
            : model;
        var client = new XaiResponsesClient(_textClient, BaseUrl, ApiKey!);
        var source = client.ProcessStreamingAsync(systemPrompt, userText, modelId, ct);
        await foreach (var delta in source)
            yield return delta;
    }

    // ITtsProviderPlugin

    public IReadOnlyList<PluginVoiceInfo> AvailableVoices =>
        _fetchedVoices is { Count: > 0 } voices
            ? voices.Select(v => new PluginVoiceInfo(v.VoiceId, v.DisplayName, v.Language)).ToList()
            : XaiTtsConfiguration.FallbackVoices;

    public string SelectedVoiceId =>
        !string.IsNullOrWhiteSpace(CustomVoiceId)
            ? CustomVoiceId
            : ListedVoiceId;

    // The voice in use when no custom voice overrides it.
    private string ListedVoiceId => ResolveSelection(
        _savedVoiceId, AvailableVoices.Select(voice => voice.Id).ToList(), XaiTtsConfiguration.DefaultVoiceId);

    public string SettingsSummary
    {
        get
        {
            var voice = AvailableVoices.FirstOrDefault(v => v.Id == SelectedVoiceId)?.DisplayName
                ?? SelectedVoiceId;
            var latency = TtsLowLatency ? "low latency" : "quality";
            return $"Voice: {voice}; {latency}";
        }
    }

    public void SelectVoice(string? voiceId)
    {
        _savedVoiceId = NormalizeVoiceId(voiceId);
        _host?.SetSetting(SelectedVoiceSettingName, _savedVoiceId);
        _host?.NotifyCapabilitiesChanged();
    }

    public async Task<ITtsPlaybackSession> SpeakAsync(TtsSpeakRequest request, CancellationToken ct)
    {
        if (!IsConfigured)
            throw new PluginRequestException(Loc.L("Settings.ApiKeyNotConfigured"), PluginRequestFailureKind.Configuration);

        var text = request.Text.Trim();
        if (string.IsNullOrWhiteSpace(text))
            return XaiInactiveTtsPlaybackSession.Instance;

        var host = _host
                   ?? throw new InvalidOperationException(
                       "xAI plugin is not activated."
                   );
        // Paid endpoint: preflight playback before issuing a request that couldn't be played.
        if (!host.PcmPlayback.IsAvailable)
        {
            host.Log(
                PluginLogLevel.Warning,
                "Skipping xAI TTS request: no supported PCM audio player is available."
            );
            return XaiInactiveTtsPlaybackSession.Instance;
        }

        var body = XaiTtsConfiguration.CreateRequestBody(
            text,
            SelectedVoiceId,
            NormalizeTtsLanguage(request.Language),
            TtsLowLatency,
            TtsTextNormalization);

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/v1/tts");
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
        httpRequest.Content = XaiJson.CreateJsonContent(body);

        using var response = await OpenAiApiHelper.SendWithErrorHandlingAsync(
            _httpClient,
            httpRequest,
            ct
        );
        var pcm = await response.Content.ReadAsByteArrayAsync(ct);
        return await host.PcmPlayback.PlayAsync(
            new PcmPlaybackRequest(
                pcm,
                XaiTtsConfiguration.SampleRate,
                1,
                PcmSampleFormat.Signed16LittleEndian
            ),
            ct
        );
    }

    // Settings support

    internal string? ApiKey { get; private set; }

    private IPluginLocalization? _injectedLocalization;

    public void SetLocalization(IPluginLocalization localization) =>
        _injectedLocalization = localization;

    // Prefer the host's localization once activated; fall back to the catalog
    // injected at load so settings labels/validation resolve even when this
    // plugin is disabled (never activated, so _host is null).
    internal IPluginLocalization? Loc => _host?.Localization ?? _injectedLocalization;
    internal string SelectedLlmModelId => ResolveSelection(
        _savedLlmModelId, SupportedModels.Select(model => model.Id).ToList(), DefaultLlmModelId);

    internal IReadOnlyList<XaiFetchedModel> FetchedLlmModels => _fetchedLlmModels;
    internal IReadOnlyList<XaiFetchedVoice> FetchedVoices => _fetchedVoices;

    /// <summary>When the current list was fetched; null without one, or for one saved before 1.3.0.</summary>
    internal DateTimeOffset? LlmModelsFetchedAt { get; private set; }

    /// <summary>When the current voices were fetched; null without any, or for ones saved before 1.3.0.</summary>
    internal DateTimeOffset? VoicesFetchedAt { get; private set; }

    /// <summary>The running or last background refresh. Tests await it.</summary>
    internal Task CatalogRefreshTask => _catalogRefresh.Current;

    internal bool RefreshesCatalogsAutomatically => _catalogRefresh.Enabled;
    internal string CustomVoiceId { get; private set; } = "";

    internal bool TtsLowLatency { get; private set; }

    internal bool TtsTextNormalization { get; private set; }

    internal async Task SetApiKeyAsync(string apiKey)
    {
        var normalized = NormalizeApiKey(apiKey);
        var wasConfigured = IsConfigured;
        var changed = !string.Equals(ApiKey, normalized, StringComparison.Ordinal);
        var hadCatalog = false;

        lock (_catalogLock)
        {
            ApiKey = normalized;
            if (changed)
            {
                // The lists belong to the previous key's account.
                _catalogGeneration++;
                _catalogRefresh.Cancel();
                hadCatalog = _fetchedLlmModels.Count > 0 || _fetchedVoices.Count > 0;
                _fetchedLlmModels = [];
                _fetchedVoices = [];
                LlmModelsFetchedAt = VoicesFetchedAt = null;
                _host?.SetSetting<XaiCatalogFetch?>(LlmModelsFetchSettingName, null);
                _host?.SetSetting<XaiCatalogFetch?>(VoicesFetchSettingName, null);
                _host?.SetSetting(FetchedLlmModelsSettingName, _fetchedLlmModels);
                _host?.SetSetting(FetchedVoicesSettingName, _fetchedVoices);
            }
        }

        if (_host is { } host)
        {
            if (normalized is null)
                await host.DeleteSecretAsync(ApiKeySecretName);
            else
                await host.StoreSecretAsync(ApiKeySecretName, normalized);

            // Read again: the plugin may have been deactivated meanwhile.
            if (changed && (wasConfigured != IsConfigured || hadCatalog))
                _host?.NotifyCapabilitiesChanged();
        }

        if (changed)
        {
            lock (_catalogLock)
                StartCatalogRefreshIfStale();
        }
    }

    internal void SelectLlmModel(string modelId)
    {
        if (SupportedModels.All(model => !string.Equals(model.Id, modelId, StringComparison.Ordinal)))
            modelId = (SupportedModels.Count > 0 ? SupportedModels[0] : null)?.Id ?? modelId;

        _savedLlmModelId = modelId;
        _host?.SetSetting(SelectedLlmModelSettingName, modelId);
        _host?.NotifyCapabilitiesChanged();
    }

    // Caller holds _catalogLock, under which deactivation and a key change cancel the refresh.
    private void StartCatalogRefreshIfStale()
    {
        if (_host is not { } host || ApiKey is not { } apiKey)
            return;

        var models = _catalogRefresh.IsStale(LlmModelsFetchedAt);
        var voices = _catalogRefresh.IsStale(VoicesFetchedAt);
        if (!models && !voices)
            return;

        var generation = _catalogGeneration;
        _catalogRefresh.Start(
            async ct =>
            {
                var fetchedModels = models ? await FetchLlmModelsAsync(apiKey, ct) : [];
                var fetchedVoices = voices ? await FetchVoicesAsync(apiKey, ct) : [];
                TryCommitCatalogs(fetchedModels, fetchedVoices, apiKey, generation, ct);
                if ((models && fetchedModels.Count == 0) || (voices && fetchedVoices.Count == 0))
                    throw new InvalidDataException("xAI returned no usable list.");
            },
            ex => host.Log(
                PluginLogLevel.Warning,
                $"xAI model and voice list refresh failed ({ex.GetType().Name}). Keeping the current list."));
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

    // An empty list is a failed fetch and keeps the current one with its date. False when the key changed or
    // the plugin was deactivated since the fetch began; throws for a cancelled background refresh.
    private bool TryCommitCatalogs(
        List<XaiFetchedModel> fetchedModels,
        List<XaiFetchedVoice> fetchedVoices,
        string apiKey,
        long generation,
        CancellationToken ct)
    {
        var models = NormalizeFetchedLlmModels(fetchedModels);
        var voices = NormalizeFetchedVoices(fetchedVoices);
        IPluginHostServices host;
        var changed = false;
        lock (_catalogLock)
        {
            ct.ThrowIfCancellationRequested();
            if (_host is null || generation != _catalogGeneration)
                return false;

            host = _host;
            var fetch = new XaiCatalogFetch(Fingerprint(apiKey), _catalogRefresh.UtcNow);
            if (models.Count > 0)
            {
                host.SetSetting(FetchedLlmModelsSettingName, models);
                host.SetSetting(LlmModelsFetchSettingName, fetch);
            }

            if (voices.Count > 0)
            {
                host.SetSetting(FetchedVoicesSettingName, voices);
                host.SetSetting(VoicesFetchSettingName, fetch);
            }

            // Only after every write: if one fails, the retry must still see a change and notify the host.
            if (models.Count > 0)
            {
                changed = !_fetchedLlmModels.SequenceEqual(models);
                _fetchedLlmModels = models;
                LlmModelsFetchedAt = fetch.FetchedAt;
            }

            if (voices.Count > 0)
            {
                changed |= !_fetchedVoices.SequenceEqual(voices);
                _fetchedVoices = voices;
                VoicesFetchedAt = fetch.FetchedAt;
            }
        }

        if (changed)
            host.NotifyCapabilitiesChanged();
        return true;
    }

    internal static string Fingerprint(string? apiKey) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"TypeWhisper.Xai.catalog/1\n{apiKey}")));

    internal async Task<List<XaiFetchedModel>> FetchLlmModelsAsync(string apiKey, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{BaseUrl}/v1/models");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        try
        {
            using var response = await ProviderResponse.SendAsync(_httpClient, request, ct);
            if (!response.IsSuccessStatusCode)
                return [];

            var json = await response.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var data)
                || data.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            return data.EnumerateArray()
                .Select(e => new XaiFetchedModel(
                    GetString(e, "id") ?? "",
                    GetString(e, "owned_by")))
                .Where(model => IsLlmModel(model.Id))
                .OrderBy(model => model.Id, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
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

    internal async Task<ApiKeyCheck> ValidateApiKeyAsync(string apiKey, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{BaseUrl}/v1/models");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        using var response = await ApiKeyValidation.TrySendAsync(_httpClient, request, ct);
        if (response is null)
            return ApiKeyCheck.Unavailable;
        if (response.IsSuccessStatusCode)
            return ApiKeyCheck.Valid;

        // xAI also uses 400 for a wrong or deleted key. A 403 accepted the key;
        // its response distinguishes an unfunded team from restricted permissions.
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized)
            return ApiKeyCheck.Invalid;
        if (response.StatusCode != HttpStatusCode.Forbidden)
            return ApiKeyCheck.Unavailable;

        await ProviderResponse.BufferErrorBodyAsync(response, ct, _httpClient);
        try
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            return body.Contains("credit", StringComparison.OrdinalIgnoreCase)
                   || body.Contains("licens", StringComparison.OrdinalIgnoreCase)
                ? ApiKeyCheck.NoTeamAccess
                : ApiKeyCheck.Forbidden;
        }
        catch (InvalidOperationException)
        {
            // The response encoding was unreadable, but the server did return 403.
            ct.ThrowIfCancellationRequested();
            return ApiKeyCheck.Forbidden;
        }
    }

    internal async Task<List<XaiFetchedVoice>> FetchVoicesAsync(string apiKey, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{BaseUrl}/v1/tts/voices");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        try
        {
            using var response = await ProviderResponse.SendAsync(_httpClient, request, ct);
            if (!response.IsSuccessStatusCode)
                return [];

            var json = await response.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("voices", out var voicesEl)
                || voicesEl.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            return voicesEl.EnumerateArray()
                .Select(e => new XaiFetchedVoice(
                    GetString(e, "voice_id") ?? "",
                    GetString(e, "name"),
                    GetString(e, "language")))
                .Where(v => !string.IsNullOrWhiteSpace(v.VoiceId))
                .OrderBy(v => v.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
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

    internal void SetCustomVoiceId(string voiceId)
    {
        CustomVoiceId = voiceId.Trim();
        _host?.SetSetting(CustomVoiceIdSettingName, CustomVoiceId);
        _host?.NotifyCapabilitiesChanged();
    }

    internal void SetTtsLowLatency(bool enabled)
    {
        TtsLowLatency = enabled;
        _host?.SetSetting(TtsLowLatencySettingName, enabled);
        _host?.NotifyCapabilitiesChanged();
    }

    internal void SetTtsTextNormalization(bool enabled)
    {
        TtsTextNormalization = enabled;
        _host?.SetSetting(TtsTextNormalizationSettingName, enabled);
        _host?.NotifyCapabilitiesChanged();
    }

    private void SetStreamResponses(bool enabled)
    {
        _streamResponses = enabled;
        _host?.SetSetting(LlmStreamingSettings.StreamResponsesSettingKey, enabled);
    }

    internal static PluginTranscriptionResult ParseSttResponse(string json, string? fallbackLanguage)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var text = GetString(root, "text")?.Trim() ?? "";
        var language = GetString(root, "language");
        var duration = TryGetDouble(root, "duration", out var durationValue) ? durationValue : 0;
        var segments = new List<PluginTranscriptionSegment>();

        // ReSharper disable once InvertIf -- subjective nesting-style suggestion; kept as-is.
        if (root.TryGetProperty("words", out var wordsEl)
            && wordsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var wordEl in wordsEl.EnumerateArray())
            {
                var wordText = GetString(wordEl, "text") ?? "";
                if (string.IsNullOrWhiteSpace(wordText)
                    || !TryGetDouble(wordEl, "start", out var start)
                    || !TryGetDouble(wordEl, "end", out var end))
                {
                    continue;
                }

                segments.Add(new PluginTranscriptionSegment(wordText, start, end));
                duration = Math.Max(duration, end);
            }
        }

        return new PluginTranscriptionResult(text, language ?? fallbackLanguage ?? "", duration)
        {
            Segments = segments,
        };
    }

    internal static bool IsLlmModel(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return false;

        var lowered = id.ToLowerInvariant();
        var excluded = new[] { "stt", "tts", "voice", "image", "embedding" };
        return !excluded.Any(lowered.Contains);
    }

    // The lists are sorted by name, so their first entry is only the last resort.
    private static string ResolveSelection(string? saved, List<string> available, string preferredDefault) =>
        saved is not null && available.Contains(saved) ? saved
        : available.Contains(preferredDefault) ? preferredDefault
        : available[0];

    // The pane saves every field back. The entry in use may only stand in for the saved one, and a refresh
    // may have dropped the shown one, so neither may replace a saved choice.
    private static bool IsNewChoice(string? value, string? saved, string inUse, IEnumerable<string> available) =>
        value is not null && (saved is null || value != inUse) && available.Contains(value);

    private static string? NormalizeApiKey(string? apiKey) =>
        string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim();

    private static string NormalizeSttModelId(string? modelId) =>
        s_sttModels.Any(model => model.Id == modelId) ? modelId! : DefaultSttModelId;

    private static string NormalizeVoiceId(string? voiceId) =>
        string.IsNullOrWhiteSpace(voiceId) ? XaiTtsConfiguration.DefaultVoiceId : voiceId.Trim();

    // The typed invoker maps "auto" to null already; this only catches direct/legacy callers.
    // Forwarding it would also make ParseSttResponse report "auto" as the detected language.
    private static string? NormalizeLanguage(string? language)
    {
        var trimmed = language?.Trim();
        return string.IsNullOrEmpty(trimmed)
            || trimmed.Equals("auto", StringComparison.OrdinalIgnoreCase)
            ? null
            : trimmed;
    }

    private static string NormalizeTtsLanguage(string? language) =>
        string.IsNullOrWhiteSpace(language) ? "auto" : language.Trim();

    private static List<XaiFetchedModel> NormalizeFetchedLlmModels(IEnumerable<XaiFetchedModel> models) =>
        models
            .Where(model => IsLlmModel(model.Id))
            .DistinctBy(model => model.Id)
            .OrderBy(model => model.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static List<XaiFetchedVoice> NormalizeFetchedVoices(IEnumerable<XaiFetchedVoice> voices) =>
        voices
            .Where(voice => !string.IsNullOrWhiteSpace(voice.VoiceId))
            .DistinctBy(voice => voice.VoiceId)
            .OrderBy(voice => voice.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();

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

    private static HttpClient CreateHttpClient() => NoRedirectHttp.CreateClient(TimeSpan.FromSeconds(120));

    public void Dispose()
    {
        _catalogRefresh.Dispose();
        _httpClient.Dispose();
        _textClient.Dispose();
    }

    // IPluginSettingsProvider
    //
    // The Windows build exposed these via the WPF XaiSettingsView UserControl;
    // the fork renders settings generically from the metadata below. The fork's
    // IPluginSettingsProvider has no explicit "refresh" action, so the dynamic
    // model/voice catalogs are fetched from ValidateAsync (the key-test entry
    // point) and cached via host.SetSetting.

    public IReadOnlyList<PluginSettingDefinition> GetSettingDefinitions() =>
        [
            new(
                Key: ApiKeySecretName,
                Label: Loc.L("Settings.ApiKey"),
                IsSecret: true,
                Placeholder: "xai-...",
                Description: Loc.L("Settings.ApiKeyDescription")
            ),
            new(
                Key: SelectedModelSettingName,
                Label: Loc.L("Settings.TranscriptionModel"),
                Description: Loc.L("Settings.TranscriptionModelDescription"),
                Options: s_sttModels
                    .Select(m => new PluginSettingOption(m.Id, m.DisplayName))
                    .ToList()
            ),
            new(
                Key: SelectedLlmModelSettingName,
                Label: Loc.L("Settings.LlmModel"),
                Description: _fetchedLlmModels.Count > 0
                    ? Loc.L("Settings.LlmModelFetched", _fetchedLlmModels.Count)
                    : Loc.L("Settings.LlmModelDefault"),
                Options: SupportedModels
                    .Select(m => new PluginSettingOption(m.Id, m.DisplayName))
                    .ToList()
            ),
            new(
                Key: LlmStreamingSettings.StreamResponsesSettingKey,
                Label: Loc.L("Settings.StreamResponses"),
                Description: Loc.L("Settings.StreamResponsesDescription"),
                Kind: PluginSettingKind.Boolean
            ),
            new(
                Key: SelectedVoiceSettingName,
                Label: Loc.L("Settings.Voice"),
                Description: _fetchedVoices.Count > 0
                    ? Loc.L("Settings.VoiceFetched", _fetchedVoices.Count)
                    : Loc.L("Settings.VoiceDefault"),
                Options: AvailableVoices
                    .Select(v => new PluginSettingOption(v.Id, v.DisplayName))
                    .ToList()
            ),
            new(
                Key: CustomVoiceIdSettingName,
                Label: Loc.L("Settings.CustomVoiceId"),
                Placeholder: Loc.L("Settings.Optional"),
                Description: Loc.L("Settings.CustomVoiceIdDescription"),
                Kind: PluginSettingKind.Text
            ),
            new(
                Key: TtsLowLatencySettingName,
                Label: Loc.L("Settings.LowLatency"),
                Description: Loc.L("Settings.LowLatencyDescription"),
                Kind: PluginSettingKind.Boolean
            ),
            new(
                Key: TtsTextNormalizationSettingName,
                Label: Loc.L("Settings.TextNormalization"),
                Description: Loc.L("Settings.TextNormalizationDescription"),
                Kind: PluginSettingKind.Boolean
            ),
        ];

    public Task<string?> GetSettingValueAsync(string key, CancellationToken ct = default) =>
        Task.FromResult(
            key switch
            {
                ApiKeySecretName => ApiKey,
                SelectedModelSettingName => SelectedModelId,
                SelectedLlmModelSettingName => SelectedLlmModelId,
                LlmStreamingSettings.StreamResponsesSettingKey
                    => _streamResponses ? "true" : "false",
                SelectedVoiceSettingName => ListedVoiceId,
                CustomVoiceIdSettingName => CustomVoiceId,
                TtsLowLatencySettingName => TtsLowLatency ? "true" : "false",
                TtsTextNormalizationSettingName => TtsTextNormalization ? "true" : "false",
                _ => null,
            }
        );

    public async Task SetSettingValueAsync(string key, string? value, CancellationToken ct = default)
    {
        switch (key)
        {
            case ApiKeySecretName:
                await SetApiKeyAsync(value ?? string.Empty);
                break;
            case SelectedModelSettingName:
                if (!string.IsNullOrWhiteSpace(value))
                    SelectModel(value);
                break;
            case SelectedLlmModelSettingName:
                if (IsNewChoice(value, _savedLlmModelId, SelectedLlmModelId, SupportedModels.Select(model => model.Id)))
                    SelectLlmModel(value!);
                break;
            case LlmStreamingSettings.StreamResponsesSettingKey:
                SetStreamResponses(ParseBool(value));
                break;
            case SelectedVoiceSettingName:
                if (IsNewChoice(value, _savedVoiceId, ListedVoiceId, AvailableVoices.Select(voice => voice.Id)))
                    SelectVoice(value);
                break;
            case CustomVoiceIdSettingName:
                SetCustomVoiceId(value ?? string.Empty);
                break;
            case TtsLowLatencySettingName:
                SetTtsLowLatency(ParseBool(value));
                break;
            case TtsTextNormalizationSettingName:
                SetTtsTextNormalization(ParseBool(value));
                break;
        }
    }

    public async Task<PluginSettingsValidationResult?> ValidateAsync(CancellationToken ct = default)
    {
        string? apiKey;
        long generation;
        lock (_catalogLock)
        {
            apiKey = ApiKey;
            generation = _catalogGeneration;
        }

        if (string.IsNullOrWhiteSpace(apiKey))
            return new PluginSettingsValidationResult(false, Loc.L("Settings.EnterApiKey"));

        var check = await ValidateApiKeyAsync(apiKey, ct);
        if (check != ApiKeyCheck.Valid)
            return new PluginSettingsValidationResult(false, Loc.L(check switch
            {
                ApiKeyCheck.NoTeamAccess => "Settings.ApiKeyNoTeamAccess",
                ApiKeyCheck.Forbidden => "Settings.ApiKeyForbidden",
                ApiKeyCheck.Unavailable => "Settings.ApiKeyUnavailable",
                _ => "Settings.ApiKeyInvalid",
            }));

        lock (_catalogLock)
        {
            // This loads the same lists, and an older background result must not replace them. A key saved
            // since the check above keeps the refresh it started.
            if (generation == _catalogGeneration)
                _catalogRefresh.Cancel();
        }

        var models = await FetchLlmModelsAsync(apiKey, ct);
        var voices = await FetchVoicesAsync(apiKey, ct);
        var saved = TryCommitCatalogs(models, voices, apiKey, generation, ct);

        return new PluginSettingsValidationResult(
            true,
            saved && (models.Count > 0 || voices.Count > 0)
                ? Loc.L("Settings.ApiKeyValidFetched", models.Count, voices.Count)
                : Loc.L("Settings.ApiKeyValidSaved")
        );
    }

    private static bool ParseBool(string? value) =>
        string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
}

/// <summary>When a list was fetched, and a fingerprint of the key it was fetched with.</summary>
internal sealed record XaiCatalogFetch(string? Owner, DateTimeOffset FetchedAt);

internal sealed record XaiFetchedModel(string Id, string? OwnedBy);

internal sealed record XaiFetchedVoice(string VoiceId, string? Name, string? Language)
{
    public string DisplayName =>
        string.IsNullOrWhiteSpace(Name) ? VoiceId : Name.Trim();
}
