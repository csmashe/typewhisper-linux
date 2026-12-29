extern alias OpenAi;
using OpenAiRealtimeStreamingSession = OpenAi::TypeWhisper.Plugins.Shared.OpenAi.OpenAiRealtimeStreamingSession;
using OpenAiRealtimeTranscriptCollector = OpenAi::TypeWhisper.Plugins.Shared.OpenAi.OpenAiRealtimeTranscriptCollector;
using OpenAiResponsesClient = OpenAi::TypeWhisper.Plugins.Shared.OpenAi.OpenAiResponsesClient;
using TypeWhisper.PluginSDK.Helpers;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Moq;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.Plugin.OpenAi;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.PluginSDK.Processes;
using TypeWhisper.PluginSDK.WebSockets;

// The CapturingHandler lambdas assert on the outgoing request (method, URI,
// headers, body) and return a canned response. ReSharper reads xUnit asserts
// as precondition checks and concludes those parameters are only validated,
// never used — but asserting on the request is exactly what these tests
// verify, so the inspection is a false positive here.
// ReSharper disable ParameterOnlyUsedForPreconditionCheck.Local

namespace TypeWhisper.PluginSystem.Tests;

public partial class OpenAiPluginTests
{
    [System.Text.RegularExpressions.GeneratedRegex(@"\{\d+\}")]
    private static partial System.Text.RegularExpressions.Regex PlaceholderRegex();

    [Theory]
    [InlineData("apiKey", "gpt-5.5")]
    [InlineData("chatgpt", "legacy-model")]
    public async Task ActivateAsync_MigratesLegacySelectionOnlyForSavedChatGptMode(string initialMode, string expectedChatModel)
    {
        var host = new TestPluginHostServices();
        host.SetSetting("authMode", initialMode);
        host.SetSetting("selectedLLMModel", "legacy-model");
        using var sut = new OpenAiPlugin();
        await sut.ActivateAsync(host);

        Assert.Equal(initialMode == "chatgpt" ? "legacy-model" : null,
            host.GetSetting<string>("selectedChatGPTModel"));
        sut.SetAuthMode(OpenAiAuthMode.ChatGpt);
        Assert.Equal(expectedChatModel, sut.SelectedLlmModelId);
        sut.SetAuthMode(OpenAiAuthMode.ApiKey);
        Assert.Equal("legacy-model", sut.SelectedLlmModelId);
        Assert.Equal("legacy-model", host.GetSetting<string>("selectedLLMModel"));
        await sut.ActivateAsync(host);
        sut.SetAuthMode(OpenAiAuthMode.ChatGpt);
        Assert.Equal(expectedChatModel, sut.SelectedLlmModelId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AuthMode_RestoresEachSelectionAcrossSwitchesAndReactivation(bool cached)
    {
        var host = new TestPluginHostServices();
        if (cached)
        {
            host.SetSetting("fetchedLLMModels", new List<OpenAiFetchedModel> { new("api-only", null) });
            host.SetSetting("fetchedChatGPTModels", new List<OpenAiChatGptModel> { new("chat-only", "Chat only", "list", 1, null) });
        }
        using (var sut = new OpenAiPlugin())
        {
            await sut.ActivateAsync(host);
            var apiModel = cached ? "api-only" : "gpt-4o";
            sut.SelectLlmModel(apiModel);
            sut.SetAuthMode(OpenAiAuthMode.ChatGpt);
            var chatModel = cached ? "chat-only" : "gpt-5.5";
            await sut.SetSettingValueAsync("selectedLLMModel", chatModel);
            sut.SetAuthMode(OpenAiAuthMode.ApiKey);
            Assert.Equal(apiModel, sut.SelectedLlmModelId);
            sut.SetAuthMode(OpenAiAuthMode.ChatGpt);
            Assert.Equal(chatModel, sut.SelectedLlmModelId);
            Assert.Equal(chatModel, await sut.GetSettingValueAsync("selectedLLMModel"));
            Assert.Equal(apiModel, host.GetSetting<string>("selectedLLMModel"));
            Assert.Equal(chatModel, host.GetSetting<string>("selectedChatGPTModel"));
        }
        using var reactivated = new OpenAiPlugin();
        await reactivated.ActivateAsync(host);
        Assert.Equal(cached ? "chat-only" : "gpt-5.5", reactivated.SelectedLlmModelId);
        reactivated.SetAuthMode(OpenAiAuthMode.ApiKey);
        Assert.Equal(cached ? "api-only" : "gpt-4o", reactivated.SelectedLlmModelId);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AuthMode_NormalizesSelectionsOnlyAgainstTheirOwnCatalog(bool apiCached, bool chatCached)
    {
        var host = new TestPluginHostServices();
        host.SetSetting("selectedLLMModel", "unknown-api");
        host.SetSetting("selectedChatGPTModel", "unknown-chat");
        if (apiCached)
            host.SetSetting("fetchedLLMModels", new List<OpenAiFetchedModel> { new("api-only", null) });
        if (chatCached)
            host.SetSetting("fetchedChatGPTModels", new List<OpenAiChatGptModel> { new("chat-only", "Chat only", "list", 1, null) });
        using var sut = new OpenAiPlugin();
        await sut.ActivateAsync(host);
        Assert.Equal(apiCached ? "api-only" : "unknown-api", sut.SelectedLlmModelId);
        sut.SetAuthMode(OpenAiAuthMode.ChatGpt);
        Assert.Equal(chatCached ? "chat-only" : "unknown-chat", sut.SelectedLlmModelId);
        sut.SetAuthMode(OpenAiAuthMode.ApiKey);
        Assert.Equal(apiCached ? "api-only" : "unknown-api", sut.SelectedLlmModelId);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task RefreshModelCatalogAsync_CredentialChangeDiscardsPendingCatalog(bool chatGpt, bool switchMode)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = new HttpClient(new CapturingHandler((request, _) =>
        {
            // Both catalogs now live at the public models endpoint; the bearer
            // credential tells the ChatGPT catalog request from the API-key one.
            Assert.Equal(ChatGptModelsEndpoint, request.RequestUri!.ToString());
            Assert.Equal(chatGpt ? "Bearer access" : "Bearer sk-old", request.Headers.Authorization?.ToString());
            started.SetResult();
            return response.Task;
        }));
        var host = new TestPluginHostServices
        {
            Secrets =
            {
                ["api-key"] = "sk-old",
                ["oauth-access-token"] = "access",
            },
        };
        host.SetSetting("oauthExpiresAt", DateTimeOffset.UtcNow.AddHours(1));
        SetChatGptPlanRegistration(host);
        host.SetSetting("authMode", chatGpt ? "chatgpt" : "apiKey");
        using var sut = new OpenAiPlugin(client);
        await sut.ActivateAsync(host);

        var refresh = sut.RefreshModelCatalogAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            if (switchMode)
                sut.SetAuthMode(chatGpt ? OpenAiAuthMode.ApiKey : OpenAiAuthMode.ChatGpt);
            else if (chatGpt)
                await sut.ClearChatGptLoginAsync();
            else
                await sut.SetApiKeyAsync("sk-new");
            var llmSelection = sut.SelectedLlmModelId;
            var transcriptionSelection = sut.SelectedModelId;
            var notifications = host.NotifyCapabilitiesChangedCount;
            host.SettingWrites.Clear();
            response.SetResult(JsonResponse(chatGpt
                ? """{"models":[{"slug":"gpt-future","display_name":"Future","visibility":"list"}]}"""
                : """{"data":[{"id":"gpt-future"},{"id":"gpt-transcribe-snapshot"}]}"""));
            await refresh.WaitAsync(TimeSpan.FromSeconds(5));

            if (switchMode)
            {
                Assert.Null(host.GetSetting<List<OpenAiChatGptModel>>("fetchedChatGPTModels"));
                Assert.Null(host.GetSetting<List<OpenAiFetchedModel>>("fetchedLLMModels"));
                Assert.Null(host.GetSetting<List<OpenAiFetchedModel>>("fetchedTranscriptionModels"));
            }
            else if (chatGpt)
                Assert.Empty(host.GetSetting<List<OpenAiChatGptModel>>("fetchedChatGPTModels")!);
            else
            {
                Assert.Empty(host.GetSetting<List<OpenAiFetchedModel>>("fetchedLLMModels")!);
                Assert.Empty(host.GetSetting<List<OpenAiFetchedModel>>("fetchedTranscriptionModels")!);
            }
            Assert.DoesNotContain(sut.SupportedModels, model => model.Id == "gpt-future");
            Assert.DoesNotContain(sut.TranscriptionModels, model => model.Id == "gpt-transcribe-snapshot");
            Assert.Equal(llmSelection, sut.SelectedLlmModelId);
            Assert.Equal(transcriptionSelection, sut.SelectedModelId);
            Assert.Empty(host.SettingWrites);
            Assert.Equal(notifications, host.NotifyCapabilitiesChangedCount);
        }
        finally
        {
            using var fallbackResponse = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            response.TrySetResult(fallbackResponse);
            await refresh.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task StartStreamingAsync_MissingApiKeyUsesLocalizedError()
    {
        using var sut = new OpenAiPlugin();
        var localization = new PluginLocalization(
            Path.GetFullPath(
                Path.Join("..", "..", "..", "..", "..", "plugins", "TypeWhisper.Plugin.OpenAi"),
                AppContext.BaseDirectory),
            "de");
        sut.SetLocalization(localization);
        var error = await Assert.ThrowsAsync<PluginRequestException>(
            () => sut.StartStreamingAsync("en", CancellationToken.None));
        Assert.Equal(localization.GetString("Settings.ApiKeyNotConfigured"), error.Message);
        Assert.NotEqual("API key not configured", error.Message);
    }

    [Theory]
    [InlineData("whisper-1", "fetchedTranscriptionModels")]
    [InlineData("gpt-4.1", "fetchedLLMModels")]
    [InlineData("unrelated-model", null)]
    public async Task RefreshModelCatalogAsync_SparseCategoriesPreserveOtherCacheAndSelection(
        string fetchedId, string? changedCache)
    {
        var host = new TestPluginHostServices
        {
            Secrets =
            {
                ["api-key"] = "sk-test",
            },
        };
        host.SetSetting("fetchedLLMModels", new List<OpenAiFetchedModel> { new("gpt-4.1-mini", null) });
        host.SetSetting("fetchedTranscriptionModels", new List<OpenAiFetchedModel> { new("gpt-4o-transcribe", null) });
        host.SetSetting("selectedLLMModel", "gpt-4.1-mini");
        host.SetSetting("selectedModel", "gpt-4o-transcribe");
        using var client = new HttpClient(new CapturingHandler((_, _) => Task.FromResult(
            JsonResponse(JsonSerializer.Serialize(new { data = new[] { new { id = fetchedId } } })))));
        using var sut = new OpenAiPlugin(client, clock: s_beforeTranscriptionShutdown);
        await sut.ActivateAsync(host);
        host.SettingWrites.Clear();
        var notifications = host.NotifyCapabilitiesChangedCount;

        await sut.RefreshModelCatalogAsync();

        Assert.Equal(changedCache == "fetchedLLMModels" ? fetchedId : "gpt-4.1-mini", Assert.Single(sut.SupportedModels).Id);
        Assert.Equal(changedCache == "fetchedTranscriptionModels" ? fetchedId : "gpt-4o-transcribe", Assert.Single(sut.TranscriptionModels).Id);
        Assert.Equal(changedCache == "fetchedLLMModels" ? fetchedId : "gpt-4.1-mini", sut.SelectedLlmModelId);
        Assert.Equal(changedCache == "fetchedTranscriptionModels" ? fetchedId : "gpt-4o-transcribe", sut.SelectedModelId);
        Assert.Equal("gpt-4.1-mini", host.GetSetting<string>("selectedLLMModel"));
        Assert.Equal("gpt-4o-transcribe", host.GetSetting<string>("selectedModel"));
        Assert.Equal(changedCache is null ? Array.Empty<string>() : [changedCache, "fetchedApiModelsAtUtc"], host.SettingWrites);
        Assert.Equal(notifications + (changedCache is null ? 0 : 1), host.NotifyCapabilitiesChangedCount);
        host.SettingWrites.Clear();
        notifications = host.NotifyCapabilitiesChangedCount;
        await sut.RefreshModelCatalogAsync();
        Assert.Equal(changedCache is null ? Array.Empty<string>() : ["fetchedApiModelsAtUtc"], host.SettingWrites);
        Assert.Equal(notifications, host.NotifyCapabilitiesChangedCount);
    }

    [Fact]
    public async Task TranscribeStreamingWithLanguageHintsAsync_SendsAllPluralHints()
    {
        var languages = new List<string>();
        using var client = new HttpClient(new CapturingHandler(async (request, _) =>
        {
            foreach (var part in Assert.IsType<MultipartFormDataContent>(request.Content))
                if (part.Headers.ContentDisposition!.Name!.Trim('"') == "languages[]")
                    languages.Add(await part.ReadAsStringAsync());
            return JsonResponse("""{"text":"hello"}""");
        }));
        using var sut = new OpenAiPlugin(client);
        var host = new TestPluginHostServices
        {
            Secrets =
            {
                ["api-key"] = "sk-test",
            },
        };
        await sut.ActivateAsync(host);
        sut.SelectModel("gpt-transcribe");
#pragma warning disable CA1859 // Host-style interface dispatch must reach the override, not the first-hint-only default.
        ITranscriptionEngineRole role = sut;
#pragma warning restore CA1859
        var result = await role.TranscribeStreamingWithLanguageHintsAsync(
            [0], ["de", "en"], false, null, _ => throw new InvalidOperationException("Unexpected progress"), CancellationToken.None);
        Assert.Equal(["de", "en"], languages);
        Assert.Equal("hello", result.Text);
    }

    [Fact]
    public async Task FailedChatGptCatalogAfterTokenRefresh_PreservesUncachedSelection()
    {
        var host = new TestPluginHostServices();
        host.SetSetting("authMode", "chatgpt");
        host.SetSetting("selectedChatGPTModel", "gpt-future");
        SetChatGptPlanRegistration(host);
        host.Secrets["oauth-access-token"] = "expired";
        host.Secrets["oauth-refresh-token"] = "refresh";
        var requestedUris = new List<string>();
        using var unavailableResponse = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        // ReSharper disable once AccessToDisposedClosure -- the handler only runs while sut lives, and sut is disposed before unavailableResponse.
        using var client = new HttpClient(new CapturingHandler((request, _) =>
        {
            requestedUris.Add(request.RequestUri!.ToString());
            return Task.FromResult(
                request.RequestUri!.Host == "auth.openai.com"
                    ? JsonResponse("""{"access_token":"fresh","expires_in":3600}""")
                    : unavailableResponse);
        }));
        using var sut = new OpenAiPlugin(client);
        await sut.ActivateAsync(host);
        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.RefreshModelCatalogAsync());
        // The token refresh succeeded and the catalog request was made with it, but failed.
        Assert.Equal([ChatGptTokenEndpoint, ChatGptModelsEndpoint], requestedUris);
        Assert.Equal("fresh", host.Secrets["oauth-access-token"]);
        Assert.Equal("gpt-future", sut.SelectedLlmModelId);
        Assert.Equal("gpt-future", host.GetSetting<string>("selectedChatGPTModel"));
    }


    [Fact]
    public async Task ClearChatGptLogin_ClearsAccountCatalog()
    {
        var host = new TestPluginHostServices();
        host.SetSetting("authMode", "chatgpt");
        host.SetSetting("fetchedChatGPTModels", new List<OpenAiChatGptModel> { new("gpt-future", "Future", "list", 1, null) });
        host.Secrets["oauth-access-token"] = "access";
        using var sut = new OpenAiPlugin();
        await sut.ActivateAsync(host);
        Assert.Equal("gpt-future", sut.SupportedModels[0].Id);
        await sut.ClearChatGptLoginAsync();
        Assert.Empty(host.GetSetting<List<OpenAiChatGptModel>>("fetchedChatGPTModels")!);
        Assert.Equal("gpt-5.5", sut.SupportedModels[0].Id);
        Assert.False(sut.HasChatGptCredentials);
    }

    [Theory]
    [InlineData("gpt-5.6-sol", "pro")]
    [InlineData("gpt-5.5", "unknown-plan")]
    public async Task ChatGptCatalog_PlanFilteringRetainsVisibleFallback(string expected, string plan)
    {
        var host = new TestPluginHostServices();
        host.SetSetting("authMode", "chatgpt");
        host.SetSetting("oauthPlanType", plan);
        host.SetSetting("oauthExpiresAt", DateTimeOffset.UtcNow.AddHours(1));
        SetChatGptPlanRegistration(host);
        host.Secrets["oauth-access-token"] = "access";
        // The catalog parser only keeps entries explicitly listed as visible.
        using var client = new HttpClient(new CapturingHandler((_, _) => Task.FromResult(JsonResponse("""
            {"models":[
                {"slug":"gpt-5.5","visibility":"list","priority":1,"available_in_plans":["plus"]},
                {"slug":"gpt-5.6-sol","visibility":"list","priority":2,"available_in_plans":["pro"]},
                {"slug":"hidden","visibility":"hide","priority":0}
            ]}
            """))));
        using var sut = new OpenAiPlugin(client);
        await sut.ActivateAsync(host);
        await sut.RefreshModelCatalogAsync();
        Assert.Equal(expected, sut.SupportedModels[0].Id);
        Assert.DoesNotContain(sut.SupportedModels, model => model.Id == "hidden");
        // The fetched catalog, not the built-in fallback list, is in use.
        Assert.DoesNotContain(sut.SupportedModels, model => model.Id == "gpt-5.4");
    }


    [Theory]
    [InlineData("OpenAi")]
    [InlineData("OpenAiCompatible")]
    public void Localization_AllFourLocalesHaveMatchingKeysAndPlaceholders(string plugin)
    {
        var directory = Path.GetFullPath(Path.Join("..", "..", "..", "..", "..", "plugins", $"TypeWhisper.Plugin.{plugin}", "Localization"), AppContext.BaseDirectory);
        var english = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Join(directory, "en.json")))!;
        foreach (var language in new[] { "de", "es", "ru" })
        {
            var translated = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Join(directory, $"{language}.json")))!;
            Assert.Equal(english.Keys.Order(), translated.Keys.Order());
            foreach (var (key, value) in english)
            {
                Assert.False(string.IsNullOrWhiteSpace(translated[key]));
                Assert.Equal(
                    PlaceholderRegex().Matches(value).Select(match => match.Value).Order(),
                    PlaceholderRegex().Matches(translated[key]).Select(match => match.Value).Order());
            }
        }
    }

    [Fact]
    public void RealtimeLivePayload_ForwardsPromptAndServerVad()
    {
        using var doc = JsonDocument.Parse(OpenAiRealtimeStreamingSession.CreateSessionUpdatePayload(
            OpenAiRealtimeStreamingSession.LiveModelId, ["de", "en"], "dictionary terms", useServerVad: true));
        var input = doc.RootElement.GetProperty("session").GetProperty("audio").GetProperty("input");
        Assert.Equal("dictionary terms", input.GetProperty("transcription").GetProperty("prompt").GetString());
        Assert.Equal("server_vad", input.GetProperty("turn_detection").GetProperty("type").GetString());
    }


    [Theory]
    [InlineData("gpt-transcribe", true)]
    [InlineData("gpt-live-transcribe", true)]
    [InlineData("whisper-1", false)]
    [InlineData("gpt-4o-transcribe", false)]
    [InlineData("gpt-4o-mini-transcribe", false)]
    [InlineData("gpt-realtime-whisper", false)]
    public async Task SupportsLanguageHints_FollowsSelectedModel(string model, bool expected)
    {
        using var sut = new OpenAiPlugin(new HttpClient(), clock: s_beforeTranscriptionShutdown);
        var host = new TestPluginHostServices
        {
            Secrets =
            {
                ["api-key"] = "sk-test",
            },
        };
        await sut.ActivateAsync(host);
        sut.SelectModel(model);
        Assert.Equal(expected, sut.SupportsLanguageHints);
        Assert.Equal(new DictionaryTermsBudget(MaxTotalChars: 600), sut.DictionaryTermsBudget);
    }

    [Theory]
    [InlineData("whisper-1", "verbose_json", true)]
    [InlineData("gpt-4o-transcribe", "json", false)]
    [InlineData("gpt-4o-mini-transcribe", "json", false)]
    public async Task SingularTranscriptionModels_SendOnlyFirstHint(string model, string format, bool translation)
    {
        var fields = new List<(string Name, string Value)>();
        using var client = new HttpClient(new CapturingHandler(async (request, _) =>
        {
            Assert.Equal(translation ? "/v1/audio/translations" : "/v1/audio/transcriptions", request.RequestUri!.AbsolutePath);
            foreach (var part in Assert.IsType<MultipartFormDataContent>(request.Content))
                fields.Add((part.Headers.ContentDisposition!.Name!.Trim('"'), await part.ReadAsStringAsync()));
            return JsonResponse("""{"text":"hello","language":"en"}""");
        }));
        using var sut = new OpenAiPlugin(client, clock: s_beforeTranscriptionShutdown);
        var host = new TestPluginHostServices
        {
            Secrets =
            {
                ["api-key"] = "sk-test",
            },
        };
        await sut.ActivateAsync(host);
        sut.SelectModel(model);
        await sut.TranscribeWithLanguageHintsAsync([0], [" de ", "en"], translation, "terms", CancellationToken.None);
        Assert.Equal(format, fields.Single(field => field.Name == "response_format").Value);
        Assert.DoesNotContain(fields, field => field.Name == "languages[]");
        if (!translation)
            Assert.Equal("de", fields.Single(field => field.Name == "language").Value);
        Assert.Equal("terms", fields.Single(field => field.Name == "prompt").Value);
    }

    [Theory]
    [InlineData("gpt-transcribe")]
    [InlineData("gpt-4o-transcribe")]
    [InlineData("gpt-4o-mini-transcribe")]
    [InlineData("gpt-live-transcribe")]
    [InlineData("gpt-realtime-whisper")]
    public async Task Translation_RejectsEveryUnsupportedModel(string model)
    {
        var requests = new List<HttpRequestMessage>();
        using var client = new HttpClient(new CapturingHandler((request, _) =>
        {
            requests.Add(request);
            return Task.FromResult(JsonResponse("""{"text":"hello","language":"en"}"""));
        }));
        using var sut = new OpenAiPlugin(client, clock: s_beforeTranscriptionShutdown);
        var host = new TestPluginHostServices
        {
            Secrets =
            {
                ["api-key"] = "sk-test",
            },
        };
        await sut.ActivateAsync(host);
        sut.SelectModel(model);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.TranscribeWithLanguageHintsAsync([0], ["de", "en"], true, null, CancellationToken.None));

        var displayName = sut.TranscriptionModels.Single(entry => entry.Id == model).DisplayName;
        Assert.Equal(host.Localization.GetString("Settings.TranslationUnsupported", displayName), error.Message);
        Assert.Equal($"{displayName} does not support translation.", error.Message);
        Assert.Empty(requests);
    }

    [Theory]
    [InlineData("en", "GPT Transcribe does not support translation.")]
    [InlineData("de", "GPT Transcribe unterstützt keine Übersetzung.")]
    [InlineData("es", "GPT Transcribe no admite traducción.")]
    [InlineData("ru", "GPT Transcribe не поддерживает перевод.")]
    public async Task Translation_UsesLocalizedModelRejection(string language, string expected)
    {
        var requests = new List<HttpRequestMessage>();
        using var client = new HttpClient(new CapturingHandler((request, _) =>
        {
            requests.Add(request);
            return Task.FromResult(JsonResponse("""{"text":"hello"}"""));
        }));
        var host = new TestPluginHostServices
        {
            Localization = new PluginLocalization(
                Path.GetFullPath(
                    Path.Join("..", "..", "..", "..", "..", "plugins", "TypeWhisper.Plugin.OpenAi"),
                    AppContext.BaseDirectory),
                language),
            Secrets = { ["api-key"] = "sk-test" },
        };
        using var sut = new OpenAiPlugin(client);
        await sut.ActivateAsync(host);
        sut.SelectModel("gpt-transcribe");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.TranscribeWithLanguageHintsAsync([0], ["de"], true, null, CancellationToken.None));

        Assert.Equal(expected, error.Message);
        Assert.Empty(requests);
    }

    [Theory]
    [InlineData("apiKey")]
    [InlineData("chatgpt")]
    public async Task RefreshModelCatalogAsync_FailurePreservesCachedSelection(string authMode)
    {
        using var unavailableResponse = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        // ReSharper disable once AccessToDisposedClosure -- the handler only runs while sut lives, and sut is disposed before unavailableResponse.
        using var client = new HttpClient(new CapturingHandler((_, _) =>
            Task.FromResult(unavailableResponse)));
        var host = new TestPluginHostServices();
        host.SetSetting("authMode", authMode);
        var selectionKey = authMode == "chatgpt" ? "selectedChatGPTModel" : "selectedLLMModel";
        host.SetSetting(selectionKey, "gpt-future");
        host.SetSetting("selectedModel", "whisper-1");
        host.SetSetting("fetchedTranscriptionModels", new List<OpenAiFetchedModel> { new("whisper-1", "openai") });
        host.SetSetting("oauthExpiresAt", DateTimeOffset.UtcNow.AddHours(1));
        // Plan permission lets the ChatGPT case reach the failing catalog request.
        SetChatGptPlanRegistration(host);
        host.Secrets["api-key"] = "sk-test";
        host.Secrets["oauth-access-token"] = "access";
        using var sut = new OpenAiPlugin(client, clock: s_beforeTranscriptionShutdown);
        await sut.ActivateAsync(host);
        Assert.Equal("gpt-future", sut.SelectedLlmModelId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.RefreshModelCatalogAsync());
        Assert.Equal("gpt-future", sut.SelectedLlmModelId);
        Assert.Equal("gpt-future", host.GetSetting<string>(selectionKey));
        Assert.Equal("whisper-1", sut.SelectedModelId);
        Assert.Equal(["whisper-1"], sut.TranscriptionModels.Select(model => model.Id));
        Assert.Equal(0, host.NotifyCapabilitiesChangedCount);
    }

    [Fact]
    public async Task ApiKeyChange_ClearsBothCatalogCaches()
    {
        var host = new TestPluginHostServices
        {
            Secrets =
            {
                ["api-key"] = "sk-old",
            },
        };
        host.SetSetting("fetchedLLMModels", new List<OpenAiFetchedModel> { new("gpt-future", "openai") });
        host.SetSetting("fetchedTranscriptionModels", new List<OpenAiFetchedModel> { new("gpt-transcribe-snapshot", "openai") });
        host.SetSetting("selectedModel", "gpt-transcribe-snapshot");
        using var sut = new OpenAiPlugin();
        await sut.ActivateAsync(host);
        await sut.SetApiKeyAsync("sk-new");
        Assert.Empty(host.GetSetting<List<OpenAiFetchedModel>>("fetchedLLMModels")!);
        Assert.Empty(host.GetSetting<List<OpenAiFetchedModel>>("fetchedTranscriptionModels")!);
        Assert.Equal("gpt-transcribe", sut.SelectedModelId);
    }

    [Theory]
    [InlineData("gpt-transcribe-snapshot", true)]
    [InlineData("whisper-1-snapshot", true)]
    [InlineData("gpt-4o-transcribe-snapshot", true)]
    [InlineData("gpt-4o-mini-transcribe-snapshot", true)]
    [InlineData("gpt-live-transcribe-snapshot", true)]
    [InlineData("gpt-realtime-whisper-snapshot", true)]
    [InlineData("gpt-transcriber", false)]
    [InlineData("gpt-4o-transcribe-diarize", false)]
    [InlineData("gpt-audio", false)]
    public async Task DiscoveredModels_MatchOnlySupportedFamilies(string model, bool supported)
    {
        using var client = new HttpClient(new CapturingHandler((_, _) =>
            Task.FromResult(JsonResponse(JsonSerializer.Serialize(new { data = new[] { new { id = model } } })))));
        var host = new TestPluginHostServices
        {
            Secrets =
            {
                ["api-key"] = "sk-test",
            },
        };
        using var sut = new OpenAiPlugin(client);
        await sut.ActivateAsync(host);
        await sut.RefreshModelCatalogAsync();
        Assert.Equal(supported, sut.TranscriptionModels.Any(entry => entry.Id == model));
    }


    [Fact]
    public async Task RefreshAvailableLlmModels_RefreshesExpiredChatGptTokenBeforeCatalogRequest()
    {
        var requestedUris = new List<string>();
        var handler = new CapturingHandler((request, body) =>
        {
            requestedUris.Add(request.RequestUri!.ToString());
            if (request.RequestUri!.Host == "auth.openai.com")
            {
                Assert.Contains("grant_type=refresh_token", body);
                Assert.Contains("refresh_token=old-refresh-token", body);
                // The refresh uses the issued app registration and the API resource.
                Assert.Contains($"client_id={ChatGptIssuedClientId}", body);
                Assert.Contains($"resource={Uri.EscapeDataString(OpenAiOAuthClient.Resource)}", body);
                return Task.FromResult(JsonResponse("""
                {
                  "access_token": "new-access-token",
                  "refresh_token": "new-refresh-token",
                  "expires_in": 3600
                }
                """));
            }

            Assert.Equal("Bearer new-access-token", request.Headers.Authorization?.ToString());
            return Task.FromResult(JsonResponse("""
            {
              "models": [
                {
                  "slug": "gpt-5.6-sol",
                  "display_name": "GPT-5.6-Sol",
                  "visibility": "list",
                  "priority": 1
                }
              ]
            }
            """));
        });
        var host = new TestPluginHostServices();
        host.SetSetting("authMode", "chatgpt");
        host.SetSetting("oauthAccountID", "acct_123");
        host.SetSetting("oauthExpiresAt", DateTimeOffset.UtcNow.AddMinutes(-1));
        SetChatGptPlanRegistration(host);
        host.Secrets["oauth-access-token"] = "expired-access-token";
        host.Secrets["oauth-refresh-token"] = "old-refresh-token";

        using var httpClient = new HttpClient(handler);
        var sut = new OpenAiPlugin(httpClient);
        await sut.ActivateAsync(host);

        var models = await sut.RefreshAvailableLlmModelsAsync();

        Assert.Equal([ChatGptTokenEndpoint, ChatGptModelsEndpoint], requestedUris);
        Assert.Equal(1, models.LlmCount);
        Assert.Equal(["gpt-5.6-sol"], sut.SupportedModels.Select(model => model.Id).ToArray());
        Assert.Equal("new-access-token", host.Secrets["oauth-access-token"]);
        Assert.Equal("new-refresh-token", host.Secrets["oauth-refresh-token"]);
        Assert.True(sut.HasChatGptPlanPermission);
    }

    [Fact]
    public async Task RefreshAvailableLlmModels_QueriesAccountSpecificChatGptCatalog()
    {
        HttpRequestMessage? capturedRequest = null;
        var handler = new CapturingHandler((request, _) =>
        {
            capturedRequest = request;
            return Task.FromResult(JsonResponse("""
            {
              "models": [
                null,
                {
                  "slug": "gpt-5.6-sol",
                  "display_name": "GPT-5.6-Sol",
                  "visibility": "list",
                  "priority": 1,
                  "available_in_plans": ["plus", "pro"]
                },
                {
                  "slug": "gpt-5.6-luna",
                  "display_name": "GPT-5.6-Luna",
                  "visibility": "list",
                  "priority": 2,
                  "available_in_plans": ["pro"]
                },
                {
                  "slug": "gpt-5.5",
                  "display_name": "GPT-5.5",
                  "visibility": "list",
                  "priority": 7,
                  "available_in_plans": []
                },
                {
                  "slug": "codex-auto-review",
                  "display_name": "Codex Auto Review",
                  "visibility": "hide",
                  "priority": 40
                }
              ]
            }
            """));
        });
        var host = new TestPluginHostServices();
        host.SetSetting("authMode", "chatgpt");
        host.SetSetting("selectedChatGPTModel", "stale-model");
        host.SetSetting("oauthAccountID", "acct_123");
        host.SetSetting("oauthPlanType", "plus");
        host.SetSetting("oauthExpiresAt", DateTimeOffset.UtcNow.AddHours(1));
        SetChatGptPlanRegistration(host);
        host.Secrets["oauth-access-token"] = "access-token";
        host.Secrets["oauth-refresh-token"] = "refresh-token";

        using var httpClient = new HttpClient(handler);
        var sut = new OpenAiPlugin(httpClient);
        await sut.ActivateAsync(host);

        var models = await sut.RefreshAvailableLlmModelsAsync(CancellationToken.None);

        // Request shape: the public models endpoint with no client_version query.
        // The account is identified by the plan-scoped bearer token alone; the
        // private-backend ChatGPT-Account-Id and originator headers are gone.
        Assert.NotNull(capturedRequest);
        Assert.Equal(ChatGptModelsEndpoint, capturedRequest.RequestUri?.ToString());
        Assert.Equal("Bearer access-token", capturedRequest.Headers.Authorization?.ToString());
        Assert.Equal("application/json", capturedRequest.Headers.Accept.Single().MediaType);
        Assert.Equal($"TypeWhisper-OpenAI-Plugin/{sut.PluginVersion}", capturedRequest.Headers.UserAgent.ToString());
        Assert.False(capturedRequest.Headers.Contains("ChatGPT-Account-Id"));
        Assert.False(capturedRequest.Headers.Contains("originator"));

        // Catalog content: a null entry is skipped, hidden models are dropped,
        // and models outside the account's plan ("pro"-only luna) are filtered.
        Assert.Equal(2, models.LlmCount);
        Assert.Equal(["gpt-5.6-sol", "gpt-5.5"], sut.SupportedModels.Select(model => model.Id).ToArray());
        Assert.Equal("GPT-5.6-Sol", sut.SupportedModels[0].DisplayName);
        Assert.Equal("gpt-5.6-sol", sut.SelectedLlmModelId);
        Assert.Equal("stale-model", host.GetSetting<string>("selectedChatGPTModel"));
        Assert.Equal(1, host.NotifyCapabilitiesChangedCount);

        var cachedModels =
            host.GetSetting<List<OpenAiChatGptModel>>("fetchedChatGPTModels");
        Assert.NotNull(cachedModels);
        Assert.Equal(["gpt-5.6-sol", "gpt-5.5"], cachedModels.Select(model => model.Slug).ToArray());
    }

    [Fact]
    public async Task RefreshAvailableLlmModels_KeepsCachedCatalogsWhenApiRequestFails()
    {
        using var unavailableResponse = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        // ReSharper disable once AccessToDisposedClosure -- the handler only runs while sut lives, and sut is disposed before unavailableResponse.
        var handler = new CapturingHandler((_, _) =>
            Task.FromResult(unavailableResponse));
        var host = new TestPluginHostServices
        {
            Secrets =
            {
                ["api-key"] = "sk-live",
            },
        };
        host.SetSetting(
            "fetchedLLMModels",
            new List<OpenAiFetchedModel> { new("gpt-4.1-mini", "openai") });
        host.SetSetting(
            "fetchedTranscriptionModels",
            new List<OpenAiFetchedModel> { new("whisper-1", "openai") });
        host.SetSetting("selectedModel", "whisper-1");

        using var httpClient = new HttpClient(handler);
        var sut = new OpenAiPlugin(httpClient, clock: s_beforeTranscriptionShutdown);
        await sut.ActivateAsync(host);

        var models = await sut.RefreshAvailableLlmModelsAsync();

        Assert.False(models.Fetched);
        Assert.Equal(["gpt-4.1-mini"], sut.SupportedModels.Select(model => model.Id).ToArray());
        Assert.Equal(["whisper-1"], sut.TranscriptionModels.Select(model => model.Id).ToArray());
        Assert.Equal("whisper-1", sut.SelectedModelId);
        Assert.Equal(0, host.NotifyCapabilitiesChangedCount);
    }

    [Fact]
    public async Task GPTTranscribe_RejectsTranslationBeforeSendingRequest()
    {
        var requests = 0;
        var handler = new CapturingHandler((_, _) =>
        {
            requests++;
            return Task.FromResult(JsonResponse("{}"));
        });
        using var httpClient = new HttpClient(handler);
        var host = new TestPluginHostServices
        {
            Secrets =
            {
                ["api-key"] = "sk-test",
            },
        };
        var sut = new OpenAiPlugin(httpClient);
        await sut.ActivateAsync(host);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.TranscribeAsync(
                [0, 1, 2, 3],
                "de",
                translate: true,
                prompt: null,
                CancellationToken.None));

        Assert.Contains("does not support translation", exception.Message);
        Assert.Equal(0, requests);
    }

    [Fact]
    public void GPTTranscribeResponseParser_AcceptsNewAndLegacyLanguageShapes()
    {
        var current = OpenAiTranscriptionClient.ParseTranscriptionResponse(
            """{"text":"Bonjour","languages":[{"code":"fr"}]}""");
        var legacy = OpenAiTranscriptionClient.ParseTranscriptionResponse(
            """{"text":"Hello","language":"en"}""");

        Assert.Equal("fr", current.DetectedLanguage);
        Assert.Equal("en", legacy.DetectedLanguage);
    }

    [Fact]
    public void GPTTranscribeResponseParser_PreservesSegmentNoSpeechProbability()
    {
        var result = OpenAiTranscriptionClient.ParseTranscriptionResponse("""
            {
                "text": "Please send the updated draft. See you tomorrow. Thank you.",
                "language": "en",
                "duration": 8.0,
                "segments": [
                    { "text": " Please send the updated draft.", "start": 0.0, "end": 3.0, "no_speech_prob": 0.02 },
                    { "text": " See you tomorrow.", "start": 3.0, "end": 5.0 },
                    { "text": " Thank you.", "start": 5.0, "end": 8.0, "no_speech_prob": 0.95 }
                ]
            }
            """);

        Assert.Equal(3, result.Segments.Count);
        Assert.Equal(0.02f, result.Segments[0].NoSpeechProbability);
        Assert.Null(result.Segments[1].NoSpeechProbability);
        Assert.Equal(0.95f, result.Segments[2].NoSpeechProbability);
        Assert.Equal(0.02f, result.NoSpeechProbability);
        Assert.Equal(0.0, result.Segments[0].Start);
        Assert.Equal(3.0, result.Segments[0].End);
        Assert.Equal(3.0, result.Segments[1].Start);
        Assert.Equal(5.0, result.Segments[1].End);
        Assert.Equal(5.0, result.Segments[2].Start);
        Assert.Equal(8.0, result.Segments[2].End);
    }

    [Fact]
    public void GPTTranscribeResponseParser_TerminalSilenceSegmentIsTrimmedByHost()
    {
        var result = OpenAiTranscriptionClient.ParseTranscriptionResponse("""
            {
                "text": "Please send the updated draft. Thank you.",
                "language": "en",
                "duration": 8.0,
                "segments": [
                    { "text": " Please send the updated draft.", "start": 0.0, "end": 5.0, "no_speech_prob": 0.02 },
                    { "text": " Thank you.", "start": 5.0, "end": 8.0, "no_speech_prob": 0.95 }
                ]
            }
            """);

        var trimmed = TerminalHallucinationTrimmer.Trim(result);

        Assert.Equal("Please send the updated draft.", trimmed.Text);
        Assert.Single(trimmed.Segments);
    }

    [Fact]
    public async Task DiscoveredGPTTranscribeSnapshot_UsesPluralRequestShape()
    {
        const string snapshotModel = "gpt-transcribe-2026-07-28";
        var fields = new List<(string Name, string Value)>();
        var handler = new CapturingHandler(async (request, _) =>
        {
            if (request.Method == HttpMethod.Get)
            {
                return JsonResponse($$"""
                {
                  "data": [
                    { "id": "{{snapshotModel}}", "owned_by": "openai" }
                  ]
                }
                """);
            }

            var multipart = Assert.IsType<MultipartFormDataContent>(request.Content);
            foreach (var part in multipart)
            {
                var name = part.Headers.ContentDisposition?.Name?.Trim('"') ?? "";
                fields.Add((name, await part.ReadAsStringAsync()));
            }

            return JsonResponse("""{"text":"Hallo","languages":[{"code":"de"}]}""");
        });
        using var httpClient = new HttpClient(handler);
        var host = new TestPluginHostServices
        {
            Secrets =
            {
                ["api-key"] = "sk-test",
            },
        };
        var sut = new OpenAiPlugin(httpClient);
        await sut.ActivateAsync(host);

        await sut.RefreshAvailableLlmModelsAsync();
        var result = await sut.TranscribeWithLanguageHintsAsync(
            [0, 1, 2, 3],
            ["de", "en"],
            translate: false,
            prompt: "TypeWhisper",
            CancellationToken.None);

        Assert.Equal([snapshotModel], sut.TranscriptionModels.Select(model => model.Id).ToArray());
        Assert.Equal(snapshotModel, sut.SelectedModelId);
        Assert.Equal("Hallo", result.Text);
        Assert.Equal(snapshotModel, fields.Single(field => field.Name == "model").Value);
        Assert.Equal(
            ["de", "en"],
            fields.Where(field => field.Name == "languages[]").Select(field => field.Value).ToArray());
        Assert.DoesNotContain(fields, field => field.Name == "language");
    }

    [Fact]
    public async Task GPTTranscribeRequest_UsesOrderedPluralLanguagesAndDictionaryPrompt()
    {
        var fields = new List<(string Name, string Value)>();
        var handler = new CapturingHandler(async (request, _) =>
        {
            Assert.Equal("https://api.openai.com/v1/audio/transcriptions", request.RequestUri?.ToString());
            Assert.Equal("Bearer sk-test", request.Headers.Authorization?.ToString());

            var multipart = Assert.IsType<MultipartFormDataContent>(request.Content);
            foreach (var part in multipart)
            {
                var name = part.Headers.ContentDisposition?.Name?.Trim('"') ?? "";
                fields.Add((name, await part.ReadAsStringAsync()));
            }

            return JsonResponse("""
            {
              "text": "  Hallo world  ",
              "languages": [{ "code": "de" }],
              "duration": 2.5
            }
            """);
        });
        using var httpClient = new HttpClient(handler);
        var host = new TestPluginHostServices
        {
            Secrets =
            {
                ["api-key"] = "sk-test",
            },
        };
        var sut = new OpenAiPlugin(httpClient);
        await sut.ActivateAsync(host);

        var result = await sut.TranscribeWithLanguageHintsAsync(
            [0, 1, 2, 3],
            [" de ", "auto", "en", "DE"],
            translate: false,
            "TypeWhisper, OpenAI",
            CancellationToken.None);

        Assert.Equal("Hallo world", result.Text);
        Assert.Equal("de", result.DetectedLanguage);
        Assert.Equal(2.5, result.DurationSeconds);
        Assert.Equal("gpt-transcribe", fields.Single(field => field.Name == "model").Value);
        Assert.DoesNotContain(fields, field => field.Name == "response_format");
        Assert.Equal(
            ["de", "en"],
            fields.Where(field => field.Name == "languages[]").Select(field => field.Value).ToArray());
        Assert.DoesNotContain(fields, field => field.Name == "language");
        Assert.Equal("TypeWhisper, OpenAI", fields.Single(field => field.Name == "prompt").Value);
    }

    private static readonly string s_structuredPrompt = PluginTranscriptionPrompt.Encode(
        "A support call about billing.",
        ["Washington, D.C.", "say \"hi\"", "Zürich", "a<b", "line\nbreak", "AC-42"])!;

    [Fact]
    public void StructuredDictionaryTerms_AreSupported()
    {
        using var sut = new OpenAiPlugin();
        Assert.True(sut.SupportsStructuredDictionaryTerms);
    }

    [Theory]
    [InlineData("A support call about billing.")]
    [InlineData(null)]
    public async Task GPTTranscribe_StructuredPrompt_SendsTermsAsKeywordsBesidePromptText(string? text)
    {
        var fields = new List<(string Name, string Value)>();
        using var client = new HttpClient(new CapturingHandler(async (request, _) =>
        {
            foreach (var part in Assert.IsType<MultipartFormDataContent>(request.Content))
                fields.Add((part.Headers.ContentDisposition!.Name!.Trim('"'), await part.ReadAsStringAsync()));
            return JsonResponse("""{"text":"hello"}""");
        }));
        using var sut = new OpenAiPlugin(client);
        await sut.ActivateAsync(new TestPluginHostServices { Secrets = { ["api-key"] = "sk-test" } });
        sut.SelectModel("gpt-transcribe");

        await sut.TranscribeWithLanguageHintsAsync(
            [0], ["en"], false,
            PluginTranscriptionPrompt.Encode(text, ["Washington, D.C.", "say \"hi\"", "Zürich", "a<b", "line\nbreak", "AC-42"]),
            CancellationToken.None);

        Assert.Equal(
            ["Washington, D.C.", "say \"hi\"", "Zürich", "AC-42"],
            fields.Where(field => field.Name == "keywords[]").Select(field => field.Value).ToArray());
        Assert.Equal(
            text is null ? "a<b, line\nbreak" : text + Environment.NewLine + "a<b, line\nbreak",
            fields.Single(field => field.Name == "prompt").Value);
    }

    [Fact]
    public async Task GPTTranscribe_StructuredPromptWithOnlyValidKeywords_KeepsPromptText()
    {
        var fields = new List<(string Name, string Value)>();
        using var client = new HttpClient(new CapturingHandler(async (request, _) =>
        {
            foreach (var part in Assert.IsType<MultipartFormDataContent>(request.Content))
                fields.Add((part.Headers.ContentDisposition!.Name!.Trim('"'), await part.ReadAsStringAsync()));
            return JsonResponse("""{"text":"hello"}""");
        }));
        using var sut = new OpenAiPlugin(client);
        await sut.ActivateAsync(new TestPluginHostServices { Secrets = { ["api-key"] = "sk-test" } });
        sut.SelectModel("gpt-transcribe");

        await sut.TranscribeWithLanguageHintsAsync(
            [0], ["en"], false, PluginTranscriptionPrompt.Encode(null, ["AC-42"]), CancellationToken.None);

        Assert.Equal("AC-42", fields.Single(field => field.Name == "keywords[]").Value);
        Assert.DoesNotContain(fields, field => field.Name == "prompt");
    }

    [Theory]
    [InlineData("tab\tterm")]
    [InlineData("line\u2028separator")]
    [InlineData("paragraph\u2029separator")]
    [InlineData("nul\0term")]
    [InlineData("a>b")]
    public async Task GPTTranscribe_InvalidKeywordTerm_GoesIntoPrompt(string term)
    {
        var fields = new List<(string Name, string Value)>();
        using var client = new HttpClient(new CapturingHandler(async (request, _) =>
        {
            foreach (var part in Assert.IsType<MultipartFormDataContent>(request.Content))
                fields.Add((part.Headers.ContentDisposition!.Name!.Trim('"'), await part.ReadAsStringAsync()));
            return JsonResponse("""{"text":"hello"}""");
        }));
        using var sut = new OpenAiPlugin(client);
        await sut.ActivateAsync(new TestPluginHostServices { Secrets = { ["api-key"] = "sk-test" } });
        sut.SelectModel("gpt-transcribe");

        await sut.TranscribeWithLanguageHintsAsync(
            [0], ["en"], false, PluginTranscriptionPrompt.Encode(null, [term, "AC-42"]), CancellationToken.None);

        Assert.Equal("AC-42", fields.Single(field => field.Name == "keywords[]").Value);
        Assert.Equal(term, fields.Single(field => field.Name == "prompt").Value);
    }

    [Theory]
    [InlineData("whisper-1")]
    [InlineData("gpt-4o-transcribe")]
    [InlineData("gpt-4o-mini-transcribe")]
    public async Task OlderModels_StructuredPrompt_SendsTermsAsPlainPromptText(string model)
    {
        var fields = new List<(string Name, string Value)>();
        using var client = new HttpClient(new CapturingHandler(async (request, _) =>
        {
            foreach (var part in Assert.IsType<MultipartFormDataContent>(request.Content))
                fields.Add((part.Headers.ContentDisposition!.Name!.Trim('"'), await part.ReadAsStringAsync()));
            return JsonResponse("""{"text":"hello","language":"en"}""");
        }));
        using var sut = new OpenAiPlugin(client, clock: s_beforeTranscriptionShutdown);
        await sut.ActivateAsync(new TestPluginHostServices { Secrets = { ["api-key"] = "sk-test" } });
        sut.SelectModel(model);

        await sut.TranscribeWithLanguageHintsAsync([0], ["en"], false, s_structuredPrompt, CancellationToken.None);

        Assert.Equal(
            "A support call about billing." + Environment.NewLine
            + "Washington, D.C., say \"hi\", Zürich, a<b, line\nbreak, AC-42",
            fields.Single(field => field.Name == "prompt").Value);
        Assert.DoesNotContain(fields, field => field.Name == "keywords[]");
    }

    [Fact]
    public async Task MalformedDictionaryEnvelope_FailsBeforeSending()
    {
        var requests = 0;
        using var client = new HttpClient(new CapturingHandler((_, _) =>
        {
            requests++;
            return Task.FromResult(JsonResponse("""{"text":"hello"}"""));
        }));
        var transport = new ScriptedWebSocketTransport(connected: false);
        using var sut = new OpenAiPlugin(client, new ScriptedWebSocketTransportFactory(transport));
        await sut.ActivateAsync(new TestPluginHostServices { Secrets = { ["api-key"] = "sk-test" } });
        const string malformed = PluginTranscriptionPrompt.EnvelopePrefix + "{}";

        await Assert.ThrowsAsync<FormatException>(() =>
            sut.TranscribeWithLanguageHintsAsync([0], [], false, malformed, CancellationToken.None));
        sut.SelectModel(OpenAiRealtimeStreamingSession.LiveModelId);
        await Assert.ThrowsAsync<FormatException>(() =>
            sut.StartStreamingWithLanguageHintsAndPromptAsync([], malformed, CancellationToken.None));

        Assert.Equal(0, requests);
        Assert.Null(transport.ConnectionOptions);
    }

    [Fact]
    public async Task LiveStreaming_StructuredPrompt_SendsKeywordsInSessionUpdate()
    {
        var transport = new ScriptedWebSocketTransport(connected: false);
        using var client = new HttpClient();
        using var sut = new OpenAiPlugin(client, new ScriptedWebSocketTransportFactory(transport));
        await sut.ActivateAsync(new TestPluginHostServices { Secrets = { ["api-key"] = "sk-test" } });
        sut.SelectModel(OpenAiRealtimeStreamingSession.LiveModelId);

        await using var session = await sut.StartStreamingWithLanguageHintsAndPromptAsync(
            ["en"], s_structuredPrompt, CancellationToken.None);
        var transcription = ReadSessionTranscription(await transport.NextSentAsync());

        Assert.Equal(
            "A support call about billing." + Environment.NewLine + "a<b, line\nbreak",
            transcription.GetProperty("prompt").GetString());
        Assert.Equal(
            ["Washington, D.C.", "say \"hi\"", "Zürich", "AC-42"],
            transcription.GetProperty("keywords").EnumerateArray().Select(keyword => keyword.GetString()!).ToArray());
    }

    [Fact]
    public async Task LegacyRealtimeStreaming_StructuredPrompt_SendsPlainPromptText()
    {
        var transport = new ScriptedWebSocketTransport(connected: false);
        using var client = new HttpClient();
        using var sut = new OpenAiPlugin(client, new ScriptedWebSocketTransportFactory(transport));
        await sut.ActivateAsync(new TestPluginHostServices { Secrets = { ["api-key"] = "sk-test" } });
        sut.SelectModel(OpenAiRealtimeStreamingSession.LegacyModelId);

        await using var session = await sut.StartStreamingWithLanguageHintsAndPromptAsync(
            ["en"], s_structuredPrompt, CancellationToken.None);
        var transcription = ReadSessionTranscription(await transport.NextSentAsync());

        Assert.Equal(
            "A support call about billing." + Environment.NewLine
            + "Washington, D.C., say \"hi\", Zürich, a<b, line\nbreak, AC-42",
            transcription.GetProperty("prompt").GetString());
        Assert.False(transcription.TryGetProperty("keywords", out _));
    }

    [Fact]
    public void RealtimeLegacySessionUpdatePayload_IgnoresKeywords()
    {
        using var doc = JsonDocument.Parse(OpenAiRealtimeStreamingSession.CreateSessionUpdatePayload(
            OpenAiRealtimeStreamingSession.LegacyModelId, ["en"], null, useServerVad: true, keywords: ["AC-42"]));
        var transcription = doc.RootElement.GetProperty("session").GetProperty("audio").GetProperty("input")
            .GetProperty("transcription");

        Assert.False(transcription.TryGetProperty("keywords", out _));
    }

    private static JsonElement ReadSessionTranscription(WebSocketOutboundMessage message)
    {
        using var doc = JsonDocument.Parse(message.Payload);
        Assert.Equal("session.update", doc.RootElement.GetProperty("type").GetString());
        return doc.RootElement.GetProperty("session").GetProperty("audio").GetProperty("input")
            .GetProperty("transcription").Clone();
    }

    [Fact]
    public void RealtimeLiveSnapshotSessionUpdatePayload_UsesLiveModelShape()
    {
        const string snapshotModel = "gpt-live-transcribe-2026-07-28";
        var json = OpenAiRealtimeStreamingSession.CreateSessionUpdatePayload(
            snapshotModel,
            ["de", "en"],
            prompt: null, useServerVad: false);

        using var doc = JsonDocument.Parse(json);
        var transcription = doc.RootElement
            .GetProperty("session")
            .GetProperty("audio")
            .GetProperty("input")
            .GetProperty("transcription");

        Assert.Equal(snapshotModel, transcription.GetProperty("model").GetString());
        Assert.Equal(["de", "en"], transcription.GetProperty("languages")
            .EnumerateArray()
            .Select(language => language.GetString()!)
            .ToArray());
        Assert.Equal("low", transcription.GetProperty("delay").GetString());
        Assert.False(transcription.TryGetProperty("language", out _));
    }

    [Fact]
    public void RealtimeLiveSessionUpdatePayload_UsesLanguagesAndLowDelay()
    {
        var json = OpenAiRealtimeStreamingSession.CreateSessionUpdatePayload(
            OpenAiRealtimeStreamingSession.LiveModelId,
            ["de", "en"],
            prompt: null, useServerVad: false);

        using var doc = JsonDocument.Parse(json);
        var transcription = doc.RootElement
            .GetProperty("session")
            .GetProperty("audio")
            .GetProperty("input")
            .GetProperty("transcription");

        Assert.Equal(OpenAiRealtimeStreamingSession.LiveModelId, transcription.GetProperty("model").GetString());
        Assert.Equal(["de", "en"], transcription.GetProperty("languages")
            .EnumerateArray()
            .Select(language => language.GetString()!)
            .ToArray());
        Assert.Equal("low", transcription.GetProperty("delay").GetString());
        Assert.False(transcription.TryGetProperty("language", out _));
        Assert.False(transcription.TryGetProperty("prompt", out _));
    }

    [Fact]
    public void RealtimeLegacySessionUpdatePayload_PreservesSingularLanguageShape()
    {
        var json = OpenAiRealtimeStreamingSession.CreateSessionUpdatePayload(
            OpenAiRealtimeStreamingSession.LegacyModelId,
            ["de", "en"],
            "TypeWhisper, OpenAI", useServerVad: false);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var session = root.GetProperty("session");
        var input = session.GetProperty("audio").GetProperty("input");
        var transcription = input.GetProperty("transcription");

        Assert.Equal("session.update", root.GetProperty("type").GetString());
        Assert.Equal("transcription", session.GetProperty("type").GetString());
        Assert.Equal("audio/pcm", input.GetProperty("format").GetProperty("type").GetString());
        Assert.Equal(24000, input.GetProperty("format").GetProperty("rate").GetInt32());
        Assert.Equal(OpenAiRealtimeStreamingSession.LegacyModelId, transcription.GetProperty("model").GetString());
        Assert.Equal("de", transcription.GetProperty("language").GetString());
        Assert.False(transcription.TryGetProperty("languages", out _));
        Assert.Equal("TypeWhisper, OpenAI", transcription.GetProperty("prompt").GetString());
        Assert.False(transcription.TryGetProperty("delay", out _));
        Assert.Equal(JsonValueKind.Null, input.GetProperty("turn_detection").ValueKind);
    }

    [Fact]
    public async Task Activate_DropsInvalidCachedChatGptModels()
    {
        var host = new TestPluginHostServices();
        host.SetSetting("authMode", "chatgpt");
        host.SetSetting("selectedChatGPTModel", "hidden-model");
        host.SetSetting(
            "fetchedChatGPTModels",
            new List<OpenAiChatGptModel>
            {
                null!,
                new(null!, "Null slug", "list", 1, null),
                new("   ", "Blank slug", "list", 1, null),
                new("hidden-model", "Hidden model", "hide", 1, null),
                new("gpt-5.5", "GPT-5.5", "list", 1, null),
                new("GPT-5.5", "Duplicate", "list", 1, null),
            });
        host.Secrets["oauth-access-token"] = "access-token";
        host.Secrets["oauth-refresh-token"] = "refresh-token";
        host.SettingWrites.Clear();

        using var sut = new OpenAiPlugin();
        await sut.ActivateAsync(host);

        Assert.Equal(["gpt-5.5"], sut.SupportedModels.Select(model => model.Id).ToArray());
        Assert.Equal("gpt-5.5", sut.SelectedLlmModelId);
        Assert.Empty(host.SettingWrites);
    }

    [Fact]
    public async Task Activate_AllInvalidChatGptCache_DoesNotKeepRejectedSelection()
    {
        var host = new TestPluginHostServices();
        host.SetSetting("authMode", "chatgpt");
        host.SetSetting("selectedChatGPTModel", "hidden-model");
        host.SetSetting("fetchedChatGPTModels", new List<OpenAiChatGptModel> { new("hidden-model", "Hidden model", "hide", 1, null) });
        using var sut = new OpenAiPlugin();
        await sut.ActivateAsync(host);

        Assert.Equal(
            ["gpt-5.5", "gpt-5.4", "gpt-5.4-mini", "gpt-5.4-nano", "gpt-5.2"],
            sut.SupportedModels.Select(model => model.Id).ToArray());
        Assert.Equal(sut.SupportedModels[0].Id, sut.SelectedLlmModelId);
    }

    [Fact]
    public async Task Activate_BlankApiSelection_FallsBackToFirstModel()
    {
        var host = new TestPluginHostServices();
        host.SetSetting("authMode", "apiKey");
        host.SetSetting("selectedLLMModel", "   ");
        host.SetSetting("fetchedLLMModels", new List<OpenAiFetchedModel> { new("   ", null) });
        using var sut = new OpenAiPlugin();
        await sut.ActivateAsync(host);

        Assert.Equal("gpt-5.5", sut.SupportedModels[0].Id);
        Assert.Equal(sut.SupportedModels[0].Id, sut.SelectedLlmModelId);
    }

    [Fact]
    public async Task Activate_MigratesChatGptSelectionOnlyAfterSanitizing()
    {
        var host = new TestPluginHostServices();
        host.SetSetting("authMode", "chatgpt");
        host.SetSetting("selectedLLMModel", "hidden-model");
        host.SetSetting("fetchedChatGPTModels", new List<OpenAiChatGptModel>
        {
            new("hidden-model", "Hidden model", "hide", 1, null),
            new("gpt-5.5", "GPT-5.5", "list", 1, null),
        });
        using var sut = new OpenAiPlugin();
        await sut.ActivateAsync(host);

        Assert.Equal("gpt-5.5", host.GetSetting<string>("selectedChatGPTModel"));
        Assert.Equal("gpt-5.5", sut.SelectedLlmModelId);
    }

    [Fact]
    public async Task Activate_DropsInvalidCachedApiModels()
    {
        var host = new TestPluginHostServices();
        host.SetSetting("authMode", "apiKey");
        host.SetSetting(
            "fetchedLLMModels",
            new List<OpenAiFetchedModel>
            {
                null!,
                new("   ", null),
                new("gpt-4.1-mini", null),
            });
        host.SetSetting(
            "fetchedTranscriptionModels",
            new List<OpenAiFetchedModel>
            {
                null!,
                new("whisper-1", null),
            });
        host.Secrets["api-key"] = "sk-test";
        host.SettingWrites.Clear();

        using var sut = new OpenAiPlugin(new HttpClient(), clock: s_beforeTranscriptionShutdown);
        var exception = await Record.ExceptionAsync(() => sut.ActivateAsync(host));

        Assert.Null(exception);
        Assert.Equal(["gpt-4.1-mini"], sut.SupportedModels.Select(model => model.Id).ToArray());
        Assert.Contains(sut.TranscriptionModels, model => model.Id == "whisper-1");
        Assert.Empty(host.SettingWrites);
    }

    [Fact]
    public async Task Activate_TrimsCachedApiModelIds()
    {
        var host = new TestPluginHostServices();
        host.SetSetting("authMode", "apiKey");
        host.SetSetting("selectedLLMModel", "gpt-4.1-mini");
        host.SetSetting("fetchedLLMModels", new List<OpenAiFetchedModel>
        {
            new(" gpt-4.1-mini ", null),
            new("gpt-4.1-mini", null),
        });
        host.SetSetting("fetchedTranscriptionModels", new List<OpenAiFetchedModel> { new(" whisper-1 ", null) });
        host.Secrets["api-key"] = "sk-test";
        host.SettingWrites.Clear();

        using var sut = new OpenAiPlugin(new HttpClient(), clock: s_beforeTranscriptionShutdown);
        await sut.ActivateAsync(host);

        Assert.All(sut.SupportedModels, model => Assert.Equal(model.Id.Trim(), model.Id));
        Assert.All(sut.TranscriptionModels, model => Assert.Equal(model.Id.Trim(), model.Id));
        Assert.Contains(sut.TranscriptionModels, model => model.Id == "whisper-1");
        Assert.Equal("gpt-4.1-mini", sut.SelectedLlmModelId);
        Assert.Empty(host.SettingWrites);
    }

    [Fact]
    public async Task Activate_KeepsPaddedSelectionOfPaddedCacheEntry()
    {
        var host = new TestPluginHostServices();
        host.SetSetting("authMode", "apiKey");
        host.SetSetting("selectedLLMModel", " gpt-4.1-mini ");
        host.SetSetting("fetchedLLMModels", new List<OpenAiFetchedModel>
        {
            new("gpt-4.1", null),
            new(" gpt-4.1-mini ", null),
        });
        host.Secrets["api-key"] = "sk-test";
        host.SettingWrites.Clear();

        using var sut = new OpenAiPlugin();
        await sut.ActivateAsync(host);

        Assert.Equal("gpt-4.1-mini", sut.SelectedLlmModelId);
        Assert.Empty(host.SettingWrites);
    }

    [Fact]
    public async Task Activate_MigratesPaddedChatGptSelectionTrimmed()
    {
        var host = new TestPluginHostServices();
        host.SetSetting("authMode", "chatgpt");
        host.SetSetting("selectedLLMModel", " gpt-5 ");
        host.SetSetting("fetchedChatGPTModels", new List<OpenAiChatGptModel>
        {
            new("gpt-5.5", "GPT-5.5", "list", 1, null),
            new(" gpt-5 ", "GPT-5", "list", 1, null),
        });
        host.Secrets["oauth-access-token"] = "access-token";
        host.Secrets["oauth-refresh-token"] = "refresh-token";

        using var sut = new OpenAiPlugin();
        await sut.ActivateAsync(host);

        Assert.Equal("gpt-5", host.GetSetting<string>("selectedChatGPTModel"));
        Assert.Equal("gpt-5", sut.SelectedLlmModelId);
    }

    [Fact]
    public async Task Activate_TrimsAndDeduplicatesCachedChatGptSlugs()
    {
        var host = new TestPluginHostServices();
        host.SetSetting("authMode", "chatgpt");
        host.SetSetting("fetchedChatGPTModels", new List<OpenAiChatGptModel>
        {
            new(" gpt-5 ", "GPT-5", "list", 1, null),
            new("gpt-5", "Duplicate", "list", 1, null),
        });
        host.Secrets["oauth-access-token"] = "access-token";
        host.Secrets["oauth-refresh-token"] = "refresh-token";
        host.SettingWrites.Clear();

        using var sut = new OpenAiPlugin();
        await sut.ActivateAsync(host);

        Assert.Equal("gpt-5", Assert.Single(sut.SupportedModels).Id);
        Assert.Empty(host.SettingWrites);
    }

    [Fact]
    public async Task Activate_BlankChatGptSelection_DoesNotMigrate()
    {
        var host = new TestPluginHostServices();
        host.SetSetting("authMode", "chatgpt");
        host.SetSetting("selectedChatGPTModel", "   ");
        host.SetSetting("selectedLLMModel", "gpt-5");
        host.SetSetting("fetchedChatGPTModels", new List<OpenAiChatGptModel>
        {
            new("gpt-5.5", "GPT-5.5", "list", 1, null),
            new("gpt-5", "GPT-5", "list", 1, null),
        });
        host.Secrets["oauth-access-token"] = "access-token";
        host.Secrets["oauth-refresh-token"] = "refresh-token";
        host.SettingWrites.Clear();

        using var sut = new OpenAiPlugin();
        await sut.ActivateAsync(host);

        Assert.Empty(host.SettingWrites);
        Assert.Equal("   ", host.GetSetting<string>("selectedChatGPTModel"));
        Assert.Equal("gpt-5.5", sut.SelectedLlmModelId);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Activate_BlankLegacySelection_StillMigratesFallback(string legacy)
    {
        var host = new TestPluginHostServices();
        host.SetSetting("authMode", "chatgpt");
        host.SetSetting("selectedLLMModel", legacy);
        host.SetSetting("fetchedChatGPTModels", new List<OpenAiChatGptModel>
        {
            new("gpt-5.5", "GPT-5.5", "list", 1, null),
            new("gpt-5", "GPT-5", "list", 1, null),
        });
        host.Secrets["oauth-access-token"] = "access-token";
        host.Secrets["oauth-refresh-token"] = "refresh-token";

        using var sut = new OpenAiPlugin();
        await sut.ActivateAsync(host);

        Assert.Equal("gpt-5.5", host.GetSetting<string>("selectedChatGPTModel"));
        Assert.Equal("gpt-5.5", sut.SelectedLlmModelId);
    }

    [Fact]
    public async Task SelectLlmModel_TrimsPaddedIdAgainstTrimmedCatalog()
    {
        var host = new TestPluginHostServices();
        host.SetSetting("authMode", "apiKey");
        host.SetSetting("fetchedLLMModels", new List<OpenAiFetchedModel>
        {
            new("gpt-4.1", null),
            new(" gpt-4.1-mini ", null),
        });
        host.Secrets["api-key"] = "sk-test";

        using var sut = new OpenAiPlugin();
        await sut.ActivateAsync(host);
        await sut.SetSettingValueAsync("selectedLLMModel", " gpt-4.1-mini ");

        Assert.Equal("gpt-4.1-mini", sut.SelectedLlmModelId);
        Assert.Equal("gpt-4.1-mini", host.GetSetting<string>("selectedLLMModel"));
    }

    [Fact]
    public async Task ActivateAsync_UsesCachedAccountSpecificChatGptModels()
    {
        var host = new TestPluginHostServices();
        host.SetSetting("authMode", "chatgpt");
        host.SetSetting(
            "fetchedChatGPTModels",
            new List<OpenAiChatGptModel>
            {
                new("gpt-5.6-sol", "GPT-5.6-Sol", "list", 1, ["plus"]),
                new("gpt-5.5", "GPT-5.5", "list", 7, ["plus"]),
            });
        host.Secrets["oauth-access-token"] = "access-token";
        host.Secrets["oauth-refresh-token"] = "refresh-token";

        var sut = new OpenAiPlugin();
        await sut.ActivateAsync(host);

        Assert.Equal(
            ["gpt-5.6-sol", "gpt-5.5"],
            sut.SupportedModels.Select(model => model.Id).ToArray());
        Assert.Equal("gpt-5.6-sol", sut.SelectedLlmModelId);
    }

    [Fact]
    public async Task ActivateAsync_UsesCachedAvailableTranscriptionModelsAndPreservesSelection()
    {
        var host = new TestPluginHostServices
        {
            Secrets =
            {
                ["api-key"] = "sk-test",
            },
        };
        host.SetSetting(
            "fetchedTranscriptionModels",
            new List<OpenAiFetchedModel>
            {
                new("gpt-live-transcribe-2026-07-28", "openai"),
                new("whisper-1", "openai"),
            });
        host.SetSetting("selectedModel", "gpt-live-transcribe-2026-07-28");

        var sut = new OpenAiPlugin(new HttpClient(), clock: s_beforeTranscriptionShutdown);
        await sut.ActivateAsync(host);

        Assert.Equal(
            ["whisper-1", "gpt-live-transcribe-2026-07-28"],
            sut.TranscriptionModels.Select(model => model.Id).ToArray());
        Assert.Equal("gpt-live-transcribe-2026-07-28", sut.SelectedModelId);
        Assert.True(sut.SupportsStreaming);
    }

    [Fact]
    public async Task ActivateAsync_InvalidTranscriptionModelFallsBackToGPTTranscribe()
    {
        var host = new TestPluginHostServices
        {
            Secrets =
            {
                ["api-key"] = "sk-test",
            },
        };
        host.SetSetting("selectedModel", "retired-model");

        var sut = new OpenAiPlugin();
        await sut.ActivateAsync(host);

        Assert.Equal("gpt-transcribe", sut.SelectedModelId);
    }

    [Fact]
    public async Task ActivateAsync_PreservesPersistedLegacyTranscriptionModel()
    {
        var host = new TestPluginHostServices
        {
            Secrets =
            {
                ["api-key"] = "sk-test",
            },
        };
        host.SetSetting("selectedModel", "whisper-1");

        var sut = new OpenAiPlugin(new HttpClient(), clock: s_beforeTranscriptionShutdown);
        await sut.ActivateAsync(host);

        Assert.Equal("whisper-1", sut.SelectedModelId);
        Assert.True(sut.SupportsTranslation);
    }

    [Fact]
    public async Task ActivateAsync_DefaultsToGPT55AndGPTTranscribe()
    {
        var host = new TestPluginHostServices
        {
            Secrets =
            {
                ["api-key"] = "sk-test",
            },
        };

        var sut = new OpenAiPlugin();
        await sut.ActivateAsync(host);

        Assert.IsType<ITtsProviderPlugin>(sut, exactMatch: false);
        Assert.Equal("gpt-5.5", sut.SupportedModels[0].Id);
        Assert.Equal("gpt-transcribe", sut.SelectedModelId);
        Assert.Equal("gpt-transcribe", sut.TranscriptionModels[0].Id);
        Assert.Contains(sut.TranscriptionModels, model => model.Id == OpenAiRealtimeStreamingSession.LiveModelId);
        Assert.Contains(sut.TranscriptionModels, model => model.Id == OpenAiRealtimeStreamingSession.LegacyModelId);

        sut.SelectModel(OpenAiRealtimeStreamingSession.LiveModelId);

        Assert.True(sut.SupportsStreaming);
        Assert.False(sut.SupportsTranslation);
    }

    [Fact]
    public async Task RealtimeStreaming_ConnectsToOpenAiWithBearerHeader()
    {
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "sk-test" } };
        var transport = new ScriptedWebSocketTransport(connected: false);
        using var client = new HttpClient();
        using var sut = new OpenAiPlugin(client, new ScriptedWebSocketTransportFactory(transport));
        await sut.ActivateAsync(host);
        sut.SelectModel(OpenAiRealtimeStreamingSession.LiveModelId);

        await using var session = await sut.StartStreamingAsync("en", CancellationToken.None);
        var options = Assert.IsType<WebSocketConnectionOptions>(transport.ConnectionOptions);
        Assert.Equal("wss://api.openai.com/v1/realtime?intent=transcription", options.Uri.AbsoluteUri);
        Assert.Equal("Bearer sk-test", Assert.Single(options.Headers!).Value);
        Assert.True(options.Headers!.ContainsKey("Authorization"));
        Assert.IsType<IStreamingSessionHealth>(session, exactMatch: false);
    }

    [Fact]
    public Task RequestFailures_AreClassified() =>
        ProviderFailureAssertions.VerifyAsync<OpenAiPlugin>();


    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResponsesClient_ConstructorsUseConfiguredEndpointAndHeaders(bool explicitEndpoint)
    {
        var expectedUri = explicitEndpoint
            ? "https://example.test/custom/responses?api-version=test"
            : "https://example.test/v1/responses";
        using var httpClient = new HttpClient(new CapturingHandler((request, body) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(expectedUri, request.RequestUri!.AbsoluteUri);
            if (explicitEndpoint)
            {
                Assert.Equal("key", Assert.Single(request.Headers.GetValues("api-key")));
                Assert.Null(request.Headers.Authorization);
            }
            else
                Assert.Equal("Bearer key", request.Headers.Authorization?.ToString());
            using var doc = JsonDocument.Parse(body!);
            Assert.Equal(0.7, doc.RootElement.GetProperty("temperature").GetDouble());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"output_text":"ok"}"""),
            });
        }));
        var client = explicitEndpoint
            ? new OpenAiResponsesClient(httpClient, new Uri(expectedUri), new Dictionary<string, string> { ["api-key"] = "key" })
            : new OpenAiResponsesClient(httpClient, "https://example.test/", "key");
        Assert.Equal("ok", await client.ProcessAsync("system", "user", "model", null, CancellationToken.None, 0.7));
    }

    [Theory]
    [InlineData("""{"status":"failed","error":{"message":"The model ran out of memory."},"output_text":"partial"}""", "The model ran out of memory.")]
    [InlineData("""{"error":{"message":"model m1 not loaded"}}""", "model m1 not loaded")]
    [InlineData("""{"output":[{"content":[{"type":"refusal","refusal":"I cannot help with that."}]}]}""", "I cannot help with that.")]
    [InlineData("""{"output_text":"partial","output":[{"content":[{"type":"refusal","refusal":"Denied"}]}]}""", "Denied")]
    public async Task ResponsesEndpoint_ReportsTheProviderFailureWithoutRetrying(string json, string reason)
    {
        var calls = 0;
        using var client = new HttpClient(new CapturingHandler((request, _) =>
        {
            Assert.Equal("/v1/responses", request.RequestUri!.AbsolutePath);
            calls++;
            return Task.FromResult(JsonResponse(json));
        }));
        using var sut = new OpenAiPlugin(client);
        await sut.ActivateAsync(new TestPluginHostServices { Secrets = { ["api-key"] = "sk-test" } });

        // ReSharper disable AccessToDisposedClosure -- both the stream and its fallback finish inside this using scope before sut is disposed.
        var source = LlmRequestRetryPolicy.ExecuteStreamingAsync(
            ct => sut.ProcessStreamingAsync("system", "user", "gpt-5.5", ct), CancellationToken.None);
        var failure = await Assert.ThrowsAsync<PluginRequestException>(() =>
            DictationOrchestrator.RunPromptActionStreamWithFallbackAsync(source,
                () => sut.ProcessAsync("system", "user", "gpt-5.5", CancellationToken.None), _ => { }, CancellationToken.None));
        // ReSharper restore AccessToDisposedClosure

        Assert.Contains("OpenAI", failure.Message);
        Assert.Contains(reason, failure.Message);
        Assert.DoesNotContain("partial", failure.Message);
        Assert.False(failure.IsTransient);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void ResponsesParser_NullErrorKeepsTheDirectOutputText()
    {
        Assert.Equal("answer", OpenAiResponsesClient.ParseResponse(
            """{"status":"completed","error":null,"output_text":" answer ","output":[{"content":[{"type":"text","text":"other"}]}]}"""));
    }

    [Fact]
    public async Task ResponsesEndpoint_RedactsDecodedSecretsBeforeTruncatingARefusal()
    {
        var key = new string('z', 100);
        var refusal = "Cannot\n  comply. query/secret query%2Fsecret default-secret " + new string('x', 180) + key + new string('y', 100);
        var part = new { type = "refusal", refusal };
        var json = JsonSerializer.Serialize(new { output = new[] { new { content = new[] { part } } } });
        using var client = new HttpClient(new CapturingHandler((_, _) => Task.FromResult(JsonResponse(json))));
        client.DefaultRequestHeaders.Add("x-token", "default-secret");
        var responses = new OpenAiResponsesClient(client, new Uri("https://example.test/responses?key=query%2Fsecret"),
            new Dictionary<string, string> { ["api-key"] = key });

        var failure = await Assert.ThrowsAsync<PluginRequestException>(() =>
            responses.ProcessAsync("system", "user", "m1", null, CancellationToken.None));

        Assert.Contains("refus", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Cannot comply.", failure.Message);
        Assert.DoesNotContain("secret", failure.Message);
        Assert.DoesNotContain("zzz", failure.Message);
        Assert.True(failure.Message.Length <= 300);
        Assert.EndsWith("…", failure.Message);
        Assert.False(failure.IsTransient);
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("cancelled")]
    public void ResponsesParser_RejectsFailedOrCancelledOutput(string status)
    {
        var ex = Assert.Throws<PluginRequestException>(() => OpenAiResponsesClient.ParseResponse(
            $$"""{"status":"{{status}}","output_text":"partial"}"""));
        Assert.Equal(PluginRequestFailureKind.OutputIncomplete, ex.FailureKind);
    }

    [Fact]
    public void ResponsesParser_ReadsNestedTextValue()
    {
        Assert.Equal("answer", OpenAiResponsesClient.ParseResponse(
            """{"output":[{"content":[{"type":"text","text":{"value":" answer "}}]}]}"""));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"output_text\":\" \"}")]
    [InlineData("{\"output\":[]}")]
    public void ResponsesParser_ClassifiesEmptyText(string json)
    {
        var ex = Assert.Throws<PluginRequestException>(() => OpenAiResponsesClient.ParseResponse(json));
        Assert.Equal(PluginRequestFailureKind.EmptyResponse, ex.FailureKind);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0.7)]
    public void ResponsesRequests_OnlyIncludeTemperatureWhenPassed(double? temperature)
    {
        var body = OpenAiResponsesClient.CreateRequestBody("model", "system", "user", null, temperature);
        Assert.Equal(temperature.HasValue, body.ContainsKey("temperature"));
        if (temperature.HasValue)
            Assert.Equal(temperature.Value, body["temperature"].GetDouble());
        Assert.Equal("message", body["input"][0].GetProperty("type").GetString());
    }

    [Fact]
    public void ResponsesParser_RejectsIncompleteTokenLimitedOutput()
    {
        var ex = Assert.Throws<PluginRequestException>(() => OpenAiResponsesClient.ParseResponse(
            """{"status":"incomplete","incomplete_details":{"reason":"max_output_tokens"},"output_text":"partial"}"""));
        Assert.Equal(PluginRequestFailureKind.OutputTruncated, ex.FailureKind);
        Assert.False(ex.IsTransient);
    }

    [Fact]
    public void ResponsesParser_ClassifiesNonTokenIncompleteOutputSeparately()
    {
        var ex = Assert.Throws<PluginRequestException>(() => OpenAiResponsesClient.ParseResponse(
            """{"status":"incomplete","incomplete_details":{"reason":"content_filter"},"output_text":"partial"}"""));
        Assert.Equal(PluginRequestFailureKind.OutputIncomplete, ex.FailureKind);
        Assert.False(ex.IsTransient);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("high")]
    public void ResponsesRequests_IncludeOutputBudget(string? effort)
    {
        var expected = effort is null ? LlmOutputTokenBudget.Calculate("system", "user")
            : LlmOutputTokenBudget.CalculateWithReasoningReserve("system", "user");
        Assert.Equal(expected, OpenAiResponsesClient.CreateRequestBody("model", "system", "user", effort)["max_output_tokens"].GetInt32());
    }

    [Fact]
    public void ChatGptBackendRequests_OmitOutputBudget()
    {
        // The ChatGPT login backend rejects max_output_tokens; truncation is caught on the stream instead.
        Assert.False(OpenAiChatGptClient.CreateRequestBody("model", "system", "user", null).ContainsKey("max_output_tokens"));
    }

    [Fact]
    public void PluginVersion_MatchesManifestVersion()
    {
        var manifest = LoadManifest();
        var sut = new OpenAiPlugin();

        Assert.Equal(manifest.GetProperty("version").GetString(), sut.PluginVersion);
    }

    [Fact]
    public void Manifest_AdvertisesOpenAiPluginIdentity()
    {
        var manifest = LoadManifest();

        Assert.Equal("com.typewhisper.openai", manifest.GetProperty("id").GetString());
        Assert.True(manifest.GetProperty("requiresApiKey").GetBoolean());
        Assert.Equal("OpenAI / ChatGPT", manifest.GetProperty("name").GetString());
        Assert.Equal(["transcription", "llm", "tts"], manifest.GetProperty("categories").EnumerateArray().Select(e => e.GetString()!).ToArray());
        Assert.Equal(
            "TypeWhisper.Plugin.OpenAi.dll",
            manifest.GetProperty("assemblyName").GetString()
        );
        Assert.Equal(
            "TypeWhisper.Plugin.OpenAi.OpenAiPlugin",
            manifest.GetProperty("pluginClass").GetString()
        );
    }

    [Fact]
    public async Task ActivateAsync_DefaultsToGpt55AndExposesTtsProvider()
    {
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "sk-test" } };

        var sut = new OpenAiPlugin();
        await sut.ActivateAsync(host);

        Assert.IsType<ITtsProviderPlugin>(sut, exactMatch: false);
        Assert.True(sut.IsConfigured);
        Assert.True(sut.IsAvailable);
        Assert.Equal("gpt-5.5", sut.SupportedModels[0].Id);
        Assert.Equal("gpt-transcribe", sut.SelectedModelId);
        Assert.Equal("marin", sut.SelectedVoiceId);
        Assert.False(sut.SupportsStreaming);
    }

    [Fact]
    public async Task LocalSelectionChanges_PersistWithoutRebuildingCapabilities()
    {
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "sk-test" } };
        var sut = new OpenAiPlugin();
        await sut.ActivateAsync(host);

        sut.SelectVoice("coral");
        sut.SelectLlmModel("gpt-4o");

        Assert.Equal("coral", host.GetSetting<string>("selectedVoice"));
        Assert.Equal("gpt-4o", host.GetSetting<string>("selectedLLMModel"));
        Assert.Equal(0, host.NotifyCapabilitiesChangedCount);
    }

    [Fact]
    public void UsesResponsesApi_RoutesGPT5AndOSeriesReasoningModelsToResponses()
    {
        Assert.True(OpenAiPlugin.UsesResponsesApi("gpt-5.5"));
        Assert.True(OpenAiPlugin.UsesResponsesApi("gpt-5.4-mini"));
        // o-series reasoning models cannot use /v1/chat/completions safely
        // (they reject the legacy temperature/max_tokens shape). They must be
        // routed to /v1/responses like GPT-5.
        Assert.True(OpenAiPlugin.UsesResponsesApi("o1-preview"));
        Assert.True(OpenAiPlugin.UsesResponsesApi("o3-mini"));
        Assert.True(OpenAiPlugin.UsesResponsesApi("o4-mini"));
        Assert.False(OpenAiPlugin.UsesResponsesApi("gpt-4o"));
        Assert.False(OpenAiPlugin.UsesResponsesApi("gpt-4.1-mini"));
    }

    [Theory]
    [InlineData("gpt-6-astra", true)]
    [InlineData("gpt-6-astra-2026-09-01", true)]
    [InlineData("GPT-6-ASTRA", true)]
    [InlineData("gpt-6", true)]
    [InlineData("gpt-6-luna", true)]
    [InlineData("gpt-6-luna-2026-11-20", true)]
    [InlineData("gpt-6-sol", true)]
    [InlineData("GPT-6.1-Terra", true)]
    [InlineData("gpt-6.1-sol-2026-12-01", true)]
    [InlineData("gpt-6.2-astra", true)]
    [InlineData("ft:gpt-6-luna-2026-11-20:org::id", true)]
    [InlineData("gpt-60", false)]
    [InlineData("gpt-6o", false)]
    [InlineData("o10", false)]
    [InlineData("o30", false)]
    [InlineData("o1", true)]
    [InlineData("o4-mini", true)]
    [InlineData("ft:o4-mini-2025-04-16:org::id", true)]
    [InlineData("ft:gpt-4o-mini:org:suffix:id", false)]
    [InlineData("gpt-4.1", false)]
    public void ReasoningModels_UseResponsesApiAndSupportReasoningEffort(string modelId, bool expected)
    {
        Assert.Equal(expected, OpenAiPlugin.UsesResponsesApi(modelId));
        Assert.Equal(expected, OpenAiPlugin.SupportsReasoningEffort(modelId));
    }

    [Theory]
    [InlineData("gpt-6-luna", "max_completion_tokens")]
    [InlineData("gpt-6.1-terra", "max_completion_tokens")]
    [InlineData("gpt-5.5", "max_completion_tokens")]
    [InlineData("o4-mini", "max_completion_tokens")]
    [InlineData("ft:o4-mini-2025-04-16:org::id", "max_completion_tokens")]
    [InlineData("gpt-7-nova", "max_completion_tokens")]
    [InlineData("chatgpt-future", "max_completion_tokens")]
    [InlineData("chatgpt-5-latest", "max_completion_tokens")]
    [InlineData("gpt-4o", "max_tokens")]
    [InlineData("gpt-4.1-mini", "max_tokens")]
    [InlineData("gpt-3.5-turbo", "max_tokens")]
    [InlineData("chatgpt-4o-latest", "max_tokens")]
    [InlineData("ft:gpt-4o-mini:org:suffix:id", "max_tokens")]
    [InlineData("ft:gpt-4o", "max_tokens")]
    public void OutputTokenParameter_KeepsMaxTokensOnlyForLegacyChatModels(string modelId, string expected) =>
        Assert.Equal(expected, OpenAiPlugin.OutputTokenParameter(modelId));

    [Theory]
    [InlineData("gpt-6-astra", null, null)]
    [InlineData("GPT-6-ASTRA-2026-09-01", "medium", null)]
    [InlineData("gpt-6-luna", null, null)]
    [InlineData("gpt-6.1-terra", "low", null)]
    [InlineData("gpt-6.2-sol-2026-12-01", null, null)]
    [InlineData("gpt-4.1", null, 0.3)]
    public void ChatCompletionTemperature_DisablesCustomTemperatureForGpt6(
        string modelId, string? reasoningEffort, double? expected)
    {
        Assert.Equal(expected, OpenAiPlugin.ChatCompletionTemperature(modelId, reasoningEffort));
        Assert.Equal(expected is not null, OpenAiPlugin.SupportsCustomTemperature(modelId, reasoningEffort));
    }

    [Fact]
    public void MapApiReasoningEffort_DemotesXHighToHighForResponsesApi()
    {
        // OpenAI's /v1/responses accepts low/medium/high; xhigh is a Codex CLI
        // internal value that would 400 on the public API.
        Assert.Equal("low", OpenAiPlugin.MapApiReasoningEffort("low"));
        Assert.Equal("medium", OpenAiPlugin.MapApiReasoningEffort("medium"));
        Assert.Equal("high", OpenAiPlugin.MapApiReasoningEffort("high"));
        Assert.Equal("high", OpenAiPlugin.MapApiReasoningEffort("xhigh"));
        Assert.Null(OpenAiPlugin.MapApiReasoningEffort(null));
    }

    [Fact]
    public async Task ProcessAsync_ApiKeyMode_DemotesXHighReasoningForResponsesApi()
    {
        string? capturedBody = null;
        var handler = new CapturingHandler((_, body) =>
        {
            capturedBody = body;
            return Task.FromResult(JsonResponse("""{"output_text":"OK"}"""));
        });

        using var httpClient = new HttpClient(handler);
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "sk-test" } };
        host.SetSetting("reasoningEffort", "xhigh");
        var sut = new OpenAiPlugin(httpClient);
        await sut.ActivateAsync(host);

        await sut.ProcessAsync("system", "user", "gpt-5.5", CancellationToken.None);

        Assert.NotNull(capturedBody);
        using var doc = JsonDocument.Parse(capturedBody!);
        Assert.Equal("high", doc.RootElement.GetProperty("reasoning").GetProperty("effort").GetString());
    }

    [Fact]
    public async Task ProcessAsync_ChatGptMode_PreservesXHighReasoning()
    {
        string? capturedBody = null;
        var handler = new CapturingHandler((_, body) =>
        {
            capturedBody = body;
            return Task.FromResult(JsonResponse("""{"output_text":"OK"}"""));
        });

        using var httpClient = new HttpClient(handler);
        var host = new TestPluginHostServices();
        host.SetSetting("authMode", "chatgpt");
        host.Secrets["oauth-access-token"] = "access-token";
        host.Secrets["oauth-refresh-token"] = "refresh-token";
        host.SetSetting("oauthExpiresAt", DateTimeOffset.UtcNow.AddHours(1));
        SetChatGptPlanRegistration(host);
        host.SetSetting("reasoningEffort", "xhigh");
        var sut = new OpenAiPlugin(httpClient);
        await sut.ActivateAsync(host);

        await sut.ProcessAsync("system", "user", "gpt-5.5", CancellationToken.None);

        Assert.NotNull(capturedBody);
        using var doc = JsonDocument.Parse(capturedBody!);
        Assert.Equal("xhigh", doc.RootElement.GetProperty("reasoning").GetProperty("effort").GetString());
    }

    [Fact]
    public async Task ProcessAsync_OSeriesModel_RoutesToResponsesApiNotChatCompletions()
    {
        HttpRequestMessage? capturedRequest = null;
        var handler = new CapturingHandler((request, _) =>
        {
            capturedRequest = request;
            return Task.FromResult(JsonResponse("""{"output_text":"OK"}"""));
        });

        using var httpClient = new HttpClient(handler);
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "sk-test" } };
        var sut = new OpenAiPlugin(httpClient);
        await sut.ActivateAsync(host);

        await sut.ProcessAsync("system", "user", "o4-mini", CancellationToken.None);

        Assert.Equal("https://api.openai.com/v1/responses", capturedRequest?.RequestUri?.ToString());
    }

    [Fact]
    public void ResponsesRequestBody_UsesStoreFalseAndReasoning()
    {
        var body = OpenAiResponsesClient.CreateRequestBody(
            model: "gpt-5.5",
            systemPrompt: "Fix grammar",
            userText: "hello world",
            reasoningEffort: "medium");

        Assert.Equal("gpt-5.5", body["model"].GetString());
        Assert.False(body["store"].GetBoolean());
        Assert.Equal("Fix grammar", body["instructions"].GetString());
        Assert.Equal("medium", body["reasoning"].GetProperty("effort").GetString());
        Assert.Equal("user", body["input"][0].GetProperty("role").GetString());
    }

    [Fact]
    public void ResponsesParser_ExtractsOutputTextFromOutputArray()
    {
        const string json = """
                            {
                              "id": "resp_123",
                              "output": [
                                {
                                  "type": "message",
                                  "content": [
                                    { "type": "output_text", "text": "Cleaned transcript" }
                                  ]
                                }
                              ]
                            }
                            """;

        Assert.Equal("Cleaned transcript", OpenAiResponsesClient.ParseResponse(json));
    }

    [Fact]
    public void TtsConfiguration_UsesRealtimeModelPcmAndDefaultVoice()
    {
        Assert.Equal("marin", OpenAiTtsConfiguration.DefaultVoiceId);
        Assert.Equal(10, OpenAiTtsConfiguration.AvailableVoices.Count);
        Assert.Contains(OpenAiTtsConfiguration.AvailableVoices, voice => voice.Id == "cedar");
        Assert.DoesNotContain(OpenAiTtsConfiguration.AvailableVoices, voice => voice.Id is "fable" or "nova" or "onyx");
        Assert.Equal(
            "wss://api.openai.com/v1/realtime?model=gpt-realtime-2.1-mini",
            OpenAiTtsConfiguration.RealtimeUri.ToString());

        using var session = JsonDocument.Parse(
            OpenAiTtsConfiguration.CreateSessionUpdatePayload(voice: null, instructions: " Speak calmly. "));
        var root = session.RootElement;
        Assert.Equal("session.update", root.GetProperty("type").GetString());
        var config = root.GetProperty("session");
        Assert.Equal("realtime", config.GetProperty("type").GetString());
        Assert.Equal(["audio"], config.GetProperty("output_modalities").EnumerateArray().Select(m => m.GetString()));
        var instructions = config.GetProperty("instructions").GetString()!;
        Assert.StartsWith(OpenAiTtsConfiguration.ReadAloudInstructions, instructions);
        Assert.EndsWith("never which words you say: Speak calmly.", instructions);
        var audio = config.GetProperty("audio");
        Assert.Equal(JsonValueKind.Null, audio.GetProperty("input").GetProperty("turn_detection").ValueKind);
        var output = audio.GetProperty("output");
        Assert.Equal("marin", output.GetProperty("voice").GetString());
        Assert.Equal("audio/pcm", output.GetProperty("format").GetProperty("type").GetString());
        Assert.Equal(24_000, output.GetProperty("format").GetProperty("rate").GetInt32());

        using var plain = JsonDocument.Parse(OpenAiTtsConfiguration.CreateSessionUpdatePayload("coral", "  "));
        Assert.Equal(
            OpenAiTtsConfiguration.ReadAloudInstructions,
            plain.RootElement.GetProperty("session").GetProperty("instructions").GetString());

        using var item = JsonDocument.Parse(OpenAiTtsConfiguration.CreateTextItemPayload("Hallo Welt"));
        Assert.Equal("conversation.item.create", item.RootElement.GetProperty("type").GetString());
        var content = Assert.Single(item.RootElement.GetProperty("item").GetProperty("content").EnumerateArray());
        Assert.Equal("input_text", content.GetProperty("type").GetString());
        Assert.Equal("Hallo Welt", content.GetProperty("text").GetString());
    }

    [Theory]
    [InlineData("gpt-5.5")]
    [InlineData("gpt-6-astra")]
    [InlineData("gpt-6-astra-2026-09-01")]
    [InlineData("gpt-6-luna")]
    [InlineData("gpt-6-sol")]
    [InlineData("gpt-6.1-sol")]
    [InlineData("gpt-6.1-terra")]
    [InlineData("gpt-6.2-astra")]
    [InlineData("ft:o4-mini-2025-04-16:org::id")]
    public async Task ProcessAsync_UsesResponsesApiForReasoningModels(string modelId)
    {
        HttpRequestMessage? capturedRequest = null;
        string? capturedBody = null;
        var handler = new CapturingHandler(async (request, body) =>
        {
            capturedRequest = request;
            capturedBody = body;
            await Task.Yield();
            return JsonResponse("""{"output_text":"Cleaned transcript"}""");
        });

        using var httpClient = new HttpClient(handler);
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "sk-live" } };
        var sut = new OpenAiPlugin(httpClient);
        await sut.ActivateAsync(host);

        var result = await sut.ProcessAsync("Fix grammar", "hello world", modelId, CancellationToken.None);

        Assert.Equal("Cleaned transcript", result);
        Assert.Equal(HttpMethod.Post, capturedRequest?.Method);
        Assert.Equal("https://api.openai.com/v1/responses", capturedRequest?.RequestUri?.ToString());
        Assert.Equal("Bearer", capturedRequest?.Headers.Authorization?.Scheme);
        Assert.Equal("sk-live", capturedRequest?.Headers.Authorization?.Parameter);
        Assert.NotNull(capturedBody);

        using var doc = JsonDocument.Parse(capturedBody!);
        Assert.Equal(modelId, doc.RootElement.GetProperty("model").GetString());
        Assert.False(doc.RootElement.GetProperty("store").GetBoolean());
        Assert.Equal("medium", doc.RootElement.GetProperty("reasoning").GetProperty("effort").GetString());
        Assert.False(doc.RootElement.TryGetProperty("temperature", out _));
        Assert.False(doc.RootElement.TryGetProperty("max_tokens", out _));
    }

    [Theory]
    [InlineData("gpt-6-luna", "low", "low")]
    [InlineData("gpt-6.1-terra", "high", "high")]
    [InlineData("gpt-6.2-astra", "xhigh", "high")]
    [InlineData("gpt-6-sol", "bogus", "medium")]
    public async Task ProcessAsync_SendsAReasoningEffortEveryGpt6ModelAccepts(
        string modelId, string savedEffort, string expectedEffort)
    {
        string? capturedBody = null;
        var handler = new CapturingHandler((_, body) =>
        {
            capturedBody = body;
            return Task.FromResult(JsonResponse("""{"output_text":"OK"}"""));
        });

        using var httpClient = new HttpClient(handler);
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "sk-live" } };
        host.SetSetting("reasoningEffort", savedEffort);
        host.SetSetting("llmTemperatureMode", "custom");
        host.SetSetting("llmTemperatureValue", 0.7);
        var sut = new OpenAiPlugin(httpClient);
        await sut.ActivateAsync(host);

        await sut.ProcessAsync("system", "user", modelId, CancellationToken.None);

        Assert.NotNull(capturedBody);
        using var doc = JsonDocument.Parse(capturedBody!);
        Assert.Equal(expectedEffort, doc.RootElement.GetProperty("reasoning").GetProperty("effort").GetString());
        Assert.False(doc.RootElement.TryGetProperty("temperature", out _));
    }

    [Fact]
    public async Task ProcessAsync_SendsMaxCompletionTokensToChatModelsOfAnUnknownFamily()
    {
        HttpRequestMessage? capturedRequest = null;
        string? capturedBody = null;
        var handler = new CapturingHandler((request, body) =>
        {
            capturedRequest = request;
            capturedBody = body;
            return Task.FromResult(JsonResponse(
                """{"choices":[{"message":{"content":"OK"}}]}"""));
        });

        using var httpClient = new HttpClient(handler);
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "sk-test" } };
        var sut = new OpenAiPlugin(httpClient);
        await sut.ActivateAsync(host);

        await sut.ProcessAsync("system", "user", "gpt-7-nova", CancellationToken.None);

        Assert.Equal("https://api.openai.com/v1/chat/completions", capturedRequest?.RequestUri?.ToString());
        Assert.NotNull(capturedBody);
        using var doc = JsonDocument.Parse(capturedBody!);
        Assert.Equal(2048, doc.RootElement.GetProperty("max_completion_tokens").GetInt32());
        Assert.False(doc.RootElement.TryGetProperty("max_tokens", out _));
    }

    [Fact]
    public async Task RefreshAvailableLlmModels_QueriesModelsEndpointFiltersChatModelsAndPersists()
    {
        HttpRequestMessage? capturedRequest = null;
        var handler = new CapturingHandler((request, _) =>
        {
            capturedRequest = request;
            return Task.FromResult(JsonResponse("""
            {
              "data": [
                null,
                { "id": "whisper-1", "owned_by": "openai" },
                { "id": "gpt-transcribe", "owned_by": "openai" },
                { "id": "gpt-4o-mini-transcribe-2025-03-20", "owned_by": "openai" },
                { "id": "gpt-4o-mini-transcribe", "owned_by": "openai" },
                { "id": "gpt-4o-transcribe-diarize", "owned_by": "openai" },
                { "id": "gpt-live-transcribe-2026-07-28", "owned_by": "openai" },
                { "id": "gpt-live-transcribe", "owned_by": "openai" },
                { "id": "gpt-realtime-whisper", "owned_by": "openai" },
                { "id": "gpt-4o-realtime-preview-2024-12-17", "owned_by": "openai" },
                { "id": "gpt-4o-search-preview", "owned_by": "openai" },
                { "id": "gpt-audio-2025-08-28", "owned_by": "openai" },
                { "id": "gpt-image-1", "owned_by": "openai" },
                { "id": "o4-mini", "owned_by": "openai" },
                { "id": "gpt-4.1-mini", "owned_by": "openai" },
                { "id": "tts-1", "owned_by": "openai" }
              ]
            }
            """));
        });

        using var httpClient = new HttpClient(handler);
        var host = new TestPluginHostServices
        {
            Secrets =
            {
                ["api-key"] = "sk-live",
            },
        };
        host.SetSetting("selectedLLMModel", "stale-model");
        host.SetSetting("selectedModel", "whisper-1");
        var sut = new OpenAiPlugin(httpClient, clock: s_beforeTranscriptionShutdown);
        await sut.ActivateAsync(host);

        var models = await sut.RefreshAvailableLlmModelsAsync(CancellationToken.None);

        Assert.Equal(2, models.LlmCount);
        Assert.Equal(["gpt-4.1-mini", "o4-mini"], sut.SupportedModels.Select(m => m.Id).ToArray());
        Assert.Equal("gpt-4.1-mini", sut.SelectedLlmModelId);
        Assert.Equal("stale-model", host.GetSetting<string>("selectedLLMModel"));
        Assert.Equal("whisper-1", sut.SelectedModelId);
        Assert.Equal(
            [
                "gpt-transcribe",
                "whisper-1",
                "gpt-4o-mini-transcribe",
                "gpt-4o-mini-transcribe-2025-03-20",
                "gpt-live-transcribe",
                "gpt-live-transcribe-2026-07-28",
                "gpt-realtime-whisper",
            ],
            sut.TranscriptionModels.Select(model => model.Id).ToArray());
        Assert.DoesNotContain(
            sut.TranscriptionModels,
            model => model.Id.Contains("diarize", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("https://api.openai.com/v1/models", capturedRequest?.RequestUri?.ToString());
        Assert.Equal("Bearer", capturedRequest?.Headers.Authorization?.Scheme);
        Assert.Equal("sk-live", capturedRequest?.Headers.Authorization?.Parameter);
        Assert.Equal(1, host.NotifyCapabilitiesChangedCount);

        var cachedModels = host.GetSetting<List<OpenAiFetchedModel>>("fetchedLLMModels");
        Assert.NotNull(cachedModels);
        Assert.Equal(["gpt-4.1-mini", "o4-mini"], cachedModels.Select(m => m.Id).ToArray());

        var cachedTranscriptionModels =
            host.GetSetting<List<OpenAiFetchedModel>>("fetchedTranscriptionModels");
        Assert.NotNull(cachedTranscriptionModels);
        Assert.Equal(7, cachedTranscriptionModels.Count);
    }

    [Theory]
    [InlineData("o1", true)]
    [InlineData("o3", true)]
    [InlineData("o4", true)]
    [InlineData("o1-2024-12-17", true)]
    [InlineData("o3-mini", true)]
    [InlineData("o4-mini", true)]
    [InlineData("ft:gpt-4o:org::id", true)]
    [InlineData("FT:GPT-4O:org::id", true)]
    [InlineData("o10", false)]
    [InlineData("o30", false)]
    [InlineData("gpt-live-1", false)]
    [InlineData("gpt-3.5-turbo-instruct", false)]
    [InlineData("gpt-3.5-turbo-instruct-0914", false)]
    [InlineData("ft:gpt-4o", false)]
    [InlineData("ft:gpt-4o:", false)]
    [InlineData("ft:gpt-4o:org::", false)]
    [InlineData("ft:whisper-1:org::id", false)]
    public void IsChatModel_FiltersBaseModelsAndFineTunes(string modelId, bool expected)
    {
        Assert.Equal(expected, OpenAiPlugin.IsChatModel(modelId));
    }

    [Fact]
    public void IsChatModel_IncludesBareOSeriesGaModelIds()
    {
        // OpenAI ships bare GA model IDs like `o1`, `o3` alongside dashed
        // variants. Upstream's verbatim filter required the trailing hyphen
        // and would drop these from the fetched catalog even though
        // UsesResponsesApi already routes them correctly.
        Assert.True(OpenAiPlugin.IsChatModel("o1"));
        Assert.True(OpenAiPlugin.IsChatModel("o3"));
        Assert.True(OpenAiPlugin.IsChatModel("o1-mini"));
        Assert.True(OpenAiPlugin.IsChatModel("o3-mini"));
        Assert.True(OpenAiPlugin.IsChatModel("o4-mini"));
        Assert.True(OpenAiPlugin.IsChatModel("gpt-4.1-mini"));
        Assert.True(OpenAiPlugin.IsChatModel("chatgpt-4o-latest"));
        // Still exclude non-chat capabilities.
        Assert.False(OpenAiPlugin.IsChatModel("whisper-1"));
        Assert.False(OpenAiPlugin.IsChatModel("o4-mini-transcribe"));
        Assert.False(OpenAiPlugin.IsChatModel("gpt-4o-realtime-preview"));
        Assert.False(OpenAiPlugin.IsChatModel("tts-1"));
    }

    [Fact]
    public async Task RefreshAvailableLlmModels_UsesTheDefaultWhileTheSavedModelIsMissing()
    {
        // Sending an id the fetched list lacks would 404, but the saved choice must survive the refresh.
        var handler = new CapturingHandler((_, _) => Task.FromResult(JsonResponse("""
        {
          "data": [
            { "id": "gpt-4.1-mini", "owned_by": "openai" },
            { "id": "o4-mini", "owned_by": "openai" }
          ]
        }
        """)));

        using var httpClient = new HttpClient(handler);
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "sk-test" } };
        host.SetSetting("selectedLLMModel", "gpt-5.5");
        var sut = new OpenAiPlugin(httpClient);
        await sut.ActivateAsync(host);

        await sut.RefreshAvailableLlmModelsAsync(CancellationToken.None);

        Assert.Equal("gpt-4.1-mini", sut.SelectedLlmModelId);
        Assert.Equal("gpt-5.5", host.GetSetting<string>("selectedLLMModel"));
    }

    [Fact]
    public async Task ChatGptAuthMode_IsAvailableWithBrowserLoginTokensWithoutApiKey()
    {
        var host = new TestPluginHostServices();
        SetChatGptPlanRegistration(host);
        host.SetSetting("authMode", "chatgpt");
        host.Secrets["oauth-access-token"] = "access-token";
        host.Secrets["oauth-refresh-token"] = "refresh-token";
        host.SetSetting("oauthAccountID", "acct_123");
        host.SetSetting("oauthExpiresAt", DateTimeOffset.UtcNow.AddHours(1));

        var sut = new OpenAiPlugin(new HttpClient(new CapturingHandler((_, _) => Task.FromResult(JsonResponse("{}")))));
        await sut.ActivateAsync(host);

        Assert.Equal(OpenAiAuthMode.ChatGpt, sut.AuthMode);
        Assert.False(sut.IsConfigured);
        Assert.True(sut.IsAvailable);
        Assert.False(sut.SupportsStreaming);
        var transcriptionError = await Assert.ThrowsAsync<PluginRequestException>(() =>
            sut.TranscribeAsync([0, 1], "de", false, null, CancellationToken.None));
        var ttsError = await Assert.ThrowsAsync<PluginRequestException>(() =>
            sut.SpeakAsync(new TtsSpeakRequest("Hallo", "de"), CancellationToken.None));
        Assert.Contains("API key", transcriptionError.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("API key", ttsError.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("gpt-5.5", sut.SupportedModels[0].Id);
    }

    [Fact]
    public void ChatGptAuthorizeUri_UsesPkceLoopbackAndOpenAiIssuer()
    {
        var uri = OpenAiOAuthClient.BuildAuthorizeUri(
            state: "state_123",
            nonce: "nonce_456",
            pkce: new OpenAiPkceCodes("verifier", "challenge"),
            clientId: OpenAiOAuthClient.DynamicClientId,
            hostId: "urn:uuid:00000000-0000-0000-0000-000000000000",
            isNewRegistration: true,
            idTokenHint: null);
        var query = ParseQuery(uri);

        Assert.Equal("https", uri.Scheme);
        Assert.Equal("auth.openai.com", uri.Host);
        Assert.Equal("/api/accounts/authorize", uri.AbsolutePath);
        Assert.Equal("code", query["response_type"]);
        // First-time sign-in uses the dynamic registration placeholder.
        Assert.Equal(OpenAiOAuthClient.DynamicClientId, query["client_id"]);
        Assert.Equal("http://127.0.0.1:1455/auth/callback", OpenAiOAuthClient.RedirectUri);
        Assert.Equal(OpenAiOAuthClient.RedirectUri, query["redirect_uri"]);
        Assert.Equal("challenge", query["code_challenge"]);
        Assert.Equal("S256", query["code_challenge_method"]);
        Assert.Equal("state_123", query["state"]);
        Assert.False(string.IsNullOrWhiteSpace(query["nonce"]));
        Assert.Equal(OpenAiOAuthClient.Resource, query["resource"]);
        var scopes = query["scope"].Split(' ');
        Assert.Contains(ChatGptPlanPermissionScope, scopes);
        Assert.Contains("offline_access", scopes);
        Assert.Contains("openid", scopes);
        Assert.False(string.IsNullOrWhiteSpace(query["ext_agent_host_id"]));
        Assert.Equal("TypeWhisper", query["agent_name_hint"]);
        Assert.False(query.ContainsKey("id_token_hint"));
        // Parameters of the private Codex CLI flow are no longer sent.
        Assert.False(query.ContainsKey("codex_cli_simplified_flow"));
        Assert.False(query.ContainsKey("originator"));
        Assert.False(query.ContainsKey("id_token_add_organizations"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ChatGptAuthorizeUri_FullOverloadCarriesRegistrationHostAndNonce(bool isNewRegistration)
    {
        var clientId = isNewRegistration ? OpenAiOAuthClient.DynamicClientId : ChatGptIssuedClientId;
        var idTokenHint = isNewRegistration ? null : "previous-id-token";
        var uri = OpenAiOAuthClient.BuildAuthorizeUri(
            "state_123",
            "nonce_456",
            new OpenAiPkceCodes("verifier", "challenge"),
            clientId,
            "urn:uuid:11111111-2222-3333-4444-555555555555",
            isNewRegistration,
            idTokenHint);
        var query = ParseQuery(uri);

        Assert.Equal("/api/accounts/authorize", uri.AbsolutePath);
        Assert.Equal(clientId, query["client_id"]);
        Assert.Equal("state_123", query["state"]);
        Assert.Equal("nonce_456", query["nonce"]);
        Assert.Equal("challenge", query["code_challenge"]);
        Assert.Equal("urn:uuid:11111111-2222-3333-4444-555555555555", query["ext_agent_host_id"]);
        Assert.Contains(ChatGptPlanPermissionScope, query["scope"].Split(' '));
        Assert.Equal(isNewRegistration, query.ContainsKey("agent_name_hint"));
        if (isNewRegistration)
            Assert.False(query.ContainsKey("id_token_hint"));
        else
            Assert.Equal("previous-id-token", query["id_token_hint"]);
    }

    [Fact]
    public void LoopbackOAuthServer_ParsesCallbackRequestLineAndRejectsWrongState()
    {
        var code = OpenAiLoopbackOAuthServer.ParseAuthorizationCode(
            "GET /auth/callback?code=abc123&state=expected HTTP/1.1",
            "expected");

        Assert.Equal("abc123", code);
        Assert.Throws<InvalidOperationException>(() =>
            OpenAiLoopbackOAuthServer.ParseAuthorizationCode(
                "GET /auth/callback?code=abc123&state=wrong HTTP/1.1",
                "expected"));
    }

    [Fact]
    public void LoopbackOAuthServer_ReportsDenialAsAuthenticationFailure()
    {
        var error = Assert.Throws<PluginRequestException>(() =>
            OpenAiLoopbackOAuthServer.ParseAuthorizationCode(
                "GET /auth/callback?error=access_denied&state=expected HTTP/1.1", "expected"));

        Assert.Equal(PluginRequestFailureKind.Authentication, error.FailureKind);
        Assert.Equal("ChatGPT sign-in was declined or cancelled.", error.Message);
    }

    [Fact]
    public void LoopbackOAuthServer_ChecksStateBeforeDenial()
    {
        Assert.Throws<InvalidOperationException>(() =>
            OpenAiLoopbackOAuthServer.ParseAuthorizationCode(
                "GET /auth/callback?error=access_denied&state=wrong HTTP/1.1", "expected"));
    }

    [Theory]
    [InlineData("{}", """{"chatgpt_plan_type":"plus"}""", null, null, null, "plus")]
    [InlineData("""{"chatgpt_account_id":"id-account"}""", """{"chatgpt_account_id":"access-account"}""", null, null, "id-account", null)]
    [InlineData("{}", "{}", null, "plus", null, "plus")]
    [InlineData("{}", """{"chatgpt_account_id":"access-account"}""", null, null, "access-account", null)]
    [InlineData("""{"chatgpt_account_id":"id-account"}""", "{}", "preferred", null, "preferred", null)]
    [InlineData("""{"chatgpt_plan_type":"pro"}""", """{"chatgpt_plan_type":"plus"}""", null, "free", null, "pro")]
    [InlineData("{}", """{"https://api.openai.com/auth":{"chatgpt_account_id":"access-account","chatgpt_plan_type":"plus"}}""", null, null, "access-account", "plus")]
    public void ExtractMetadata_ResolvesEachFieldWithTokenPrecedenceAndFallback(
        string idPayload, string accessPayload, string? preferredAccountId, string? fallbackPlanType,
        string? expectedAccountId, string? expectedPlanType)
    {
        var tokens = new OpenAiOAuthTokenResponse(CreateJwt(idPayload), CreateJwt(accessPayload), null, 3600);

        var metadata = OpenAiOAuthClient.ExtractMetadata(
            tokens, preferredAccountId: preferredAccountId, fallbackPlanType: fallbackPlanType);

        Assert.Equal(expectedAccountId, metadata.AccountId);
        Assert.Equal(expectedPlanType, metadata.PlanType);
    }

    [Fact]
    public async Task ProcessAsync_UsesChatGptEndpointWhenChatGptAuthModeIsSelected()
    {
        HttpRequestMessage? capturedRequest = null;
        string? capturedBody = null;
        var handler = new CapturingHandler((request, body) =>
        {
            capturedRequest = request;
            capturedBody = body;
            return Task.FromResult(JsonResponse("""{"output_text":"Cleaned with ChatGPT"}"""));
        });
        var host = new TestPluginHostServices();
        host.SetSetting("authMode", "chatgpt");
        host.SetSetting("oauthAccountID", "acct_123");
        host.SetSetting("oauthExpiresAt", DateTimeOffset.UtcNow.AddHours(1));
        SetChatGptPlanRegistration(host);
        host.Secrets["oauth-access-token"] = "access-token";
        host.Secrets["oauth-refresh-token"] = "refresh-token";

        using var httpClient = new HttpClient(handler);
        var sut = new OpenAiPlugin(httpClient);
        await sut.ActivateAsync(host);
        Assert.True(sut.HasChatGptPlanPermission);

        var result = await sut.ProcessAsync("Fix grammar", "hello world", "gpt-5.5", CancellationToken.None);

        Assert.Equal("Cleaned with ChatGPT", result);
        // Plan usage goes through the public Responses API, authorized by the
        // plan-scoped OAuth token (no API key is configured in this host).
        Assert.Equal(ChatGptResponsesEndpoint, capturedRequest?.RequestUri?.ToString());
        Assert.Equal("Bearer", capturedRequest?.Headers.Authorization?.Scheme);
        Assert.Equal("access-token", capturedRequest?.Headers.Authorization?.Parameter);
        Assert.False(capturedRequest?.Headers.Contains("ChatGPT-Account-Id") ?? true);
        Assert.Equal("text/event-stream", capturedRequest?.Headers.Accept.Single().MediaType);

        using var doc = JsonDocument.Parse(capturedBody!);
        Assert.Equal("gpt-5.5", doc.RootElement.GetProperty("model").GetString());
        Assert.Equal("Fix grammar", doc.RootElement.GetProperty("instructions").GetString());
        Assert.False(doc.RootElement.GetProperty("store").GetBoolean());
        Assert.True(doc.RootElement.GetProperty("stream").GetBoolean());
        Assert.False(doc.RootElement.TryGetProperty("max_output_tokens", out _));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("openid profile email offline_access resource.invoke", false)]
    [InlineData("openid offline_access chatgpt.tokens.use", false)]
    [InlineData("openid offline_access CHATGPT.TOKENS.USE.DIRECT", false)]
    [InlineData(null, true)]
    public async Task ProcessAsync_ChatGptModeWithoutPlanPermission_ThrowsNotAuthorizedWithoutAnyRequest(
        string? grantedScopes, bool expired)
    {
        var requests = new List<Uri>();
        using var httpClient = new HttpClient(new CapturingHandler((request, _) =>
        {
            requests.Add(request.RequestUri!);
            return Task.FromResult(JsonResponse("""{"output_text":"must not be used"}"""));
        }));
        var host = new TestPluginHostServices();
        host.SetSetting("authMode", "chatgpt");
        host.SetSetting("oauthClientId", ChatGptIssuedClientId);
        if (grantedScopes is not null)
            host.SetSetting("oauthGrantedScopes", grantedScopes);
        host.SetSetting("oauthExpiresAt", expired
            ? DateTimeOffset.UtcNow.AddMinutes(-5)
            : DateTimeOffset.UtcNow.AddHours(1));
        host.Secrets["oauth-access-token"] = "access-token";
        host.Secrets["oauth-refresh-token"] = "refresh-token";
        using var sut = new OpenAiPlugin(httpClient);
        await sut.ActivateAsync(host);

        Assert.True(sut.HasChatGptCredentials);
        Assert.False(sut.HasChatGptPlanPermission);
        var error = await Assert.ThrowsAsync<PluginRequestException>(() =>
            sut.ProcessAsync("system", "user", "gpt-5.5", CancellationToken.None));

        Assert.Equal(
            "ChatGPT plan use was not authorized. Reconnect ChatGPT and enable plan usage.",
            error.Message);
        Assert.Equal(PluginRequestFailureKind.Authentication, error.FailureKind);
        Assert.False(error.IsTransient);
        // Neither the prompt nor a token refresh is sent with an unauthorized login.
        Assert.Empty(requests);
        Assert.Equal("access-token", host.Secrets["oauth-access-token"]);
        Assert.Equal("refresh-token", host.Secrets["oauth-refresh-token"]);
    }

    [Fact]
    public async Task ChatGptResponseParser_ExtractsServerSentEventText()
    {
        var stream = string.Join(
            "\n",
            "event: response.output_text.delta",
            "data: {\"type\":\"response.output_text.delta\",\"delta\":\"Hello\"}",
            "",
            "event: response.output_text.delta",
            "data: {\"type\":\"response.output_text.delta\",\"delta\":\" world\"}",
            "",
            "data: {\"type\":\"response.completed\"}",
            "",
            "");

        Assert.Equal("Hello world", await OpenAiChatGptClient.ParseResponseTextAsync(stream));
    }

    [Fact]
    public async Task ChatGptRefresh_PreservesExistingRefreshTokenWhenResponseOmitsRefreshToken()
    {
        // RFC 6749 §6: a refresh response is allowed to omit `refresh_token`,
        // meaning the previously issued refresh token is still valid. The
        // upstream code unconditionally overwrote `_oauthRefreshToken` from
        // the response, which would null out the only usable refresh token.
        HttpRequestMessage? capturedTokenRequest = null;
        string? capturedTokenBody = null;
        var handler = new CapturingHandler((request, body) =>
        {
            if (request.RequestUri?.AbsoluteUri != ChatGptTokenEndpoint)
            {
                return Task.FromResult(JsonResponse("""{"output_text":"OK"}"""));
            }

            capturedTokenRequest = request;
            capturedTokenBody = body;
            // The response omits refresh_token and scope alike.
            return Task.FromResult(JsonResponse(
                """{"access_token":"new-access-token","expires_in":3600}"""));

        });

        var host = new TestPluginHostServices();
        host.SetSetting("authMode", "chatgpt");
        host.SetSetting("oauthExpiresAt", DateTimeOffset.UtcNow.AddMinutes(-5));
        SetChatGptPlanRegistration(host);
        host.Secrets["oauth-access-token"] = "old-access-token";
        host.Secrets["oauth-refresh-token"] = "original-refresh-token";

        using var httpClient = new HttpClient(handler);
        var sut = new OpenAiPlugin(httpClient);
        await sut.ActivateAsync(host);

        await sut.ProcessAsync("system", "user", "gpt-5.5", CancellationToken.None);

        Assert.NotNull(capturedTokenRequest);
        Assert.Contains("refresh_token=original-refresh-token", capturedTokenBody);
        Assert.Contains($"client_id={ChatGptIssuedClientId}", capturedTokenBody);
        Assert.Equal("original-refresh-token", host.Secrets["oauth-refresh-token"]);
        Assert.Equal("new-access-token", host.Secrets["oauth-access-token"]);
        // The same rule keeps the app registration and the granted plan
        // permission when the refresh response does not restate them.
        Assert.Equal(ChatGptIssuedClientId, host.GetSetting<string>("oauthClientId"));
        Assert.Equal(ChatGptGrantedScopes, host.GetSetting<string>("oauthGrantedScopes"));
        Assert.True(sut.HasChatGptPlanPermission);
    }

    [Fact]
    public async Task ChatGptRefresh_PreservesExistingPlanWhenBothTokensOmitPlanType()
    {
        var accessToken = CreateJwt("{}");
        var idToken = CreateJwt("""{"chatgpt_account_id":"acct_123"}""");
        var tokenResponse = JsonSerializer.Serialize(new
        {
            access_token = accessToken,
            id_token = idToken,
            expires_in = 3600,
        });
        var handler = new CapturingHandler((request, _) => Task.FromResult(JsonResponse(
            request.RequestUri?.AbsoluteUri == ChatGptTokenEndpoint
                ? tokenResponse
                : """{"output_text":"OK"}""")));
        var host = new TestPluginHostServices();
        host.SetSetting("authMode", "chatgpt");
        host.SetSetting("oauthPlanType", "plus");
        host.SetSetting("oauthExpiresAt", DateTimeOffset.UtcNow.AddMinutes(-5));
        SetChatGptPlanRegistration(host);
        host.Secrets["oauth-access-token"] = "old-access-token";
        host.Secrets["oauth-refresh-token"] = "original-refresh-token";

        using var httpClient = new HttpClient(handler);
        using var sut = new OpenAiPlugin(httpClient);
        await sut.ActivateAsync(host);

        await sut.ProcessAsync("system", "user", "gpt-5.5", CancellationToken.None);

        Assert.Equal(accessToken, host.Secrets["oauth-access-token"]);
        Assert.Equal(idToken, host.Secrets["oauth-id-token"]);
        Assert.Equal("plus", host.GetSetting<string>("oauthPlanType"));
        Assert.Equal("plus", sut.ChatGptPlanType);
    }

    [Fact]
    public async Task ConcurrentChatGptRequests_RefreshOnceAndUseOneCoherentCredentialSnapshot()
    {
        const long expiresAtUnixSeconds = 4_102_444_800;
        var firstAccessToken = CreateJwt("""
            {
              "exp": 4102444800
            }
            """);
        var firstIdToken = CreateJwt("""
            {
              "chatgpt_account_id": "acct_single_refresh",
              "chatgpt_plan_type": "pro"
            }
            """);
        var secondAccessToken = CreateJwt("""
            {
              "exp": 4102444800,
              "jti": "duplicate"
            }
            """);
        var secondIdToken = CreateJwt("""
            {
              "chatgpt_account_id": "acct_duplicate_refresh",
              "chatgpt_plan_type": "free"
            }
            """);
        var firstRefreshResponse = JsonSerializer.Serialize(new
        {
            access_token = firstAccessToken,
            refresh_token = "rotated-refresh-token",
            id_token = firstIdToken,
            expires_in = 3600,
        });
        var duplicateRefreshResponse = JsonSerializer.Serialize(new
        {
            access_token = secondAccessToken,
            refresh_token = "duplicate-rotated-refresh-token",
            id_token = secondIdToken,
            expires_in = 3600,
        });
        var firstRefreshStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstRefresh = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var downstreamAccessTokens = new List<string?>();
        var tokenPostCount = 0;
        var handler = new CapturingHandler(async (request, _) =>
        {
            if (request.RequestUri?.AbsoluteUri == ChatGptTokenEndpoint)
            {
                // ReSharper disable once AccessToModifiedClosure -- intentional shared counter across handler invocations; Interlocked.Increment coordinates the concurrent-refresh dedup this test asserts.
                var refreshNumber = Interlocked.Increment(ref tokenPostCount);
                // ReSharper disable once InvertIf -- the positive form states the first-refresh case this test coordinates.
                if (refreshNumber == 1)
                {
                    firstRefreshStarted.TrySetResult(true);
                    await releaseFirstRefresh.Task;
                    return JsonResponse(firstRefreshResponse);
                }

                return JsonResponse(duplicateRefreshResponse);
            }

            lock (downstreamAccessTokens)
            {
                downstreamAccessTokens.Add(request.Headers.Authorization?.Parameter);
            }

            return JsonResponse("""{"output_text":"OK"}""");
        });
        var host = new TestPluginHostServices();
        host.SetSetting("authMode", "chatgpt");
        host.SetSetting("oauthExpiresAt", DateTimeOffset.UtcNow.AddMinutes(-5));
        SetChatGptPlanRegistration(host);
        host.Secrets["oauth-access-token"] = "expired-access-token";
        host.Secrets["oauth-refresh-token"] = "original-refresh-token";

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var httpClient = new HttpClient(handler);
        var sut = new OpenAiPlugin(httpClient);
        await sut.ActivateAsync(host);

        var firstRequest = sut.ProcessAsync(
            "system",
            "first",
            "gpt-5.5",
            timeoutCts.Token);
        await firstRefreshStarted.Task.WaitAsync(timeoutCts.Token);
        var secondRequest = sut.ProcessAsync(
            "system",
            "second",
            "gpt-5.5",
            timeoutCts.Token);

        releaseFirstRefresh.TrySetResult(true);
        await Task.WhenAll(firstRequest, secondRequest).WaitAsync(timeoutCts.Token);

        Assert.Equal(1, Volatile.Read(ref tokenPostCount));
        lock (downstreamAccessTokens)
        {
            Assert.Equal(2, downstreamAccessTokens.Count);
            Assert.All(
                downstreamAccessTokens,
                accessToken => Assert.Equal(firstAccessToken, accessToken));
        }
        Assert.Equal(firstAccessToken, host.Secrets["oauth-access-token"]);
        Assert.Equal("rotated-refresh-token", host.Secrets["oauth-refresh-token"]);
        Assert.Equal(firstIdToken, host.Secrets["oauth-id-token"]);
        Assert.Equal("acct_single_refresh", host.GetSetting<string>("oauthAccountID"));
        Assert.Equal("pro", host.GetSetting<string>("oauthPlanType"));
        Assert.Equal(ChatGptIssuedClientId, host.GetSetting<string>("oauthClientId"));
        Assert.Equal(ChatGptGrantedScopes, host.GetSetting<string>("oauthGrantedScopes"));
        Assert.Equal(
            DateTimeOffset.FromUnixTimeSeconds(expiresAtUnixSeconds),
            host.GetSetting<DateTimeOffset?>("oauthExpiresAt"));
    }

    [Fact]
    public async Task ChatGptRefresh_FailureReleasesCredentialGateForWaitingRequest()
    {
        var firstRefreshStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstRefresh = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var tokenPostCount = 0;
        var handler = new CapturingHandler(async (request, _) =>
        {
            if (request.RequestUri?.AbsoluteUri != ChatGptTokenEndpoint)
                return JsonResponse("""{"output_text":"OK"}""");

            // ReSharper disable once AccessToModifiedClosure -- intentional shared counter across handler invocations; Interlocked.Increment coordinates the concurrent-refresh dedup this test asserts.
            var refreshNumber = Interlocked.Increment(ref tokenPostCount);
            // ReSharper disable once InvertIf -- the positive form states the first-refresh case this test coordinates.
            if (refreshNumber == 1)
            {
                firstRefreshStarted.TrySetResult(true);
                await releaseFirstRefresh.Task;
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent(
                        """{"error":"rejected refresh token"}""",
                        Encoding.UTF8,
                        "application/json"),
                };
            }

            return JsonResponse(
                """{"access_token":"recovered-access-token","refresh_token":"recovered-refresh-token","expires_in":3600}""");
        });
        var host = new TestPluginHostServices();
        host.SetSetting("authMode", "chatgpt");
        host.SetSetting("oauthExpiresAt", DateTimeOffset.UtcNow.AddMinutes(-5));
        SetChatGptPlanRegistration(host);
        host.Secrets["oauth-access-token"] = "expired-access-token";
        host.Secrets["oauth-refresh-token"] = "original-refresh-token";

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var httpClient = new HttpClient(handler);
        var sut = new OpenAiPlugin(httpClient);
        await sut.ActivateAsync(host);

        var failingRequest = sut.ProcessAsync(
            "system",
            "first",
            "gpt-5.5",
            timeoutCts.Token);
        await firstRefreshStarted.Task.WaitAsync(timeoutCts.Token);
        var waitingRequest = sut.ProcessAsync(
            "system",
            "second",
            "gpt-5.5",
            timeoutCts.Token);

        try
        {
            for (var i = 0; i < 10; i++)
                await Task.Yield();
            Assert.Equal(1, Volatile.Read(ref tokenPostCount));

            releaseFirstRefresh.TrySetResult(true);
            await Assert.ThrowsAsync<PluginRequestException>(() => failingRequest);
            Assert.Equal("OK", await waitingRequest.WaitAsync(timeoutCts.Token));
            Assert.Equal(2, Volatile.Read(ref tokenPostCount));
            Assert.Equal("recovered-access-token", host.Secrets["oauth-access-token"]);
            Assert.Equal("recovered-refresh-token", host.Secrets["oauth-refresh-token"]);
        }
        finally
        {
            releaseFirstRefresh.TrySetResult(true);
        }
    }

    [Fact]
    public async Task ChatGptRefresh_CancellationReleasesCredentialGateForWaitingRequest()
    {
        var firstRefreshStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var tokenPostCount = 0;
        var handler = new CapturingHandler(async (request, _, cancellationToken) =>
        {
            if (request.RequestUri?.AbsoluteUri != ChatGptTokenEndpoint)
                return JsonResponse("""{"output_text":"OK"}""");

            // ReSharper disable once AccessToModifiedClosure -- intentional shared counter across handler invocations; Interlocked.Increment coordinates the concurrent-refresh dedup this test asserts.
            var refreshNumber = Interlocked.Increment(ref tokenPostCount);
            // ReSharper disable once InvertIf -- the positive form states the first-refresh case this test coordinates.
            if (refreshNumber == 1)
            {
                firstRefreshStarted.TrySetResult(true);
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            return JsonResponse(
                """{"access_token":"recovered-access-token","refresh_token":"recovered-refresh-token","expires_in":3600}""");
        });
        var host = new TestPluginHostServices();
        host.SetSetting("authMode", "chatgpt");
        host.SetSetting("oauthExpiresAt", DateTimeOffset.UtcNow.AddMinutes(-5));
        SetChatGptPlanRegistration(host);
        host.Secrets["oauth-access-token"] = "expired-access-token";
        host.Secrets["oauth-refresh-token"] = "original-refresh-token";

        using var firstRequestCts = new CancellationTokenSource();
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var httpClient = new HttpClient(handler);
        var sut = new OpenAiPlugin(httpClient);
        await sut.ActivateAsync(host);

        var canceledRequest = sut.ProcessAsync(
            "system",
            "first",
            "gpt-5.5",
            firstRequestCts.Token);
        await firstRefreshStarted.Task.WaitAsync(timeoutCts.Token);
        var waitingRequest = sut.ProcessAsync(
            "system",
            "second",
            "gpt-5.5",
            timeoutCts.Token);

        try
        {
            for (var i = 0; i < 10; i++)
                await Task.Yield();
            Assert.Equal(1, Volatile.Read(ref tokenPostCount));

            // ReSharper disable once MethodHasAsyncOverload -- synchronous Cancel must trip the token before the assertion; CancelAsync would defer it.
            firstRequestCts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceledRequest);
            Assert.Equal("OK", await waitingRequest.WaitAsync(timeoutCts.Token));
            Assert.Equal(2, Volatile.Read(ref tokenPostCount));
            Assert.Equal("recovered-access-token", host.Secrets["oauth-access-token"]);
            Assert.Equal("recovered-refresh-token", host.Secrets["oauth-refresh-token"]);
        }
        finally
        {
            // ReSharper disable once MethodHasAsyncOverload -- Cancel() is fine in this teardown path; CancelAsync() only defers callbacks, with no benefit here.
            firstRequestCts.Cancel();
        }
    }

    [Fact]
    public async Task ValidateAsync_ChatGptMode_DiscardsGrantWithoutPlanScopeAndAsksForConsent()
    {
        var requests = new List<Uri>();
        using var httpClient = new HttpClient(new CapturingHandler((request, _) =>
        {
            requests.Add(request.RequestUri!);
            return Task.FromResult(JsonResponse("""{"access_token":"must-not-be-issued","expires_in":3600}"""));
        }));
        var launchedUris = new List<Uri>();
        var processes = new Mock<IPluginProcessSupervisor>(MockBehavior.Strict);
        processes.Setup(supervisor => supervisor.LaunchUri(It.IsAny<Uri>()))
            .Callback<Uri>(launchedUris.Add)
            .Returns(new DetachedLaunchOutcome(false, "no browser available"));
        var host = new TestPluginHostServices { Processes = processes.Object };
        host.SetSetting("authMode", "chatgpt");
        host.SetSetting("oauthClientId", ChatGptIssuedClientId);
        host.SetSetting("oauthGrantedScopes", "openid profile email offline_access");
        host.SetSetting("oauthExpiresAt", DateTimeOffset.UtcNow.AddHours(1));
        host.Secrets["oauth-access-token"] = "no-plan-access-token";
        host.Secrets["oauth-refresh-token"] = "no-plan-refresh-token";
        var callbackServer = new FakeOAuthCallbackServer(() => throw new InvalidOperationException("Browser launch should fail first."));
        using var sut = new OpenAiPlugin(httpClient, oauthServerFactory: _ => callbackServer);
        await sut.ActivateAsync(host);
        Assert.True(sut.HasChatGptCredentials);
        Assert.False(sut.IsAvailable);

        var result = await sut.ValidateAsync();

        Assert.NotNull(result);
        Assert.False(result.IsSuccess);
        Assert.Equal(
            host.Localization.GetString("Settings.ChatGptLoginNoBrowser", "no browser available"),
            result.Message);

        // The tokens are gone without a refresh attempt; the registration stays.
        Assert.False(sut.HasChatGptCredentials);
        Assert.False(host.Secrets.ContainsKey("oauth-access-token"));
        Assert.False(host.Secrets.ContainsKey("oauth-refresh-token"));
        Assert.Equal(ChatGptIssuedClientId, host.GetSetting<string>("oauthClientId"));
        Assert.True(host.GetSetting<bool>("oauthPlanConsentDeclined"));
        Assert.Empty(requests);

        // Re-auth reuses the registration and forces the consent screen.
        var query = ParseQuery(Assert.Single(launchedUris));
        Assert.Equal(ChatGptIssuedClientId, query["client_id"]);
        Assert.Equal("consent", query["prompt"]);
        Assert.False(query.ContainsKey("agent_name_hint"));
    }

    // Replaces ImportExistingLogin_LoadsTokensFromCodexAuthFile. Tokens from ~/.codex/auth.json
    // or the old private Codex registration carry no issued app registration, so validation
    // discards them unsent and starts the plan sign-in.
    [Fact]
    public async Task ValidateAsync_ChatGptMode_DiscardsLegacyCodexLoginAndStartsPlanSignIn()
    {
        var requests = new List<Uri>();
        using var httpClient = new HttpClient(new CapturingHandler((request, _) =>
        {
            requests.Add(request.RequestUri!);
            return Task.FromResult(JsonResponse("""{"access_token":"must-not-be-issued","expires_in":3600}"""));
        }));
        var launchedUris = new List<Uri>();
        var processes = new Mock<IPluginProcessSupervisor>(MockBehavior.Strict);
        // Report a missing browser so sign-in stops after the launch instead of
        // waiting for a loopback callback that never arrives.
        processes.Setup(supervisor => supervisor.LaunchUri(It.IsAny<Uri>()))
            .Callback<Uri>(launchedUris.Add)
            .Returns(new DetachedLaunchOutcome(false, "no browser available"));
        var host = new TestPluginHostServices { Processes = processes.Object };
        host.SetSetting("authMode", "chatgpt");
        host.SetSetting("oauthAccountID", "acct_from_codex");
        host.SetSetting("oauthPlanType", "plus");
        host.SetSetting("oauthExpiresAt", DateTimeOffset.UtcNow.AddHours(1));
        host.Secrets["oauth-access-token"] = "codex-access-token";
        host.Secrets["oauth-refresh-token"] = "codex-refresh-token";
        host.Secrets["oauth-id-token"] = "codex-id-token";
        var callbackServer = new FakeOAuthCallbackServer(() => throw new InvalidOperationException("Browser launch should fail first."));
        using var sut = new OpenAiPlugin(httpClient, oauthServerFactory: _ => callbackServer);
        await sut.ActivateAsync(host);
        Assert.True(sut.HasChatGptCredentials);
        Assert.False(sut.IsAvailable);

        var result = await sut.ValidateAsync();

        Assert.NotNull(result);
        Assert.False(result.IsSuccess);
        Assert.Equal(
            host.Localization.GetString("Settings.ChatGptLoginNoBrowser", "no browser available"),
            result.Message);

        // The legacy login is gone and was never refreshed, validated, or used.
        Assert.False(sut.HasChatGptCredentials);
        Assert.Null(sut.ChatGptPlanType);
        Assert.False(host.Secrets.ContainsKey("oauth-access-token"));
        Assert.False(host.Secrets.ContainsKey("oauth-refresh-token"));
        Assert.False(host.Secrets.ContainsKey("oauth-id-token"));
        Assert.Null(host.GetSetting<string>("oauthAccountID"));
        Assert.Empty(requests);

        // The user is sent to a fresh first-time plan sign-in. The old ID
        // token is not offered as a hint to the new registration.
        var authorizeUri = Assert.Single(launchedUris);
        Assert.Equal("auth.openai.com", authorizeUri.Host);
        Assert.Equal("/api/accounts/authorize", authorizeUri.AbsolutePath);
        var query = ParseQuery(authorizeUri);
        Assert.Equal(OpenAiOAuthClient.DynamicClientId, query["client_id"]);
        Assert.Contains(ChatGptPlanPermissionScope, query["scope"].Split(' '));
        Assert.Equal("TypeWhisper", query["agent_name_hint"]);
        Assert.False(query.ContainsKey("id_token_hint"));
        Assert.StartsWith("urn:uuid:", query["ext_agent_host_id"]);
        Assert.Equal(host.GetSetting<string>("oauthHostId"), query["ext_agent_host_id"]);
    }

    [Fact]
    public async Task GetSettingDefinitions_ExposesAuthModeKeyModelsVoiceAndForgetToggle()
    {
        var host = new TestPluginHostServices();
        var sut = new OpenAiPlugin();
        await sut.ActivateAsync(host);

        var keys = sut.GetSettingDefinitions().Select(d => d.Key).ToArray();

        Assert.Equal(
            [
                "authMode",
                "api-key",
                "selectedModel",
                "selectedLLMModel",
                "reasoningEffort",
                "llmTemperatureMode",
                "llmTemperatureValue",
                "streamResponses",
                "selectedVoice",
                "ttsInstructions",
                "forgetChatGptLogin",
            ],
            keys);
    }

    [Fact]
    public async Task SetSettingValueAsync_RoundTripsAuthModeModelVoiceAndInstructions()
    {
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "sk-test" } };
        var sut = new OpenAiPlugin(new HttpClient(), clock: s_beforeTranscriptionShutdown);
        await sut.ActivateAsync(host);

        await sut.SetSettingValueAsync("authMode", "chatgpt");
        await sut.SetSettingValueAsync("selectedModel", "gpt-4o-transcribe");
        await sut.SetSettingValueAsync("reasoningEffort", "high");
        await sut.SetSettingValueAsync("selectedVoice", "coral");
        await sut.SetSettingValueAsync("ttsInstructions", "Speak calmly.");
        await sut.SetSettingValueAsync("forgetChatGptLogin", "true");

        Assert.Equal("chatgpt", await sut.GetSettingValueAsync("authMode"));
        Assert.Equal(OpenAiAuthMode.ChatGpt, sut.AuthMode);
        Assert.Equal("gpt-4o-transcribe", await sut.GetSettingValueAsync("selectedModel"));
        Assert.Equal("high", await sut.GetSettingValueAsync("reasoningEffort"));
        Assert.Equal("coral", await sut.GetSettingValueAsync("selectedVoice"));
        Assert.Equal("coral", sut.SelectedVoiceId);
        Assert.Equal("Speak calmly.", await sut.GetSettingValueAsync("ttsInstructions"));
        Assert.Equal("true", await sut.GetSettingValueAsync("forgetChatGptLogin"));
    }

    [Theory]
    [InlineData("[]", false)]
    [InlineData("[]", true)]
    [InlineData("[{\"id\":\"unrelated-model\"}]", false)]
    [InlineData("[{\"id\":\"unrelated-model\"}]", true)]
    [InlineData("[{\"id\":\"whisper-1\"}]", true)]
    [InlineData("[{\"id\":\"gpt-4.1\"}]", true)]
    [InlineData("[{\"id\":\"gpt-4.1\"},{\"id\":\"whisper-1\"}]", true)]
    public async Task ValidateAsync_ApiKeyMode_ReportsOnlyFetchedCategories(string data, bool cached)
    {
        var host = new TestPluginHostServices
        {
            Secrets =
            {
                ["api-key"] = "sk-test",
            },
        };
        if (cached)
        {
            host.SetSetting("fetchedLLMModels", new List<OpenAiFetchedModel> { new("gpt-4.1-mini", null) });
            host.SetSetting("fetchedTranscriptionModels", new List<OpenAiFetchedModel> { new("gpt-4o-transcribe", null) });
        }
        using var client = new HttpClient(new CapturingHandler((_, _) => Task.FromResult(
            JsonResponse("{\"data\":" + data + "}"))));
        using var sut = new OpenAiPlugin(client);
        await sut.ActivateAsync(host);
        var llms = sut.SupportedModels.ToArray();
        var audio = sut.TranscriptionModels.ToArray();
        var llmSelection = sut.SelectedLlmModelId;
        var audioSelection = sut.SelectedModelId;
        host.SettingWrites.Clear();

        var result = await sut.ValidateAsync();

        Assert.NotNull(result);
        Assert.True(result.IsSuccess);
        var hasLlm = data.Contains("gpt-4.1", StringComparison.Ordinal);
        var hasAudio = data.Contains("whisper-1", StringComparison.Ordinal);
        var key = hasLlm && hasAudio ? "Settings.ApiKeyValidFetched"
            : hasLlm ? "Settings.ApiKeyValidLanguageModelsOnly"
            : hasAudio ? "Settings.ApiKeyValidAudioModels" : "Settings.ApiKeyValidNoModels";
        Assert.Equal(host.Localization.GetString(key, 1), result.Message);
        if (!hasLlm)
        {
            Assert.Equal(llms, sut.SupportedModels);
            Assert.Equal(llmSelection, sut.SelectedLlmModelId);
        }
        if (!hasAudio)
        {
            Assert.Equal(audio, sut.TranscriptionModels);
            Assert.Equal(audioSelection, sut.SelectedModelId);
        }
        if (!hasLlm && !hasAudio)
            Assert.Empty(host.SettingWrites);
    }

    [Fact]
    public async Task ValidateAsync_ApiKeyMode_FetchesAndCachesModelCatalog()
    {
        var handler = new CapturingHandler((request, _) =>
        {
            Assert.Equal("https://api.openai.com/v1/models", request.RequestUri?.ToString());
            return Task.FromResult(JsonResponse("""
            {
              "data": [
                { "id": "gpt-4.1-mini", "owned_by": "openai" },
                { "id": "o4-mini", "owned_by": "openai" },
                { "id": "whisper-1", "owned_by": "openai" }
              ]
            }
            """));
        });

        using var httpClient = new HttpClient(handler);
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "sk-live" } };
        var sut = new OpenAiPlugin(httpClient);
        await sut.ActivateAsync(host);

        var result = await sut.ValidateAsync();

        Assert.NotNull(result);
        Assert.True(result.IsSuccess);
        Assert.Contains("2", result.Message);
        Assert.Equal(["gpt-4.1-mini", "o4-mini"], sut.SupportedModels.Select(m => m.Id).ToArray());
    }

    [Fact]
    public async Task ValidateAsync_ChatGptMode_ReportsConnectedPlanWhenCredentialsPresent()
    {
        var host = new TestPluginHostServices();
        host.SetSetting("authMode", "chatgpt");
        host.Secrets["oauth-access-token"] = "access-token";
        host.Secrets["oauth-refresh-token"] = "refresh-token";
        host.SetSetting("oauthPlanType", "plus");
        host.SetSetting("oauthExpiresAt", DateTimeOffset.UtcNow.AddHours(1));
        // Without an issued registration the login counts as legacy, is discarded,
        // and browser sign-in starts (which needs host.Processes).
        SetChatGptPlanRegistration(host);

        var sut = new OpenAiPlugin(new HttpClient(new CapturingHandler((_, _) => Task.FromResult(JsonResponse("{}")))));
        await sut.ActivateAsync(host);

        var result = await sut.ValidateAsync();

        Assert.NotNull(result);
        Assert.True(result.IsSuccess);
        Assert.Equal(host.Localization.GetString("Settings.ChatGptLoginConnectedPlan", "plus"), result.Message);
        Assert.Contains("plus", result.Message);
        Assert.True(sut.HasChatGptCredentials);
        Assert.Equal("access-token", host.Secrets["oauth-access-token"]);
    }

    [Fact]
    public async Task ValidateAsync_ChatGptMode_ForgetToggleClearsStoredLogin()
    {
        var host = new TestPluginHostServices();
        host.SetSetting("authMode", "chatgpt");
        host.Secrets["oauth-access-token"] = "access-token";
        host.Secrets["oauth-refresh-token"] = "refresh-token";
        host.SetSetting("oauthExpiresAt", DateTimeOffset.UtcNow.AddHours(1));

        var sut = new OpenAiPlugin(new HttpClient(new CapturingHandler((_, _) => Task.FromResult(JsonResponse("{}")))));
        await sut.ActivateAsync(host);
        await sut.SetSettingValueAsync("forgetChatGptLogin", "true");

        var result = await sut.ValidateAsync();

        Assert.NotNull(result);
        Assert.True(result.IsSuccess);
        Assert.Contains("removed", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(sut.HasChatGptCredentials);
        Assert.False(host.Secrets.ContainsKey("oauth-access-token"));
        Assert.Equal("false", await sut.GetSettingValueAsync("forgetChatGptLogin"));
    }

    [Fact]
    public async Task SpeakAsync_SkipsNetworkRequestWhenNoPlayerAvailable()
    {
        var transport = new ScriptedWebSocketTransport(connected: false);
        using var httpClient = new HttpClient();
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "sk-live" } };
        var sut = new OpenAiPlugin(httpClient, new ScriptedWebSocketTransportFactory(transport));
        await sut.ActivateAsync(host);

        var session = await sut.SpeakAsync(new TtsSpeakRequest("Read this", "en"), CancellationToken.None);

        Assert.False(session.IsActive);
        Assert.Null(transport.ConnectionOptions);
    }

    [Fact]
    public async Task ProcessAsync_UsesCustomTemperatureForApiKeyChatCompletions()
    {
        // GPT-4o routes through /v1/chat/completions (not the Responses API),
        // so the temperature/max-tokens dictionary built in OpenAiChatHelper is
        // observable in the outgoing body. Setting llmTemperatureMode=custom
        // pins the user's chosen sampling temperature into that body.
        string? capturedBody = null;
        var handler = new CapturingHandler((_, body) =>
        {
            capturedBody = body;
            return Task.FromResult(JsonResponse(
                """{"choices":[{"message":{"content":"OK"}}]}"""));
        });

        using var httpClient = new HttpClient(handler);
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "sk-test" } };
        host.SetSetting("llmTemperatureMode", "custom");
        host.SetSetting("llmTemperatureValue", 0.7);
        var sut = new OpenAiPlugin(httpClient);
        await sut.ActivateAsync(host);

        await sut.ProcessAsync("system", "user", "gpt-4o", CancellationToken.None);

        Assert.NotNull(capturedBody);
        using var doc = JsonDocument.Parse(capturedBody!);
        Assert.Equal(0.7, doc.RootElement.GetProperty("temperature").GetDouble(), 5);
        Assert.Equal(2048, doc.RootElement.GetProperty("max_tokens").GetInt32());
    }

    [Fact]
    public async Task ProcessAsync_AppliesReasoningEffortToOSeriesChatCompletions()
    {
        // o-series models route to /v1/responses (UsesResponsesApi covers o4),
        // and the Responses body must include reasoning.effort so the model
        // actually exercises its reasoning channel. Regression test for the
        // o-series path B4 introduced.
        string? capturedBody = null;
        HttpRequestMessage? capturedRequest = null;
        var handler = new CapturingHandler((request, body) =>
        {
            capturedRequest = request;
            capturedBody = body;
            return Task.FromResult(JsonResponse("""{"output_text":"OK"}"""));
        });

        using var httpClient = new HttpClient(handler);
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "sk-test" } };
        host.SetSetting("reasoningEffort", "high");
        var sut = new OpenAiPlugin(httpClient);
        await sut.ActivateAsync(host);

        await sut.ProcessAsync("system", "user", "o4-mini", CancellationToken.None);

        Assert.Equal("https://api.openai.com/v1/responses", capturedRequest?.RequestUri?.ToString());
        Assert.NotNull(capturedBody);
        using var doc = JsonDocument.Parse(capturedBody!);
        Assert.Equal("high", doc.RootElement.GetProperty("reasoning").GetProperty("effort").GetString());
    }

    [Fact]
    public async Task ResolvedTemperature_ReturnsNullForGPT5WithReasoning()
    {
        // Pins the rule: GPT-5 with reasoning_effort set rejects the
        // temperature field, so ResolvedTemperature must return null even
        // when the user explicitly chose Custom mode.
        var host = new TestPluginHostServices();
        host.SetSetting("reasoningEffort", "medium");
        host.SetSetting("llmTemperatureMode", "custom");
        host.SetSetting("llmTemperatureValue", 0.7);
        var sut = new OpenAiPlugin();
        await sut.ActivateAsync(host);

        Assert.Null(sut.ResolvedTemperature("gpt-5.5"));
        // Non-reasoning model in Custom mode honors the user's value.
        Assert.Equal(0.7, sut.ResolvedTemperature("gpt-4o"));
    }

    [Fact]
    public async Task SetSettingValueAsync_RejectsNonFiniteTemperatureValues()
    {
        // double.TryParse(NumberStyles.Float, …) accepts "NaN" / "Infinity" /
        // "-Infinity", and Math.Clamp(NaN, …) returns NaN. Persisting NaN
        // would throw inside System.Text.Json on the next chat-completion or
        // activate. The plugin must drop non-finite inputs and keep the
        // current value (which itself was normalized to a finite default).
        var host = new TestPluginHostServices();
        var sut = new OpenAiPlugin();
        await sut.ActivateAsync(host);

        await sut.SetSettingValueAsync("llmTemperatureValue", "NaN");
        Assert.Equal(0.3, sut.TemperatureValue);

        await sut.SetSettingValueAsync("llmTemperatureValue", "Infinity");
        Assert.Equal(0.3, sut.TemperatureValue);

        await sut.SetSettingValueAsync("llmTemperatureValue", "-Infinity");
        Assert.Equal(0.3, sut.TemperatureValue);

        // Sanity: a finite value still goes through and clamps to range.
        await sut.SetSettingValueAsync("llmTemperatureValue", "9.5");
        Assert.Equal(2.0, sut.TemperatureValue);
    }



    // C5 Phase 7 — realtime streaming session
    // ----------------------------------------
    // Pure-function tests exercise the protocol payloads and collector.
    // Transport-backed tests below cover finalize ordering without network
    // access, plus the fork-specific model + auth-mode gating.

    [Fact]
    public void RealtimeUri_UsesGAEndpointWithoutBetaHeader()
    {
        var headers = OpenAiRealtimeStreamingSession.CreateRealtimeHeaders("sk-test");
        var uri = OpenAiRealtimeStreamingSession.BuildRealtimeUri();

        Assert.Equal("wss://api.openai.com/v1/realtime?intent=transcription", uri.AbsoluteUri);
        Assert.Equal("Bearer sk-test", headers["Authorization"]);
        Assert.DoesNotContain(
            headers.Keys,
            header => header.Equals("OpenAI-Beta", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void RealtimeSessionUpdatePayload_BatchMode_DisablesTurnDetection()
    {
        // Batch (TranscribeWavAsync) sends an explicit input_audio_buffer.commit
        // at end. turn_detection must be null so the server doesn't auto-commit
        // on internal silences and return early before all audio is processed.
        var json = OpenAiRealtimeStreamingSession.CreateSessionUpdatePayload(
            OpenAiRealtimeStreamingSession.LegacyModelId,
            ["de"], "TypeWhisper, OpenAI", useServerVad: false);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var session = root.GetProperty("session");
        var input = session.GetProperty("audio").GetProperty("input");
        var transcription = input.GetProperty("transcription");

        Assert.Equal("session.update", root.GetProperty("type").GetString());
        Assert.Equal("transcription", session.GetProperty("type").GetString());
        Assert.Equal("audio/pcm", input.GetProperty("format").GetProperty("type").GetString());
        Assert.Equal(24000, input.GetProperty("format").GetProperty("rate").GetInt32());
        Assert.Equal("gpt-realtime-whisper", transcription.GetProperty("model").GetString());
        Assert.Equal("de", transcription.GetProperty("language").GetString());
        // Caller-supplied prompt forwards to the server so realtime gets the
        // same guidance the batch whisper path uses — the HTTP transcription
        // API and dictation pipeline both merge prompt + dictionary terms
        // before calling TranscribeAsync.
        Assert.Equal("TypeWhisper, OpenAI", transcription.GetProperty("prompt").GetString());
        Assert.Equal(JsonValueKind.Null, input.GetProperty("turn_detection").ValueKind);
    }

    [Fact]
    public void RealtimeSessionUpdatePayload_NullPrompt_OmitsPromptField()
    {
        // When no prompt is supplied (e.g. live-streaming path with
        // prompt: null), the field is omitted entirely rather than sent
        // as null or empty — keeps the session.update minimal.
        var json = OpenAiRealtimeStreamingSession.CreateSessionUpdatePayload(
            OpenAiRealtimeStreamingSession.LegacyModelId, ["en"], prompt: null, useServerVad: true);

        using var doc = JsonDocument.Parse(json);
        var transcription = doc.RootElement
            .GetProperty("session")
            .GetProperty("audio")
            .GetProperty("input")
            .GetProperty("transcription");

        Assert.False(transcription.TryGetProperty("prompt", out _));
    }

    [Fact]
    public void RealtimeSessionUpdatePayload_StreamingMode_EnablesServerVad()
    {
        // Live-streaming relies on server VAD to auto-commit per utterance —
        // without it the server buffers audio until our FinalizeAsync sends
        // commit, which happens only when the user stops dictating, so the
        // live coordinator would receive zero partials/finals during a
        // multi-second dictation.
        var json = OpenAiRealtimeStreamingSession.CreateSessionUpdatePayload(
            OpenAiRealtimeStreamingSession.LegacyModelId, ["en"], prompt: null, useServerVad: true);

        using var doc = JsonDocument.Parse(json);
        var input = doc.RootElement.GetProperty("session").GetProperty("audio").GetProperty("input");
        var turnDetection = input.GetProperty("turn_detection");

        Assert.Equal(JsonValueKind.Object, turnDetection.ValueKind);
        Assert.Equal("server_vad", turnDetection.GetProperty("type").GetString());
    }

    [Fact]
    public void RealtimeAudioPayload_Resamples16kPcmTo24kPcm()
    {
        var oneSecond16KPcm = new byte[16_000 * sizeof(short)];

        var payload = OpenAiRealtimeStreamingSession.CreateAudioAppendPayload(oneSecond16KPcm);

        using var doc = JsonDocument.Parse(payload);
        var bytes = Convert.FromBase64String(doc.RootElement.GetProperty("audio").GetString()!);
        Assert.Equal("input_audio_buffer.append", doc.RootElement.GetProperty("type").GetString());
        Assert.Equal(24_000 * sizeof(short), bytes.Length);
    }

    [Fact]
    public void RealtimeTranscriptCollector_PublishesDeltaAndCompletedText()
    {
        var collector = new OpenAiRealtimeTranscriptCollector();

        var delta = collector.ApplyEvent(
            """{"type":"conversation.item.input_audio_transcription.delta","item_id":"item_1","delta":"Hello"}""",
            out var deltaEvent);
        var completed = collector.ApplyEvent(
            """{"type":"conversation.item.input_audio_transcription.completed","item_id":"item_1","transcript":"Hello world"}""",
            out var completedEvent);

        Assert.True(delta);
        Assert.Equal(new StreamingTranscriptEvent("Hello", false), deltaEvent);
        Assert.True(completed);
        Assert.Equal(new StreamingTranscriptEvent("Hello world", true), completedEvent);
        Assert.Equal("Hello world", collector.CurrentText);
    }

    [Fact]
    public void RealtimeTranscriptCollector_MultipleCompletedItems_EmitsPerSegmentFinals()
    {
        // The fork's StreamingTranscriptionCoordinator appends each IsFinal
        // event's text to _finalSegments separated by newlines. If this
        // collector emitted cumulative CurrentText on each completed item,
        // two segments "hello" then "world" would become "hello\nhello world"
        // in the host's final transcript. Per-segment emission keeps the
        // host's final output as "hello\nworld" while CurrentText still
        // exposes the cumulative "hello world" for TranscribeWavAsync.
        var collector = new OpenAiRealtimeTranscriptCollector();

        collector.ApplyEvent(
            """{"type":"conversation.item.input_audio_transcription.completed","item_id":"item_1","transcript":"hello"}""",
            out var firstFinal);
        collector.ApplyEvent(
            """{"type":"conversation.item.input_audio_transcription.completed","item_id":"item_2","transcript":"world"}""",
            out var secondFinal);

        Assert.Equal(new StreamingTranscriptEvent("hello", true), firstFinal);
        Assert.Equal(new StreamingTranscriptEvent("world", true), secondFinal);
        // CurrentText stays cumulative so batch TranscribeWavAsync returns
        // the joined transcript.
        Assert.Equal("hello world", collector.CurrentText);
    }

    [Fact]
    public void RealtimeTranscriptCollector_PartialDelta_IsPerItemNotCumulative()
    {
        // After one completed item, an interim delta on the NEXT item must
        // emit only that item's running text — not the prior completed item
        // concatenated with the new delta. Otherwise, the orchestrator's
        // StreamingTranscriptState would treat the next utterance as an
        // extension of the prior finalized one and corrupt the live UI.
        var collector = new OpenAiRealtimeTranscriptCollector();

        collector.ApplyEvent(
            """{"type":"conversation.item.input_audio_transcription.completed","item_id":"item_1","transcript":"hello"}""",
            out _);
        collector.ApplyEvent(
            """{"type":"conversation.item.input_audio_transcription.delta","item_id":"item_2","delta":"wo"}""",
            out var partial);
        collector.ApplyEvent(
            """{"type":"conversation.item.input_audio_transcription.delta","item_id":"item_2","delta":"rld"}""",
            out var partial2);

        Assert.Equal(new StreamingTranscriptEvent("wo", false), partial);
        Assert.Equal(new StreamingTranscriptEvent("world", false), partial2);
    }

    [Fact]
    public void RealtimeExtractPcm16Data_HandlesOddSizedChunkBeforeData()
    {
        // RIFF spec: odd-sized chunks are followed by a 1-byte pad so the
        // next chunk header lands on a word boundary. The verbatim upstream
        // ExtractPcm16Data didn't account for this, so a WAV with an odd
        // 'INFO'/'bext'/etc. chunk before 'data' would miss the data chunk
        // and fall back to wavAudio[44..] — sending header/metadata bytes
        // as PCM to the realtime endpoint.
        //
        // Construct a minimal RIFF: header (12) + fmt (8+16) + LIST chunk
        // with odd size 3 + pad (1) + data chunk with 4 PCM bytes.
        var fmtData = new byte[]
        {
            1, 0,      // format = PCM
            1, 0,      // channels = 1
            0x80, 0x3e, 0, 0,  // sample rate 16000
            0, 0x7d, 0, 0,     // byte rate
            2, 0,      // block align
            16, 0, // bits per sample
        };
        var listData = "INFO"u8.ToArray();  // 4 bytes ("INFO")
        var oddListPayload = new byte[] { 1, 2, 3 };  // odd size triggers pad
        var pcmPayload = new byte[] { 0x11, 0x22, 0x33, 0x44 };

        var wav = new List<byte>();
        wav.AddRange("RIFF"u8.ToArray());
        wav.AddRange(BitConverter.GetBytes(0));   // placeholder file size
        wav.AddRange("WAVE"u8.ToArray());
        wav.AddRange("fmt "u8.ToArray());
        wav.AddRange(BitConverter.GetBytes(fmtData.Length));
        wav.AddRange(fmtData);
        wav.AddRange("LIST"u8.ToArray());
        wav.AddRange(BitConverter.GetBytes(listData.Length + oddListPayload.Length));
        wav.AddRange(listData);
        wav.AddRange(oddListPayload);
        wav.Add(0x00);  // RIFF pad byte for odd chunk size
        wav.AddRange("data"u8.ToArray());
        wav.AddRange(BitConverter.GetBytes(pcmPayload.Length));
        wav.AddRange(pcmPayload);

        var pcm = OpenAiRealtimeStreamingSession.ExtractPcm16Data(wav.ToArray());

        Assert.Equal(pcmPayload, pcm);
    }

    [Fact]
    public void RealtimeExtractPcm16Data_NegativeChunkSize_DoesNotSpin()
    {
        // Malformed RIFF with a negative chunkSize would, without
        // bounds validation, drive the offset-advance loop to either
        // stand still or go backwards — hanging transcription. Verify
        // the parser breaks out and falls through to the header-skip
        // fallback in bounded time.
        var wav = new List<byte>();
        wav.AddRange("RIFF"u8.ToArray());
        wav.AddRange(BitConverter.GetBytes(0));
        wav.AddRange("WAVE"u8.ToArray());
        // First chunk header with chunkSize = -8 (the value that would
        // pin offset at the same byte under the previous formula).
        wav.AddRange("LIST"u8.ToArray());
        wav.AddRange(BitConverter.GetBytes(-8));
        // Padding so the file is > 44 bytes (the early-return guard).
        wav.AddRange(new byte[40]);

        var pcm = OpenAiRealtimeStreamingSession.ExtractPcm16Data(wav.ToArray());

        // Header-skip fallback returns wavAudio[44..]; the test passes
        // by virtue of completing instead of spinning.
        Assert.NotNull(pcm);
    }

    [Fact]
    public void RealtimeExtractPcm16Data_OversizedChunkSize_DoesNotThrow()
    {
        // chunkSize = int.MaxValue overflows `dataStart + chunkSize`
        // to a large negative, sneaking past the `<=` bounds check
        // and crashing wavAudio[dataStart..(dataStart + chunkSize)]
        // with ArgumentOutOfRangeException. Fixed by clamping against
        // the buffer remainder before indexing.
        var wav = new List<byte>();
        wav.AddRange("RIFF"u8.ToArray());
        wav.AddRange(BitConverter.GetBytes(0));
        wav.AddRange("WAVE"u8.ToArray());
        wav.AddRange("data"u8.ToArray());
        wav.AddRange(BitConverter.GetBytes(int.MaxValue));
        wav.AddRange(new byte[40]);

        var pcm = OpenAiRealtimeStreamingSession.ExtractPcm16Data(wav.ToArray());

        // Header-skip fallback is fine; the contract is "doesn't throw".
        Assert.NotNull(pcm);
    }

    [Fact]
    public void RealtimeTranscriptCollector_EmptyCompletion_MarksHasCompletedTranscript()
    {
        // Silent audio: OpenAI emits a completed event with an empty
        // transcript. The collector must still record the completion so
        // TranscribeWavAsync's WaitForCompletedTranscriptAsync poll
        // observes HasCompletedTranscript and returns immediately —
        // otherwise batch transcription of silence hangs for the full
        // 10s timeout and then throws.
        var collector = new OpenAiRealtimeTranscriptCollector();

        var applied = collector.ApplyEvent(
            """{"type":"conversation.item.input_audio_transcription.completed","item_id":"item_1","transcript":""}""",
            out var evt);

        Assert.False(applied);
        Assert.Null(evt);
        Assert.True(collector.HasCompletedTranscript);
        Assert.Equal("", collector.CurrentText);
    }

    [Fact]
    public void RealtimeTranscriptCollector_ErrorEvent_CapturesErrorMessage()
    {
        // Provider error events set Error and return false — the receiveing
        // loop promotes Error to a captured fault that SendAudioAsync /
        // FinalizeAsync then throw, triggering batch fallback in the
        // orchestrator. Without this contract a server-side error after a
        // good final segment would silently ship a truncated transcript.
        var collector = new OpenAiRealtimeTranscriptCollector();

        var applied = collector.ApplyEvent(
            """{"type":"error","error":{"message":"invalid_audio_format"}}""",
            out var evt);

        Assert.False(applied);
        Assert.Null(evt);
        Assert.Equal("invalid_audio_format", collector.Error);
    }

    [Fact]
    public async Task RealtimeFinalize_AppendAfterEarlierCompletedItem_CommitsAndWaitsForTailItem()
    {
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var socket = new FakeRealtimeWebSocket();
        await using var session =
            await OpenAiRealtimeStreamingSession.CreateConnectedSessionForTests(socket);

        await session.SendAudioAsync(new byte[] { 1, 0, 2, 0 }, timeoutCts.Token);

        // Synchronize through a later transcript delta: receive ordering
        // guarantees committed-A was applied before this callback fires.
        var firstDelta = WaitForTranscriptAsync(
            session,
            new StreamingTranscriptEvent("a", false),
            timeoutCts.Token);
        socket.QueueTextMessage(
            """{"type":"input_audio_buffer.committed","item_id":"item_a"}""");
        socket.QueueTextMessage(
            """{"type":"conversation.item.input_audio_transcription.delta","item_id":"item_a","delta":"a"}""");
        await firstDelta;

        await session.SendAudioAsync(new byte[] { 3, 0, 4, 0 }, timeoutCts.Token);

        var firstCompleted = WaitForTranscriptAsync(
            session,
            new StreamingTranscriptEvent("utterance A", true),
            timeoutCts.Token);
        socket.QueueTextMessage(
            """{"type":"conversation.item.input_audio_transcription.completed","item_id":"item_a","transcript":"utterance A"}""");
        await firstCompleted;

        var finalizeTask = session.FinalizeAsync(timeoutCts.Token);
        await socket.WaitForSentMessageTypeAsync(
            "input_audio_buffer.commit",
            timeoutCts.Token);

        Assert.False(finalizeTask.IsCompleted);
        Assert.Equal(1, socket.CountSentMessages("input_audio_buffer.commit"));

        // The explicit commit must bind finalize to item B. A committed
        // acknowledgement alone is not enough; its transcription result
        // is the terminal event finalize is waiting for.
        var secondDelta = WaitForTranscriptAsync(
            session,
            new StreamingTranscriptEvent("b", false),
            timeoutCts.Token);
        socket.QueueTextMessage(
            """{"type":"input_audio_buffer.committed","item_id":"item_b"}""");
        socket.QueueTextMessage(
            """{"type":"conversation.item.input_audio_transcription.delta","item_id":"item_b","delta":"b"}""");
        await secondDelta;

        Assert.False(finalizeTask.IsCompleted);

        socket.QueueTextMessage(
            """{"type":"conversation.item.input_audio_transcription.completed","item_id":"item_b","transcript":"utterance B"}""");
        await finalizeTask;
    }

    [Fact]
    public async Task RealtimeFinalize_AllAudioAlreadyServerCommitted_SendsNoCommitAndWaitsForTranscription()
    {
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var socket = new FakeRealtimeWebSocket();
        await using var session =
            await OpenAiRealtimeStreamingSession.CreateConnectedSessionForTests(socket);

        await session.SendAudioAsync(new byte[] { 1, 0, 2, 0 }, timeoutCts.Token);

        var delta = WaitForTranscriptAsync(
            session,
            new StreamingTranscriptEvent("ready", false),
            timeoutCts.Token);
        socket.QueueTextMessage(
            """{"type":"input_audio_buffer.committed","item_id":"item_a"}""");
        socket.QueueTextMessage(
            """{"type":"conversation.item.input_audio_transcription.delta","item_id":"item_a","delta":"ready"}""");
        await delta;

        var finalizeTask = session.FinalizeAsync(timeoutCts.Token);

        Assert.Equal(0, socket.CountSentMessages("input_audio_buffer.commit"));
        Assert.False(finalizeTask.IsCompleted);

        socket.QueueTextMessage(
            """{"type":"conversation.item.input_audio_transcription.completed","item_id":"item_a","transcript":"ready"}""");
        await finalizeTask;

        Assert.Equal(0, socket.CountSentMessages("input_audio_buffer.commit"));
    }

    [Fact]
    public async Task RealtimeFinalize_ManualCommitMode_SendsOneCommitAndWaitsForTranscription()
    {
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var socket = new FakeRealtimeWebSocket();
        await using var session =
            await OpenAiRealtimeStreamingSession.CreateConnectedSessionForTests(socket);

        // No server-VAD commit arrives in manual mode. Finalize retains the
        // existing batch behavior of sending exactly one explicit commit.
        await session.SendAudioAsync(new byte[] { 1, 0, 2, 0 }, timeoutCts.Token);

        var finalizeTask = session.FinalizeAsync(timeoutCts.Token);
        await socket.WaitForSentMessageTypeAsync(
            "input_audio_buffer.commit",
            timeoutCts.Token);

        Assert.Equal(1, socket.CountSentMessages("input_audio_buffer.commit"));
        Assert.False(finalizeTask.IsCompleted);

        var delta = WaitForTranscriptAsync(
            session,
            new StreamingTranscriptEvent("batch", false),
            timeoutCts.Token);
        socket.QueueTextMessage(
            """{"type":"input_audio_buffer.committed","item_id":"item_batch"}""");
        socket.QueueTextMessage(
            """{"type":"conversation.item.input_audio_transcription.delta","item_id":"item_batch","delta":"batch"}""");
        await delta;

        Assert.False(finalizeTask.IsCompleted);

        socket.QueueTextMessage(
            """{"type":"conversation.item.input_audio_transcription.completed","item_id":"item_batch","transcript":"batch"}""");
        await finalizeTask;

        Assert.Equal(1, socket.CountSentMessages("input_audio_buffer.commit"));
    }

    [Fact]
    public async Task RealtimeFinalize_CancellationWhileWaitingForCommitAcknowledgement_Throws()
    {
        using var testTimeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var finalizeCts = new CancellationTokenSource();
        var socket = new FakeRealtimeWebSocket();
        await using var session =
            await OpenAiRealtimeStreamingSession.CreateConnectedSessionForTests(socket);

        await session.SendAudioAsync(new byte[] { 1, 0, 2, 0 }, testTimeoutCts.Token);

        var finalizeTask = session.FinalizeAsync(finalizeCts.Token);
        await socket.WaitForSentMessageTypeAsync(
            "input_audio_buffer.commit",
            testTimeoutCts.Token);
        Assert.False(finalizeTask.IsCompleted);

        // ReSharper disable once MethodHasAsyncOverload -- synchronous Cancel must trip the token before the assertion; CancelAsync would defer it.
        finalizeCts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await finalizeTask);
    }

    [Fact]
    public async Task SupportsStreaming_RequiresRealtimeModelAndApiKeyMode()
    {
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "sk-test" } };
        var sut = new OpenAiPlugin();
        await sut.ActivateAsync(host);

        Assert.Equal("gpt-transcribe", sut.SelectedModelId);
        Assert.False(sut.SupportsStreaming);

        sut.SelectModel("gpt-realtime-whisper");
        Assert.True(sut.SupportsStreaming);

        // ChatGPT-OAuth mode can't authenticate the realtime endpoint —
        // streaming must report unavailable even with the realtime model
        // picked, so the orchestrator falls through to polling rather
        // than surfacing a 401 at connect time.
        await sut.SetSettingValueAsync("authMode", "chatgpt");
        Assert.False(sut.SupportsStreaming);
    }

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    [InlineData("es")]
    [InlineData("ru")]
    public async Task StartStreamingAsync_ThrowsWhenModelOrAuthModeIsWrong(string language)
    {
        var localization = new PluginLocalization(
            Path.GetFullPath(
                Path.Join("..", "..", "..", "..", "..", "plugins", "TypeWhisper.Plugin.OpenAi"),
                AppContext.BaseDirectory), language);
        var host = new TestPluginHostServices
        {
            Secrets = { ["api-key"] = "sk-test" },
            Localization = localization,
        };
        using var sut = new OpenAiPlugin();
        await sut.ActivateAsync(host);

        var modelEx = await Assert.ThrowsAsync<NotSupportedException>(
            () => sut.StartStreamingAsync("en", CancellationToken.None));
        Assert.Equal(localization.GetString("Settings.StreamingRequiresRealtimeModel"), modelEx.Message);
        Assert.NotEqual("Settings.StreamingRequiresRealtimeModel", modelEx.Message);

        // ChatGPT-OAuth mode → InvalidOperationException with the API-key
        // requirement, even if the realtime model is selected.
        sut.SelectModel("gpt-realtime-whisper");
        await sut.SetSettingValueAsync("authMode", "chatgpt");
        var authEx = await Assert.ThrowsAsync<InvalidOperationException>(
            () => sut.StartStreamingAsync("en", CancellationToken.None));
        Assert.Equal(localization.GetString("Settings.StreamingRequiresApiKeyMode"), authEx.Message);
        Assert.NotEqual("Settings.StreamingRequiresApiKeyMode", authEx.Message);
    }

    private static async Task WaitForTranscriptAsync(
        OpenAiRealtimeStreamingSession session,
        StreamingTranscriptEvent expected,
        CancellationToken ct)
    {
        var received = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        session.TranscriptReceived += OnTranscript;
        try
        {
            await received.Task.WaitAsync(ct);
        }
        finally
        {
            session.TranscriptReceived -= OnTranscript;
        }

        return;

        void OnTranscript(StreamingTranscriptEvent transcriptEvent)
        {
            if (transcriptEvent == expected)
                received.TrySetResult(true);
        }
    }

    private static JsonElement LoadManifest()
    {
        var basePath = Path.GetFullPath(AppContext.BaseDirectory);
        var relativeManifestPath = Path.Join(
            "..", "..", "..", "..", "..",
            "plugins", "TypeWhisper.Plugin.OpenAi", "manifest.json");
        var manifestPath = Path.GetFullPath(relativeManifestPath, basePath);
        using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
        return doc.RootElement.Clone();
    }

    private static Dictionary<string, string> ParseQuery(Uri uri)
    {
        var query = uri.Query.TrimStart('?');
        return query.Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Split('=', 2))
            .ToDictionary(
                pair => Uri.UnescapeDataString(pair[0]),
                pair => pair.Length > 1 ? Uri.UnescapeDataString(pair[1].Replace("+", " ")) : "");
    }

    [Fact]
    public async Task ProcessStreamingAsync_ChatCompletionsModel_StreamsDeltas()
    {
        HttpRequestMessage? capturedRequest = null;
        string? capturedBody = null;
        var sse = string.Join("\n",
            "data: {\"choices\":[{\"delta\":{\"role\":\"assistant\"}}]}",
            "",
            "data: {\"choices\":[{\"delta\":{\"content\":\"Hello\"}}]}",
            "",
            "data: {\"choices\":[{\"delta\":{\"content\":\" world\"}}]}",
            "",
            "data: [DONE]",
            "",
            "");
        var handler = new CapturingHandler((request, body) =>
        {
            capturedRequest = request;
            capturedBody = body;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
            });
        });

        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "sk-test" } };
        using var httpClient = new HttpClient(handler);
        var sut = new OpenAiPlugin(httpClient);
        await sut.ActivateAsync(host);

        var chunks = new List<string>();
        await foreach (var chunk in sut.ProcessStreamingAsync("sys", "user", "gpt-4o", CancellationToken.None))
            chunks.Add(chunk);

        Assert.Equal(["Hello", " world"], chunks);
        Assert.Equal("https://api.openai.com/v1/chat/completions", capturedRequest?.RequestUri?.ToString());
        using var doc = JsonDocument.Parse(capturedBody!);
        Assert.True(doc.RootElement.GetProperty("stream").GetBoolean());
    }

    [Theory]
    [InlineData("gpt-4o", true, true)]
    [InlineData("gpt-4o", false, false)]
    [InlineData("gpt-5.5", true, false)]
    [InlineData("", true, false)] // The default model uses the Responses API.
    public async Task StreamsResponse_OnlyForChatCompletionsWithStreamingOn(
        string model, bool streamResponses, bool expected)
    {
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "sk-test" } };
        host.SetSetting("streamResponses", streamResponses);
        using var httpClient = new HttpClient(new CapturingHandler((_, _) => Task.FromResult(JsonResponse("{}"))));
        var sut = new OpenAiPlugin(httpClient);
        await sut.ActivateAsync(host);

        Assert.Equal(expected, sut.StreamsResponse(model));
    }

    [Fact]
    public async Task ProcessStreamingAsync_ToggleOff_YieldsSingleBulkChunk()
    {
        var handler = new CapturingHandler((_, _) => Task.FromResult(JsonResponse(
            """{"choices":[{"message":{"content":"bulk result"}}]}""")));

        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "sk-test" } };
        host.SetSetting("streamResponses", false);
        using var httpClient = new HttpClient(handler);
        var sut = new OpenAiPlugin(httpClient);
        await sut.ActivateAsync(host);

        var chunks = new List<string>();
        await foreach (var chunk in sut.ProcessStreamingAsync("sys", "user", "gpt-4o", CancellationToken.None))
            chunks.Add(chunk);

        Assert.Single(chunks);
        Assert.Equal("bulk result", chunks[0]);
    }

    // Token endpoint used by both the authorization-code exchange and refresh.
    private const string ChatGptTokenEndpoint = "https://auth.openai.com/api/accounts/oauth/token";

    // The catalog and the prompt requests both go to the public API resource.
    private const string ChatGptModelsEndpoint = "https://api.openai.com/v1/models";
    private const string ChatGptResponsesEndpoint = "https://api.openai.com/v1/responses";

    // The scope that grants ChatGPT plan usage. ValidOAuthCredentialsAsync
    // rejects every ChatGPT request whose stored scopes lack this exact token.
    private const string ChatGptPlanPermissionScope = "chatgpt.tokens.use.direct";
    private const string ChatGptGrantedScopes =
        "openid profile email offline_access resource.invoke " + ChatGptPlanPermissionScope;

    // An app registration issued by the plan sign-in flow. Credentials without
    // one come from the older private Codex registration and are discarded.
    private const string ChatGptIssuedClientId = "app_issued_registration";

    /// <summary>
    ///     Marks the stored ChatGPT login as one made through the current plan
    ///     sign-in: an issued app registration plus the plan-permission scope.
    /// </summary>
    private static void SetChatGptPlanRegistration(TestPluginHostServices host)
    {
        host.SetSetting("oauthClientId", ChatGptIssuedClientId);
        host.SetSetting("oauthGrantedScopes", ChatGptGrantedScopes);
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

    private static string CreateJwt(string payload)
    {
        var encodedPayload = Convert.ToBase64String(Encoding.UTF8.GetBytes(payload))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
        return $"e30.{encodedPayload}.signature";
    }

    private sealed class CapturingHandler(
        Func<HttpRequestMessage, string?, CancellationToken, Task<HttpResponseMessage>> responder)
        : HttpMessageHandler
    {
        public CapturingHandler(
            Func<HttpRequestMessage, string?, Task<HttpResponseMessage>> responder)
            : this((request, body, _) => responder(request, body))
        {
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            return await responder(request, body, cancellationToken);
        }
    }

    private sealed class FakeRealtimeWebSocket : WebSocket
    {
        private readonly Channel<byte[]> _incoming = Channel.CreateUnbounded<byte[]>();
        private readonly List<string> _sentMessages = [];
        private readonly SemaphoreSlim _sentSignal = new(0);
        private readonly Lock _sentLock = new();
        private int _state = (int)WebSocketState.Open;
        private WebSocketCloseStatus? _closeStatus;
        private string? _closeStatusDescription;

        // ReSharper disable once ConvertToAutoPropertyWithPrivateSetter -- WebSocket declares these get-only, so an override cannot add a private setter.
        public override WebSocketCloseStatus? CloseStatus => _closeStatus;
        // ReSharper disable once ConvertToAutoPropertyWithPrivateSetter -- WebSocket declares these get-only, so an override cannot add a private setter.
        public override string? CloseStatusDescription => _closeStatusDescription;
        public override WebSocketState State => (WebSocketState)Volatile.Read(ref _state);
        public override string? SubProtocol => null;

        public void QueueTextMessage(string json)
        {
            if (!_incoming.Writer.TryWrite(Encoding.UTF8.GetBytes(json)))
                throw new InvalidOperationException("The fake WebSocket receive queue is closed.");
        }

        public int CountSentMessages(string messageType)
        {
            lock (_sentLock)
            {
                return _sentMessages.Count(message => GetMessageType(message) == messageType);
            }
        }

        public async Task WaitForSentMessageTypeAsync(
            string messageType,
            CancellationToken ct)
        {
            while (true)
            {
                lock (_sentLock)
                {
                    if (_sentMessages.Any(message => GetMessageType(message) == messageType))
                        return;
                }

                await _sentSignal.WaitAsync(ct);
            }
        }

        public override void Abort()
        {
            Interlocked.Exchange(ref _state, (int)WebSocketState.Aborted);
            _incoming.Writer.TryComplete();
        }

        public override Task CloseAsync(
            WebSocketCloseStatus closeStatus,
            string? statusDescription,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _closeStatus = closeStatus;
            _closeStatusDescription = statusDescription;
            Interlocked.Exchange(ref _state, (int)WebSocketState.Closed);
            _incoming.Writer.TryComplete();
            return Task.CompletedTask;
        }

        public override Task CloseOutputAsync(
            WebSocketCloseStatus closeStatus,
            string? statusDescription,
            CancellationToken cancellationToken) =>
            CloseAsync(closeStatus, statusDescription, cancellationToken);

        public override void Dispose()
        {
            Interlocked.Exchange(ref _state, (int)WebSocketState.Closed);
            _incoming.Writer.TryComplete();
            _sentSignal.Dispose();
        }

        public override async Task<WebSocketReceiveResult> ReceiveAsync(
            ArraySegment<byte> buffer,
            CancellationToken cancellationToken)
        {
            var message = await _incoming.Reader.ReadAsync(cancellationToken);
            if (message.Length > buffer.Count)
                throw new InvalidOperationException("The fake WebSocket receive buffer is too small.");

            message.CopyTo(buffer.Array!.AsSpan(buffer.Offset, buffer.Count));
            return new WebSocketReceiveResult(
                message.Length,
                WebSocketMessageType.Text,
                endOfMessage: true);
        }

        public override Task SendAsync(
            ArraySegment<byte> buffer,
            WebSocketMessageType messageType,
            bool endOfMessage,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (messageType != WebSocketMessageType.Text || !endOfMessage)
                throw new InvalidOperationException("The fake WebSocket only accepts complete text messages.");

            var message = Encoding.UTF8.GetString(
                buffer.Array!,
                buffer.Offset,
                buffer.Count);
            lock (_sentLock)
            {
                _sentMessages.Add(message);
            }

            _sentSignal.Release();
            return Task.CompletedTask;
        }

        private static string? GetMessageType(string json)
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.GetProperty("type").GetString();
        }
    }

    private sealed class TestPluginHostServices : IPluginHostServices
    {
        private static readonly JsonSerializerOptions s_jsonOptions = new()
        {
            PropertyNameCaseInsensitive = true,
        };

        private readonly Dictionary<string, JsonElement> _settings = [];
        public Dictionary<string, string?> Secrets { get; } = [];
        public int NotifyCapabilitiesChangedCount { get; private set; }

        public Task StoreSecretAsync(string key, string value)
        {
            Secrets[key] = value;
            return Task.CompletedTask;
        }

        public Task<string?> LoadSecretAsync(string key) =>
            Task.FromResult(Secrets.GetValueOrDefault(key));

        public Task DeleteSecretAsync(string key)
        {
            Secrets.Remove(key);
            return Task.CompletedTask;
        }

        public T? GetSetting<T>(string key) =>
            _settings.TryGetValue(key, out var value)
                ? value.Deserialize<T>(s_jsonOptions)
                : default;

        public List<string> SettingWrites { get; } = [];
        public void SetSetting<T>(string key, T value)
        {
            SettingWrites.Add(key);
            _settings[key] = JsonSerializer.SerializeToElement(value, s_jsonOptions);
        }

        public string PluginDataDirectory => Path.GetTempPath();
        public IPluginPcmPlaybackService PcmPlayback { get; init; } =
            UnavailablePluginPcmPlaybackService.Instance;

        // Unset by default so a test that unexpectedly reaches browser sign-in
        // fails the same way an old host would, instead of launching anything.
        public IPluginProcessSupervisor Processes
        {
            get => field
                ?? throw new NotSupportedException("This plugin host does not provide process supervision.");
            init;
        }
        public string? ActiveAppProcessName => null;
        public string? ActiveAppName => null;
        public IPluginEventBus EventBus { get; } = new TestPluginEventBus();
        public IReadOnlyList<string> AvailableProfileNames => [];
        public void Log(PluginLogLevel level, string message) { }
        public void NotifyCapabilitiesChanged() => NotifyCapabilitiesChangedCount++;
        public IPluginLocalization Localization { get; init; } = new TestPluginLocalization();
    }

    // Resolve from the plugin's real en.json (source tree) so validation
    // messages come back in English with format args applied — mirroring the
    // host's PluginLocalization in production, instead of echoing raw keys.
    private sealed class TestPluginLocalization : IPluginLocalization
    {
        private static readonly PluginLocalization s_en = new(
            Path.GetFullPath(
                Path.Join("..", "..", "..", "..", "..", "plugins", "TypeWhisper.Plugin.OpenAi"),
                AppContext.BaseDirectory),
            "en");

        public string CurrentLanguage => s_en.CurrentLanguage;
        public IReadOnlyList<string> AvailableLanguages => s_en.AvailableLanguages;
        public string GetString(string key) => s_en.GetString(key);
        public string GetString(string key, params object[] args) => s_en.GetString(key, args);
    }

    private sealed class TestPluginEventBus : IPluginEventBus
    {
        public void Publish<T>(T pluginEvent) where T : PluginEvent { }

        public IDisposable Subscribe<T>(Func<T, Task> handler) where T : PluginEvent =>
            new NoOpDisposable();
    }

    private sealed class NoOpDisposable : IDisposable
    {
        public void Dispose() { }
    }

    [Fact]
    public async Task RefreshAvailableLlmModels_SortsCatalogByPriorityThenSlug()
    {
        var handler = new CapturingHandler((_, _) => Task.FromResult(JsonResponse("""
        {
          "models": [
            { "slug": "model-c", "visibility": "list", "priority": 3 },
            { "slug": "model-a", "visibility": "list", "priority": 1 },
            { "slug": "model-b", "visibility": "list", "priority": 2 },
            { "slug": "model-z", "visibility": "list" },
            { "slug": "model-x", "visibility": "list" }
          ]
        }
        """)));

        using var httpClient = new HttpClient(handler);
        var host = new TestPluginHostServices();
        host.SetSetting("authMode", "chatgpt");
        SetChatGptPlanRegistration(host);
        host.Secrets["oauth-access-token"] = "valid-token";
        host.SetSetting("oauthExpiresAt", DateTimeOffset.UtcNow.AddHours(1));

        var sut = new OpenAiPlugin(httpClient);
        await sut.ActivateAsync(host);
        await sut.RefreshAvailableLlmModelsAsync(CancellationToken.None);

        Assert.Equal(["model-a", "model-b", "model-c", "model-x", "model-z"],
            sut.SupportedModels.Select(m => m.Id).ToArray());
    }

    [Fact]
    public async Task ValidOAuthCredentialsAsync_ThrowsWhenRefreshRevokesDirectTokenScope()
    {
        var handler = new CapturingHandler((_, _) => Task.FromResult(JsonResponse("""
        {
          "access_token": "new-token",
          "refresh_token": "new-refresh",
          "expires_in": 3600,
          "scope": "openid profile"
        }
        """)));

        using var httpClient = new HttpClient(handler);
        var host = new TestPluginHostServices();
        host.SetSetting("authMode", "chatgpt");
        SetChatGptPlanRegistration(host);
        host.Secrets["oauth-access-token"] = "expired-token";
        host.Secrets["oauth-refresh-token"] = "old-refresh";
        host.SetSetting("oauthExpiresAt", DateTimeOffset.UtcNow.AddHours(-1));

        var sut = new OpenAiPlugin(httpClient);
        await sut.ActivateAsync(host);

        var ex = await Assert.ThrowsAsync<PluginRequestException>(() =>
            sut.ProcessAsync("test", "test", "gpt-5.5", CancellationToken.None));
        Assert.Equal(PluginRequestFailureKind.Authentication, ex.FailureKind);
        Assert.True(host.GetSetting<bool>("oauthPlanConsentDeclined"));
    }
}
