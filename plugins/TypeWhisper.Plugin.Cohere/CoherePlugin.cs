// ReSharper disable MemberCanBePrivate.Global
// ReSharper disable UnusedMember.Global
// Plugin types are instantiated by the host via reflection and invoked through plugin interfaces
// and JSON settings binding; the analyzer cannot see those consumers, so these .Global inspections misfire.

using System.Buffers.Binary;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Helpers;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.Plugins.Shared.Transcription;

namespace TypeWhisper.Plugin.Cohere;

public sealed class CoherePlugin
    : ILlmProviderPlugin,
        ITranscriptionEnginePlugin,
        ITranscriptionLanguageSelectionCapabilities,
        IPluginSettingsProvider,
        IPluginLocalizationAware
{
    private const string BaseUrl = "https://api.cohere.com/compatibility";
    private const string TranscriptionUrl = "https://api.cohere.com/v2/audio/transcriptions";
    private const string Transcribe2ModelId = "cohere-transcribe-2.0";
    private const string Transcribe2NanoModelId = "cohere-transcribe-2.0-nano";
    private const string Transcribe032026ModelId = "cohere-transcribe-03-2026";
    private const string AutoLanguage = "auto";

    // Cohere's documented 25 MB limit, read as decimal megabytes to stay on the safe side.
    private const int MaxUploadBytes = 25_000_000;

    // Cohere Transcribe's documented languages, the same for every model.
    private static readonly IReadOnlyList<string> s_transcriptionLanguages =
        ["ar", "de", "el", "en", "es", "fr", "it", "ja", "ko", "nl", "pl", "pt", "vi", "zh"];

    private static readonly IReadOnlyList<PluginModelInfo> s_transcriptionModels =
    [
        new(Transcribe2ModelId, "Cohere Transcribe 2")
        {
            IsRecommended = true,
            LanguageCount = s_transcriptionLanguages.Count,
        },
        new(Transcribe2NanoModelId, "Cohere Transcribe 2 Nano") { LanguageCount = s_transcriptionLanguages.Count },
        new(Transcribe032026ModelId, "Cohere Transcribe 03-2026") { LanguageCount = s_transcriptionLanguages.Count },
    ];

    private readonly HttpClient _httpClient;
    private IPluginHostServices? _host;
    private string? _apiKey;
    private bool _streamResponses = true;
    private volatile string _selectedModelId = Transcribe2ModelId;

    public CoherePlugin()
        : this(new HttpClient { Timeout = TimeSpan.FromSeconds(120) })
    {
    }

    internal CoherePlugin(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public string PluginId => "com.typewhisper.cohere";
    public string PluginName => "Cohere";
    public string PluginVersion => PluginBuildInfo.Version;

    public async Task ActivateAsync(IPluginHostServices host)
    {
        _host = host;
        _apiKey = await host.LoadSecretAsync("apiKey");
        _streamResponses = host.GetSetting<bool?>(LlmStreamingSettings.StreamResponsesSettingKey) ?? true;
        host.Log(PluginLogLevel.Info, $"Activated (configured={IsAvailable})");
    }

    public Task DeactivateAsync()
    {
        _host = null;
        return Task.CompletedTask;
    }

    public string ProviderName => "Cohere";
    public bool IsAvailable => !string.IsNullOrEmpty(_apiKey);

    public string ProviderId => "cohere";
    public string ProviderDisplayName => "Cohere";
    public bool IsConfigured => IsAvailable;
    public IReadOnlyList<PluginModelInfo> TranscriptionModels => s_transcriptionModels;
    public string SelectedModelId => _selectedModelId;
    public bool SupportsTranslation => false;
    public LanguageSelectionSupport AutomaticDetectionSupport =>
        DetectsLanguage(_selectedModelId) ? LanguageSelectionSupport.Supported : LanguageSelectionSupport.Unsupported;
    public LanguageSelectionSupport ExplicitSelectionSupport => LanguageSelectionSupport.Supported;
    public IReadOnlyList<string> SupportedLanguages => s_transcriptionLanguages;

    private IPluginLocalization? _injectedLocalization;

    public void SetLocalization(IPluginLocalization localization) =>
        _injectedLocalization = localization;

    // Prefer the host's localization once activated; fall back to the catalog
    // injected at load so settings labels/validation resolve even when this
    // plugin is disabled (never activated, so _host is null).
    internal IPluginLocalization? Loc => _host?.Localization ?? _injectedLocalization;

    public IReadOnlyList<PluginModelInfo> SupportedModels { get; } =
    [new("command-a-03-2025", "Command A") { IsRecommended = true }];

    public async Task<string> ProcessAsync(
        string systemPrompt,
        string userText,
        string model,
        CancellationToken ct
    )
    {
        if (!IsAvailable)
            throw new PluginRequestException(Loc.L("Settings.ApiKeyNotConfigured"), PluginRequestFailureKind.Configuration);

        return await OpenAiChatHelper.SendChatCompletionAsync(
            _httpClient,
            BaseUrl,
            _apiKey!,
            model,
            systemPrompt,
            userText,
            ct
        );
    }

    public bool StreamsResponse(string model) => _streamResponses;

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

        if (!IsAvailable)
            throw new PluginRequestException(Loc.L("Settings.ApiKeyNotConfigured"), PluginRequestFailureKind.Configuration);

        var source = OpenAiChatHelper.SendChatCompletionStreamingAsync(
            _httpClient,
            BaseUrl,
            _apiKey!,
            model,
            systemPrompt,
            userText,
            ct
        );

        await foreach (var delta in source)
            yield return delta;
    }

    public void SelectModel(string modelId)
    {
        if (!IsKnownModel(modelId))
            throw new ArgumentException($"Unknown model: {modelId}");
        if (modelId == _selectedModelId)
            return;

        // The host saves the choice and selects it again on every model load.
        _selectedModelId = modelId;
        _host?.NotifyCapabilitiesChanged();
    }

    private static bool IsKnownModel(string modelId) => s_transcriptionModels.Any(model => model.Id == modelId);

    // 03-2026 rejects language=auto, verbose_json (400) and transcript_mode (422); the others take all three.
    private static bool DetectsLanguage(string modelId) => modelId != Transcribe032026ModelId;

    public async Task<PluginTranscriptionResult> TranscribeAsync(
        byte[] wavAudio,
        string? language,
        bool translate,
        string? prompt,
        CancellationToken ct
    )
    {
        if (translate)
            throw new NotSupportedException("Translation is not supported by the Cohere plugin.");

        var model = _selectedModelId;
        // Defense in depth: the host invoker already rejects Auto for 03-2026 and folds regional tags to base codes.
        var languageCode = ResolveTranscriptionLanguage(model, language);

        if (!IsAvailable)
            throw new PluginRequestException(Loc.L("Settings.ApiKeyNotConfigured"), PluginRequestFailureKind.Configuration);

        if (wavAudio.Length > MaxUploadBytes)
            throw new PluginRequestException(Loc.L("Errors.RecordingTooLarge"), PluginRequestFailureKind.RequestTooLarge);

        // Cohere rejects the upload unless every text field precedes the file part.
        using var content = new MultipartFormDataContent();
        content.Add(new StringContent(model), "model");
        content.Add(new StringContent(languageCode), "language");
        if (DetectsLanguage(model))
        {
            content.Add(new StringContent("clean"), "transcript_mode");
            content.Add(new StringContent("verbose_json"), "response_format");
            content.Add(new StringContent("word"), "timestamp_granularities[]");
        }

        var file = new ByteArrayContent(wavAudio);
        file.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        content.Add(file, "file", "audio.wav");

        using var request = new HttpRequestMessage(HttpMethod.Post, TranscriptionUrl);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
        request.Content = content;

        using var response = await OpenAiApiHelper.SendWithErrorHandlingAsync(_httpClient, request, ct);
        var json = await OpenAiApiHelper.ReadBodyWithErrorHandlingAsync(
            () => response.Content.ReadAsStringAsync(ct), ct);

        return ParseTranscription(json, wavAudio);
    }

    private string ResolveTranscriptionLanguage(string model, string? language)
    {
        var trimmed = language?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Equals(AutoLanguage, StringComparison.OrdinalIgnoreCase))
        {
            return DetectsLanguage(model)
                ? AutoLanguage
                : throw new LanguageSelectionNotSupportedException(ProviderId, model, LanguageSelection.Automatic);
        }

        var baseCode = trimmed.Split('-', '_')[0].ToLowerInvariant();
        return s_transcriptionLanguages.Contains(baseCode)
            ? baseCode
            : throw new NotSupportedException($"Cohere Transcribe does not support the language '{trimmed}'.");
    }

    // Cohere reports no detected language, so none is returned.
    private static PluginTranscriptionResult ParseTranscription(string json, byte[] wavAudio)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw InvalidTranscriptionResponse(ex);
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (
                root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("text", out var text)
                || text.ValueKind != JsonValueKind.String
            )
                throw InvalidTranscriptionResponse(null);

            var transcript = text.GetString()!.Trim();
            var segments = ParseSegments(root);
            var (cues, timings) = WordCues.Build(ReadWords(root), transcript);

            // verbose_json carries the duration; the plain answer has only the text.
            return new PluginTranscriptionResult(
                transcript,
                DetectedLanguage: null,
                Seconds(root, "duration") ?? CalculateWavDurationSeconds(wavAudio)
            )
            {
                // Cohere documents segments but sends an empty list.
                Segments = segments.Count > 0 ? segments : cues,
                TokenTimings = timings,
            };
        }
    }

    private static List<WordCues.Word> ReadWords(JsonElement root)
    {
        var result = new List<WordCues.Word>();
        if (!root.TryGetProperty("words", out var words) || words.ValueKind != JsonValueKind.Array)
            return result;

        foreach (var word in words.EnumerateArray())
        {
            if (TrimmedText(word, "word") is { } text)
                result.Add(new WordCues.Word(text, Milliseconds(word, "start"), Milliseconds(word, "end")));
        }

        return result;

        // Rounded, so that 0.07 s is 70 ms and not 70.00000000000001.
        static double? Milliseconds(JsonElement word, string name) =>
            Seconds(word, name) is { } seconds ? Math.Round(seconds * 1000) : null;
    }

    // A malformed segment is skipped: the text is complete without its times.
    private static List<PluginTranscriptionSegment> ParseSegments(JsonElement root)
    {
        if (!root.TryGetProperty("segments", out var segments) || segments.ValueKind != JsonValueKind.Array)
            return [];

        var result = new List<PluginTranscriptionSegment>();
        foreach (var segment in segments.EnumerateArray())
        {
            if (TrimmedText(segment, "text") is { } text
                && Seconds(segment, "start") is { } start
                && Seconds(segment, "end") is { } end
                && end >= start)
                result.Add(new PluginTranscriptionSegment(text, start, end));
        }

        return result;
    }

    private static string? TrimmedText(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
        && value.GetString()!.Trim() is { Length: > 0 } text
            ? text
            : null;

    // Cohere sends the duration as a string ("3.779") and word times as numbers; accept both.
    private static double? Seconds(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
            return null;

        double? parsed = value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetDouble(out var number) => number,
            JsonValueKind.String when double.TryParse(
                value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var text) => text,
            _ => null,
        };
        return parsed is { } seconds && double.IsFinite(seconds) && seconds >= 0 ? seconds : null;
    }

    private static PluginRequestException InvalidTranscriptionResponse(Exception? inner) =>
        new(
            "Invalid Cohere transcription response: required field 'text' must be a string.",
            PluginRequestFailureKind.OutputIncomplete,
            innerException: inner
        );

    // Bounded chunk walk, so a truncated or hostile header cannot loop forever.
    internal static double CalculateWavDurationSeconds(byte[] wavAudio)
    {
        if (wavAudio.Length < 12
            || Encoding.ASCII.GetString(wavAudio, 0, 4) != "RIFF"
            || Encoding.ASCII.GetString(wavAudio, 8, 4) != "WAVE")
        {
            return 0;
        }

        var byteRate = 0;
        var dataSize = 0;
        for (var offset = 12; offset <= wavAudio.Length - 8;)
        {
            var chunkId = Encoding.ASCII.GetString(wavAudio, offset, 4);
            // Unsigned, because FFmpeg streaming to a pipe writes 0xFFFFFFFF ("unknown length")
            // for the data chunk; it is clamped to the bytes actually present below.
            var chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(wavAudio.AsSpan(offset + 4, 4));
            var dataStart = offset + 8;
            switch (chunkId)
            {
                case "fmt " when chunkSize >= 12 && dataStart <= wavAudio.Length - 12:
                    byteRate = BinaryPrimitives.ReadInt32LittleEndian(wavAudio.AsSpan(dataStart + 8, 4));
                    break;
                case "data":
                    dataSize = (int)Math.Min(chunkSize, (uint)(wavAudio.Length - dataStart));
                    break;
            }

            var paddedChunkSize = (long)chunkSize + (chunkSize & 1);
            if (paddedChunkSize > wavAudio.Length - (long)dataStart)
                break;
            offset = dataStart + (int)paddedChunkSize;
        }

        return byteRate > 0 && dataSize > 0 ? dataSize / (double)byteRate : 0;
    }

    internal async Task SetApiKeyAsync(string apiKey)
    {
        _apiKey = string.IsNullOrWhiteSpace(apiKey) ? null : apiKey;
        if (_host is not null)
        {
            if (string.IsNullOrWhiteSpace(apiKey))
                await _host.DeleteSecretAsync("apiKey");
            else
                await _host.StoreSecretAsync("apiKey", apiKey);

            _host.NotifyCapabilitiesChanged();
        }
    }

    internal async Task<bool> ValidateApiKeyAsync(string apiKey, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{BaseUrl}/v1/models");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        try
        {
            using var response = await _httpClient.SendAsync(request, ct);
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public IReadOnlyList<PluginSettingDefinition> GetSettingDefinitions() =>
        [
            new(
                Key: "apiKey",
                Label: Loc.L("Settings.ApiKey"),
                IsSecret: true,
                Placeholder: "co-...",
                Description: Loc.L("Settings.ApiKeyDescription")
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
                "apiKey" => _apiKey,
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
            case "apiKey":
                await SetApiKeyAsync(value ?? string.Empty);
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
        if (string.IsNullOrWhiteSpace(_apiKey))
            return new PluginSettingsValidationResult(false, Loc.L("Settings.EnterApiKey"));

        var valid = await ValidateApiKeyAsync(_apiKey, ct);
        return valid
            ? new PluginSettingsValidationResult(true, Loc.L("Settings.ApiKeyValid"))
            : new PluginSettingsValidationResult(false, Loc.L("Settings.ApiKeyInvalid"));
    }

    public void Dispose() => _httpClient.Dispose();
}
