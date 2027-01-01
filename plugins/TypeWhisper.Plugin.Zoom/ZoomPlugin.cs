// ReSharper disable MemberCanBePrivate.Global
// ReSharper disable UnusedMember.Global
// ReSharper disable UnusedType.Global
// Plugin types are instantiated by the host via reflection and invoked through plugin interfaces
// and JSON settings binding; the analyzer cannot see those consumers, so these .Global inspections misfire.

using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Helpers;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Plugin.Zoom;

/// <summary>Zoom Scribe transcription: the Fast mode for recordings and files, the Live mode for dictations.</summary>
public sealed partial class ZoomPlugin
    : ITranscriptionEnginePlugin,
        ITranscriptionLanguageSelectionCapabilities,
        IPluginSettingsProvider,
        IPluginLocalizationAware
{
    internal const string FastUrl = "https://api.zoom.us/v2/aiservices/scribe/transcribe";
    internal const string TranscriptionModeSettingName = "transcriptionMode";

    /// <summary>
    ///     The Fast mode takes at most 2 MB of request body: about 45 s of 16 kHz PCM16 WAV in base64 with 100
    ///     dictionary terms. A longer recording fails as too large before it is sent, and the host splits it.
    /// </summary>
    internal const int MaximumBodyBytes = 2 * 1024 * 1024;

    private static readonly TimeSpan s_requestTimeout = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan s_keyCheckTimeout = TimeSpan.FromSeconds(20);

    private static readonly IReadOnlyList<PluginModelInfo> s_models =
    [
        .. ZoomModels.All.Select(model => new PluginModelInfo(model.Id, model.Name)
        {
            LanguageCount = model.Languages.Count,
            IsRecommended = model.Id == ZoomModels.Default.Id,
        }),
    ];

    private readonly HttpClient _httpClient;
    private readonly Func<string, ZoomRequest, CancellationToken, Task<IStreamingSession>> _connectLive;
    private IPluginHostServices? _host;

    // Each request sets its own deadline.
    public ZoomPlugin()
        : this(new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan }) { }

    internal ZoomPlugin(
        HttpClient httpClient,
        Func<string, ZoomRequest, CancellationToken, Task<IStreamingSession>>? connectLive = null
    )
    {
        _httpClient = httpClient;
        _connectLive = connectLive ?? ZoomStreamingSession.ConnectAsync;
    }

    public string PluginId => "com.typewhisper.zoom";
    public string PluginName => "Zoom Scribe";
    public string PluginVersion => PluginBuildInfo.Version;

    public async Task ActivateAsync(IPluginHostServices host)
    {
        _host = host;
        ApiKey = await host.LoadSecretAsync("api-key");
        var savedModelId = host.GetSetting<string>("selectedModel");
        SelectedModelId = ZoomModels.Resolve(savedModelId).Id;
        if (savedModelId is not null && savedModelId != SelectedModelId)
            host.SetSetting("selectedModel", SelectedModelId);
        Mode = ZoomModes.Normalize(host.GetSetting<string>(TranscriptionModeSettingName));
        host.Log(PluginLogLevel.Info, $"Activated (configured={IsConfigured})");
    }

    public Task DeactivateAsync()
    {
        _host = null;
        return Task.CompletedTask;
    }

    public string ProviderId => "zoom";
    public string ProviderDisplayName => "Zoom Scribe";
    public bool IsConfigured => !string.IsNullOrWhiteSpace(ApiKey);
    public IReadOnlyList<PluginModelInfo> TranscriptionModels => s_models;
    public string? SelectedModelId { get; private set; } = ZoomModels.Default.Id;
    public bool SupportsTranslation => false;

    // Only Live streams, so After recording never bills a live connection on top of the recording.
    public bool SupportsStreaming => Mode == ZoomModes.Live;
    public bool SupportsStructuredDictionaryTerms => true;
    public DictionaryTermsBudget DictionaryTermsBudget => ZoomModels.Budget;

    // Every model hands the languages it lacks to Scribe Multilingual, so all of them take its ten.
    public IReadOnlyList<string> SupportedLanguages => ZoomModels.Multilingual.Languages;
    public LanguageSelectionSupport AutomaticDetectionSupport => LanguageSelectionSupport.Supported;
    public LanguageSelectionSupport ExplicitSelectionSupport => LanguageSelectionSupport.Supported;

    internal string? ApiKey { get; private set; }
    internal string Mode { get; private set; } = ZoomModes.Live;

    internal ZoomRequest RequestFor(string? language, string? prompt) =>
        ZoomRequest.For(ZoomModels.Resolve(SelectedModelId), language, prompt);

    public void SelectModel(string modelId)
    {
        var model = ZoomModels.Find(modelId) ?? throw new ArgumentException($"Unknown model: {modelId}");
        SelectedModelId = model.Id;
        _host?.SetSetting("selectedModel", model.Id);
    }

    public Task<IStreamingSession> StartStreamingAsync(string? language, CancellationToken ct) =>
        StartStreamAsync(language, null, ct);

    public Task<IStreamingSession> StartStreamingWithLanguageHintsAndPromptAsync(
        IReadOnlyList<string> languageHints,
        string? prompt,
        CancellationToken ct
    ) =>
        StartStreamAsync(languageHints.FirstOrDefault(static hint => !string.IsNullOrWhiteSpace(hint)), prompt, ct);

    private Task<IStreamingSession> StartStreamAsync(string? language, string? prompt, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var apiKey = RequireKey();
        // ReSharper disable once ConvertIfStatementToReturnStatement -- subjective style; kept as an explicit if.
        if (!SupportsStreaming)
            throw new NotSupportedException("Live transcription is off in the Zoom Scribe settings.");
        return _connectLive(apiKey, RequestFor(language, prompt), ct);
    }

    /// <summary>Recordings, files and dictations without a live session use the Fast mode.</summary>
    public async Task<PluginTranscriptionResult> TranscribeAsync(
        byte[] wavAudio,
        string? language,
        bool translate,
        string? prompt,
        CancellationToken ct
    )
    {
        ct.ThrowIfCancellationRequested();
        var apiKey = RequireKey();
        if (translate)
            throw new NotSupportedException("Zoom Scribe does not support native translation.");
        if (wavAudio.Length == 0)
            throw new ArgumentException("Audio is empty.", nameof(wavAudio));

        var transcription = RequestFor(language, prompt);
        // The Base64 length alone rules out long recordings before they are encoded at all.
        var body = (wavAudio.Length + 2L) / 3 * 4 > MaximumBodyBytes ? null : FastBody(wavAudio, transcription);
        if (body is null || body.Length > MaximumBodyBytes)
            throw new PluginRequestException(
                "The audio is too large for one Zoom Scribe request.",
                PluginRequestFailureKind.RequestTooLarge,
                413
            );

        var started = Stopwatch.StartNew();
        using var request = Request(apiKey, body);
        using var response = await ReadAsync(request, s_requestTimeout, ct);
        var result = ParseFastResult(response.RootElement, transcription);
        _host?.Log(PluginLogLevel.Info, $"Zoom Scribe returned the transcript with {transcription.Model} after {started.ElapsedMilliseconds} ms.");
        return result;
    }

    internal static byte[] FastBody(byte[] wavAudio, ZoomRequest transcription)
    {
        using var stream = new MemoryStream(wavAudio.Length / 3 * 4 + 4096);
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("file", "data:audio/wav;base64," + Convert.ToBase64String(wavAudio));
            writer.WritePropertyName("config");
            JsonSerializer.Serialize(writer, transcription.Config());
            writer.WriteEndObject();
        }

        return stream.ToArray();
    }

    /// <summary>
    ///     The transcript of a Fast response: a nonblank <c>result.text_display</c>, or the segment texts. <c>result.language</c>
    ///     or the segments' language is the detected language; a request with a fixed language reports none.
    /// </summary>
    internal static PluginTranscriptionResult ParseFastResult(JsonElement root, ZoomRequest transcription)
    {
        // Without either transcript form, a split recording would silently lose this piece.
        if (!root.TryGetProperty("result", out var result)
            || result.ValueKind != JsonValueKind.Object)
            throw InvalidResponse();
        var display = OptionalString(result, "text_display");
        if (display is null && !(result.TryGetProperty("segments", out var segmentList) && segmentList.ValueKind == JsonValueKind.Array))
            throw InvalidResponse();

        var segments = new List<PluginTranscriptionSegment>();
        var texts = new List<string>();
        var leading = new List<string>();
        string? segmentLanguage = null;
        if (result.TryGetProperty("segments", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var segment in list.EnumerateArray())
            {
                if (OptionalString(segment, "text")?.Trim() is not { Length: > 0 } text)
                    continue;
                texts.Add(text);
                segmentLanguage ??= NonEmpty(OptionalString(segment, "language"));
                // A segment without times joins the one before it, or the next one at the start, so subtitles keep all text.
                if (Number(segment, "start") is { } start && Number(segment, "end") is { } end && end >= start)
                {
                    segments.Add(new PluginTranscriptionSegment(ZoomText.Join(leading.Append(text)), start, end));
                    leading.Clear();
                }
                else if (segments.Count > 0)
                    segments[^1] = segments[^1] with { Text = ZoomText.Join([segments[^1].Text, text]) };
                else
                    leading.Add(text);
            }
        }

        // Segments without any text and no display text are not silence: silence is an empty transcript.
        if (display is null && texts.Count == 0 && list.GetArrayLength() > 0)
            throw InvalidResponse();

        var transcript = NonEmpty(display) ?? ZoomText.Join(texts);
        var language = NonEmpty(OptionalString(result, "language")) ?? segmentLanguage;
        var duration = Number(root, "duration_sec") ?? (segments.Count > 0 ? segments.Max(static s => s.End) : 0);
        return new PluginTranscriptionResult(
            transcript.Trim(),
            language is null ? transcription.LanguageCode : ZoomModels.LanguageCode(language),
            duration,
            NoSpeechProbability: null
        )
        {
            Segments = segments,
        };
    }

    private static HttpRequestMessage Request(string apiKey, byte[] body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, FastUrl) { Content = new ByteArrayContent(body) };
        request.Headers.Add("Authorization", "Bearer " + apiKey);
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        return request;
    }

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
                throw Rejected((int)response.StatusCode, json, response.Headers.RetryAfter?.Delta);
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
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new PluginRequestException("Zoom Scribe request timed out.", PluginRequestFailureKind.Timeout);
        }
        catch (HttpRequestException ex)
        {
            throw new PluginRequestException("Could not reach Zoom Scribe.", PluginRequestFailureKind.Network, innerException: ex);
        }
    }

    /// <summary>
    ///     The failure for a rejected request. Zoom's errors carry a <c>reason</c> such as <c>UNSUPPORTED_MODEL</c>,
    ///     which the message includes; Zoom's free-text message is left out, so no request content reaches logs.
    /// </summary>
    internal static PluginRequestException Rejected(int status, string body, TimeSpan? retryAfter = null)
    {
        var kind = status switch
        {
            401 => PluginRequestFailureKind.Authentication,
            403 => PluginRequestFailureKind.Permission,
            402 or 429 => PluginRequestFailureKind.RateLimit,
            408 => PluginRequestFailureKind.Timeout,
            413 => PluginRequestFailureKind.RequestTooLarge,
            >= 500 => PluginRequestFailureKind.ServerError,
            _ => PluginRequestFailureKind.InvalidRequest,
        };
        var reason = Reason(body);
        var message = status == 402
            ? "Zoom Scribe declined the request; the account may be out of Build Credits."
            : "Zoom Scribe rejected the request" + (reason is null ? "." : $" ({reason}).");
        // 402 is out of credit: retrying cannot help until the account is topped up.
        return new PluginRequestException(message, kind, status, retryAfter, isTransient: status == 402 ? false : null);
    }

    /// <summary>The <c>reason</c> or <c>code</c> of a Zoom error body, when it is an identifier.</summary>
    internal static string? Reason(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;
            foreach (var name in new[] { "reason", "code" })
            {
                if (!root.TryGetProperty(name, out var field))
                    continue;
                var value = field.ValueKind switch
                {
                    JsonValueKind.String => field.GetString(),
                    JsonValueKind.Number => field.GetRawText(),
                    _ => null,
                };
                if (value is not null && SafeReason().IsMatch(value))
                    return value;
            }
        }
        catch (JsonException)
        {
            // Not JSON: no reason to report.
        }

        return null;
    }

    [GeneratedRegex("^[A-Za-z0-9_.-]{1,64}$")]
    private static partial Regex SafeReason();

    private string RequireKey() =>
        IsConfigured
            ? ApiKey!
            : throw new PluginRequestException(Loc.L("Settings.NotConfiguredApiKeyRequired"), PluginRequestFailureKind.Configuration);

    private static PluginRequestException InvalidResponse() =>
        new("Zoom Scribe returned an invalid or incomplete response.", PluginRequestFailureKind.OutputIncomplete);

    internal static string? OptionalString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var field)
        && field.ValueKind == JsonValueKind.String
            ? field.GetString()
            : null;

    private static string? NonEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static double? Number(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var field)
        && field.ValueKind == JsonValueKind.Number
        && field.TryGetDouble(out var value)
        && double.IsFinite(value)
        && value >= 0
            ? value
            : null;

    private static byte[] KeyCheckBody =>
        """{"file":"data:audio/wav;base64,","config":{"language":"en-US","model":"typewhisper-key-check"}}"""u8.ToArray();

    /// <summary>
    ///     Checks a key without transcribing anything: Zoom answers a request for an unknown model with 400 for a
    ///     valid key and 401 for an invalid one, so the check costs no credits.
    /// </summary>
    internal async Task CheckKeyAsync(string apiKey, CancellationToken ct)
    {
        using var request = Request(apiKey, KeyCheckBody);
        try
        {
            using var _ = await ReadAsync(request, s_keyCheckTimeout, ct);
        }
        catch (PluginRequestException ex) when (ex.HttpStatusCode == 400)
        {
            // The expected answer for a valid key.
        }
    }

    public void Dispose()
    {
        _httpClient.Dispose();
    }

    private IPluginLocalization? _injectedLocalization;

    public void SetLocalization(IPluginLocalization localization) => _injectedLocalization = localization;

    // Prefer the host's localization once activated; fall back to the catalog injected at load so
    // settings labels resolve even when this plugin is disabled.
    internal IPluginLocalization? Loc => _host?.Localization ?? _injectedLocalization;

    internal async Task SetApiKeyAsync(string apiKey)
    {
        var key = string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim();
        if (key is not null && (key.Length > 1024 || key.Any(char.IsControl)))
            throw new ArgumentException("Invalid API key format.", nameof(apiKey));

        // A failed save or delete keeps the previous key active.
        var host = _host;
        if (host is not null)
        {
            if (key is null)
                await host.DeleteSecretAsync("api-key");
            else
                await host.StoreSecretAsync("api-key", key);
        }

        ApiKey = key;
        host?.NotifyCapabilitiesChanged();
    }

    public IReadOnlyList<PluginSettingDefinition> GetSettingDefinitions() =>
        [
            new("api-key", Loc.L("Settings.ApiKey"), true, null, Loc.L("Settings.ApiKeyDescription")),
            new(
                "selectedModel",
                Loc.L("Settings.TranscriptionModel"),
                Description: Loc.L("Settings.ModelDescription"),
                Options: [.. s_models.Select(static model => new PluginSettingOption(model.Id, model.DisplayName))]
            ),
            new(
                TranscriptionModeSettingName,
                Loc.L("Settings.TranscriptionMode"),
                Description: Loc.L("Settings.TranscriptionModeDescription"),
                Options:
                [
                    new PluginSettingOption(ZoomModes.Live, Loc.L("Settings.TranscriptionMode.Live")),
                    new PluginSettingOption(ZoomModes.Batch, Loc.L("Settings.TranscriptionMode.Batch")),
                ]
            ),
        ];

    public Task<string?> GetSettingValueAsync(string key, CancellationToken ct = default) =>
        Task.FromResult(
            key switch
            {
                "api-key" => ApiKey,
                "selectedModel" => SelectedModelId,
                TranscriptionModeSettingName => Mode,
                _ => null,
            }
        );

    public async Task SetSettingValueAsync(string key, string? value, CancellationToken ct = default)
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
            case TranscriptionModeSettingName:
                var mode = ZoomModes.Normalize(value);
                if (mode == Mode)
                    break;
                Mode = mode;
                _host?.SetSetting(TranscriptionModeSettingName, Mode);
                // Live text availability follows this setting.
                _host?.NotifyCapabilitiesChanged();
                break;
        }
    }

    public async Task<PluginSettingsValidationResult?> ValidateAsync(CancellationToken ct = default)
    {
        if (!IsConfigured)
            return new PluginSettingsValidationResult(false, Loc.L("Settings.EnterApiKey"));

        try
        {
            await CheckKeyAsync(ApiKey!, ct);
            return new PluginSettingsValidationResult(true, Loc.L("Settings.ApiKeyValid"));
        }
        catch (PluginRequestException ex) when (ex.FailureKind is PluginRequestFailureKind.Authentication or PluginRequestFailureKind.Permission)
        {
            return new PluginSettingsValidationResult(false, Loc.L("Settings.ApiKeyInvalid"));
        }
        catch (PluginRequestException ex)
        {
            return new PluginSettingsValidationResult(false, Loc.L("Settings.CheckFailed", ex.Message));
        }
    }
}
