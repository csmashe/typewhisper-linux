// ReSharper disable MemberCanBePrivate.Global
// Plugin types are instantiated by the host via reflection and invoked through plugin interfaces
// and JSON settings binding; the analyzer cannot see those consumers, so these .Global inspections misfire.

using System.Buffers.Binary;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using TypeWhisper.Plugins.Shared.Net;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Plugin.MicrosoftAi;

internal enum MicrosoftAiTranscriptStyle
{
    Clean,
    Verbatim,
}

public sealed class MicrosoftAiPlugin : ITranscriptionEnginePlugin,
    IPluginSettingsProvider, IPluginLocalizationAware,
    ITranscriptionLanguageSelectionCapabilities
{
    internal const string ApiVersion = "2025-10-15";
    internal const int MaximumAudioBytes = 250_000_000;
    internal const double MaximumAudioDurationSeconds = 2 * 60 * 60;

    private const string ApiKeySecretName = "api-key";
    private const string EndpointSettingName = "endpoint";
    private const string BackupApiKeySecretName = "backup-api-key";
    private const string BackupEndpointSettingName = "backupEndpoint";
    private const string SelectedModelSettingName = "selectedModel";
    private const string TranscriptStyleSettingName = "transcriptStyle";
    private const string SpeakerDiarizationSettingName = "speakerDiarizationEnabled";

    private static readonly IReadOnlyList<string> s_allowedHostSuffixes =
    [
        ".cognitiveservices.azure.com",
        ".api.cognitive.microsoft.com",
        ".services.ai.azure.com",
        ".openai.azure.com",
        ".cognitiveservices.azure.us",
        ".api.cognitive.microsoft.us",
        ".services.ai.azure.us",
        ".openai.azure.us",
        ".cognitiveservices.azure.cn",
        ".api.cognitive.azure.cn",
        ".services.ai.azure.cn",
        ".openai.azure.cn",
    ];
    private static readonly IReadOnlyList<string> s_regionalHostSuffixes =
    [
        ".api.cognitive.microsoft.com",
        ".api.cognitive.microsoft.us",
        ".api.cognitive.azure.cn",
    ];
    // Azure's LLM speech region table for MAI Transcribe 2.5 and 2 (3 December 2026).
    private static readonly IReadOnlyList<string> s_supportedMaiRegions =
    [
        "centralindia", "centralus", "eastus", "northeurope", "southeastasia", "swedencentral",
        "westeurope", "westus", "westus2",
    ];
    private readonly HttpClient _httpClient;
    private readonly Lock _connectionLock = new();
    private IPluginHostServices? _host;
    private string? _apiKey;
    private string _endpointValue = "";
    private string? _backupApiKey;
    private string _backupEndpointValue = "";
    private string _selectedModelId = MicrosoftAiModels.Default.Id;
    private bool _speakerDiarizationEnabled;

    public MicrosoftAiPlugin()
        : this(NoRedirectHttp.CreateClient(TimeSpan.FromSeconds(180)))
    {
    }

    internal MicrosoftAiPlugin(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public string PluginId => "com.typewhisper.microsoft-ai";

    public string PluginName => "Microsoft AI";

    public string PluginVersion => PluginBuildInfo.Version;

    public async Task ActivateAsync(IPluginHostServices host)
    {
        _host = host;
        _apiKey = NormalizeSecret(await host.LoadSecretAsync(ApiKeySecretName));
        _endpointValue = NormalizePersistedEndpoint(host.GetSetting<string>(EndpointSettingName));
        _backupApiKey = NormalizeSecret(await host.LoadSecretAsync(BackupApiKeySecretName));
        _backupEndpointValue = NormalizePersistedEndpoint(host.GetSetting<string>(BackupEndpointSettingName));

        // A retired model such as MAI-Transcribe-1.5 moves to the default.
        var storedModel = host.GetSetting<string>(SelectedModelSettingName)?.Trim();
        _selectedModelId = (MicrosoftAiModels.Find(storedModel) ?? MicrosoftAiModels.Default).Id;
        if (!string.Equals(storedModel, _selectedModelId, StringComparison.Ordinal))
            host.SetSetting(SelectedModelSettingName, _selectedModelId);

        TranscriptStyle = string.Equals(
            host.GetSetting<string>(TranscriptStyleSettingName),
            "verbatim",
            StringComparison.OrdinalIgnoreCase)
            ? MicrosoftAiTranscriptStyle.Verbatim
            : MicrosoftAiTranscriptStyle.Clean;
        _speakerDiarizationEnabled =
            host.GetSetting<bool?>(SpeakerDiarizationSettingName) ?? false;

        host.Log(PluginLogLevel.Info, $"Activated (configured={IsConfigured})");
    }

    public Task DeactivateAsync()
    {
        _host = null;
        return Task.CompletedTask;
    }

    public string ProviderId => "microsoft-ai";

    public string ProviderDisplayName => "Microsoft AI (MAI Transcribe)";

    public bool IsConfigured => _apiKey is not null && Endpoint is not null;

    public IReadOnlyList<PluginModelInfo> TranscriptionModels { get; } =
    [
        .. MicrosoftAiModels.All.Select(model => new PluginModelInfo(model.Id, model.DisplayName)
        {
            IsRecommended = model == MicrosoftAiModels.Default,
            LanguageCount = model.Languages.Count,
        }),
    ];

    // ReSharper disable once ReturnTypeCanBeNotNullable -- matches the interface contract
    public string? SelectedModelId => _selectedModelId;

    public bool SupportsTranslation => false;
    // Speaker numbers restart in every request, so joined chunks would mix up the speakers.
    public bool SupportsHostSplitting => !_speakerDiarizationEnabled;

    public bool SupportsStreaming => false;

    // Of several hints, one the model transcribes is sent as the language; otherwise MAI detects it.
    public bool SupportsLanguageHints => true;

    public bool SupportsStructuredDictionaryTerms => true;

    public DictionaryTermsBudget DictionaryTermsBudget => Model.Budget;

    public LanguageSelectionSupport AutomaticDetectionSupport => LanguageSelectionSupport.Supported;
    public LanguageSelectionSupport ExplicitSelectionSupport => LanguageSelectionSupport.Supported;

    public IReadOnlyList<string> SupportedLanguages => Model.Languages;

    public void SelectModel(string modelId)
    {
        var selected = MicrosoftAiModels.Find(modelId)?.Id
            ?? throw new ArgumentException($"Unknown Microsoft AI transcription model: {modelId}", nameof(modelId));

        if (string.Equals(_selectedModelId, selected, StringComparison.Ordinal))
            return;

        _selectedModelId = selected;
        _host?.SetSetting(SelectedModelSettingName, selected);
        _host?.NotifyCapabilitiesChanged();
    }

    public Task<PluginTranscriptionResult> TranscribeAsync(
        byte[] wavAudio,
        string? language,
        bool translate,
        string? prompt,
        CancellationToken ct)
    {
        var model = Model;
        var code = MicrosoftAiModels.LanguageCode(language, model);
        if (code is null && NormalizeLanguage(language) is { } requested)
        {
            _host?.Log(PluginLogLevel.Trace,
                $"Language '{requested}' is not supported by {model.Id}; using automatic detection.");
        }
        return TranscribeCoreAsync(wavAudio, model, code, translate, prompt, ct);
    }

    public Task<PluginTranscriptionResult> TranscribeWithLanguageHintsAsync(
        byte[] wavAudio,
        IReadOnlyList<string> languageHints,
        bool translate,
        string? prompt,
        CancellationToken ct)
    {
        // The host sends a lone hint here only under automatic detection, where locales would force it.
        var model = Model;
        var code = languageHints.Count > 1 ? MicrosoftAiModels.LanguageCode(languageHints, model) : null;
        return TranscribeCoreAsync(wavAudio, model, code, translate, prompt, ct);
    }

    internal IPluginLocalization? Loc => _host?.Localization ?? _injectedLocalization;

    private IPluginLocalization? _injectedLocalization;

    public void SetLocalization(IPluginLocalization localization) =>
        _injectedLocalization = localization;

    public IReadOnlyList<PluginSettingDefinition> GetSettingDefinitions() =>
    [
        new(ApiKeySecretName, Loc.L("Settings.ApiKey"), IsSecret: true,
            Description: Loc.L("Settings.ApiKeyHint"), Kind: PluginSettingKind.Secret),
        new(EndpointSettingName, Loc.L("Settings.Endpoint"),
            Placeholder: Loc.L("Settings.EndpointPlaceholder"),
            Description: Loc.L("Settings.EndpointHint"), Kind: PluginSettingKind.Text),
        new(SelectedModelSettingName, Loc.L("Settings.Model"),
            Description: Loc.L("Settings.ModelHint"),
            Options: TranscriptionModels.Select(model => new PluginSettingOption(model.Id, model.DisplayName)).ToList(),
            Kind: PluginSettingKind.Dropdown),
        new(TranscriptStyleSettingName, Loc.L("Settings.TranscriptStyle"),
            Description: Loc.L("Settings.StyleHint"),
            Options: [new PluginSettingOption("clean", Loc.L("Settings.StyleClean")), new PluginSettingOption("verbatim", Loc.L("Settings.StyleVerbatim"))],
            Kind: PluginSettingKind.Dropdown),
        new(SpeakerDiarizationSettingName, Loc.L("Settings.SpeakerDiarization"),
            Description: Loc.L("Settings.DiarizationHint"), Kind: PluginSettingKind.Boolean),
        // The host saves fields in this order; the key must precede the endpoint whose emptying deletes it.
        new(BackupApiKeySecretName, Loc.L("Settings.BackupApiKey"), IsSecret: true,
            Description: Loc.L("Settings.BackupApiKeyHint"), Kind: PluginSettingKind.Secret),
        new(BackupEndpointSettingName, Loc.L("Settings.BackupEndpoint"),
            Placeholder: Loc.L("Settings.BackupEndpointPlaceholder"),
            Description: Loc.L("Settings.BackupEndpointHint"), Kind: PluginSettingKind.Text),
    ];

    public Task<string?> GetSettingValueAsync(string key, CancellationToken ct = default) =>
        Task.FromResult(key switch
        {
            ApiKeySecretName => _apiKey,
            EndpointSettingName => _endpointValue,
            BackupApiKeySecretName => _backupApiKey,
            BackupEndpointSettingName => _backupEndpointValue,
            SelectedModelSettingName => _selectedModelId,
            TranscriptStyleSettingName => TranscriptStyle == MicrosoftAiTranscriptStyle.Verbatim ? "verbatim" : "clean",
            SpeakerDiarizationSettingName => _speakerDiarizationEnabled ? "true" : "false",
            _ => null,
        });

    public async Task SetSettingValueAsync(string key, string? value, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        switch (key)
        {
            case ApiKeySecretName:
                await SetApiKeyAsync(value ?? "");
                break;
            case EndpointSettingName:
                SetEndpoint(value ?? "");
                break;
            case BackupApiKeySecretName:
                await SetBackupApiKeyAsync(value ?? "");
                break;
            case BackupEndpointSettingName:
                await SetBackupEndpointAsync(value ?? "");
                break;
            case SelectedModelSettingName:
                if (MicrosoftAiModels.Find(value) is not null)
                    SelectModel(value!);
                break;
            case TranscriptStyleSettingName:
                SetTranscriptStyle(string.Equals(value, "verbatim", StringComparison.OrdinalIgnoreCase)
                    ? MicrosoftAiTranscriptStyle.Verbatim : MicrosoftAiTranscriptStyle.Clean);
                break;
            case SpeakerDiarizationSettingName:
                SetSpeakerDiarizationEnabled(bool.TryParse(value, out var enabled) && enabled);
                break;
        }
    }

    // Sends half a second of silence to each endpoint with the selected model, which checks the
    // key, the region and the model (and bills that half second).
    public async Task<PluginSettingsValidationResult?> ValidateAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        string endpointValue;
        string? apiKey;
        string backupEndpointValue;
        string? backupApiKey;
        lock (_connectionLock)
        {
            endpointValue = _endpointValue;
            apiKey = _apiKey;
            backupEndpointValue = _backupEndpointValue;
            backupApiKey = _backupApiKey;
        }

        if (string.IsNullOrWhiteSpace(endpointValue) && apiKey is null
            && string.IsNullOrWhiteSpace(backupEndpointValue))
        {
            return new PluginSettingsValidationResult(true, Loc.L("Settings.Removed"));
        }
        var endpoint = NormalizeEndpoint(endpointValue);
        if (endpoint is null)
            return new PluginSettingsValidationResult(false, Loc.L("Settings.InvalidEndpoint"));
        if (apiKey is null)
            return new PluginSettingsValidationResult(false, Loc.L("Settings.ApiKeyRequired"));
        if (GetUnsupportedMaiRegion(endpoint) is { } region)
            return new PluginSettingsValidationResult(false, RegionUnsupportedMessage(region));

        List<Connection> connections = [new(endpoint, apiKey)];
        if (!string.IsNullOrWhiteSpace(backupEndpointValue))
        {
            var backup = NormalizeEndpoint(backupEndpointValue);
            if (backup is null)
                return new PluginSettingsValidationResult(false, Loc.L("Settings.InvalidBackupEndpoint"));
            if (backupApiKey is null)
                return new PluginSettingsValidationResult(false, Loc.L("Settings.BackupApiKeyRequired"));
            if (GetUnsupportedMaiRegion(backup) is { } backupRegion)
            {
                return new PluginSettingsValidationResult(false,
                    Loc.L("Settings.BackupCheckFailed", RegionUnsupportedMessage(backupRegion)));
            }
            connections.Add(new Connection(backup, backupApiKey));
        }

        var model = Model;
        var definitionJson = BuildDefinitionJson(model.Id, null, [], MicrosoftAiTranscriptStyle.Clean, false);
        for (var index = 0; index < connections.Count; index++)
        {
            try
            {
                await SendAsync(connections[index], definitionJson, Silence, ct);
            }
            catch (PluginRequestException ex) when (!ct.IsCancellationRequested)
            {
                return new PluginSettingsValidationResult(false,
                    index == 0 ? ex.Message : Loc.L("Settings.BackupCheckFailed", ex.Message));
            }
        }
        return new PluginSettingsValidationResult(true, Loc.L(
            connections.Count > 1 ? "Settings.BothConnectionsVerified" : "Settings.ConnectionVerified",
            model.DisplayName));
    }

    internal MicrosoftAiTranscriptStyle TranscriptStyle { get; private set; } = MicrosoftAiTranscriptStyle.Clean;

    internal MicrosoftAiModel Model => MicrosoftAiModels.Find(_selectedModelId) ?? MicrosoftAiModels.Default;

    internal void SetEndpoint(string value)
    {
        var normalized = NormalizeEndpoint(value)?.AbsoluteUri.TrimEnd('/') ?? value.Trim();
        lock (_connectionLock)
        {
            if (string.Equals(_endpointValue, normalized, StringComparison.Ordinal))
                return;

            var wasConfigured = IsConfigured;
            _endpointValue = normalized;
            _host?.SetSetting(EndpointSettingName, normalized);
            if (_host is not null && wasConfigured != IsConfigured)
                _host.NotifyCapabilitiesChanged();
        }
    }

    internal async Task SetBackupEndpointAsync(string value)
    {
        var normalized = NormalizeEndpoint(value)?.AbsoluteUri.TrimEnd('/') ?? value.Trim();
        lock (_connectionLock)
        {
            if (!string.Equals(_backupEndpointValue, normalized, StringComparison.Ordinal))
            {
                _backupEndpointValue = normalized;
                _host?.SetSetting(BackupEndpointSettingName, normalized);
            }
        }

        if (normalized.Length == 0)
            await SetBackupApiKeyAsync("");
    }

    internal Task SetApiKeyAsync(string value) => SetKeyAsync(value, backup: false);

    internal Task SetBackupApiKeyAsync(string value) => SetKeyAsync(value, backup: true);

    private async Task SetKeyAsync(string value, bool backup)
    {
        var normalized = NormalizeSecret(value);
        var secretName = backup ? BackupApiKeySecretName : ApiKeySecretName;
        lock (_connectionLock)
        {
            if (string.Equals(backup ? _backupApiKey : _apiKey, normalized, StringComparison.Ordinal))
                return;
        }

        if (_host is not null)
        {
            if (normalized is null)
                await _host.DeleteSecretAsync(secretName);
            else
                await _host.StoreSecretAsync(secretName, normalized);
        }

        lock (_connectionLock)
        {
            if (string.Equals(backup ? _backupApiKey : _apiKey, normalized, StringComparison.Ordinal))
                return;

            var wasConfigured = IsConfigured;
            if (backup)
                _backupApiKey = normalized;
            else
                _apiKey = normalized;
            if (_host is not null && wasConfigured != IsConfigured)
                _host.NotifyCapabilitiesChanged();
        }
    }

    internal void SetTranscriptStyle(MicrosoftAiTranscriptStyle value)
    {
        if (TranscriptStyle == value)
            return;
        TranscriptStyle = value;
        _host?.SetSetting(
            TranscriptStyleSettingName,
            value == MicrosoftAiTranscriptStyle.Verbatim ? "verbatim" : "clean");
    }

    internal void SetSpeakerDiarizationEnabled(bool enabled)
    {
        if (_speakerDiarizationEnabled == enabled)
            return;
        _speakerDiarizationEnabled = enabled;
        _host?.SetSetting(SpeakerDiarizationSettingName, enabled);
    }

    internal static Uri? NormalizeEndpoint(string? rawValue)
    {
        var value = rawValue?.Trim();
        if (string.IsNullOrEmpty(value))
            return null;

        if (!value.Contains("://", StringComparison.Ordinal))
        {
            if (!IsValidResourceName(value))
                return null;
            value = $"https://{value}.cognitiveservices.azure.com";
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment)
            || (uri.AbsolutePath.Length > 0 && uri.AbsolutePath != "/"))
        {
            return null;
        }

        var host = uri.IdnHost.ToLowerInvariant();
        return s_allowedHostSuffixes.Any(suffix => host.EndsWith(suffix, StringComparison.Ordinal))
            ? new Uri(uri.GetLeftPart(UriPartial.Authority), UriKind.Absolute)
            : null;
    }

    internal static Uri BuildTranscriptionUri(Uri endpoint) =>
        new(endpoint, $"speechtotext/transcriptions:transcribe?api-version={ApiVersion}");

    internal static string? GetRegionalEndpointRegion(Uri endpoint)
    {
        var host = endpoint.IdnHost.ToLowerInvariant();
        var suffix = s_regionalHostSuffixes.FirstOrDefault(suffix => host.EndsWith(suffix, StringComparison.Ordinal));
        if (suffix is null)
            return null;
        var region = host[..^suffix.Length];
        return region.Length > 0 && !region.Contains('.') ? region : null;
    }

    internal static string? GetUnsupportedMaiRegion(Uri endpoint)
    {
        var region = GetRegionalEndpointRegion(endpoint);
        return region is not null
            && !s_supportedMaiRegions.Contains(region, StringComparer.OrdinalIgnoreCase)
            ? region
            : null;
    }

    // Dictionary terms stay whole. An API caller's prompt text has no MAI field of its own, so its
    // comma-separated items go ahead of the dictionary, as before.
    internal static IReadOnlyList<string> ExtractDictionaryTerms(string? prompt, DictionaryTermsBudget budget)
    {
        var parsed = PluginTranscriptionPrompt.Parse(prompt);
        var promptTerms = parsed.Text?.Split([',', '\r', '\n'],
            StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) ?? [];
        return PluginDictionaryTerms.Clip(promptTerms.Concat(parsed.DictionaryTerms), budget);
    }

    internal static string BuildDefinitionJson(
        string modelId,
        string? language,
        IReadOnlyList<string> phrases,
        MicrosoftAiTranscriptStyle transcriptStyle,
        bool speakerDiarizationEnabled)
    {
        var definition = new Dictionary<string, object?>
        {
            ["enhancedMode"] = new Dictionary<string, object?>
            {
                ["enabled"] = true,
                ["model"] = modelId,
                ["modelOptions"] = new Dictionary<string, object?>
                {
                    ["timestamps"] = "segment",
                    ["transcribeStyle"] = transcriptStyle == MicrosoftAiTranscriptStyle.Verbatim
                        ? "verbatim"
                        : "clean",
                },
            },
            ["profanityFilterMode"] = "None",
        };
        if (language is not null)
            definition["locales"] = (string[])[language];
        if (speakerDiarizationEnabled)
            definition["diarization"] = new Dictionary<string, object?> { ["enabled"] = true };
        if (phrases.Count > 0)
            definition["phraseList"] = new Dictionary<string, object?> { ["phrases"] = phrases };

        return JsonSerializer.Serialize(definition);
    }

    internal static PluginTranscriptionResult ParseResponse(string json, IPluginLocalization? localization = null)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var hasPhrases = root.TryGetProperty("phrases", out var phrases)
                && phrases.ValueKind == JsonValueKind.Array;
            var hasCombinedPhrases = root.TryGetProperty("combinedPhrases", out var combinedPhrases)
                && combinedPhrases.ValueKind == JsonValueKind.Array;
            if (!hasPhrases && !hasCombinedPhrases)
                throw new PluginRequestException(localization.L("Error.InvalidResponse"),
                    PluginRequestFailureKind.OutputIncomplete);

            var segments = new List<PluginTranscriptionSegment>();
            string? detectedLanguage = null;
            var hasSpeakers = false;

            if (hasPhrases)
            {
                foreach (var phrase in phrases.EnumerateArray())
                {
                    var phraseText = ReadPhraseText(phrase, localization);
                    if (string.IsNullOrEmpty(phraseText))
                        continue;

                    var start = Math.Max(GetOptionalDouble(phrase, "offsetMilliseconds") ?? 0, 0) / 1000d;
                    var duration = Math.Max(GetOptionalDouble(phrase, "durationMilliseconds") ?? 0, 0) / 1000d;
                    var speaker = phrase.TryGetProperty("speaker", out var speakerElement)
                        ? NormalizeSpeakerLabel(speakerElement, localization)
                        : null;
                    hasSpeakers |= speaker is not null;
                    var segmentText = speaker is null ? phraseText : $"{speaker}: {phraseText}";
                    segments.Add(new PluginTranscriptionSegment(segmentText, start, start + duration));

                    if (detectedLanguage is null
                        && phrase.TryGetProperty("locale", out var localeElement)
                        && localeElement.ValueKind == JsonValueKind.String)
                    {
                        detectedLanguage = NormalizeLanguage(localeElement.GetString());
                    }
                }
            }

            var combinedText = ReadCombinedText(root, localization);
            var outputText = hasSpeakers
                ? string.Join("\n", segments.Select(static segment => segment.Text))
                : !string.IsNullOrEmpty(combinedText)
                    ? combinedText
                    : string.Join(" ", segments.Select(static segment => segment.Text));

            var durationSeconds = Math.Max(GetOptionalDouble(root, "durationMilliseconds") ?? 0, 0) / 1000d;
            if (segments.Count > 0)
                durationSeconds = Math.Max(durationSeconds, segments.Max(static segment => segment.End));

            return new PluginTranscriptionResult(
                outputText,
                detectedLanguage,
                durationSeconds,
                NoSpeechProbability: null)
            {
                Segments = segments,
            };
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            throw new PluginRequestException(
                localization.L("Error.InvalidResponse"),
                PluginRequestFailureKind.OutputIncomplete,
                innerException: ex);
        }
    }

    public void Dispose() => _httpClient.Dispose();

    private Uri? Endpoint => NormalizeEndpoint(_endpointValue);

    // Half a second of 16 kHz mono PCM16 silence.
    internal static byte[] Silence { get; } = CreateSilentWav(8_000);

    internal static bool IsCapacityRefusal(PluginRequestException ex) =>
        ex.FailureKind is PluginRequestFailureKind.RateLimit
            or PluginRequestFailureKind.ServerError
            or PluginRequestFailureKind.Timeout
            or PluginRequestFailureKind.Network;

    private sealed record Connection(Uri Endpoint, string ApiKey);

    private async Task<PluginTranscriptionResult> TranscribeCoreAsync(
        byte[] wavAudio,
        MicrosoftAiModel model,
        string? language,
        bool translate,
        string? prompt,
        CancellationToken ct)
    {
        List<Connection> connections = [];
        lock (_connectionLock)
        {
            if (Endpoint is { } endpoint && _apiKey is { } apiKey)
            {
                connections.Add(new Connection(endpoint, apiKey));
                if (NormalizeEndpoint(_backupEndpointValue) is { } backup && _backupApiKey is { } backupApiKey)
                    connections.Add(new Connection(backup, backupApiKey));
            }
        }
        if (connections.Count == 0)
        {
            throw new PluginRequestException(
                Loc.L("Error.ConfigurationMissing"),
                PluginRequestFailureKind.Configuration);
        }
        if (translate)
        {
            throw new PluginRequestException(
                Loc.L("Error.TranslationUnsupported"),
                PluginRequestFailureKind.InvalidRequest);
        }
        if (wavAudio.Length >= MaximumAudioBytes
            || TryGetWavDurationSeconds(wavAudio) is >= MaximumAudioDurationSeconds)
        {
            throw new PluginRequestException(
                Loc.L("Error.AudioTooLarge"),
                PluginRequestFailureKind.RequestTooLarge);
        }

        var definitionJson = BuildDefinitionJson(
            model.Id,
            language,
            ExtractDictionaryTerms(prompt, model.Budget),
            TranscriptStyle,
            _speakerDiarizationEnabled);
        for (var index = 0; ; index++)
        {
            try
            {
                return await SendAsync(connections[index], definitionJson, wavAudio, ct);
            }
            catch (PluginRequestException ex) when (index + 1 < connections.Count && IsCapacityRefusal(ex))
            {
                _host?.Log(PluginLogLevel.Warning,
                    $"The Microsoft AI endpoint refused the request ({ex.FailureKind}); sending it to the backup endpoint.");
            }
        }
    }

    private async Task<PluginTranscriptionResult> SendAsync(
        Connection connection,
        string definitionJson,
        byte[] wavAudio,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, BuildTranscriptionUri(connection.Endpoint));
        request.Headers.TryAddWithoutValidation("Ocp-Apim-Subscription-Key", connection.ApiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(definitionJson, Encoding.UTF8, "application/json"), "definition");
        var audio = new ByteArrayContent(wavAudio);
        audio.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(audio, "audio", "audio.wav");
        request.Content = form;

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, ct);
        }
        catch (PluginRequestException ex)
        {
            throw new PluginRequestException(
                Loc.L("Error.Redirected"), ex.FailureKind, ex.HttpStatusCode, innerException: ex);
        }
        catch (HttpRequestException ex)
        {
            ct.ThrowIfCancellationRequested();
            throw new PluginRequestException(
                Loc.L("Error.NetworkUnreachable"),
                PluginRequestFailureKind.Network,
                innerException: ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new PluginRequestException(
                Loc.L("Error.Timeout"),
                PluginRequestFailureKind.Timeout,
                innerException: ex);
        }

        using (response)
        {
            var responseJson = await response.Content.ReadAsStringAsync(ct);
            return response.IsSuccessStatusCode
                ? ParseResponse(responseJson, Loc)
                : throw CreateHttpFailure(response, responseJson, connection.Endpoint, connection.ApiKey);
        }
    }

    private PluginRequestException CreateHttpFailure(
        HttpResponseMessage response,
        string responseBody,
        Uri endpoint,
        string apiKey)
    {
        var statusCode = (int)response.StatusCode;
        var retryAfter = response.Headers.RetryAfter?.Delta;
        if (retryAfter is null && response.Headers.RetryAfter?.Date is { } retryAt)
            retryAfter = retryAt - DateTimeOffset.UtcNow;

        var summary = ExtractErrorSummary(responseBody, apiKey);
        if (statusCode == 400
            && summary.Contains("enhanced mode with model", StringComparison.OrdinalIgnoreCase)
            && GetUnsupportedMaiRegion(endpoint) is { } region)
        {
            return new PluginRequestException(
                RegionUnsupportedMessage(region),
                PluginRequestFailureKind.InvalidRequest,
                statusCode);
        }

        var kind = statusCode switch
        {
            401 or 403 => PluginRequestFailureKind.Authentication,
            408 => PluginRequestFailureKind.Timeout,
            413 => PluginRequestFailureKind.RequestTooLarge,
            429 => PluginRequestFailureKind.RateLimit,
            >= 500 and <= 599 => PluginRequestFailureKind.ServerError,
            >= 400 and <= 499 => PluginRequestFailureKind.InvalidRequest,
            _ => PluginRequestFailureKind.Unknown,
        };
        var message = statusCode switch
        {
            401 or 403 => Loc.L("Error.Authentication"),
            413 => Loc.L("Error.SizeLimit"),
            429 => Loc.L("Error.RateLimit"),
            _ => Loc.L("Error.HttpFailure", statusCode, summary),
        };
        return new PluginRequestException(message, kind, statusCode, retryAfter);
    }

    private string RegionUnsupportedMessage(string region) =>
        Loc.L("Settings.RegionUnsupported", region, string.Join(", ", s_supportedMaiRegions));

    private string ExtractErrorSummary(string body, string apiKey)
    {
        var summary = Loc.L("Error.ServerError");
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var document = JsonDocument.Parse(body);
                var root = document.RootElement;
                if (TryReadErrorText(root, out var errorText))
                    summary = errorText;
            }
            catch (JsonException)
            {
                summary = body.Trim();
            }
        }

        summary = string.Join(' ', summary.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (!string.IsNullOrEmpty(apiKey))
            summary = summary.Replace(apiKey, "[redacted]", StringComparison.Ordinal);
        return summary.Length <= 500 ? summary : summary[..500] + "…";
    }

    private static bool TryReadErrorText(JsonElement root, out string text)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            text = "";
            return false;
        }

        foreach (var propertyName in (string[])["message", "detail", "code"])
        {
            if (!root.TryGetProperty(propertyName, out var property)
                || property.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(property.GetString()))
                continue;
            text = property.GetString()!;
            return true;
        }

        text = "";
        if (!root.TryGetProperty("error", out var error))
            return false;
        // ReSharper disable once InvertIf -- handle a direct error string before the recursive object fallback.
        if (error.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(error.GetString()))
        {
            text = error.GetString()!;
            return true;
        }
        return error.ValueKind == JsonValueKind.Object && TryReadErrorText(error, out text);
    }

    private static string ReadCombinedText(JsonElement root, IPluginLocalization? localization)
    {
        if (!root.TryGetProperty("combinedPhrases", out var combined)
            || combined.ValueKind != JsonValueKind.Array)
        {
            return "";
        }

        return string.Join(
            "\n",
            combined.EnumerateArray()
                .Select(phrase => ReadPhraseText(phrase, localization))
                .Where(static text => !string.IsNullOrEmpty(text)));
    }

    private static string ReadPhraseText(JsonElement phrase, IPluginLocalization? localization)
    {
        if (phrase.ValueKind != JsonValueKind.Object
            || !phrase.TryGetProperty("text", out var text)
            || text.ValueKind != JsonValueKind.String)
        {
            throw new PluginRequestException(localization.L("Error.InvalidResponse"),
                PluginRequestFailureKind.OutputIncomplete);
        }

        return text.GetString()!.Trim();
    }

    private static string? NormalizeSpeakerLabel(JsonElement speaker, IPluginLocalization? localization)
    {
        var value = speaker.ValueKind switch
        {
            JsonValueKind.String => speaker.GetString(),
            JsonValueKind.Number => speaker.GetRawText(),
            _ => null,
        };
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed)
            || string.Equals(trimmed, "unknown", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return trimmed.Contains("speaker", StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : localization?.GetString("Transcript.SpeakerLabel", trimmed) ?? $"Speaker {trimmed}";
    }

    private static double? GetOptionalDouble(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var property)
        && property.ValueKind == JsonValueKind.Number
        && property.TryGetDouble(out var value)
            ? value
            : null;

    private static string? NormalizeLanguage(string? language)
    {
        var normalized = language?.Trim().Replace('_', '-');
        return string.IsNullOrEmpty(normalized)
            || string.Equals(normalized, "auto", StringComparison.OrdinalIgnoreCase)
            ? null
            : normalized;
    }

    private static string NormalizePersistedEndpoint(string? endpoint) =>
        NormalizeEndpoint(endpoint)?.AbsoluteUri.TrimEnd('/') ?? endpoint?.Trim() ?? "";

    private static string? NormalizeSecret(string? value)
    {
        var normalized = value?.Trim();
        return string.IsNullOrEmpty(normalized) ? null : normalized;
    }

    private static bool IsValidResourceName(string value)
    {
        if (value.Length is < 1 or > 64
            || !char.IsAsciiLetterOrDigit(value[0])
            || !char.IsAsciiLetterOrDigit(value[^1]))
        {
            return false;
        }
        return value.All(static character => char.IsAsciiLetterOrDigit(character) || character == '-');
    }

    private static byte[] CreateSilentWav(int samples)
    {
        var dataSize = samples * 2;
        var wav = new byte[44 + dataSize];
        "RIFF"u8.CopyTo(wav);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4), 36 + dataSize);
        "WAVEfmt "u8.CopyTo(wav.AsSpan(8));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(20), 1);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(22), 1);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24), 16_000);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28), 32_000);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(32), 2);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(34), 16);
        "data"u8.CopyTo(wav.AsSpan(36));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(40), dataSize);
        return wav;
    }

    private static double? TryGetWavDurationSeconds(byte[] wavAudio)
    {
        if (wavAudio.Length < 12
            || !wavAudio.AsSpan(0, 4).SequenceEqual("RIFF"u8)
            || !wavAudio.AsSpan(8, 4).SequenceEqual("WAVE"u8))
        {
            return null;
        }

        uint byteRate = 0;
        uint dataSize = 0;
        var offset = 12;
        while (offset <= wavAudio.Length - 8)
        {
            var chunkId = wavAudio.AsSpan(offset, 4);
            var chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(wavAudio.AsSpan(offset + 4, 4));
            var contentOffset = offset + 8;
            if (chunkSize > int.MaxValue || contentOffset > wavAudio.Length - (int)chunkSize)
                break;

            if (chunkId.SequenceEqual("fmt "u8) && chunkSize >= 12)
                byteRate = BinaryPrimitives.ReadUInt32LittleEndian(wavAudio.AsSpan(contentOffset + 8, 4));
            else if (chunkId.SequenceEqual("data"u8))
                dataSize = chunkSize;

            var paddedSize = (long)chunkSize + (chunkSize & 1);
            if (paddedSize > int.MaxValue - contentOffset)
                break;
            offset = contentOffset + (int)paddedSize;
        }

        return byteRate > 0 && dataSize > 0 ? dataSize / (double)byteRate : null;
    }
}
