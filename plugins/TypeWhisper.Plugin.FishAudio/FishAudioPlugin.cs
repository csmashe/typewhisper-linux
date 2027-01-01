// ReSharper disable MemberCanBePrivate.Global
// ReSharper disable UnusedMember.Global
// ReSharper disable UnusedType.Global
// Plugin types are instantiated by the host via reflection and invoked through plugin interfaces
// and JSON settings binding; the analyzer cannot see those consumers, so these .Global inspections misfire.

using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Helpers;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Plugin.FishAudio;

/// <summary>Fish Audio speech to text: Transcribe 2 Pro for recordings and files, Transcribe Stream 2 for live dictations.</summary>
public sealed class FishAudioPlugin
    : ITranscriptionEnginePlugin,
        ITranscriptionLanguageSelectionCapabilities,
        IPluginSettingsProvider,
        IPluginLocalizationAware
{
    internal const string BatchUrl = "https://api.fish.audio/v1/asr";
    // Needs no scope, unlike the API-credit endpoint, which a key limited to speech to text may not read.
    internal const string KeyInfoUrl = "https://api.fish.audio/apikey/self";
    internal const string ApiKeySettingKey = "api-key";
    internal const string ModeSettingKey = "transcriptionMode";

    /// <summary>The <see cref="Exception.Data"/> key of Fish Audio's error <c>code</c>.</summary>
    internal const string ErrorCodeKey = "FishAudioErrorCode";

    /// <summary>
    /// Ten minutes of 16 kHz PCM16 WAV, 19.2 MB. Transcribe 2 Pro takes up to an hour per request but states no size limit
    /// for WAV, so a longer recording is refused as too large and the host splits it.
    /// </summary>
    internal const int MaximumWavBytes = 44 + 600 * 16_000 * 2;

    /// <summary>
    /// Fish Audio recommends a long client timeout: one request holds the account's concurrency slot until the whole
    /// transcript is ready. Ten minutes of audio take well under this.
    /// </summary>
    private static readonly TimeSpan s_requestTimeout = TimeSpan.FromSeconds(300);

    private static readonly TimeSpan s_validationTimeout = TimeSpan.FromSeconds(20);

    private static readonly IReadOnlyList<PluginModelInfo> s_models =
    [
        new(FishAudioModels.BatchModelId, FishAudioModels.BatchModelName)
        {
            LanguageCount = FishAudioModels.Languages.Count,
            IsRecommended = true,
        },
    ];

    private readonly HttpClient _httpClient;
    private readonly Func<string, FishAudioStreamRequest, CancellationToken, Task<IStreamingSession>> _connectLive;
    private IPluginHostServices? _host;
    private IPluginLocalization? _injectedLocalization;

    public FishAudioPlugin()
        // Each request sets its own deadline in ReadAsync.
        : this(new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan })
    {
    }

    internal FishAudioPlugin(
        HttpClient httpClient,
        Func<string, FishAudioStreamRequest, CancellationToken, Task<IStreamingSession>>? connectLive = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _connectLive = connectLive ?? FishAudioStreamingSession.ConnectAsync;
    }

    public string PluginId => "com.typewhisper.fish-audio";
    public string PluginName => "Fish Audio";
    public string PluginVersion => PluginBuildInfo.Version;

    public string ProviderId => "fish-audio";
    public string ProviderDisplayName => PluginName;
    public bool IsConfigured => !string.IsNullOrEmpty(ApiKey);

    internal string? ApiKey { get; private set; }

    internal string Mode { get; private set; } = FishAudioModes.Live;

    /// <summary>Only Transcribe 2 Pro; live dictations use Transcribe Stream 2 in the Live mode.</summary>
    public IReadOnlyList<PluginModelInfo> TranscriptionModels => s_models;

    public string SelectedModelId => FishAudioModels.BatchModelId;
    public bool SupportsTranslation => false;

    /// <summary>Only the Live mode streams, so After recording pays for no live session.</summary>
    public bool SupportsStreaming => Mode == FishAudioModes.Live;

    public bool SupportsStructuredDictionaryTerms => true;
    public DictionaryTermsBudget DictionaryTermsBudget => FishAudioKeyterms.Budget;
    public bool SupportsLanguageHints => true;
    public IReadOnlyList<string> SupportedLanguages => FishAudioModels.Languages;

    // Without a language both models detect it.
    public LanguageSelectionSupport AutomaticDetectionSupport => LanguageSelectionSupport.Supported;
    public LanguageSelectionSupport ExplicitSelectionSupport => LanguageSelectionSupport.Supported;

    public async Task ActivateAsync(IPluginHostServices host)
    {
        _host = host;
        ApiKey = NormalizeKey(await host.LoadSecretAsync(ApiKeySettingKey));
        Mode = FishAudioModes.Normalize(host.GetSetting<string>(ModeSettingKey));
        host.Log(PluginLogLevel.Info, $"Activated (configured={IsConfigured}, mode={Mode})");
    }

    public Task DeactivateAsync()
    {
        _host = null;
        return Task.CompletedTask;
    }

    public void SelectModel(string modelId)
    {
        if (modelId != FishAudioModels.BatchModelId)
            throw new ArgumentException($"Unknown model: {modelId}", nameof(modelId));
    }

    /// <summary>Whether the prompt's terms fit a live session, which takes fewer and shorter ones than Transcribe 2 Pro.</summary>
    public bool SupportsStreamingForPrompt(string? prompt) =>
        SupportsStreaming && FishAudioKeyterms.FitLiveSession(FishAudioKeyterms.Terms(prompt));

    /// <summary>Whether live text is only a preview: the terms don't fit a live session, so the final text comes from the complete recording.</summary>
    public bool SupportsStreamingPreviewForPrompt(string? prompt) =>
        SupportsStreaming && !SupportsStreamingForPrompt(prompt);

    public Task<IStreamingSession> StartStreamingAsync(string? language, CancellationToken ct) =>
        StartStreamAsync([language], null, ct);

    public Task<IStreamingSession> StartStreamingWithLanguageHintsAsync(IReadOnlyList<string> languageHints, CancellationToken ct) =>
        StartStreamAsync(languageHints, null, ct);

    public Task<IStreamingSession> StartStreamingWithLanguageHintsAndPromptAsync(
        IReadOnlyList<string> languageHints,
        string? prompt,
        CancellationToken ct) =>
        StartStreamAsync(languageHints, prompt, ct);

    private async Task<IStreamingSession> StartStreamAsync(IEnumerable<string?> languageHints, string? prompt, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var key = RequireKey();
        if (!SupportsStreaming)
            throw new NotSupportedException("Live transcription is off in the Fish Audio settings.");

        var terms = FishAudioKeyterms.Terms(prompt);
        if (!FishAudioKeyterms.FitLiveSession(terms))
            throw new NotSupportedException("These dictionary terms need the complete recording.");

        var request = new FishAudioStreamRequest(FishAudioModels.StreamLanguageHints(languageHints), terms);
        try
        {
            return await _connectLive(key, request, ct);
        }
        catch (FishAudioConfigRejectedException) when (request.Terms.Count > 0)
        {
            // A dictionary term Fish Audio does not take should not cost the live preview.
            _host?.Log(PluginLogLevel.Warning, "Fish Audio refused the live settings with dictionary terms; retrying without them.");
            return await _connectLive(key, request.WithoutTerms(), ct);
        }
    }

    /// <summary>Recordings, files and dictations without a live session use Transcribe 2 Pro.</summary>
    public Task<PluginTranscriptionResult> TranscribeAsync(
        byte[] wavAudio,
        string? language,
        bool translate,
        string? prompt,
        CancellationToken ct) =>
        TranscribeCoreAsync(wavAudio, FishAudioModels.LanguageCode(language), translate, prompt, ct);

    /// <summary>Transcribe 2 Pro takes one language; several hints leave the choice to its detection.</summary>
    public Task<PluginTranscriptionResult> TranscribeWithLanguageHintsAsync(
        byte[] wavAudio,
        IReadOnlyList<string> languageHints,
        bool translate,
        string? prompt,
        CancellationToken ct)
    {
        var codes = FishAudioModels.LanguageCodes(languageHints);
        return TranscribeCoreAsync(wavAudio, codes.Count == 1 ? codes[0] : null, translate, prompt, ct);
    }

    private async Task<PluginTranscriptionResult> TranscribeCoreAsync(
        byte[] wavAudio,
        string? code,
        bool translate,
        string? prompt,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var key = RequireKey();
        if (translate)
            throw new NotSupportedException("Fish Audio does not support native translation.");
        // ReSharper disable once ConvertIfStatementToSwitchStatement -- separate guards, each with its own failure; a switch on the length would hide that.
        if (wavAudio.Length == 0)
            throw new ArgumentException("Audio is empty.", nameof(wavAudio));
        if (wavAudio.Length > MaximumWavBytes)
        {
            throw new PluginRequestException(
                "The audio is too large for one Fish Audio request.", PluginRequestFailureKind.RequestTooLarge);
        }

        var keyterms = FishAudioKeyterms.Terms(prompt);
        var started = Stopwatch.StartNew();
        try
        {
            return Finish(await PostAsync(key, wavAudio, code, keyterms, ct));
        }
        catch (PluginRequestException ex) when (ex.HttpStatusCode == 400
                                               && ex.Data[ErrorCodeKey] is "invalid_parameter"
                                               && keyterms.Count > 0)
        {
            // A dictionary term Fish Audio does not take fails the whole request; the text without terms is better than none.
            _host?.Log(PluginLogLevel.Warning, "Fish Audio refused the request with dictionary terms; retrying without them.");
            return Finish(await PostAsync(key, wavAudio, code, [], ct));
        }

        PluginTranscriptionResult Finish(JsonDocument response)
        {
            using (response)
            {
                var result = ParseResult(response.RootElement, code);
                _host?.Log(
                    PluginLogLevel.Info,
                    $"Fish Audio returned the transcript with {FishAudioModels.BatchModelId} after {started.ElapsedMilliseconds} ms.");
                return result;
            }
        }
    }

    private async Task<JsonDocument> PostAsync(
        string key,
        byte[] wavAudio,
        string? language,
        IReadOnlyList<string> keyterms,
        CancellationToken ct)
    {
        using var request = BatchRequest(key, wavAudio, language, keyterms);
        return await ReadAsync(request, s_requestTimeout, ct);
    }

    /// <summary>
    /// One <c>POST /v1/asr</c> with Transcribe 2 Pro, selected by the <c>model</c> header. <c>diarize=false</c> and
    /// <c>tag_audio_events=false</c> keep speaker markers such as <c>&lt;|speaker:0|&gt;</c> and cues such as
    /// <c>[typing sound]</c> out of the text. Without a language Fish Audio detects it.
    /// </summary>
    internal static HttpRequestMessage BatchRequest(string key, byte[] wavAudio, string? language, IReadOnlyList<string> keyterms)
    {
        var form = new MultipartFormDataContent("TypeWhisper-" + Guid.NewGuid().ToString("N"));
        var audio = new ByteArrayContent(wavAudio);
        audio.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(audio, "audio", "audio.wav");
        if (language is not null)
            form.Add(Field(language), "language");
        form.Add(Field("false"), "diarize");
        form.Add(Field("false"), "tag_audio_events");
        foreach (var term in keyterms)
            form.Add(Field(term), "keyterms");

        var request = new HttpRequestMessage(HttpMethod.Post, BatchUrl) { Content = form };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        request.Headers.TryAddWithoutValidation("model", FishAudioModels.BatchModelId);
        return request;
    }

    /// <summary>A plain form field, without the text/plain header StringContent adds.</summary>
    private static StringContent Field(string value)
    {
        var content = new StringContent(value);
        content.Headers.ContentType = null;
        return content;
    }

    /// <summary>
    /// The transcript of a Transcribe 2 Pro response: <c>text</c>, the detected <c>language_code</c> (or the requested
    /// language) and the audio's <c>duration</c>.
    /// </summary>
    internal static PluginTranscriptionResult ParseResult(JsonElement root, string? requestedLanguage)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("text", out var text)
            || text.ValueKind != JsonValueKind.String)
        {
            throw InvalidResponse();
        }

        var detected = OptionalString(root, "language_code") is { Length: > 0 } code
            ? code.Trim().Split('-', '_')[0].ToLowerInvariant()
            : null;
        var duration = root.TryGetProperty("duration", out var seconds)
                       && seconds.ValueKind == JsonValueKind.Number
                       && seconds.TryGetDouble(out var value)
                       && double.IsFinite(value)
                       && value >= 0
            ? value
            : 0;
        return new PluginTranscriptionResult((text.GetString() ?? "").Trim(), detected ?? requestedLanguage, duration, NoSpeechProbability: null);
    }

    /// <summary>Sends <paramref name="request"/> with a deadline of <paramref name="timeout"/>; a missed deadline is a timeout failure.</summary>
    private async Task<JsonDocument> ReadAsync(HttpRequestMessage request, TimeSpan timeout, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        try
        {
            using var response = await ProviderResponse.SendAsync(_httpClient, request, deadline.Token);
            if (!response.IsSuccessStatusCode)
                await ProviderResponse.BufferErrorBodyAsync(response, deadline.Token);
            var json = await response.Content.ReadAsStringAsync(deadline.Token);
            if (!response.IsSuccessStatusCode)
                throw Rejected((int)response.StatusCode, ErrorCode(json), retryAfter: response.Headers.RetryAfter?.Delta);

            var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
                return document;

            document.Dispose();
            throw InvalidResponse();
        }
        catch (JsonException)
        {
            throw InvalidResponse();
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new PluginRequestException("Fish Audio request timed out.", PluginRequestFailureKind.Timeout, innerException: ex);
        }
        catch (HttpRequestException ex)
        {
            throw new PluginRequestException("Could not reach Fish Audio.", PluginRequestFailureKind.Network, innerException: ex);
        }
    }

    /// <summary>
    /// The failure for a rejected request or live session. Fish Audio's errors carry a <c>code</c> such as
    /// <c>invalid_parameter</c>, which the message includes; Fish Audio's free-text message is left out, so no request
    /// content reaches logs. 402 means the account has no API credit left and is not retried.
    /// </summary>
    internal static PluginRequestException Rejected(int status, string? code, bool live = false, TimeSpan? retryAfter = null)
    {
        var what = live ? "the live session" : "the request";
        var failure = status switch
        {
            401 => new PluginRequestException("Fish Audio rejected the API key.", PluginRequestFailureKind.Authentication, status),
            403 => new PluginRequestException("This Fish Audio API key may not use speech to text.", PluginRequestFailureKind.Permission, status),
            402 => new PluginRequestException(
                "Your Fish Audio account has no API credit left. Add credit at fish.audio.",
                PluginRequestFailureKind.RateLimit,
                status,
                isTransient: false),
            429 => new PluginRequestException(
                "Fish Audio's limit of parallel requests for your account is reached. Try again in a moment.",
                PluginRequestFailureKind.RateLimit,
                status,
                retryAfter),
            408 => new PluginRequestException($"Fish Audio timed out on {what}.", PluginRequestFailureKind.Timeout, status),
            413 => new PluginRequestException("The audio is too large for one Fish Audio request.", PluginRequestFailureKind.RequestTooLarge, status),
            >= 500 => new PluginRequestException(
                $"Fish Audio could not process {what}" + (code is null ? "." : $" ({code})."),
                PluginRequestFailureKind.ServerError,
                status),
            _ => new PluginRequestException(
                $"Fish Audio rejected {what}" + (code is null ? "." : $" ({code})."),
                PluginRequestFailureKind.InvalidRequest,
                status),
        };
        failure.Data[ErrorCodeKey] = code;
        return failure;
    }

    /// <summary>The <c>code</c> of a Fish Audio error body, when it is an identifier.</summary>
    internal static string? ErrorCode(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return OptionalString(document.RootElement, "code") is { } code && FishAudioWebSocketAdapter.SafeIdentifier().IsMatch(code)
                ? code
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private string RequireKey() =>
        ApiKey ?? throw new PluginRequestException(
            Loc.L("Settings.NotConfigured"), PluginRequestFailureKind.Configuration);

    internal static PluginRequestException InvalidResponse() =>
        new("Fish Audio returned an invalid or incomplete response.", PluginRequestFailureKind.OutputIncomplete);

    private static string? OptionalString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var field)
        && field.ValueKind == JsonValueKind.String
            ? field.GetString()
            : null;

    private static string? NormalizeKey(string? key) => string.IsNullOrWhiteSpace(key) ? null : key.Trim();

    public void SetLocalization(IPluginLocalization localization) => _injectedLocalization = localization;

    // Prefer the host's localization once activated; fall back to the catalog
    // injected at load so settings labels/validation resolve even when this
    // plugin is disabled (never activated, so _host is null).
    internal IPluginLocalization? Loc => _host?.Localization ?? _injectedLocalization;

    public IReadOnlyList<PluginSettingDefinition> GetSettingDefinitions() =>
    [
        new(
            ApiKeySettingKey,
            Loc.L("Settings.ApiKey"),
            true,
            null,
            Loc.L("Settings.ApiKeyDescription"),
            Kind: PluginSettingKind.Secret),
        new(
            ModeSettingKey,
            Loc.L("Settings.TranscriptionMode"),
            Description: Loc.L("Settings.TranscriptionModeDescription"),
            Options:
            [
                new PluginSettingOption(FishAudioModes.Live, Loc.L("Settings.ModeLive")),
                new PluginSettingOption(FishAudioModes.Batch, Loc.L("Settings.ModeBatch")),
            ],
            Kind: PluginSettingKind.Dropdown),
    ];

    public Task<string?> GetSettingValueAsync(string key, CancellationToken ct = default) =>
        Task.FromResult(
            key switch
            {
                ApiKeySettingKey => ApiKey,
                ModeSettingKey => Mode,
                _ => null,
            });

    public async Task SetSettingValueAsync(string key, string? value, CancellationToken ct = default)
    {
        switch (key)
        {
            case ApiKeySettingKey:
                await SetApiKeyAsync(value);
                break;
            case ModeSettingKey:
                SetMode(value);
                break;
        }
    }

    internal async Task SetApiKeyAsync(string? apiKey)
    {
        ApiKey = NormalizeKey(apiKey);
        if (_host is null)
            return;

        if (ApiKey is null)
            await _host.DeleteSecretAsync(ApiKeySettingKey);
        else
            await _host.StoreSecretAsync(ApiKeySettingKey, ApiKey);
        _host.NotifyCapabilitiesChanged();
    }

    internal void SetMode(string? mode)
    {
        // Null clears the setting: the default, as for a missing saved mode.
        mode ??= FishAudioModes.Live;
        if (!FishAudioModes.All.Contains(mode))
            throw new ArgumentException($"Unknown Fish Audio transcription mode: {mode}", nameof(mode));
        if (mode == Mode)
            return;

        Mode = mode;
        _host?.SetSetting(ModeSettingKey, mode);
        // Streaming support follows the mode.
        _host?.NotifyCapabilitiesChanged();
    }

    /// <summary>
    /// Checks the key without transcribing anything: Fish Audio describes a valid key (401 otherwise) and lists what it may
    /// do, so a key without the <c>stt:write</c> scope is caught here rather than at the first dictation.
    /// </summary>
    public async Task<PluginSettingsValidationResult?> ValidateAsync(CancellationToken ct = default)
    {
        var key = ApiKey;
        if (key is null)
            return new PluginSettingsValidationResult(false, Loc.L("Settings.EnterApiKey"));

        using var request = new HttpRequestMessage(HttpMethod.Get, KeyInfoUrl);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        try
        {
            using var keyInfo = await ReadAsync(request, s_validationTimeout, ct);
            return MaySpeechToText(keyInfo.RootElement)
                ? new PluginSettingsValidationResult(true, Loc.L("Settings.ApiKeyValid"))
                : new PluginSettingsValidationResult(false, Loc.L("Settings.ApiKeyNoSpeechScope"));
        }
        catch (PluginRequestException ex) when (ex.FailureKind == PluginRequestFailureKind.Authentication)
        {
            return new PluginSettingsValidationResult(false, Loc.L("Settings.ApiKeyInvalid"));
        }
        catch (PluginRequestException ex)
        {
            return new PluginSettingsValidationResult(false, Loc.L("Settings.CheckFailed", ex.Message));
        }
    }

    /// <summary>Whether <c>effective_scopes</c> grants <c>stt:write</c>; a response without the list is not held against the key.</summary>
    internal static bool MaySpeechToText(JsonElement keyInfo) =>
        !keyInfo.TryGetProperty("effective_scopes", out var scopes)
        || scopes.ValueKind != JsonValueKind.Array
        || scopes.EnumerateArray().Any(scope => scope.ValueKind == JsonValueKind.String && scope.GetString() == "stt:write");

    public void Dispose()
    {
        _httpClient.Dispose();
    }
}
