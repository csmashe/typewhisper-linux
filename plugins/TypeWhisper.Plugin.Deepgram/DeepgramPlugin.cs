// ReSharper disable MemberCanBePrivate.Global
// ReSharper disable UnusedMember.Global
// ReSharper disable UnusedType.Global
// Plugin types are instantiated by the host via reflection and invoked through plugin interfaces
// and JSON settings binding; the analyzer cannot see those consumers, so these .Global inspections misfire.

using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using TypeWhisper.Plugins.Shared.Net;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Helpers;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Plugin.Deepgram;

public sealed class DeepgramPlugin
    : ITranscriptionEnginePlugin,
        ITranscriptionLanguageSelectionCapabilities,
        IPluginSettingsProvider,
        IPluginLocalizationAware
{
    private const string BaseUrl = "https://api.deepgram.com";

    private readonly HttpClient _httpClient;
    private IPluginHostServices? _host;

    // https://developers.deepgram.com/docs/models-languages-overview (checked 2026-09-10)
    private static readonly IReadOnlyList<string> s_nova2Languages = Array.AsReadOnly(
        "multi bg ca zh zh-CN zh-Hans zh-TW zh-Hant zh-HK cs da da-DK nl en en-US en-AU en-GB en-NZ en-IN et fi nl-BE fr fr-CA de de-CH el hi hu id it ja ko ko-KR lv lt ms no pl pt pt-BR pt-PT ro ru sk es es-419 sv sv-SE th th-TH tr uk vi".Split(' ')
    );

    private static readonly IReadOnlyList<string> s_nova3Languages = Array.AsReadOnly(
        "multi af af-ZA ar ar-AE ar-SA ar-QA ar-KW ar-SY ar-LB ar-PS ar-JO ar-EG ar-SD ar-TD ar-MA ar-DZ ar-TN ar-IQ ar-IR hy as as-IN be bn bs bg ca zh-HK zh zh-CN zh-Hans zh-TW zh-Hant hr cs cs-CZ da da-DK nl en en-US en-AU en-GB en-IN en-NZ et fi nl-BE fr fr-CA ka ka-GE de de-CH el gu gu-IN he hi hu id it ja kn kk kk-KZ ko ko-KR lv lt mk ms mr mn ne no ps ps-AF fa pl pt pt-BR pt-PT pa pa-IN ro ru sr sk sl es es-419 sv sv-SE tl ta te th th-TH tr tr-TR uk ur vi".Split(' ')
    );

    private static readonly IReadOnlyList<PluginModelInfo> s_models =
    [
        new("nova-3", "Nova-3")
        {
            LanguageCount = s_nova3Languages.Count(code => code != "multi" && !code.Contains('-')),
        },
        new("nova-2", "Nova-2")
        {
            LanguageCount = s_nova2Languages.Count(code => code != "multi" && !code.Contains('-')),
        },
    ];

    public DeepgramPlugin() : this(NoRedirectHttp.CreateClient(TimeSpan.FromSeconds(100))) { }

    internal DeepgramPlugin(HttpClient httpClient) => _httpClient = httpClient;

    public string PluginId => "com.typewhisper.deepgram";
    public string PluginName => "Deepgram";
    public string PluginVersion => PluginBuildInfo.Version;

    public async Task ActivateAsync(IPluginHostServices host)
    {
        _host = host;
        ApiKey = await host.LoadSecretAsync("api-key");
        SelectedModelId = host.GetSetting<string>("selectedModel") ?? s_models[0].Id;
        host.Log(PluginLogLevel.Info, $"Activated (configured={IsConfigured})");
    }

    public Task DeactivateAsync()
    {
        _host = null;
        return Task.CompletedTask;
    }

    public string ProviderId => "deepgram";
    public string ProviderDisplayName => "Deepgram";
    public bool IsConfigured => !string.IsNullOrEmpty(ApiKey);

    public IReadOnlyList<PluginModelInfo> TranscriptionModels => s_models;
    public IReadOnlyList<string> SupportedLanguages =>
        SelectedModelId == "nova-2" ? s_nova2Languages : s_nova3Languages;

    public string? SelectedModelId { get; private set; }

    public bool SupportsTranslation => false;
    public bool SupportsStreaming => true;
    // Every Deepgram model accepts an unspecified language: batch sends
    // detect_language=true and streaming sends language=multi on Nova-3 and
    // defers to the endpoint default otherwise.
    public LanguageSelectionSupport AutomaticDetectionSupport => LanguageSelectionSupport.Supported;
    public LanguageSelectionSupport ExplicitSelectionSupport => LanguageSelectionSupport.Supported;

    public async Task<IStreamingSession> StartStreamingAsync(string? language, CancellationToken ct)
    {
        if (!IsConfigured || SelectedModelId is null)
            throw new PluginRequestException(
                "Plugin not configured. API key and model required.", PluginRequestFailureKind.Configuration
            );
        return await DeepgramStreamingSession.ConnectAsync(
            ApiKey!,
            SelectedModelId,
            language,
            ct
        );
    }

    public void SelectModel(string modelId)
    {
        if (s_models.All(m => m.Id != modelId))
            throw new ArgumentException($"Unknown model: {modelId}");
        if (string.Equals(modelId, SelectedModelId, StringComparison.Ordinal))
            return;
        SelectedModelId = modelId;
        _host?.SetSetting("selectedModel", modelId);
        _host?.NotifyCapabilitiesChanged();
    }

    public async Task<PluginTranscriptionResult> TranscribeAsync(
        byte[] wavAudio,
        string? language,
        bool translate,
        string? prompt,
        CancellationToken ct
    )
    {
        if (!IsConfigured || SelectedModelId is null)
            throw new PluginRequestException(
                "Plugin not configured. API key and model required.", PluginRequestFailureKind.Configuration
            );

        var langParam =
            string.IsNullOrEmpty(language)
                ? "&detect_language=true"
                : $"&language={Uri.EscapeDataString(language)}";
        var url =
            $"{BaseUrl}/v1/listen?model={Uri.EscapeDataString(SelectedModelId)}&smart_format=true&punctuate=true{langParam}";

        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Token", ApiKey);
        request.Content = new ByteArrayContent(wavAudio);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");

        using var response = await OpenAiApiHelper.SendWithErrorHandlingAsync(
            _httpClient, request, HttpCompletionOption.ResponseContentRead, ct,
            (errorResponse, errorBody) => ErrorMessage(errorResponse.StatusCode, errorBody));
        var json = await response.Content.ReadAsStringAsync(ct);

        try
        {
            return ParseResponse(json);
        }
        // What JsonElement throws for a missing, mistyped or unreadable value.
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException
            or IndexOutOfRangeException or FormatException)
        {
            throw ProviderAnswer.Invalid("Deepgram");
        }
    }

    private static PluginTranscriptionResult ParseResponse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var transcript =
            root.GetProperty("results")
                .GetProperty("channels")[0]
                .GetProperty("alternatives")[0]
                .GetProperty("transcript")
                .GetString()
            ?? throw ProviderAnswer.Invalid("Deepgram");

        var duration = root.GetProperty("metadata").GetProperty("duration").GetDouble();

        string? detectedLanguage = null;
        if (
            root.GetProperty("results")
                .GetProperty("channels")[0]
                .TryGetProperty("detected_language", out var langEl)
        )
            detectedLanguage = langEl.GetString();

        return new PluginTranscriptionResult(
            transcript,
            detectedLanguage,
            duration,
            NoSpeechProbability: null
        );
    }

    // Passes on Deepgram's own sentence, never the raw body.
    private string ErrorMessage(HttpStatusCode status, string body)
    {
        // Deepgram also answers 401 when a working key lacks a permission.
        var code = ProviderAnswer.Sentence(body, static root => ProviderAnswer.Text(root, "err_code"));
        if (status == HttpStatusCode.Unauthorized && code != "INSUFFICIENT_PERMISSIONS")
            return Loc.L("Errors.ApiKeyRejected");
        if (status == HttpStatusCode.PaymentRequired)
            return Loc.L("Errors.NoCredit");

        var sentence = ProviderAnswer.Sentence(
            body,
            static root => ProviderAnswer.Text(root, "err_msg") is { } text && !string.IsNullOrWhiteSpace(text)
                ? text
                : ProviderAnswer.Text(root, "message"));
        return $"Deepgram error {(int)status}: {sentence}".TrimEnd(' ', ':');
    }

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
        ApiKey = string.IsNullOrWhiteSpace(apiKey) ? null : apiKey;
        if (_host is not null)
        {
            if (string.IsNullOrWhiteSpace(apiKey))
                await _host.DeleteSecretAsync("api-key");
            else
                await _host.StoreSecretAsync("api-key", apiKey);

            _host.NotifyCapabilitiesChanged();
        }
    }

    internal async Task<bool?> ValidateApiKeyAsync(string apiKey, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{BaseUrl}/v1/projects");
        request.Headers.Authorization = new AuthenticationHeaderValue("Token", apiKey);
        return await ApiKeyValidation.CheckAsync(_httpClient, request, ct);
    }

    public void Dispose()
    {
        _httpClient.Dispose();
    }

    public IReadOnlyList<PluginSettingDefinition> GetSettingDefinitions() =>
        [
            new(
                "api-key",
                Loc.L("Settings.ApiKey"),
                true,
                "dg...",
                Loc.L("Settings.ApiKeyDescription")
            ),
            new(
                "selectedModel",
                Loc.L("Settings.TranscriptionModel"),
                Description: Loc.L("Settings.ModelDescription"),
                Options: s_models.Select(m => new PluginSettingOption(m.Id, m.DisplayName)).ToList()
            ),
        ];

    public Task<string?> GetSettingValueAsync(string key, CancellationToken ct = default) =>
        Task.FromResult(
            key switch
            {
                "api-key" => ApiKey,
                "selectedModel" => SelectedModelId,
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
            case "api-key":
                await SetApiKeyAsync(value ?? string.Empty);
                break;
            case "selectedModel":
                if (!string.IsNullOrWhiteSpace(value))
                    SelectModel(value);
                break;
        }
    }

    public async Task<PluginSettingsValidationResult?> ValidateAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            return new PluginSettingsValidationResult(false, Loc.L("Settings.EnterApiKey"));

        var valid = await ValidateApiKeyAsync(ApiKey, ct);
        return valid == true
            ? new PluginSettingsValidationResult(true, Loc.L("Settings.ApiKeyValid"))
            : ApiKeyValidation.Failure(Loc, valid);
    }
}
