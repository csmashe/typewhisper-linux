// ReSharper disable MemberCanBePrivate.Global
// ReSharper disable UnusedMember.Global
// Plugin types are instantiated by the host via reflection and invoked through plugin interfaces
// and JSON settings binding; the analyzer cannot see those consumers, so these .Global inspections misfire.

using System.Net.Http.Headers;
using System.Text.Json;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Helpers;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.PluginSDK.WebSockets;
using TypeWhisper.Plugins.Shared.Catalog;

namespace TypeWhisper.Plugin.SmallestAi;

public sealed partial class SmallestAiPlugin
    : ITranscriptionEnginePlugin,
        ITranscriptionLanguageSelectionCapabilities,
        IPluginSettingsProvider,
        IPluginLocalizationAware
{
    private const string BaseUrl = "https://api.smallest.ai";
    private const string AutomaticLanguage = "auto";
    private const string PulseEndpoint = $"{BaseUrl}/waves/v1/pulse/get_text";
    private const string ApiKeySecretName = "api-key";
    private const string DefaultModelId = "pulse";

    private static readonly IReadOnlyList<PluginModelInfo> s_models =
    [
        new(DefaultModelId, "Pulse"),
    ];

    // Keep complete for every region: the host refuses any language missing here.
    // https://docs.smallest.ai/models/supported-languages
    private static readonly IReadOnlyList<string> s_languages =
    [
        "bg", "bn", "cs", "da", "de", "en", "es", "et", "fi", "fr", "gu", "hi",
        "hu", "it", "ja", "kn", "ko", "lt", "lv", "ml", "mr", "mt", "nl", "or",
        "pl", "pt", "ro", "ru", "sk", "sv", "ta", "te", "uk", "zh",
        "yue", // live text only
    ];

    // The realtime column of the same page, every region.
    private static readonly IReadOnlyList<string> s_liveLanguages =
    [
        "bn", "de", "en", "es", "fr", "gu", "hi", "it", "ja", "kn", "ko", "ml",
        "mr", "nl", "or", "pt", "ru", "ta", "te", "yue", "zh",
    ];

    private readonly HttpClient _httpClient;
    private readonly IWebSocketTransportFactory? _transportFactory;
    private readonly SemaphoreSlim _apiKeyWriteLock = new(1, 1);
    private readonly ModelCatalogAutoRefresh _voiceRefresh;
    private IPluginHostServices? _host;
    private string _selectedModelId = DefaultModelId;

    public SmallestAiPlugin()
        : this(CreateHttpClient(), refreshVoicesAutomatically: ModelCatalogAutoRefresh.AllowedInThisProcess)
    {
    }

    // Tests keep the background refresh off unless they opt in, so they never reach Smallest AI.
    internal SmallestAiPlugin(HttpClient httpClient, bool refreshVoicesAutomatically = false, TimeProvider? clock = null,
        IWebSocketTransportFactory? transportFactory = null)
    {
        _httpClient = httpClient;
        _transportFactory = transportFactory;
        _voiceRefresh = new ModelCatalogAutoRefresh(refreshVoicesAutomatically, clock);
    }

    // ITypeWhisperPlugin

    public string PluginId => "com.typewhisper.smallest-ai";
    public string PluginName => "Smallest AI";
    public string PluginVersion => PluginBuildInfo.Version;

    public async Task ActivateAsync(IPluginHostServices host)
    {
        _host = host;
        ApiKey = NormalizeApiKey(await host.LoadSecretAsync(ApiKeySecretName));
        _selectedModelId = DefaultModelId;
        RestoreSpeechSettings(host);
        host.Log(PluginLogLevel.Info, $"Activated (configured={IsConfigured})");

        await _apiKeyWriteLock.WaitAsync();
        try
        {
            StartVoiceRefreshIfStale();
        }
        finally
        {
            _apiKeyWriteLock.Release();
        }

        // The app often runs for days without activating plugins again.
        _voiceRefresh.StartRechecks(RecheckVoices);
    }

    public async Task DeactivateAsync()
    {
        // Under the lock, so an hourly check on a timer thread either started its refresh before this
        // cancels it, or finds the plugin deactivated.
        await _apiKeyWriteLock.WaitAsync();
        try
        {
            _voiceRefresh.StopRechecks();
            _voiceRefresh.Cancel();
            _host = null;
        }
        finally
        {
            _apiKeyWriteLock.Release();
        }
    }

    // ITranscriptionEnginePlugin

    public string ProviderId => "smallest-ai";
    public string ProviderDisplayName => "Smallest AI";
    public bool IsConfigured => !string.IsNullOrEmpty(ApiKey);
    public IReadOnlyList<PluginModelInfo> TranscriptionModels => s_models;
    // ReSharper disable once ReturnTypeCanBeNotNullable -- matches the interface contract, which declares this member nullable.
    public string? SelectedModelId => _selectedModelId;
    public bool SupportsTranslation => false;
    public bool SupportsStreaming => true;
    public LanguageSelectionSupport AutomaticDetectionSupport => LanguageSelectionSupport.Supported;
    public LanguageSelectionSupport ExplicitSelectionSupport => LanguageSelectionSupport.Supported;
    public IReadOnlyList<string> SupportedLanguages => s_languages;

    public void SelectModel(string modelId)
    {
        if (s_models.All(model => !string.Equals(model.Id, modelId, StringComparison.Ordinal)))
            throw new ArgumentException($"Unknown model: {modelId}");
        _selectedModelId = modelId;
    }

    public async Task<PluginTranscriptionResult> TranscribeAsync(
        byte[] wavAudio,
        string? language,
        bool translate,
        string? prompt,
        CancellationToken ct)
    {
        if (translate)
            throw new InvalidOperationException("Smallest AI Pulse does not support translation.");

        if (!IsConfigured)
            throw new PluginRequestException(Loc.L("Settings.NotConfiguredApiKeyRequired"), PluginRequestFailureKind.Configuration);

        using var request = new HttpRequestMessage(HttpMethod.Post, BuildPulseUri(language, includeWordTimestamps: true));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
        request.Content = CreateWavContent(wavAudio);

        using var response = await OpenAiApiHelper.SendWithErrorHandlingAsync(
            _httpClient, request, HttpCompletionOption.ResponseContentRead, ct,
            (errorResponse, errorBody) => $"Smallest AI Pulse API error {(int)errorResponse.StatusCode}: {ExtractApiError(errorBody)}");
        var json = await response.Content.ReadAsStringAsync(ct);

        return ParseTranscriptionResponse(json, NormalizeLanguage(language));
    }

    public async Task<IStreamingSession> StartStreamingAsync(string? language, CancellationToken ct)
    {
        if (!IsConfigured)
            throw new PluginRequestException(Loc.L("Settings.NotConfiguredApiKeyRequired"), PluginRequestFailureKind.Configuration);

        var liveLanguage = NormalizeLanguage(language);
        // The host transcribes the recording instead when a session cannot start.
        if (liveLanguage is not null && !s_liveLanguages.Contains(liveLanguage, StringComparer.OrdinalIgnoreCase))
            throw new NotSupportedException("Real-time dictation does not support this language.");

        return await SmallestAiStreamingSession.ConnectAsync(ApiKey!, liveLanguage, ct, _transportFactory);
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

    internal async Task SetApiKeyAsync(string apiKey)
    {
        var normalized = NormalizeApiKey(apiKey);
        IPluginHostServices? hostToNotify = null;

        await _apiKeyWriteLock.WaitAsync();
        try
        {
            var wasConfigured = IsConfigured;
            var changed = !string.Equals(ApiKey, normalized, StringComparison.Ordinal);

            // Persist first: a failed write must not leave a key in memory that won't survive restart.
            if (_host is not null)
            {
                if (normalized is null)
                    await _host.DeleteSecretAsync(ApiKeySecretName);
                else
                    await _host.StoreSecretAsync(ApiKeySecretName, normalized);
            }

            ApiKey = normalized;
            if (changed)
            {
                // The voice lists are public and the same for every account, so a key change keeps them.
                _voiceRefresh.Cancel();
                StartVoiceRefreshIfStale();
            }

            if (wasConfigured != IsConfigured)
                hostToNotify = _host;
        }
        finally
        {
            _apiKeyWriteLock.Release();
        }

        hostToNotify?.NotifyCapabilitiesChanged();
    }

    internal async Task<bool> ValidateApiKeyAsync(string apiKey, CancellationToken ct = default)
    {
        var normalized = NormalizeApiKey(apiKey);
        if (normalized is null)
            return false;

        using var request = new HttpRequestMessage(HttpMethod.Post, PulseEndpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", normalized);
        request.Content = CreateWavContent([0]);

        try
        {
            using var response = await _httpClient.SendAsync(request, ct);
            if (response.IsSuccessStatusCode)
                return true;

            var statusCode = (int)response.StatusCode;
            return statusCode is 400 or 415 or 422;
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
        catch (HttpRequestException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    internal static PluginTranscriptionResult ParseTranscriptionResponse(string json, string? fallbackLanguage)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (IsApiError(root))
            throw new InvalidOperationException(ExtractApiError(root));

        var text = GetString(root, "transcription")?.Trim()
            ?? GetString(root, "text")?.Trim()
            ?? "";
        var language = GetString(root, "language")
            ?? GetString(root, "detected_language")
            ?? GetFirstString(root, "languages")
            ?? fallbackLanguage;

        var duration = TryGetDouble(root, "duration", out var durationValue) ? durationValue : 0;
        var segments = ParseUtteranceSegments(root, ref duration);
        if (segments.Count == 0)
            segments = ParseWordSegments(root, ref duration);

        return new PluginTranscriptionResult(text, language, duration, NoSpeechProbability: null)
        {
            Segments = segments,
        };
    }

    private static List<PluginTranscriptionSegment> ParseUtteranceSegments(JsonElement root, ref double duration)
    {
        var segments = new List<PluginTranscriptionSegment>();
        if (!root.TryGetProperty("utterances", out var utterances)
            || utterances.ValueKind != JsonValueKind.Array)
        {
            return segments;
        }

        foreach (var utterance in utterances.EnumerateArray())
        {
            var text = GetString(utterance, "text")?.Trim();
            if (string.IsNullOrWhiteSpace(text)
                || !TryGetDouble(utterance, "start", out var start)
                || !TryGetDouble(utterance, "end", out var end))
            {
                continue;
            }

            segments.Add(new PluginTranscriptionSegment(text, start, end));
            duration = Math.Max(duration, end);
        }

        return segments;
    }

    private static List<PluginTranscriptionSegment> ParseWordSegments(JsonElement root, ref double duration)
    {
        var segments = new List<PluginTranscriptionSegment>();
        if (!root.TryGetProperty("words", out var words)
            || words.ValueKind != JsonValueKind.Array)
        {
            return segments;
        }

        foreach (var word in words.EnumerateArray())
        {
            var text = (GetString(word, "word") ?? GetString(word, "text"))?.Trim();
            if (string.IsNullOrWhiteSpace(text)
                || !TryGetDouble(word, "start", out var start)
                || !TryGetDouble(word, "end", out var end))
            {
                continue;
            }

            segments.Add(new PluginTranscriptionSegment(text, start, end));
            duration = Math.Max(duration, end);
        }

        return segments;
    }

    private static Uri BuildPulseUri(string? language, bool includeWordTimestamps)
    {
        var query = new List<string>();
        // An omitted language means the provider's "multi" aggregator, which many regions reject.
        var normalizedLanguage = NormalizeLanguage(language) ?? AutomaticLanguage;
        query.Add($"language={Uri.EscapeDataString(normalizedLanguage)}");

        if (includeWordTimestamps)
            query.Add("word_timestamps=true");

        var suffix = query.Count == 0 ? "" : "?" + string.Join("&", query);
        return new Uri(PulseEndpoint + suffix);
    }

    private static ByteArrayContent CreateWavContent(byte[] wavAudio)
    {
        var content = new ByteArrayContent(wavAudio);
        content.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        return content;
    }

    private static string? NormalizeApiKey(string? apiKey) =>
        string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim();

    internal static string? NormalizeLanguage(string? language) =>
        string.IsNullOrWhiteSpace(language) ? null : language.Trim();

    private static bool IsApiError(JsonElement root)
    {
        if (GetString(root, "status") is { } status
            && status.Equals("error", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // ReSharper disable once ConvertIfStatementToReturnStatement -- subjective style; kept as an explicit if.
        if (root.TryGetProperty("error", out var error)
            && error.ValueKind is JsonValueKind.Object or JsonValueKind.String)
        {
            return true;
        }

        return false;
    }

    private static string ExtractApiError(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return ExtractApiError(doc.RootElement);
        }
        catch (JsonException)
        {
            return string.IsNullOrWhiteSpace(json) ? "Unknown error" : json;
        }
    }

    internal static string ExtractApiError(JsonElement root)
    {
        // ReSharper disable once InvertIf -- subjective nesting-style suggestion; kept as-is.
        if (root.TryGetProperty("error", out var error))
        {
            // ReSharper disable once ConvertIfStatementToSwitchStatement -- subjective control-flow style; the if-chain reads fine here.
            if (error.ValueKind == JsonValueKind.String)
                return error.GetString() ?? "Unknown error";

            // ReSharper disable once InvertIf -- subjective nesting-style suggestion; kept as-is.
            if (error.ValueKind == JsonValueKind.Object)
            {
                if (GetString(error, "message") is { } objectMessage)
                    return objectMessage;
                if (GetString(error, "detail") is { } detail)
                    return detail;
            }
        }

        return GetString(root, "message")
            ?? GetString(root, "detail")
            ?? "Unknown error";
    }

    private static string? GetString(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var property)
        && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private static string? GetFirstString(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var property)
            || property.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        return property.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString())
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
    }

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

    private static HttpClient CreateHttpClient() => new() { Timeout = TimeSpan.FromSeconds(120) };

    public void Dispose()
    {
        _voiceRefresh.Dispose();
        _httpClient.Dispose();
        _apiKeyWriteLock.Dispose();
    }

    // IPluginSettingsProvider

    public IReadOnlyList<PluginSettingDefinition> GetSettingDefinitions() =>
        [
            new(
                ApiKeySecretName,
                Loc.L("Settings.ApiKey"),
                true,
                Description: Loc.L("Settings.ApiKeyDescription")
            ),
            SpeechSpeedSettingDefinition(),
        ];

    public Task<string?> GetSettingValueAsync(string key, CancellationToken ct = default) =>
        Task.FromResult(
            key switch
            {
                ApiKeySecretName => ApiKey,
                SpeechSpeedSettingName => FormatSpeed(SpeechSpeed),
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
            case ApiKeySecretName:
                await SetApiKeyAsync(value ?? string.Empty);
                break;
            case SpeechSpeedSettingName:
                SetSpeechSpeed(value);
                break;
        }
    }

    public async Task<PluginSettingsValidationResult?> ValidateAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            return new PluginSettingsValidationResult(false, Loc.L("Settings.EnterApiKey"));

        var valid = await ValidateApiKeyAsync(ApiKey, ct);
        if (!valid)
            return new PluginSettingsValidationResult(false, Loc.L("Settings.ApiKeyInvalid"));

        // A disabled plugin has no host to cache voices in; they load once it is enabled.
        if (_host is null)
            return new PluginSettingsValidationResult(true, Loc.L("Settings.ApiKeyValid"));

        // A valid key with a failed catalog refresh is still a valid key; the cached voices stay.
        var refresh = await RefreshVoicesAsync(ct);
        return new PluginSettingsValidationResult(
            true,
            refresh.IsSuccess
                ? Loc.L("Settings.ApiKeyValidVoices", Voices.Length)
                : Loc.L("Settings.ApiKeyValidVoicesKept", refresh.Message)
        );
    }
}
