// ReSharper disable MemberCanBePrivate.Global
// ReSharper disable UnusedMember.Global
// Plugin types are instantiated by the host via reflection and invoked through plugin interfaces
// and JSON settings binding; the analyzer cannot see those consumers, so these .Global inspections misfire.

using System.ComponentModel;
using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;
using TypeWhisper.Plugins.Shared.Net;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Helpers;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.PluginSDK.WebSockets;
using TypeWhisper.Plugins.Shared.Catalog;
using TypeWhisper.Plugins.Shared.OpenAi;

namespace TypeWhisper.Plugin.OpenAi;

public sealed class OpenAiPlugin
    : ITranscriptionEnginePlugin,
        ITranscriptionLanguageSelectionCapabilities,
        ILlmProviderPlugin,
        ITtsProviderPlugin,
        IPluginSettingsProvider,
        IModelCatalogProvider,
        IPluginLocalizationAware
{
    private const string BaseUrl = "https://api.openai.com";
    private const string ChatGptModelsEndpoint = "https://api.openai.com/v1/models";
    private const string FetchedTranscriptionModelsSettingName = "fetchedTranscriptionModels";
    private const string FetchedChatGptModelsSettingName = "fetchedChatGPTModels";
    private const string ApiKeySecretName = "api-key";
    private const string SelectedModelSettingName = "selectedModel";
    private const string SelectedLlmModelSettingName = "selectedLLMModel";
    private const string SelectedChatGptModelSettingName = "selectedChatGPTModel";
    private const string ReasoningEffortSettingName = "reasoningEffort";
    private const string SelectedVoiceSettingName = "selectedVoice";
    private const string TtsInstructionsSettingName = "ttsInstructions";
    private const string FetchedLlmModelsSettingName = "fetchedLLMModels";
    private const string ApiModelsFetchedAtSettingName = "fetchedApiModelsAtUtc";
    private const string AuthModeSettingName = "authMode";
    private const string ForgetChatGptLoginSettingName = "forgetChatGptLogin";
    private const string OAuthAccessTokenSecretName = "oauth-access-token";
    private const string OAuthRefreshTokenSecretName = "oauth-refresh-token";
    private const string OAuthIdTokenSecretName = "oauth-id-token";
    private const string OAuthAccountIdSettingName = "oauthAccountID";
    private const string OAuthPlanTypeSettingName = "oauthPlanType";
    private const string OAuthExpiresAtSettingName = "oauthExpiresAt";
    private const string OAuthClientIdSettingName = "oauthClientId";
    private const string OAuthHostIdSettingName = "oauthHostId";
    private const string OAuthGrantedScopesSettingName = "oauthGrantedScopes";
    private const string OAuthPlanConsentDeclinedSettingName = "oauthPlanConsentDeclined";
    private const string TemperatureModeSettingName = "llmTemperatureMode";
    private const string TemperatureValueSettingName = "llmTemperatureValue";
    private const string TemperatureModeProviderDefault = "providerDefault";
    private const string TemperatureModeCustom = "custom";

    private static readonly DictionaryTermsBudget s_dictionaryBudget = new(MaxTotalChars: 600);

    private static readonly JsonSerializerOptions s_jsonReadOptions =
        new() { PropertyNameCaseInsensitive = true };

    private readonly HttpClient _httpClient;
    private readonly HttpClient _textClient;
    private readonly Func<string, IOpenAiOAuthCallbackServer> _oauthServerFactory;
    private readonly IWebSocketTransportFactory? _transportFactory;
    private readonly Lock _catalogCredentialLock = new();
    private readonly ModelCatalogAutoRefresh _modelRefresh;
    private long _credentialRevision;
    private readonly TimeProvider _clock;
    private IPluginHostServices? _host;
    // The saved choice; SelectedModelEntry resolves it against the current list.
    private string? _preferredTranscriptionModelId;
    private List<OpenAiFetchedModel> _fetchedTranscriptionModels = [];
    private List<OpenAiChatGptModel> _fetchedChatGptModels = [];
    private List<TranscriptionModelEntry> _availableTranscriptionModelEntries = [];
    private string? _selectedVoiceId;
    private List<OpenAiFetchedModel> _fetchedLlmModels = [];
    private readonly SemaphoreSlim _oauthCredentialGate = new(1, 1);
    private OAuthCredentialSnapshot _oauthCredentials = OAuthCredentialSnapshot.Empty;
    private bool _forgetChatGptLogin;
    // The saved registration was last granted without plan usage; a plain re-auth would skip consent.
    private bool _planConsentDeclined;
    private bool _streamResponses = true;

    // OpenAI's announced shutdown dates; GPT Transcribe and GPT Live Transcribe replace these models.
    private static readonly Dictionary<string, DateOnly> s_transcriptionShutdowns = new(StringComparer.OrdinalIgnoreCase)
    {
        ["gpt-4o-mini-transcribe-2025-03-20"] = new DateOnly(2027, 1, 20),
        ["whisper-1"] = new DateOnly(2027, 2, 26),
        ["gpt-4o-transcribe"] = new DateOnly(2027, 2, 26),
        ["gpt-4o-mini-transcribe"] = new DateOnly(2027, 2, 26),
        ["gpt-4o-mini-transcribe-2025-12-15"] = new DateOnly(2027, 2, 26),
    };

    private static readonly IReadOnlyList<TranscriptionModelEntry> s_fallbackTranscriptionModelEntries =
    [
        new(
            "gpt-transcribe",
            "GPT Transcribe",
            "gpt-transcribe",
            ResponseFormat: null,
            SupportsTranslation: false,
            LanguageFormat: TranscriptionLanguageFormat.Plural),
        new("whisper-1", "Whisper 1", "whisper-1", "verbose_json", SupportsTranslation: true),
        new("gpt-4o-transcribe", "GPT-4o Transcribe", "gpt-4o-transcribe", "json", SupportsTranslation: false),
        new("gpt-4o-mini-transcribe", "GPT-4o Mini Transcribe", "gpt-4o-mini-transcribe", "json", SupportsTranslation: false),
        new(
            OpenAiRealtimeStreamingSession.LiveModelId,
            "GPT Live Transcribe",
            OpenAiRealtimeStreamingSession.LiveModelId,
            "json",
            SupportsTranslation: false,
            Transport: TranscriptionTransport.Realtime,
            LanguageFormat: TranscriptionLanguageFormat.Plural),
        new(
            OpenAiRealtimeStreamingSession.LegacyModelId,
            "GPT Realtime Whisper",
            OpenAiRealtimeStreamingSession.LegacyModelId,
            "json",
            SupportsTranslation: false,
            Transport: TranscriptionTransport.Realtime),
    ];

    // GPT-4.1 Nano and o4-mini are left out: OpenAI shut both down on 23 October 2026.
    private static readonly IReadOnlyList<PluginModelInfo> s_fallbackLlmModels =
    [
        new("gpt-5.5", "GPT-5.5"),
        new("gpt-4.1-mini", "GPT-4.1 Mini"),
        new("gpt-4.1", "GPT-4.1"),
        new("gpt-4o", "GPT-4o"),
        new("gpt-4o-mini", "GPT-4o Mini"),
    ];

    private static readonly IReadOnlyList<PluginModelInfo> s_fallbackChatGptModels =
    [
        new("gpt-5.5", "GPT-5.5"),
        new("gpt-5.4", "GPT-5.4"),
        new("gpt-5.4-mini", "GPT-5.4 Mini"),
        new("gpt-5.4-nano", "GPT-5.4 Nano"),
        new("gpt-5.2", "GPT-5.2"),
    ];

    public OpenAiPlugin()
        : this(
            CreateHttpClient(),
            refreshModelsAutomatically: ModelCatalogAutoRefresh.AllowedInThisProcess,
            textClient: NoRedirectHttp.CreateTextClient())
    {
    }

    // Tests keep the background refresh off unless they opt in, so they never reach OpenAI.
    internal OpenAiPlugin(HttpClient httpClient, IWebSocketTransportFactory? transportFactory = null,
        Func<string, IOpenAiOAuthCallbackServer>? oauthServerFactory = null,
        bool refreshModelsAutomatically = false, TimeProvider? clock = null, HttpClient? textClient = null)
    {
        _modelRefresh = new ModelCatalogAutoRefresh(refreshModelsAutomatically, clock);
        _httpClient = httpClient;
        _textClient = textClient ?? httpClient;
        _transportFactory = transportFactory;
        _clock = clock ?? TimeProvider.System;
        _oauthServerFactory = oauthServerFactory ?? (state => new OpenAiLoopbackOAuthServer(state));
    }

    // ITypeWhisperPlugin

    public string PluginId => "com.typewhisper.openai";
    public string PluginName => "OpenAI / ChatGPT";
    public string PluginVersion => PluginBuildInfo.Version;

    public async Task ActivateAsync(IPluginHostServices host)
    {
        _host = host;
        ApiKey = NormalizeApiKey(await host.LoadSecretAsync(ApiKeySecretName));

        await _oauthCredentialGate.WaitAsync();
        try
        {
            Volatile.Write(
                ref _oauthCredentials,
                new OAuthCredentialSnapshot(
                    NormalizeApiKey(await host.LoadSecretAsync(OAuthAccessTokenSecretName)),
                    NormalizeApiKey(await host.LoadSecretAsync(OAuthRefreshTokenSecretName)),
                    NormalizeApiKey(await host.LoadSecretAsync(OAuthIdTokenSecretName)),
                    host.GetSetting<string>(OAuthAccountIdSettingName),
                    host.GetSetting<string>(OAuthPlanTypeSettingName),
                    LoadExpiresAt(host),
                    host.GetSetting<string>(OAuthClientIdSettingName),
                    host.GetSetting<string>(OAuthGrantedScopesSettingName) ?? ""
                ));
        }
        finally
        {
            _oauthCredentialGate.Release();
        }

        _planConsentDeclined = host.GetSetting<bool>(OAuthPlanConsentDeclinedSettingName);
        AuthMode = OpenAiAuthModeExtensions.Parse(host.GetSetting<string>(AuthModeSettingName));
        var rawApiKeySelection = host.GetSetting<string>(SelectedLlmModelSettingName);
        _selectedApiKeyModelId = NormalizeModelSelection(rawApiKeySelection);
        var rawChatGptSelection = host.GetSetting<string>(SelectedChatGptModelSettingName);
        _selectedChatGptModelId = NormalizeModelSelection(rawChatGptSelection);
        var migratedChatGptSelection = false;
        if (rawChatGptSelection is null && AuthMode == OpenAiAuthMode.ChatGpt && rawApiKeySelection is not null)
        {
            _selectedChatGptModelId = _selectedApiKeyModelId;
            migratedChatGptSelection = true;
        }
        // A saved retired voice stays, so speech asks for a new voice instead of switching silently.
        var savedVoice = host.GetSetting<string>(SelectedVoiceSettingName);
        _selectedVoiceId = IsRetiredVoice(savedVoice) ? savedVoice : NormalizeVoiceId(savedVoice);
        TtsInstructions = host.GetSetting<string>(TtsInstructionsSettingName) ?? "";
        ReasoningEffort = NormalizeReasoningEffort(host.GetSetting<string>(ReasoningEffortSettingName));
        // Element-nullable: a hand-edited settings file can deserialize null list entries.
        var cachedLlmModels = host.GetSetting<List<OpenAiFetchedModel?>>(FetchedLlmModelsSettingName);
        _fetchedLlmModels = SanitizeApiModels(cachedLlmModels);
        TemperatureMode = NormalizeTemperatureMode(host.GetSetting<string>(TemperatureModeSettingName));
        TemperatureValue = NormalizeTemperatureValue(host.GetSetting<double?>(TemperatureValueSettingName));
        _streamResponses = host.GetSetting<bool?>(LlmStreamingSettings.StreamResponsesSettingKey) ?? true;

        _fetchedTranscriptionModels = SanitizeApiModels(host.GetSetting<List<OpenAiFetchedModel>>(FetchedTranscriptionModelsSettingName));
        var cachedChatGptModels = host.GetSetting<List<OpenAiChatGptModel?>>(FetchedChatGptModelsSettingName);
        _fetchedChatGptModels = SanitizeChatGptModels(cachedChatGptModels);
        var removedLlmModelIds = (cachedLlmModels ?? []).OfType<OpenAiFetchedModel>()
            .Select(model => model.Id)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim())
            .Except(_fetchedLlmModels.Select(model => model.Id), StringComparer.OrdinalIgnoreCase)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var removedChatGptModelIds = (cachedChatGptModels ?? []).OfType<OpenAiChatGptModel>()
            .Select(model => model.Slug)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim())
            .Except(_fetchedChatGptModels.Select(model => model.Slug), StringComparer.OrdinalIgnoreCase)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // An id the sanitizer just rejected must not survive unknown-id preservation.
        if (_selectedApiKeyModelId is not null && removedLlmModelIds.Contains(_selectedApiKeyModelId))
            _selectedApiKeyModelId = null;
        if (_selectedChatGptModelId is not null && removedChatGptModelIds.Contains(_selectedChatGptModelId))
            _selectedChatGptModelId = null;
        ApplyTranscriptionCatalog(_fetchedTranscriptionModels);
        _preferredTranscriptionModelId =
            host.GetSetting<string>(SelectedModelSettingName) ?? s_fallbackTranscriptionModelEntries[0].Id;
        ApiModelsFetchedAt = host.GetSetting<DateTimeOffset?>(ApiModelsFetchedAtSettingName);
        if (migratedChatGptSelection)
        {
            _selectedChatGptModelId = ResolveLlmModel(OpenAiAuthMode.ChatGpt);
            host.SetSetting(SelectedChatGptModelSettingName, _selectedChatGptModelId);
        }
        host.Log(PluginLogLevel.Info, $"Activated (configured={IsConfigured})");
        lock (_catalogCredentialLock)
            StartApiModelRefreshIfStale();
        // The app often runs for days without activating plugins again.
        _modelRefresh.StartRechecks(RecheckApiModels);
    }

    public Task DeactivateAsync()
    {
        lock (_catalogCredentialLock)
        {
            _modelRefresh.StopRechecks();
            _modelRefresh.Cancel();
            _credentialRevision++;
            _host = null;
        }

        return Task.CompletedTask;
    }

    // ITranscriptionEnginePlugin

    public string ProviderId => "openai";
    public string ProviderDisplayName => "OpenAI / ChatGPT";
    public bool IsConfigured => !string.IsNullOrEmpty(ApiKey);

    public IReadOnlyList<PluginModelInfo> TranscriptionModels =>
        AvailableTranscriptionModelEntries.Select(m => new PluginModelInfo(m.Id, m.DisplayName)).ToList();

    public bool SupportsLanguageHints => SelectedModelEntry is { LanguageFormat: TranscriptionLanguageFormat.Plural };

    public DictionaryTermsBudget DictionaryTermsBudget => s_dictionaryBudget;

    public bool SupportsStructuredDictionaryTerms => true;

    public string? SelectedModelId => SelectedModelEntry?.Id;

    public string TranscriptionModelForUnlistedSelection(string modelId) => ResolveTranscriptionModel(modelId).Id;

    public bool SupportsTranslation =>
        IsConfigured && SelectedModelEntry is { SupportsTranslation: true };

    public LanguageSelectionSupport AutomaticDetectionSupport => LanguageSelectionSupport.Supported;
    public LanguageSelectionSupport ExplicitSelectionSupport => LanguageSelectionSupport.Supported;

    // Realtime streaming uses an API-key-authenticated WebSocket. ChatGPT
    // OAuth tokens are scoped for the consumer chat backend and 401 at
    // wss://api.openai.com/v1/realtime, so we gate streaming off when the
    // user is in OAuth mode even with the realtime model selected.
    public bool SupportsStreaming =>
        IsConfigured
        && AuthMode != OpenAiAuthMode.ChatGpt
        && SelectedModelEntry is { SupportsStreaming: true };

    public void SelectModel(string modelId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        var requested = modelId.Trim();
        // The app selects its own saved model before each dictation, so an unlisted one is kept, not replaced.
        // An API call that names only the engine selects the model in use, which may only stand in for the saved one.
        if (_preferredTranscriptionModelId is not null
            && !string.Equals(_preferredTranscriptionModelId, requested, StringComparison.OrdinalIgnoreCase)
            && string.Equals(SelectedModelId, requested, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _preferredTranscriptionModelId = requested;
        _host?.SetSetting(SelectedModelSettingName, _preferredTranscriptionModelId);
    }

    public Task<PluginTranscriptionResult> TranscribeAsync(
        byte[] wavAudio, string? language, bool translate, string? prompt, CancellationToken ct) =>
        TranscribeWithLanguageHintsAsync(
            wavAudio,
            NormalizeLanguage(language) is { } normalizedLanguage ? [normalizedLanguage] : [],
            translate,
            prompt,
            ct);

    public Task<PluginTranscriptionResult> TranscribeStreamingWithLanguageHintsAsync(
        byte[] wavAudio, IReadOnlyList<string> languageHints, bool translate, string? prompt,
        Func<string, bool> onProgress, CancellationToken ct) =>
        TranscribeWithLanguageHintsAsync(wavAudio, languageHints, translate, prompt, ct);

    public async Task<PluginTranscriptionResult> TranscribeWithLanguageHintsAsync(
        byte[] wavAudio,
        IReadOnlyList<string> languageHints,
        bool translate,
        string? prompt,
        CancellationToken ct)
    {
        if (!IsConfigured || SelectedModelEntry is not { } entry)
            throw new PluginRequestException("Plugin not configured. API key and model required.", PluginRequestFailureKind.Configuration);

        if (translate && !entry.SupportsTranslation)
            throw new InvalidOperationException(Loc.L("Settings.TranslationUnsupported", entry.DisplayName));

        var (promptText, keywords) = SplitPrompt(entry, prompt);
        var normalizedLanguageHints = NormalizeLanguageHints(languageHints);
        if (entry.Transport == TranscriptionTransport.Realtime)
        {
            return await OpenAiRealtimeStreamingSession.TranscribeWavAsync(
                ApiKey!,
                entry.ApiModelName,
                wavAudio,
                normalizedLanguageHints,
                promptText,
                ct,
                keywords);
        }

        if (entry.LanguageFormat == TranscriptionLanguageFormat.Plural)
        {
            return await OpenAiTranscriptionClient.TranscribeAsync(
                _httpClient,
                BaseUrl,
                ApiKey!,
                entry.ApiModelName,
                wavAudio,
                normalizedLanguageHints,
                entry.ResponseFormat,
                promptText,
                keywords,
                ct);
        }

        return await OpenAiTranscriptionHelper.TranscribeAsync(
            _httpClient,
            BaseUrl,
            ApiKey!,
            entry.ApiModelName,
            wavAudio,
            normalizedLanguageHints.Count > 0 ? normalizedLanguageHints[0] : null,
            translate,
            entry.ResponseFormat ?? "json",
            ct,
            promptText);
    }

    public Task<IStreamingSession> StartStreamingAsync(string? language, CancellationToken ct) =>
        StartStreamingWithLanguageHintsAsync(
            NormalizeLanguage(language) is { } normalizedLanguage ? [normalizedLanguage] : [],
            ct);

    public Task<IStreamingSession> StartStreamingWithLanguageHintsAsync(
        IReadOnlyList<string> languageHints,
        CancellationToken ct) =>
        StartStreamingWithLanguageHintsAndPromptAsync(languageHints, null, ct);

    public async Task<IStreamingSession> StartStreamingWithLanguageHintsAndPromptAsync(
        IReadOnlyList<string> languageHints,
        string? prompt,
        CancellationToken ct)
    {
        if (AuthMode == OpenAiAuthMode.ChatGpt)
            throw new InvalidOperationException(Loc.L("Settings.StreamingRequiresApiKeyMode"));
        if (!IsConfigured)
            throw new PluginRequestException(Loc.L("Settings.ApiKeyNotConfigured"), PluginRequestFailureKind.Configuration);
        if (SelectedModelEntry is not { Transport: TranscriptionTransport.Realtime } entry)
            throw new NotSupportedException(Loc.L("Settings.StreamingRequiresRealtimeModel"));

        var (promptText, keywords) = SplitPrompt(entry, prompt);
        return await OpenAiRealtimeStreamingSession.ConnectAsync(
            OpenAiRealtimeStreamingSession.OpenAiRealtimeEndpoint,
            OpenAiRealtimeStreamingSession.CreateRealtimeHeaders(ApiKey!),
            entry.ApiModelName,
            NormalizeLanguageHints(languageHints),
            promptText,
            useServerVad: true,
            realtimeProtocol: "auto",
            ct,
            _transportFactory,
            keywords);
    }

    // GPT Transcribe and GPT Live Transcribe take terms as keywords; older models read only the prompt.
    // OpenAI rejects keywords containing '<', '>' or a line break, so those terms go into the prompt.
    // Control characters and Unicode line/paragraph separators are treated as line breaks.
    private static (string? Prompt, IReadOnlyList<string> Keywords) SplitPrompt(
        TranscriptionModelEntry entry,
        string? prompt)
    {
        var parsed = PluginTranscriptionPrompt.Parse(prompt);
        if (entry.LanguageFormat != TranscriptionLanguageFormat.Plural)
            return (parsed.ToPlainText(), []);

        var keywords = new List<string>();
        var promptTerms = new List<string>();
        foreach (var term in parsed.DictionaryTerms)
            (term.Any(IsInvalidKeywordChar) ? promptTerms : keywords).Add(term);

        var promptText = promptTerms.Count == 0 ? parsed.Text
            : parsed.Text is null ? string.Join(", ", promptTerms)
            : parsed.Text + Environment.NewLine + string.Join(", ", promptTerms);
        return (promptText, keywords);
    }

    private static bool IsInvalidKeywordChar(char c) =>
        c is '<' or '>'
        || char.IsControl(c)
        || char.GetUnicodeCategory(c) is UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;

    // ILlmProviderPlugin

    public string ProviderName => "OpenAI";

    public bool IsAvailable => AuthMode switch
    {
        OpenAiAuthMode.ChatGpt => HasChatGptCredentials && HasChatGptPlanPermission,
        _ => IsConfigured,
    };

    public IReadOnlyList<PluginModelInfo> SupportedModels =>
        GetSupportedModels(AuthMode);

    private IReadOnlyList<PluginModelInfo> GetSupportedModels(OpenAiAuthMode mode) =>
        mode == OpenAiAuthMode.ChatGpt
            ? AvailableChatGptModels
            // Read once: a refresh can replace the list meanwhile.
            : _fetchedLlmModels is { Count: > 0 } models
                ? models.Select(model => new PluginModelInfo(model.Id, model.Id)).ToList()
                : s_fallbackLlmModels;

    public async Task<string> ProcessAsync(
        string systemPrompt,
        string userText,
        string model,
        CancellationToken ct
    )
    {
        var modelId = string.IsNullOrWhiteSpace(model)
            ? SelectedLlmModelId
            : model;

        if (AuthMode == OpenAiAuthMode.ChatGpt)
        {
            var credentials = await ValidOAuthCredentialsAsync(ct);
            var client = new OpenAiChatGptClient(
                _textClient,
                credentials.AccessToken!,
                Loc
            );
            return await client.ProcessAsync(
                systemPrompt,
                userText,
                modelId,
                SupportsReasoningEffort(modelId) ? ReasoningEffort : null,
                ct);
        }

        if (!IsConfigured)
            throw new PluginRequestException(Loc.L("Settings.ApiKeyNotConfigured"), PluginRequestFailureKind.Configuration);

        // ReSharper disable once InvertIf -- subjective nesting-style suggestion; kept as-is.
        if (UsesResponsesApi(modelId))
        {
            var client = new OpenAiResponsesClient(_textClient, BaseUrl, ApiKey!);
            return await client.ProcessAsync(
                systemPrompt,
                userText,
                modelId,
                SupportsReasoningEffort(modelId) ? MapApiReasoningEffort(ReasoningEffort) : null,
                ct);
        }

        return await OpenAiChatHelper.SendChatCompletionAsync(
            _textClient,
            BaseUrl,
            ApiKey!,
            modelId,
            systemPrompt,
            userText,
            new OpenAiChatRequestOptions
            {
                ProviderName = "OpenAI",
                MaxOutputTokens = 2048,
                MaxOutputTokenParameter = OutputTokenParameter(modelId),
                ReasoningEffort = SupportsReasoningEffort(modelId) ? ReasoningEffort : null,
                Temperature = ResolvedTemperature(modelId),
            },
            ct
        );
    }

    // Self-gated per the C7 per-provider toggle. Also bulk-yield the
    // ChatGPT-OAuth and Responses-API sub-paths: only /v1/chat/completions has
    // a streaming reader so far (the shared helper). The other two stay
    // byte-identical to ProcessAsync — see the C7 Phase 3 doc's scope note.
    public bool StreamsResponse(string model) =>
        _streamResponses
        && AuthMode != OpenAiAuthMode.ChatGpt
        && !UsesResponsesApi(ResolveLlmModelId(model));

    private string ResolveLlmModelId(string model) =>
        string.IsNullOrWhiteSpace(model) ? SelectedLlmModelId : model;

    public async IAsyncEnumerable<string> ProcessStreamingAsync(
        string systemPrompt,
        string userText,
        string model,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct
    )
    {
        var modelId = ResolveLlmModelId(model);

        if (!StreamsResponse(modelId))
        {
            yield return await ProcessAsync(systemPrompt, userText, modelId, ct);
            yield break;
        }

        if (!IsConfigured)
            throw new PluginRequestException(Loc.L("Settings.ApiKeyNotConfigured"), PluginRequestFailureKind.Configuration);

        var source = OpenAiChatHelper.SendChatCompletionStreamingAsync(
            _textClient,
            BaseUrl,
            ApiKey!,
            modelId,
            systemPrompt,
            userText,
            new OpenAiChatRequestOptions
            {
                ProviderName = "OpenAI",
                MaxOutputTokens = 2048,
                MaxOutputTokenParameter = OutputTokenParameter(modelId),
                ReasoningEffort = SupportsReasoningEffort(modelId) ? ReasoningEffort : null,
                Temperature = ResolvedTemperature(modelId),
            },
            ct
        );

        await foreach (var delta in source)
            yield return delta;
    }

    // ITtsProviderPlugin

    // A saved retired voice stays listed, marked unavailable, until another voice is chosen.
    public IReadOnlyList<PluginVoiceInfo> AvailableVoices =>
        RetiredVoiceName(_selectedVoiceId) is { } retired
            ? [.. OpenAiTtsConfiguration.AvailableVoices, new PluginVoiceInfo(_selectedVoiceId!, Loc.L("Settings.VoiceNoLongerAvailable", retired))]
            : OpenAiTtsConfiguration.AvailableVoices;

    // ReSharper disable once ReturnTypeCanBeNotNullable -- matches the interface contract, which declares this member nullable.
    public string? SelectedVoiceId => _selectedVoiceId ?? OpenAiTtsConfiguration.DefaultVoiceId;

    // ReSharper disable once ReturnTypeCanBeNotNullable -- matches the interface contract, which declares this member nullable.
    public string? SettingsSummary
    {
        get
        {
            var voice = AvailableVoices.FirstOrDefault(v => v.Id == SelectedVoiceId)?.DisplayName
                ?? OpenAiTtsConfiguration.DefaultVoiceId;
            return $"Voice: {voice}; OpenAI";
        }
    }

    public void SelectVoice(string? voiceId)
    {
        // Keeping the saved retired voice is not a choice of Marin.
        if (IsRetiredVoice(voiceId) && voiceId == _selectedVoiceId)
            return;
        _selectedVoiceId = NormalizeVoiceId(voiceId);
        _host?.SetSetting(SelectedVoiceSettingName, _selectedVoiceId);
    }

    public async Task<ITtsPlaybackSession> SpeakAsync(TtsSpeakRequest request, CancellationToken ct)
    {
        if (!IsConfigured)
            throw new PluginRequestException(Loc.L("Settings.ApiKeyNotConfigured"), PluginRequestFailureKind.Configuration);

        var text = request.Text.Trim();
        if (string.IsNullOrWhiteSpace(text))
            return OpenAiInactiveTtsPlaybackSession.Instance;

        var host = _host
                   ?? throw new InvalidOperationException(
                       "OpenAI plugin is not activated."
                   );
        // Paid endpoint: preflight playback before issuing a request that couldn't be played.
        if (!host.PcmPlayback.IsAvailable)
        {
            host.Log(
                PluginLogLevel.Warning,
                "Skipping OpenAI TTS request: no supported PCM audio player is available."
            );
            return OpenAiInactiveTtsPlaybackSession.Instance;
        }

        var voice = SelectedVoiceId ?? OpenAiTtsConfiguration.DefaultVoiceId;
        if (RetiredVoiceName(voice) is { } retired)
            throw new PluginRequestException(Loc.L("Settings.VoiceRetired", retired), PluginRequestFailureKind.Configuration);

        var apiKey = ApiKey!;
        var pcm = await OpenAiRealtimeSpeech.SynthesizeAsync(
            token => ConnectSpeechAsync(apiKey, token),
            text,
            voice,
            TtsInstructions,
            ct);
        if (pcm.Length == 0 || pcm.Length % 2 != 0)
            throw new InvalidDataException("Speech audio is empty or malformed.");
        return await host.PcmPlayback.PlayAsync(
            new PcmPlaybackRequest(
                pcm,
                OpenAiTtsConfiguration.SampleRate,
                1,
                PcmSampleFormat.Signed16LittleEndian
            ),
            ct
        );
    }

    // LLM model catalog

    internal OpenAiAuthMode AuthMode { get; private set; } = OpenAiAuthMode.ApiKey;

    internal bool HasChatGptCredentials
    {
        get
        {
            var credentials = Volatile.Read(ref _oauthCredentials);
            return !string.IsNullOrWhiteSpace(credentials.RefreshToken)
                || !string.IsNullOrWhiteSpace(credentials.AccessToken);
        }
    }

    internal string? ChatGptPlanType => Volatile.Read(ref _oauthCredentials).PlanType;
    internal bool HasChatGptPlanPermission => HasPlanPermission(Volatile.Read(ref _oauthCredentials));

    private static bool HasPlanPermission(OAuthCredentialSnapshot credentials) =>
        !string.IsNullOrWhiteSpace(credentials.ClientId)
        && credentials.ClientId != OpenAiOAuthClient.DynamicClientId
        && credentials.GrantedScopes.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Contains("chatgpt.tokens.use.direct", StringComparer.Ordinal);

    private void SetPlanConsentDeclined(bool declined)
    {
        _planConsentDeclined = declined;
        _host?.SetSetting(OAuthPlanConsentDeclinedSettingName, declined);
    }

    private void RequirePlanPermission(OAuthCredentialSnapshot credentials)
    {
        if (!HasPlanPermission(credentials))
            throw new PluginRequestException(Loc.L("Settings.ChatGptPlanNotAuthorized"),
                PluginRequestFailureKind.Authentication);
    }

    // The saved choices. While a list lacks one, its default is used instead, and the saved one applies
    // again once a list offers it.
    private string? _selectedApiKeyModelId;
    private string? _selectedChatGptModelId;

    private string? SavedLlmModelId(OpenAiAuthMode mode) =>
        mode == OpenAiAuthMode.ChatGpt ? _selectedChatGptModelId : _selectedApiKeyModelId;

    internal string SelectedLlmModelId => ResolveLlmModel(AuthMode);

    /// <summary>When the API-key models were fetched; null without any, or for ones saved before 1.6.0.</summary>
    internal DateTimeOffset? ApiModelsFetchedAt { get; private set; }

    /// <summary>The running or last background refresh. Tests await it.</summary>
    internal Task ModelRefreshTask => _modelRefresh.Current;

    internal bool RefreshesModelsAutomatically => _modelRefresh.Enabled;

    internal string ReasoningEffort { get; private set; } = "medium";

    internal string TtsInstructions { get; private set; } = "";

    internal string TemperatureMode { get; private set; } = TemperatureModeProviderDefault;

    internal double TemperatureValue { get; private set; } = 0.3;

    internal static bool UsesResponsesApi(string modelId)
    {
        // Reasoning-capable models do not accept the legacy /v1/chat/completions
        // shape (temperature/max_tokens, no reasoning payload). Route them to
        // /v1/responses instead — upstream only matched gpt-5* here, so
        // o-series fallbacks like o4-mini silently failed at runtime.
        var lowered = BaseModelId(modelId.ToLowerInvariant());
        return lowered.StartsWith("gpt-5", StringComparison.Ordinal)
            || IsGpt6Model(lowered)
            || MatchesModelFamily(lowered, "o1")
            || MatchesModelFamily(lowered, "o3")
            || MatchesModelFamily(lowered, "o4");
    }

    /// <summary>
    ///     Every GPT-6 model and snapshot. Like GPT-5 they are reasoning models, and they
    ///     accept every reasoning effort the settings offer.
    /// </summary>
    private static bool IsGpt6Model(string lowered) =>
        MatchesModelFamily(lowered, "gpt-6")
        || lowered.StartsWith("gpt-6.", StringComparison.Ordinal);

    internal static string? MapApiReasoningEffort(string? effort) =>
        // OpenAI's /v1/responses accepts low/medium/high (and newer "minimal").
        // "xhigh" is a Codex-CLI internal level preserved for ChatGPT-mode
        // requests; mapping it to "high" here keeps API-key Responses calls
        // valid for users who picked "X High" in the dropdown.
        effort == "xhigh" ? "high" : effort;

    internal static bool SupportsReasoningEffort(string modelId)
    {
        var lowered = BaseModelId(modelId.ToLowerInvariant());
        return lowered.StartsWith("gpt-5", StringComparison.Ordinal)
            || IsGpt6Model(lowered)
            || MatchesModelFamily(lowered, "o1")
            || MatchesModelFamily(lowered, "o3")
            || MatchesModelFamily(lowered, "o4")
            || lowered.Contains("codex", StringComparison.Ordinal);
    }

    /// <summary>
    ///     Returns the chat-completion body field used to cap output tokens.
    ///     Chat Completions deprecated <c>max_tokens</c> and reasoning models reject it,
    ///     so only GPT-3.5, GPT-4, ChatGPT-4o and their fine-tunes keep it; a model
    ///     family this list doesn't know yet gets <c>max_completion_tokens</c>.
    /// </summary>
    internal static string OutputTokenParameter(string modelId)
    {
        var lowered = BaseModelId(modelId.ToLowerInvariant());
        return lowered.StartsWith("gpt-3.5", StringComparison.Ordinal)
            || lowered.StartsWith("gpt-4", StringComparison.Ordinal)
            || MatchesModelFamily(lowered, "chatgpt-4o")
            || lowered.StartsWith("ft:", StringComparison.Ordinal)
            ? "max_tokens"
            : "max_completion_tokens";
    }

    /// <summary>
    ///     Whether the model accepts a user-supplied <c>temperature</c> parameter
    ///     in chat-completion mode. GPT-6 and GPT-5 with reasoning_effort set do not.
    /// </summary>
    internal static bool SupportsCustomTemperature(string modelId, string? reasoningEffort) =>
        ChatCompletionTemperature(modelId, reasoningEffort) is not null;

    /// <summary>
    ///     Provider-default chat-completion temperature for the given model.
    ///     Returns <c>null</c> for GPT-6 or GPT-5 with reasoning_effort set (the model
    ///     rejects the field outright in that mode); otherwise 0.3 — the value
    ///     upstream picked when surfacing the setting to users.
    /// </summary>
    internal static double? ChatCompletionTemperature(string modelId, string? reasoningEffort)
    {
        var lowered = BaseModelId(modelId.ToLowerInvariant());
        if (IsGpt6Model(lowered)
            || (lowered.StartsWith("gpt-5", StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(reasoningEffort)))
        {
            return null;
        }

        return 0.3;
    }

    internal static string NormalizeTemperatureMode(string? mode) =>
        mode == TemperatureModeCustom ? TemperatureModeCustom : TemperatureModeProviderDefault;

    internal static double NormalizeTemperatureValue(double? value)
    {
        // `Math.Clamp(double.NaN, …)` returns NaN unchanged (IEEE 754: every
        // NaN comparison is false, so the min/max checks short-circuit). A
        // persisted NaN would later throw inside System.Text.Json when the
        // chat-completion body is serialized — and re-throw on every activate
        // that loads the setting. Reject non-finite inputs up-front so a
        // corrupted config can't poison the runtime.
        if (value is null || !double.IsFinite(value.Value))
            return 0.3;

        return Math.Clamp(value.Value, 0.0, 2.0);
    }

    public async Task RefreshModelCatalogAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var revision = Interlocked.Read(ref _credentialRevision);
        var result = await RefreshAvailableLlmModelsAsync(ct);
        ct.ThrowIfCancellationRequested();
        // A newer credential owns the catalog and supersedes this request.
        if (!result.Fetched && revision == Interlocked.Read(ref _credentialRevision))
            throw new InvalidOperationException(Loc.L("Settings.CatalogRefreshFailed"));
    }

    internal readonly record struct CatalogRefreshResult(bool Fetched, int LlmCount, int TranscriptionCount);

    internal async Task<CatalogRefreshResult> RefreshAvailableLlmModelsAsync(CancellationToken ct = default)
    {
        long credentialRevision;
        OpenAiAuthMode authMode;
        string? apiKey;
        lock (_catalogCredentialLock)
        {
            credentialRevision = _credentialRevision;
            authMode = AuthMode;
            apiKey = ApiKey;
            // This loads the same list, and an older background result must not replace it.
            if (authMode == OpenAiAuthMode.ApiKey)
                _modelRefresh.Cancel();
        }

        if (authMode == OpenAiAuthMode.ChatGpt)
        {
            var chatGptModels = await FetchChatGptModelsAsync(ct);
            lock (_catalogCredentialLock)
            {
                if (credentialRevision != _credentialRevision)
                    return default;

                if (chatGptModels is null || chatGptModels.Count == 0)
                    return default;

                _fetchedChatGptModels = chatGptModels.ToList();
                _host?.SetSetting(FetchedChatGptModelsSettingName, _fetchedChatGptModels);
                _host?.NotifyCapabilitiesChanged();
                return new CatalogRefreshResult(true, SupportedModels.Count, 0);
            }
        }

        if (apiKey is null || await FetchApiModelsAsync(apiKey, ct) is not { } models)
            return default;

        CatalogRefreshResult result;
        IPluginHostServices? hostToNotify;
        lock (_catalogCredentialLock)
        {
            if (credentialRevision != _credentialRevision)
                return default;

            result = StoreApiModels(models, out hostToNotify);
        }

        hostToNotify?.NotifyCapabilitiesChanged();
        return result;
    }

    // Caller holds _catalogCredentialLock and notifies the host, if one is returned, after releasing it.
    // A category without models keeps its current list.
    private CatalogRefreshResult StoreApiModels(
        IReadOnlyList<OpenAiFetchedModel> models,
        out IPluginHostServices? hostToNotify)
    {
        hostToNotify = null;
        var llmModels = models
            .Where(model => IsChatModel(model.Id))
            .OrderBy(model => model.Id, StringComparer.Ordinal)
            .ToList();
        var transcriptionModels = models
            .Where(model => CreateDiscoveredTranscriptionModelEntry(model.Id) is not null)
            .DistinctBy(model => model.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var llmChanged = llmModels.Count > 0 && !llmModels.SequenceEqual(_fetchedLlmModels);
        var transcriptionChanged = transcriptionModels.Count > 0
            && !transcriptionModels.SequenceEqual(_fetchedTranscriptionModels);
        if (llmChanged)
            _host?.SetSetting(FetchedLlmModelsSettingName, llmModels);
        if (transcriptionChanged)
            _host?.SetSetting(FetchedTranscriptionModelsSettingName, transcriptionModels);
        if (llmModels.Count > 0 || transcriptionModels.Count > 0)
        {
            var fetchedAt = _modelRefresh.UtcNow;
            _host?.SetSetting<DateTimeOffset?>(ApiModelsFetchedAtSettingName, fetchedAt);
            ApiModelsFetchedAt = fetchedAt;
        }

        // Only after every write: if one fails, the retry must still see a change and notify the host.
        if (llmChanged)
            _fetchedLlmModels = llmModels;
        if (transcriptionChanged)
        {
            _fetchedTranscriptionModels = transcriptionModels;
            ApplyTranscriptionCatalog(transcriptionModels);
        }
        if (llmChanged || transcriptionChanged)
            hostToNotify = _host;
        return new CatalogRefreshResult(true, llmModels.Count, transcriptionModels.Count);
    }

    // Loads only the API-key list, also in ChatGPT mode: transcription and speech keep using the key there.
    // The ChatGPT list needs a sign-in that may have to be renewed, so it stays on the button.
    // Caller holds _catalogCredentialLock, under which deactivation and a key change cancel the refresh.
    private void StartApiModelRefreshIfStale()
    {
        if (_host is not { } host || ApiKey is not { } apiKey || !_modelRefresh.IsStale(ApiModelsFetchedAt))
            return;

        _modelRefresh.Start(
            async ct =>
            {
                var models = await FetchApiModelsAsync(apiKey, ct)
                    ?? throw new InvalidDataException("OpenAI returned no model list.");
                CatalogRefreshResult result;
                IPluginHostServices? hostToNotify;
                lock (_catalogCredentialLock)
                {
                    ct.ThrowIfCancellationRequested();
                    result = StoreApiModels(models, out hostToNotify);
                }

                hostToNotify?.NotifyCapabilitiesChanged();
                if (result is { LlmCount: 0, TranscriptionCount: 0 })
                    throw new InvalidDataException("OpenAI returned no usable models.");
            },
            ex => host.Log(
                PluginLogLevel.Warning,
                $"OpenAI model list refresh failed ({ex.GetType().Name}). Keeping the current list."));
    }

    // The hourly check, on a timer thread.
    private void RecheckApiModels()
    {
        lock (_catalogCredentialLock)
        {
            // A key change can start a refresh after the helper checked for one; that refresh keeps running.
            if (_modelRefresh.Current.IsCompleted)
                StartApiModelRefreshIfStale();
        }
    }

    private async Task<IReadOnlyList<OpenAiFetchedModel>?> FetchApiModelsAsync(string apiKey, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{BaseUrl}/v1/models");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        try
        {
            using var response = await ProviderResponse.SendAsync(_httpClient, request, ct);
            if (!response.IsSuccessStatusCode)
                return null;

            var json = await response.Content.ReadAsStringAsync(ct);
            var decoded = JsonSerializer.Deserialize<OpenAiModelsResponse>(
                json,
                s_jsonReadOptions);
            return decoded?.Data is { } apiModels ? SanitizeApiModels(apiModels) : null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or PluginRequestException)
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal async Task<IReadOnlyList<OpenAiChatGptModel>?> FetchChatGptModelsAsync(
        CancellationToken ct = default)
    {
        if (!HasChatGptCredentials)
            return null;

        try
        {
            var credentials = await ValidOAuthCredentialsAsync(ct);
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                ChatGptModelsEndpoint);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credentials.AccessToken);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.UserAgent.ParseAdd($"TypeWhisper-OpenAI-Plugin/{PluginBuildInfo.Version}");

            using var response = await ProviderResponse.SendAsync(_httpClient, request, ct);
            if (!response.IsSuccessStatusCode)
                return null;

            var json = await response.Content.ReadAsStringAsync(ct);
            if (!TryReadChatGptModels(json, out var catalogModels))
                return null;

            var visibleModels = SanitizeChatGptModels(catalogModels)
                .OrderBy(model => model.Priority ?? int.MaxValue)
                .ThenBy(model => model.Slug, StringComparer.Ordinal)
                .ToList();
            if (visibleModels.Count == 0)
                return null;

            if (string.IsNullOrWhiteSpace(credentials.PlanType))
                return visibleModels;

            var planModels = visibleModels
                .Where(model => model.AvailableInPlans is not { Count: > 0 }
                    || model.AvailableInPlans.Contains(credentials.PlanType, StringComparer.OrdinalIgnoreCase))
                .ToList();
            return planModels.Count > 0 ? planModels : visibleModels;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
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

    internal static bool IsChatModel(string id)
    {
        var lowered = id.ToLowerInvariant();
        if (lowered.StartsWith("ft:", StringComparison.Ordinal))
        {
            var parts = lowered.Split(':', 3);
            if (parts.Length != 3 || string.IsNullOrWhiteSpace(parts[2])
                || string.IsNullOrWhiteSpace(parts[2][(parts[2].LastIndexOf(':') + 1)..]))
            {
                return false;
            }

            lowered = parts[1];
        }

        var hasChatPrefix = lowered.StartsWith("gpt-", StringComparison.Ordinal)
            || MatchesModelFamily(lowered, "o1")
            || MatchesModelFamily(lowered, "o3")
            || MatchesModelFamily(lowered, "o4")
            || lowered.StartsWith("chatgpt-", StringComparison.Ordinal);
        if (!hasChatPrefix)
            return false;

        string[] excludeSuffixes = ["-tts", "-embedding"];
        string[] excludeContains =
        [
            "dall-e",
            "whisper",
            "transcribe",
            "tts-",
            "text-embedding",
            "audio",
            "realtime",
            "gpt-image",
            "gpt-live",
            "-instruct",
            "-search",
        ];
        return !excludeSuffixes.Any(suffix => lowered.EndsWith(suffix, StringComparison.Ordinal))
            && !excludeContains.Any(fragment => lowered.Contains(fragment, StringComparison.Ordinal));
    }

    // A persisted cache is trusted no more than a live response: a hand-edited or pre-filter settings
    // file must not surface blank ids or hidden ChatGPT models, or let one become the selection.
    // Ids are trimmed so padding never reaches the API; ChatGPT catalogs are deduplicated afterwards,
    // so a padded entry no longer duplicates a real model there.
    private static List<OpenAiFetchedModel> SanitizeApiModels(IEnumerable<OpenAiFetchedModel?>? models) =>
        (models ?? []).OfType<OpenAiFetchedModel>()
            .Where(model => !string.IsNullOrWhiteSpace(model.Id))
            .Select(model => model with { Id = model.Id.Trim() })
            .ToList();

    private static List<OpenAiChatGptModel> SanitizeChatGptModels(IEnumerable<OpenAiChatGptModel?>? models) =>
        (models ?? []).OfType<OpenAiChatGptModel>()
            .Where(IsVisibleChatGptModel)
            .Select(model => model with { Slug = model.Slug.Trim() })
            .DistinctBy(model => model.Slug, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    ///     Reads either the ChatGPT catalog shape (<c>models[]</c> with slug, visibility, priority, and
    ///     available_in_plans) or the standard <c>/v1/models</c> list shape (<c>data[]</c> with id).
    ///     Malformed entries are skipped so one bad item cannot discard the whole catalog.
    /// </summary>
    internal static bool TryReadChatGptModels(string json, out List<OpenAiChatGptModel?> models)
    {
        models = [];
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            return false;

        if (root.TryGetProperty("models", out var catalog) && catalog.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in catalog.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;
                var slug = ReadString(item, "slug");
                var visibility = ReadString(item, "visibility");
                if (string.IsNullOrWhiteSpace(slug) || visibility != "list")
                    continue;
                int? priority = item.TryGetProperty("priority", out var priorityValue)
                    && priorityValue.ValueKind == JsonValueKind.Number && priorityValue.TryGetInt32(out var parsed)
                        ? parsed : null;
                List<string>? plans = null;
                if (item.TryGetProperty("available_in_plans", out var planValues) && planValues.ValueKind == JsonValueKind.Array)
                    plans = planValues.EnumerateArray()
                        .Where(plan => plan.ValueKind == JsonValueKind.String)
                        .Select(plan => plan.GetString()!)
                        .ToList();
                models.Add(new OpenAiChatGptModel(slug, ReadString(item, "display_name") ?? slug, visibility, priority, plans));
            }
            return true;
        }

        if (!root.TryGetProperty("data", out var list) || list.ValueKind != JsonValueKind.Array)
            return false;

        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object && ReadString(item, "id") is { Length: > 0 } id && IsChatModel(id))
                models.Add(new OpenAiChatGptModel(id, id, "list", null, null));
        }
        return true;

        static string? ReadString(JsonElement item, string name) =>
            item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    internal static bool IsVisibleChatGptModel(OpenAiChatGptModel model) =>
        !string.IsNullOrWhiteSpace(model.Slug)
        && !string.Equals(model.Visibility, "hide", StringComparison.OrdinalIgnoreCase);

    internal void SetAuthMode(OpenAiAuthMode mode)
    {
        lock (_catalogCredentialLock)
        {
            if (AuthMode == mode)
                return;

            _credentialRevision++;
            AuthMode = mode;
            _host?.SetSetting(AuthModeSettingName, mode.ToStorageValue());
            _host?.NotifyCapabilitiesChanged();
        }
    }

    internal void SelectLlmModel(string modelId)
    {
        modelId = modelId.Trim();
        if (SupportedModels.All(model => !string.Equals(model.Id, modelId, StringComparison.Ordinal)))
            modelId = (SupportedModels.Count > 0 ? SupportedModels[0] : null)?.Id ?? modelId;

        if (AuthMode == OpenAiAuthMode.ChatGpt)
        {
            _selectedChatGptModelId = modelId;
            _host?.SetSetting(SelectedChatGptModelSettingName, modelId);
        }
        else
        {
            _selectedApiKeyModelId = modelId;
            _host?.SetSetting(SelectedLlmModelSettingName, modelId);
        }
    }

    internal void SetReasoningEffort(string effort)
    {
        ReasoningEffort = NormalizeReasoningEffort(effort);
        _host?.SetSetting(ReasoningEffortSettingName, ReasoningEffort);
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

    // ChatGPT OAuth login

    internal async Task LoginWithChatGptInBrowserAsync(CancellationToken ct = default)
    {
        var state = OpenAiOAuthClient.RandomState();
        var nonce = OpenAiOAuthClient.RandomState();
        var pkce = OpenAiOAuthClient.GeneratePkceCodes();
        await using var server = _oauthServerFactory(state);
        server.Start();

        var host = _host ?? throw new InvalidOperationException("OpenAI plugin is not activated.");
        var hostId = host.GetSetting<string>(OAuthHostIdSettingName);
        if (string.IsNullOrWhiteSpace(hostId))
        {
            hostId = $"urn:uuid:{Guid.NewGuid():D}";
            host.SetSetting(OAuthHostIdSettingName, hostId);
        }
        var existing = Volatile.Read(ref _oauthCredentials);
        var clientId = string.IsNullOrWhiteSpace(existing.ClientId)
            ? OpenAiOAuthClient.DynamicClientId
            : existing.ClientId;
        var isNewRegistration = clientId == OpenAiOAuthClient.DynamicClientId;
        var authUri = OpenAiOAuthClient.BuildAuthorizeUri(
            state, nonce, pkce, clientId, hostId,
            isNewRegistration,
            existing.IdToken,
            requestConsent: !isNewRegistration && _planConsentDeclined);
        var launch = host.Processes.LaunchUri(authUri);
        if (!launch.Started)
        {
            // LaunchUri reports failure instead of throwing; re-raise as Win32Exception
            // so existing catch sites still match.
            throw new Win32Exception(
                launch.StartError ?? "Could not open the authorization page."
            );
        }

        var callback = await server.WaitForAuthorizationCallbackAsync(ct);
        var issuedClientId = callback.ClientId ?? clientId;
        if (clientId != OpenAiOAuthClient.DynamicClientId
            && !string.Equals(issuedClientId, clientId, StringComparison.Ordinal))
            throw new InvalidOperationException("ChatGPT returned a different app registration. Sign in again.");
        if (issuedClientId == OpenAiOAuthClient.DynamicClientId)
            throw new InvalidOperationException("ChatGPT did not return the app registration ID.");
        // Registration belongs to this installation, even if exchange or identity validation fails.
        await _oauthCredentialGate.WaitAsync(ct);
        try
        {
            var registered = Volatile.Read(ref _oauthCredentials) with { ClientId = issuedClientId };
            host.SetSetting(OAuthClientIdSettingName, issuedClientId);
            Volatile.Write(ref _oauthCredentials, registered);
        }
        finally
        {
            _oauthCredentialGate.Release();
        }
        var tokens = await OpenAiOAuthClient.ExchangeAuthorizationCodeAsync(
            _httpClient, callback.Code, pkce, issuedClientId, ct);
        // OAuth omission means the granted scopes equal those requested.
        tokens = tokens with { Scope = tokens.Scope ?? OpenAiOAuthClient.RequestedScopes };
        var granted = CreateOAuthCredentialSnapshot(tokens, null, null, clientId: issuedClientId);
        // A grant without plan usage makes the next sign-in ask for consent again.
        SetPlanConsentDeclined(!HasPlanPermission(granted));
        RequirePlanPermission(granted);
        var identity = await OpenAiOAuthClient.ValidateIdTokenAsync(_httpClient, tokens.IdToken, issuedClientId, nonce, ct);
        await StoreOAuthTokensAsync(tokens, identity.Subject, issuedClientId, ct);
        SetAuthMode(OpenAiAuthMode.ChatGpt);
        await RefreshAvailableLlmModelsAsync(ct);
    }

    internal async Task ClearChatGptLoginAsync(CancellationToken ct = default)
    {
        await _oauthCredentialGate.WaitAsync(ct);
        try
        {
            var current = Volatile.Read(ref _oauthCredentials);
            await CommitOAuthCredentialSnapshotUnderGateAsync(
                OAuthCredentialSnapshot.Empty with { ClientId = current.ClientId });
        }
        finally
        {
            _oauthCredentialGate.Release();
        }
    }

    // API key / settings management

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
        bool changed;
        bool notify;
        lock (_catalogCredentialLock)
        {
            var wasConfigured = IsConfigured;
            var hadFetchedModels = _fetchedLlmModels.Count > 0 || _fetchedTranscriptionModels.Count > 0;
            changed = !string.Equals(ApiKey, normalized, StringComparison.Ordinal);
            ApiKey = normalized;
            if (changed)
            {
                _credentialRevision++;
                _modelRefresh.Cancel();
                ApiModelsFetchedAt = null;
                // First, so the old account's lists are never saved with a date that keeps them.
                _host?.SetSetting<DateTimeOffset?>(ApiModelsFetchedAtSettingName, null);
                _fetchedLlmModels = [];
                _fetchedTranscriptionModels = [];
                _host?.SetSetting(FetchedLlmModelsSettingName, _fetchedLlmModels);
                _host?.SetSetting(FetchedTranscriptionModelsSettingName, _fetchedTranscriptionModels);
                ApplyTranscriptionCatalog(_fetchedTranscriptionModels);
            }
            notify = changed && (wasConfigured != IsConfigured || hadFetchedModels);
        }

        if (_host is { } host)
        {
            if (normalized is null)
                await host.DeleteSecretAsync(ApiKeySecretName);
            else
                await host.StoreSecretAsync(ApiKeySecretName, normalized);

            // Read again: the plugin may have been deactivated meanwhile.
            if (notify)
                _host?.NotifyCapabilitiesChanged();
        }

        if (changed)
        {
            lock (_catalogCredentialLock)
                StartApiModelRefreshIfStale();
        }
    }

    internal void SetTtsInstructions(string instructions)
    {
        TtsInstructions = instructions.Trim();
        _host?.SetSetting(TtsInstructionsSettingName, TtsInstructions);
    }

    internal async Task<bool?> ValidateApiKeyAsync(string apiKey, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{BaseUrl}/v1/models");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        return await ApiKeyValidation.CheckAsync(_httpClient, request, ct);
    }

    public void Dispose()
    {
        _modelRefresh.Dispose();
        _httpClient.Dispose();
        _textClient.Dispose();
    }

    // Models past their shutdown date are left out, including from a cached catalog: one saved before the
    // date would keep offering them until the next refresh succeeds.
    private IReadOnlyList<TranscriptionModelEntry> AvailableTranscriptionModelEntries
    {
        get
        {
            var fetched = WithoutShutDownModels(_availableTranscriptionModelEntries);
            return fetched.Count > 0 ? fetched : WithoutShutDownModels(s_fallbackTranscriptionModelEntries);
        }
    }

    private List<TranscriptionModelEntry> WithoutShutDownModels(IEnumerable<TranscriptionModelEntry> entries)
    {
        var today = DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime);
        return entries
            .Where(entry => !s_transcriptionShutdowns.TryGetValue(entry.Id, out var shutdown) || today < shutdown)
            .ToList();
    }

    private IReadOnlyList<PluginModelInfo> AvailableChatGptModels =>
        _fetchedChatGptModels is { Count: > 0 } models
            ? models
                .Select(model => new PluginModelInfo(
                    model.Slug,
                    string.IsNullOrWhiteSpace(model.DisplayName)
                        ? model.Slug
                        : model.DisplayName))
                .ToList()
            : s_fallbackChatGptModels;

    // Resolved on every use, so a model reaching its shutdown date falls back while the app runs.
    private TranscriptionModelEntry? SelectedModelEntry =>
        _preferredTranscriptionModelId is null ? null : ResolveTranscriptionModel(_preferredTranscriptionModelId);

    private TranscriptionModelEntry ResolveTranscriptionModel(string modelId)
    {
        var models = AvailableTranscriptionModelEntries;
        return models.FirstOrDefault(model =>
                string.Equals(model.Id, modelId, StringComparison.OrdinalIgnoreCase))
            ?? models.FirstOrDefault(model =>
                string.Equals(
                    model.Id,
                    s_fallbackTranscriptionModelEntries[0].Id,
                    StringComparison.OrdinalIgnoreCase))
            ?? models[0];
    }

    private void ApplyTranscriptionCatalog(IReadOnlyList<OpenAiFetchedModel> models)
    {
        var discoveredModels = models
            .Select(model => CreateDiscoveredTranscriptionModelEntry(model.Id))
            .Where(model => model is not null)
            .Select(model => model!)
            .DistinctBy(model => model.Id, StringComparer.OrdinalIgnoreCase)
            .OrderBy(model => TranscriptionModelFamilyOrder(model.Id))
            .ThenBy(model => IsBaseTranscriptionModel(model.Id) ? 0 : 1)
            .ThenBy(model => model.Id, StringComparer.Ordinal)
            .ToList();
        // An empty list falls back to the built-in models in AvailableTranscriptionModelEntries.
        _availableTranscriptionModelEntries = discoveredModels;
    }

    private static TranscriptionModelEntry? CreateDiscoveredTranscriptionModelEntry(string modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId)
            || modelId.Contains("diarize", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var template = s_fallbackTranscriptionModelEntries.FirstOrDefault(candidate =>
            MatchesModelFamily(modelId, candidate.Id));
        return template is null
            ? null
            : template with
            {
                Id = modelId,
                DisplayName = string.Equals(modelId, template.Id, StringComparison.OrdinalIgnoreCase)
                    ? template.DisplayName
                    : modelId,
                ApiModelName = modelId,
            };
    }

    /// <summary>
    ///     Strips the <c>ft:base:org:suffix:id</c> fine-tune wrapper so capability
    ///     checks see the base model; the full id is still what gets sent.
    /// </summary>
    private static string BaseModelId(string lowered)
    {
        if (!lowered.StartsWith("ft:", StringComparison.Ordinal))
            return lowered;
        var parts = lowered.Split(':', 3);
        return parts.Length == 3 ? parts[1] : lowered;
    }

    private static bool MatchesModelFamily(string modelId, string baseModelId) =>
        string.Equals(modelId, baseModelId, StringComparison.OrdinalIgnoreCase)
        || modelId.StartsWith($"{baseModelId}-", StringComparison.OrdinalIgnoreCase);

    private static int TranscriptionModelFamilyOrder(string modelId)
    {
        for (var index = 0; index < s_fallbackTranscriptionModelEntries.Count; index++)
        {
            if (MatchesModelFamily(modelId, s_fallbackTranscriptionModelEntries[index].Id))
                return index;
        }

        return int.MaxValue;
    }

    private static bool IsBaseTranscriptionModel(string modelId) =>
        s_fallbackTranscriptionModelEntries.Any(model =>
            string.Equals(model.Id, modelId, StringComparison.OrdinalIgnoreCase));

    private async Task<IWebSocketTransport> ConnectSpeechAsync(string apiKey, CancellationToken ct)
    {
        if (_transportFactory is null)
            return await OpenAiRealtimeSpeech.ConnectAsync(OpenAiTtsConfiguration.RealtimeUri, apiKey, ct);

        var transport = _transportFactory.Create();
        try
        {
            await transport.ConnectAsync(
                new WebSocketConnectionOptions(
                    OpenAiTtsConfiguration.RealtimeUri,
                    OpenAiRealtimeStreamingSession.CreateRealtimeHeaders(apiKey)),
                ct);
            return transport;
        }
        catch
        {
            await transport.DisposeAsync();
            throw;
        }
    }

    private async Task<OAuthCredentialSnapshot> ValidOAuthCredentialsAsync(CancellationToken ct)
    {
        var credentials = Volatile.Read(ref _oauthCredentials);
        RequirePlanPermission(credentials);
        if (HasValidOAuthAccessToken(credentials))
            return credentials;

        await _oauthCredentialGate.WaitAsync(ct);
        try
        {
            // A preceding waiter may have refreshed and atomically replaced
            // the credential snapshot while this request waited for the gate.
            credentials = Volatile.Read(ref _oauthCredentials);
            RequirePlanPermission(credentials);
            if (HasValidOAuthAccessToken(credentials))
                return credentials;

            if (string.IsNullOrWhiteSpace(credentials.RefreshToken))
                throw new PluginRequestException(Loc.L("Settings.ChatGptLoginNotConfigured"), PluginRequestFailureKind.Configuration);

            var refreshed = await OpenAiOAuthClient.RefreshTokenAsync(
                _httpClient,
                credentials.RefreshToken,
                credentials.ClientId ?? throw new InvalidOperationException("ChatGPT app registration is missing."),
                ct);
            var refreshedCredentials = CreateOAuthCredentialSnapshot(
                refreshed,
                credentials.AccountId,
                credentials.RefreshToken,
                credentials.PlanType,
                credentials.ClientId,
                credentials.GrantedScopes);
            await CommitOAuthCredentialSnapshotUnderGateAsync(refreshedCredentials);
            // A refresh that drops plan usage needs the same consent recovery as a declined login.
            if (!HasPlanPermission(refreshedCredentials))
                SetPlanConsentDeclined(true);
            RequirePlanPermission(refreshedCredentials);
            return refreshedCredentials;
        }
        finally
        {
            _oauthCredentialGate.Release();
        }
    }

    private async Task StoreOAuthTokensAsync(
        OpenAiOAuthTokenResponse tokens,
        string? preferredAccountId,
        string? clientId = null,
        CancellationToken ct = default)
    {
        await _oauthCredentialGate.WaitAsync(ct);
        try
        {
            var currentCredentials = Volatile.Read(ref _oauthCredentials);
            var credentials = CreateOAuthCredentialSnapshot(
                tokens,
                preferredAccountId,
                currentCredentials.RefreshToken,
                clientId: clientId,
                fallbackScopes: currentCredentials.GrantedScopes);
            await CommitOAuthCredentialSnapshotUnderGateAsync(credentials);
        }
        finally
        {
            _oauthCredentialGate.Release();
        }
    }

    private static OAuthCredentialSnapshot CreateOAuthCredentialSnapshot(
        OpenAiOAuthTokenResponse tokens,
        string? preferredAccountId,
        string? existingRefreshToken,
        string? fallbackPlanType = null,
        string? clientId = null,
        string? fallbackScopes = null)
    {
        var metadata = OpenAiOAuthClient.ExtractMetadata(tokens, preferredAccountId, fallbackPlanType);
        // RFC 6749 §6: a refresh response MAY omit `refresh_token`, meaning
        // "keep using the previously issued one". Unconditionally assigning
        // tokens.RefreshToken here would null out the only usable refresh
        // token on the first refresh that doesn't rotate it.
        var effectiveRefreshToken = string.IsNullOrEmpty(tokens.RefreshToken)
            ? existingRefreshToken
            : tokens.RefreshToken;

        return new OAuthCredentialSnapshot(
            tokens.AccessToken,
            effectiveRefreshToken,
            tokens.IdToken,
            metadata.AccountId,
            metadata.PlanType,
            metadata.ExpiresAt,
            clientId,
            tokens.Scope ?? fallbackScopes ?? ""
        );
    }

    private async Task CommitOAuthCredentialSnapshotUnderGateAsync(
        OAuthCredentialSnapshot credentials)
    {
        lock (_catalogCredentialLock)
        {
            if (!string.Equals(_oauthCredentials.AccountId, credentials.AccountId, StringComparison.Ordinal)
                || string.IsNullOrWhiteSpace(credentials.AccessToken) && string.IsNullOrWhiteSpace(credentials.RefreshToken))
            {
                _credentialRevision++;
                _fetchedChatGptModels = [];
                _host?.SetSetting(FetchedChatGptModelsSettingName, _fetchedChatGptModels);
            }
            Volatile.Write(ref _oauthCredentials, credentials);
        }

        var host = _host;
        if (host is null)
            return;

        if (string.IsNullOrWhiteSpace(credentials.AccessToken))
            await host.DeleteSecretAsync(OAuthAccessTokenSecretName);
        else
            await host.StoreSecretAsync(OAuthAccessTokenSecretName, credentials.AccessToken);
        if (string.IsNullOrWhiteSpace(credentials.RefreshToken))
            await host.DeleteSecretAsync(OAuthRefreshTokenSecretName);
        else
            await host.StoreSecretAsync(OAuthRefreshTokenSecretName, credentials.RefreshToken);
        if (string.IsNullOrWhiteSpace(credentials.IdToken))
            await host.DeleteSecretAsync(OAuthIdTokenSecretName);
        else
            await host.StoreSecretAsync(OAuthIdTokenSecretName, credentials.IdToken);
        host.SetSetting(OAuthAccountIdSettingName, credentials.AccountId);
        host.SetSetting(OAuthPlanTypeSettingName, credentials.PlanType);
        host.SetSetting(OAuthExpiresAtSettingName, credentials.ExpiresAt);
        host.SetSetting(OAuthClientIdSettingName, credentials.ClientId);
        host.SetSetting(OAuthGrantedScopesSettingName, credentials.GrantedScopes);
        // Signed out: a model only the old account's list offered would otherwise stay in use.
        if (string.IsNullOrWhiteSpace(credentials.AccessToken)
            && string.IsNullOrWhiteSpace(credentials.RefreshToken)
            && !IsListed(AvailableChatGptModels, _selectedChatGptModelId))
        {
            _selectedChatGptModelId = AvailableChatGptModels[0].Id;
            host.SetSetting(SelectedChatGptModelSettingName, _selectedChatGptModelId);
        }
        host.NotifyCapabilitiesChanged();
    }

    private static bool HasValidOAuthAccessToken(OAuthCredentialSnapshot credentials) =>
        !string.IsNullOrWhiteSpace(credentials.AccessToken)
        && credentials.ExpiresAt is { } expiresAt
        && expiresAt > DateTimeOffset.UtcNow.AddSeconds(60);

    internal double? ResolvedTemperature(string modelId)
    {
        // When the model rejects temperature outright (e.g. GPT-5 with a
        // reasoning_effort set), honor that regardless of the user's mode —
        // sending the field would 400 the request.
        var reasoningEffort = SupportsReasoningEffort(modelId) ? ReasoningEffort : null;
        if (!SupportsCustomTemperature(modelId, reasoningEffort))
            return null;

        return TemperatureMode == TemperatureModeCustom
            ? TemperatureValue
            : ChatCompletionTemperature(modelId, reasoningEffort);
    }

    // The saved model while the list offers it. Without a fetched list nothing says it is gone, so it stays.
    private string ResolveLlmModel(OpenAiAuthMode mode)
    {
        // A key change can clear the list between checking its count and reading its models.
        lock (_catalogCredentialLock)
        {
            var isChatGpt = mode == OpenAiAuthMode.ChatGpt;
            var saved = SavedLlmModelId(mode);
            var hasFetchedCatalog = isChatGpt ? _fetchedChatGptModels.Count > 0 : _fetchedLlmModels.Count > 0;
            var available = GetSupportedModels(mode);
            if (saved is not null && (!hasFetchedCatalog || IsListed(available, saved)))
                return saved;

            // The API-key list is sorted by id, so its first entry is only the last resort.
            var preferred = isChatGpt
                ? null
                : s_fallbackLlmModels.FirstOrDefault(model => IsListed(available, model.Id));
            return (preferred ?? available[0]).Id;
        }
    }

    private static bool IsListed(IReadOnlyList<PluginModelInfo> models, string? id) =>
        models.Any(model => string.Equals(model.Id, id, StringComparison.Ordinal));

    // The pane saves every field back. The model in use may only stand in for the saved one, and a refresh
    // may have dropped the shown one, so neither may replace a saved choice.
    private static bool IsNewChoice(
        string? value,
        string? saved,
        string? inUse,
        IReadOnlyList<PluginModelInfo> models) =>
        value?.Trim() is { } id && (saved is null || id != inUse) && IsListed(models, id);

    private static DateTimeOffset? LoadExpiresAt(IPluginHostServices host)
    {
        try
        {
            var value = host.GetSetting<DateTimeOffset?>(OAuthExpiresAtSettingName);
            return value;
        }
        catch
        {
            return null;
        }
    }

    private static HttpClient CreateHttpClient() => NoRedirectHttp.CreateClient(TimeSpan.FromSeconds(120));

    private static string? NormalizeApiKey(string? apiKey) =>
        string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim();

    private static string? NormalizeModelSelection(string? id) => string.IsNullOrWhiteSpace(id) ? null : id.Trim();

    // The typed invoker maps "auto" to null already; this only catches direct/legacy callers.
    private static string? NormalizeLanguage(string? language)
    {
        var normalizedLanguage = language?.Trim();
        return string.IsNullOrWhiteSpace(normalizedLanguage)
            || normalizedLanguage.Equals("auto", StringComparison.OrdinalIgnoreCase)
            ? null
            : normalizedLanguage;
    }

    private static List<string> NormalizeLanguageHints(IReadOnlyList<string> languageHints)
    {
        var normalizedLanguageHints = new List<string>();
        foreach (var languageHint in languageHints)
        {
            if (NormalizeLanguage(languageHint) is not { } normalizedLanguage
                || normalizedLanguageHints.Contains(normalizedLanguage, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            normalizedLanguageHints.Add(normalizedLanguage);
        }

        return normalizedLanguageHints;
    }

    private static string NormalizeReasoningEffort(string? effort) =>
        effort is "low" or "medium" or "high" or "xhigh" ? effort : "medium";

    private static bool IsRetiredVoice(string? voiceId) => RetiredVoiceName(voiceId) is not null;

    private static string? RetiredVoiceName(string? voiceId) =>
        voiceId is not null && OpenAiTtsConfiguration.RetiredVoices.TryGetValue(voiceId, out var name) ? name : null;

    private static string NormalizeVoiceId(string? voiceId) =>
        !string.IsNullOrWhiteSpace(voiceId)
        && OpenAiTtsConfiguration.AvailableVoices.Any(v => v.Id == voiceId)
            ? voiceId
            : OpenAiTtsConfiguration.DefaultVoiceId;

    // IPluginSettingsProvider
    //
    // The Windows build exposed these via the WPF OpenAiSettingsView UserControl;
    // the fork renders settings generically from the metadata below. The fork's
    // IPluginSettingsProvider has no explicit "refresh"/"login" action, so the
    // API-key catalog fetch and the ChatGPT login flow are both driven from
    // ValidateAsync (the host's key-test entry point) — the same pattern B1
    // (xAI) used for its dynamic model/voice catalog.

    public IReadOnlyList<PluginSettingDefinition> GetSettingDefinitions() =>
        [
            new(
                Key: AuthModeSettingName,
                Label: Loc.L("Settings.ConnectionMethod"),
                Description: Loc.L("Settings.ConnectionMethodDescription"),
                Options:
                [
                    new PluginSettingOption(
                        OpenAiAuthMode.ApiKey.ToStorageValue(),
                        Loc.L("Settings.ApiKey")),
                    new PluginSettingOption(
                        OpenAiAuthMode.ChatGpt.ToStorageValue(),
                        Loc.L("Settings.ChatGptLogin")),
                ],
                Kind: PluginSettingKind.Dropdown
            ),
            new(
                Key: ApiKeySecretName,
                Label: Loc.L("Settings.ApiKey"),
                IsSecret: true,
                Placeholder: "sk-...",
                Description: Loc.L("Settings.ApiKeyDescription")
            ),
            new(
                Key: SelectedModelSettingName,
                Label: Loc.L("Settings.TranscriptionModel"),
                Description: Loc.L("Settings.TranscriptionModelDescription"),
                Options: TranscriptionModels
                    .Select(m => new PluginSettingOption(m.Id, m.DisplayName))
                    .ToList(),
                Kind: PluginSettingKind.Dropdown
            ),
            new(
                Key: SelectedLlmModelSettingName,
                Label: Loc.L("Settings.LlmModel"),
                Description: AuthMode == OpenAiAuthMode.ChatGpt
                    ? Loc.L("Settings.LlmModelDescriptionChatGpt")
                    : _fetchedLlmModels.Count > 0
                        ? Loc.L("Settings.LlmModelDescriptionFetched", _fetchedLlmModels.Count)
                        : Loc.L("Settings.LlmModelDescriptionDefault"),
                Options: SupportedModels
                    .Select(m => new PluginSettingOption(m.Id, m.DisplayName))
                    .ToList(),
                Kind: PluginSettingKind.Dropdown
            ),
            new(
                Key: ReasoningEffortSettingName,
                Label: Loc.L("Settings.ReasoningEffort"),
                Description: Loc.L("Settings.ReasoningEffortDescription"),
                Options:
                [
                    new PluginSettingOption("low", Loc.L("Settings.ReasoningLow")),
                    new PluginSettingOption("medium", Loc.L("Settings.ReasoningMedium")),
                    new PluginSettingOption("high", Loc.L("Settings.ReasoningHigh")),
                    new PluginSettingOption("xhigh", Loc.L("Settings.ReasoningXHigh")),
                ],
                Kind: PluginSettingKind.Dropdown
            ),
            new(
                Key: TemperatureModeSettingName,
                Label: Loc.L("Settings.Temperature"),
                Description: Loc.L("Settings.TemperatureDescription"),
                Options:
                [
                    new PluginSettingOption(
                        TemperatureModeProviderDefault,
                        Loc.L("Settings.TemperatureProviderDefault")),
                    new PluginSettingOption(
                        TemperatureModeCustom,
                        Loc.L("Settings.TemperatureCustom")),
                ],
                Kind: PluginSettingKind.Dropdown
            ),
            new(
                Key: TemperatureValueSettingName,
                Label: Loc.L("Settings.TemperatureValue"),
                Placeholder: "0.3",
                Description: Loc.L("Settings.TemperatureValueDescription"),
                Kind: PluginSettingKind.Text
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
                Description: Loc.L("Settings.VoiceDescription"),
                Options: AvailableVoices
                    .Select(v => new PluginSettingOption(v.Id, v.DisplayName))
                    .ToList(),
                Kind: PluginSettingKind.Dropdown
            ),
            new(
                Key: TtsInstructionsSettingName,
                Label: Loc.L("Settings.VoiceInstructions"),
                Placeholder: Loc.L("Settings.Optional"),
                Description: Loc.L("Settings.VoiceInstructionsDescription"),
                Kind: PluginSettingKind.Multiline
            ),
            new(
                Key: ForgetChatGptLoginSettingName,
                Label: Loc.L("Settings.ForgetChatGptLogin"),
                Description: Loc.L("Settings.ForgetChatGptLoginDescription"),
                Kind: PluginSettingKind.Boolean
            ),
        ];

    public Task<string?> GetSettingValueAsync(string key, CancellationToken ct = default) =>
        Task.FromResult(
            key switch
            {
                AuthModeSettingName => AuthMode.ToStorageValue(),
                ApiKeySecretName => ApiKey,
                SelectedModelSettingName => SelectedModelId,
                SelectedLlmModelSettingName => SelectedLlmModelId,
                ReasoningEffortSettingName => ReasoningEffort,
                TemperatureModeSettingName => TemperatureMode,
                TemperatureValueSettingName => TemperatureValue.ToString(
                    CultureInfo.InvariantCulture),
                SelectedVoiceSettingName => _selectedVoiceId,
                TtsInstructionsSettingName => TtsInstructions,
                ForgetChatGptLoginSettingName => _forgetChatGptLogin ? "true" : "false",
                LlmStreamingSettings.StreamResponsesSettingKey => _streamResponses ? "true" : "false",
                _ => null,
            }
        );

    public async Task SetSettingValueAsync(string key, string? value, CancellationToken ct = default)
    {
        switch (key)
        {
            case AuthModeSettingName:
                SetAuthMode(OpenAiAuthModeExtensions.Parse(value));
                break;
            case ApiKeySecretName:
                await SetApiKeyAsync(value ?? string.Empty);
                break;
            case SelectedModelSettingName:
                if (IsNewChoice(value, _preferredTranscriptionModelId, SelectedModelId, TranscriptionModels))
                    SelectModel(value!.Trim());
                break;
            case SelectedLlmModelSettingName:
                // Keep validation and persistence on the same catalog even during a daily refresh.
                lock (_catalogCredentialLock)
                {
                    if (IsNewChoice(value, SavedLlmModelId(AuthMode), SelectedLlmModelId, SupportedModels))
                        SelectLlmModel(value!);
                }
                break;
            case ReasoningEffortSettingName:
                if (!string.IsNullOrWhiteSpace(value))
                    SetReasoningEffort(value);
                break;
            case TemperatureModeSettingName:
                SetTemperatureMode(value);
                break;
            case TemperatureValueSettingName:
                // `double.TryParse(..., NumberStyles.Float, ...)` accepts
                // "NaN" / "Infinity" / "-Infinity" — reject them before they
                // can reach the persisted setting (System.Text.Json throws on
                // non-finite doubles by default, which would break both save
                // and the next activate).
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
            case SelectedVoiceSettingName:
                if (!string.IsNullOrWhiteSpace(value))
                    SelectVoice(value);
                break;
            case TtsInstructionsSettingName:
                SetTtsInstructions(value ?? string.Empty);
                break;
            case ForgetChatGptLoginSettingName:
                _forgetChatGptLogin = ParseBool(value);
                break;
            case LlmStreamingSettings.StreamResponsesSettingKey:
                SetStreamResponses(ParseBool(value));
                break;
        }
    }

    internal void SetStreamResponses(bool enabled)
    {
        _streamResponses = enabled;
        _host?.SetSetting(LlmStreamingSettings.StreamResponsesSettingKey, enabled);
    }

    public async Task<PluginSettingsValidationResult?> ValidateAsync(CancellationToken ct = default) =>
        AuthMode == OpenAiAuthMode.ChatGpt
            ? await ValidateChatGptAsync(ct)
            : await ValidateApiKeyModeAsync(ct);

    private async Task<PluginSettingsValidationResult?> ValidateApiKeyModeAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            return new PluginSettingsValidationResult(false, Loc.L("Settings.EnterApiKey"));

        var valid = await ValidateApiKeyAsync(ApiKey, ct);
        if (valid != true)
            return ApiKeyValidation.Failure(Loc, valid);

        var models = await RefreshAvailableLlmModelsAsync(ct);
        return new PluginSettingsValidationResult(
            true,
            models.LlmCount > 0
                ? Loc.L(models.TranscriptionCount > 0
                    ? "Settings.ApiKeyValidFetched"
                    : "Settings.ApiKeyValidLanguageModelsOnly", models.LlmCount)
                : models.TranscriptionCount > 0
                    ? Loc.L("Settings.ApiKeyValidAudioModels", models.TranscriptionCount)
                    : Loc.L(models.Fetched ? "Settings.ApiKeyValidNoModels" : "Settings.ApiKeyValidDefault")
        );
    }

    private async Task<PluginSettingsValidationResult?> ValidateChatGptAsync(CancellationToken ct)
    {
        if (_forgetChatGptLogin)
        {
            await ClearChatGptLoginAsync(ct);
            _forgetChatGptLogin = false;
            return new PluginSettingsValidationResult(true, Loc.L("Settings.ChatGptLoginRemoved"));
        }

        // Legacy Codex tokens and grants that lost plan usage cannot authorize the
        // plan-sharing flow: discard them and sign in again, with consent if registered.
        if (HasChatGptCredentials && !HasChatGptPlanPermission)
        {
            if (!string.IsNullOrWhiteSpace(Volatile.Read(ref _oauthCredentials).ClientId))
                SetPlanConsentDeclined(true);
            await ClearChatGptLoginAsync(ct);
        }

        if (HasChatGptCredentials)
        {
            // Stored credentials might have been revoked or expired beyond refresh.
            // ValidOAuthCredentialsAsync returns the cached credentials if the access token is
            // still valid, otherwise hits the refresh endpoint — either way, a
            // failure means the credentials no longer work.
            try
            {
                _ = await ValidOAuthCredentialsAsync(ct);
                return new PluginSettingsValidationResult(true, ChatGptConnectedMessage());
            }
            catch (Exception ex)
                when (ex is InvalidOperationException or HttpRequestException or JsonException)
            {
                // Don't auto-clear credentials here — HttpRequestException can also fire
                // on transient network failures where the stored tokens are still valid.
                // Surface the failure plus an explicit recovery path the user can take.
                return new PluginSettingsValidationResult(
                    false,
                    Loc.L("Settings.ChatGptLoginRefreshFailed", ex.Message));
            }
        }

        try
        {
            await LoginWithChatGptInBrowserAsync(ct);
            return new PluginSettingsValidationResult(true, ChatGptConnectedMessage());
        }
        catch (SocketException)
        {
            return new PluginSettingsValidationResult(
                false,
                Loc.L("Settings.ChatGptLoginPortInUse"));
        }
        catch (Win32Exception ex)
        {
            // The process supervisor launches the browser via xdg-open. On headless or
            // minimal installs with no default browser, that handoff fails here instead
            // of faulting the settings-validation command.
            return new PluginSettingsValidationResult(
                false,
                Loc.L("Settings.ChatGptLoginNoBrowser", ex.Message));
        }
        catch (Exception ex)
            when (ex is InvalidOperationException or HttpRequestException or IOException)
        {
            return new PluginSettingsValidationResult(false, Loc.L("Settings.ChatGptLoginFailed", ex.Message));
        }
    }

    private string ChatGptConnectedMessage() =>
        string.IsNullOrWhiteSpace(ChatGptPlanType)
            ? Loc.L("Settings.ChatGptLoginConnected")
            : Loc.L("Settings.ChatGptLoginConnectedPlan", ChatGptPlanType);

    private static bool ParseBool(string? value) =>
        string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);

    private sealed record OAuthCredentialSnapshot(
        string? AccessToken,
        string? RefreshToken,
        string? IdToken,
        string? AccountId,
        string? PlanType,
        DateTimeOffset? ExpiresAt,
        string? ClientId,
        string GrantedScopes)
    {
        public static OAuthCredentialSnapshot Empty { get; } =
            new(null, null, null, null, null, null, null, "");
    }

    private sealed record TranscriptionModelEntry(
        string Id,
        string DisplayName,
        string ApiModelName,
        string? ResponseFormat,
        bool SupportsTranslation,
        TranscriptionTransport Transport = TranscriptionTransport.Rest,
        TranscriptionLanguageFormat LanguageFormat = TranscriptionLanguageFormat.Singular)
    {
        public bool SupportsStreaming => Transport == TranscriptionTransport.Realtime;
    }

    private enum TranscriptionTransport
    {
        Rest,
        Realtime,
    }

    private enum TranscriptionLanguageFormat
    {
        Singular,
        Plural,
    }

    private sealed record OpenAiModelsResponse(List<OpenAiFetchedModel?> Data);
}
