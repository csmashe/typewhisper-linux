using System.Net;
using System.Text;
using System.Text.Json;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Services;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.Linux.Services.SpokenCommand;
using TypeWhisper.Plugin.OpenRouter;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Helpers;
using TypeWhisper.PluginSDK.Models;

// The CapturingHandler lambdas assert on the outgoing request (method, URI,
// headers, body) and return a canned response. ReSharper reads xUnit asserts
// as precondition checks and concludes those parameters are only validated,
// never used — but asserting on the request is exactly what these tests
// verify, so the inspection is a false positive here.
// ReSharper disable ParameterOnlyUsedForPreconditionCheck.Local

namespace TypeWhisper.PluginSystem.Tests;

public class OpenRouterPluginTests
{
    private const string CatalogJson = """{"data":[{"id":"fixture/model","name":"Fixture","architecture":{"modality":"text->text"}}]}""";

    [Fact]
    public async Task RefreshCatalog_UpdatesBothAndDoesNotNotifyForUnchangedCatalogs()
    {
        using var client = new HttpClient(new CapturingHandler((_, _) => JsonResponse(CatalogJson)));
        using var sut = new OpenRouterPlugin(client);
        var host = new TestPluginHostServices();
        await sut.ActivateAsync(host);
        await sut.RefreshModelCatalogAsync();
        Assert.Contains(sut.FetchedModels, model => model.Id == "fixture/model");
        Assert.Equal("fixture/model", Assert.Single(sut.FetchedTranscriptionModels).Id);
        var notifications = host.NotifyCapabilitiesChangedCount;
        await sut.RefreshModelCatalogAsync();
        Assert.Equal(notifications, host.NotifyCapabilitiesChangedCount);
    }

    [Fact]
    public async Task RefreshCatalog_BothFailuresPreserveCatalogsAndSelections()
    {
        using var client = new HttpClient(new CapturingHandler((_, _) => new HttpResponseMessage(HttpStatusCode.BadGateway)));
        using var sut = new OpenRouterPlugin(client);
        var host = new TestPluginHostServices();
        await sut.ActivateAsync(host);
        sut.SetFetchedModels([new OpenRouterFetchedModel("saved/model", "Saved", "0", "0")]);
        sut.SelectLlmModel("saved/model");
        sut.SetFetchedTranscriptionModels([new OpenRouterFetchedModel("saved/audio", "Saved audio", "0", "0")]);
        var notifications = host.NotifyCapabilitiesChangedCount;
        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.RefreshModelCatalogAsync());
        Assert.Contains(sut.FetchedModels, model => model.Id == "saved/model");
        Assert.Equal("saved/audio", Assert.Single(sut.FetchedTranscriptionModels).Id);
        Assert.Equal("saved/model", sut.SelectedLlmModelId);
        Assert.Equal("saved/audio", sut.SelectedModelId);
        Assert.True(host.GetSetting<bool>("userSelectedLlmModel"));
        Assert.Equal(notifications, host.NotifyCapabilitiesChangedCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefreshCatalog_DiscardsResponseAfterNewRefreshOrKeyChange(bool changeKey)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var client = new HttpClient(new AsyncCatalogHandler(async () =>
        {
            if (Interlocked.Increment(ref calls) != 1)
            {
                return JsonResponse(CatalogJson);
            }

            started.SetResult();
            await release.Task;
            return JsonResponse(CatalogJson.Replace("fixture/model", "stale/model"));
        }));
        using var sut = new OpenRouterPlugin(client);
        await sut.ActivateAsync(new TestPluginHostServices());
        var oldRefresh = sut.RefreshModelCatalogAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (changeKey)
            await sut.SetApiKeyAsync("new-key");
        else
            await sut.RefreshModelCatalogAsync();
        release.SetResult();
        await oldRefresh;
        Assert.DoesNotContain(sut.FetchedModels, model => model.Id == "stale/model");
    }

    [Fact]
    public async Task RefreshCatalog_DeadlinePreventsLateMutationEvenWhenHandlerIgnoresCancellation()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = new HttpClient(new AsyncCatalogHandler(async () =>
        {
            await release.Task;
            return JsonResponse(CatalogJson);
        }));
        using var sut = new OpenRouterPlugin(client, TimeSpan.FromMilliseconds(50));
        var host = new TestPluginHostServices();
        await sut.ActivateAsync(host);
        await Assert.ThrowsAsync<TimeoutException>(() => sut.RefreshModelCatalogAsync());
        release.SetResult();
        await Task.Delay(100);
        Assert.Empty(sut.FetchedModels);
        Assert.Empty(sut.FetchedTranscriptionModels);
        Assert.Equal(0, host.NotifyCapabilitiesChangedCount);
    }

    private sealed class AsyncCatalogHandler(Func<Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => respond();
    }

    [Fact]
    public Task RequestFailures_AreClassified() =>
        ProviderFailureAssertions.VerifyAsync<OpenRouterPlugin>();


    [Fact]
    public void PluginVersion_MatchesManifestVersion()
    {
        var manifest = LoadManifest();
        var sut = new OpenRouterPlugin();

        Assert.Equal(manifest.GetProperty("version").GetString(), sut.PluginVersion);
    }

    [Fact]
    public void Manifest_AdvertisesOpenRouterIdentity()
    {
        var manifest = LoadManifest();

        Assert.Equal("com.typewhisper.openrouter", manifest.GetProperty("id").GetString());
        Assert.Equal("OpenRouter", manifest.GetProperty("name").GetString());
        Assert.Equal(["transcription", "llm"], manifest.GetProperty("categories").EnumerateArray().Select(e => e.GetString()!).ToArray());
        Assert.Equal(
            "TypeWhisper.Plugin.OpenRouter.dll",
            manifest.GetProperty("assemblyName").GetString());
        Assert.Equal(
            "TypeWhisper.Plugin.OpenRouter.OpenRouterPlugin",
            manifest.GetProperty("pluginClass").GetString());
    }

    [Fact]
    public async Task ActivateAsync_ExposesOpenRouterAsTranscriptionEngineWithDefaultModel()
    {
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "openrouter-key" } };

        var sut = new OpenRouterPlugin();
        await sut.ActivateAsync(host);

        Assert.IsType<ITranscriptionEnginePlugin>(sut, exactMatch: false);
        Assert.IsType<ILlmProviderPlugin>(sut, exactMatch: false);
        Assert.IsType<IPluginSettingsProvider>(sut, exactMatch: false);
        Assert.Equal("openrouter", sut.ProviderId);
        Assert.Equal("OpenRouter", sut.ProviderDisplayName);
        Assert.True(sut.IsConfigured);
        Assert.False(sut.SupportsTranslation);
        Assert.False(((ITranscriptionEnginePlugin)sut).SupportsStreaming);
        Assert.Equal("openai/whisper-large-v3-turbo", sut.SelectedModelId);
        Assert.Contains(sut.TranscriptionModels, model => model.Id == "openai/gpt-4o-mini-transcribe");
        Assert.Contains(sut.TranscriptionModels, model => model.Id == "openai/whisper-large-v3-turbo");
    }

    [Fact]
    public async Task SupportedLanguages_FollowSelectedModel()
    {
        var host = new TestPluginHostServices();
        using var sut = new OpenRouterPlugin();
        await sut.ActivateAsync(host);

        Assert.Equal(57, sut.SupportedLanguages.Count);
        Assert.Contains("en", sut.SupportedLanguages);
        Assert.Contains("de", sut.SupportedLanguages);
        Assert.DoesNotContain("de-DE", sut.SupportedLanguages);
        sut.SelectModel("openai/whisper-large-v3-turbo");
        Assert.Equal(0, host.NotifyCapabilitiesChangedCount);

        sut.SelectModel("google/chirp-3");
        Assert.Empty(sut.SupportedLanguages);
        Assert.Equal(1, host.NotifyCapabilitiesChangedCount);
        sut.SelectModel("google/chirp-3");
        Assert.Equal(1, host.NotifyCapabilitiesChangedCount);

        sut.SelectModel("openai/whisper-1");
        Assert.Equal(57, sut.SupportedLanguages.Count);
        Assert.Equal(2, host.NotifyCapabilitiesChangedCount);
    }

    [Fact]
    public async Task TranscriptionModels_CarryLanguageCountsForFallbackAndFetchedModels()
    {
        using var sut = new OpenRouterPlugin();
        await sut.ActivateAsync(new TestPluginHostServices());
        var openAiIds = new[]
        {
            "openai/whisper-large-v3-turbo", "openai/whisper-large-v3", "openai/whisper-1",
            "openai/gpt-4o-mini-transcribe", "openai/gpt-4o-transcribe", "openai/gpt-transcribe",
        };
        Assert.All(sut.TranscriptionModels, model =>
            Assert.Equal(openAiIds.Contains(model.Id) ? 57 : 0, model.LanguageCount));

        var ids = openAiIds.Concat(["google/chirp-3", "openai/other", "groq/whisper-large-v3"]);
        sut.SetFetchedTranscriptionModels(ids.Select(id => new OpenRouterFetchedModel(id, id, "0", "0")).ToList());

        Assert.All(sut.TranscriptionModels, model =>
        {
            var expected = openAiIds.Contains(model.Id) ? 57 : 0;
            Assert.Equal(expected, model.LanguageCount);
            sut.SelectModel(model.Id);
            Assert.Equal(expected, sut.SupportedLanguages.Count);
        });

        sut.SetFetchedTranscriptionModels([new OpenRouterFetchedModel("OpenAI/whisper-1", "Case variant", "0", "0")]);
        sut.SelectModel("OpenAI/whisper-1");
        Assert.Equal(0, Assert.Single(sut.TranscriptionModels).LanguageCount);
        Assert.Empty(sut.SupportedLanguages);
    }

    [Fact]
    public async Task ActivateAsync_RestoresFetchedTranscriptionModelsAndKeepsTheSavedSelection()
    {
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "openrouter-key" } };
        host.SetSetting("fetchedTranscriptionModels", new List<OpenRouterFetchedModel>
        {
            new("z/stt", "Zulu STT", "0.000002", "0"),
            new("a/stt", "Alpha STT", "0", "0"),
        });
        host.SetSetting("selectedTranscriptionModel", "missing/stt");

        var sut = new OpenRouterPlugin();
        await sut.ActivateAsync(host);

        Assert.Equal("a/stt", sut.SelectedModelId);
        Assert.Equal(["a/stt", "z/stt"], sut.TranscriptionModels.Select(m => m.Id).ToArray());
        Assert.Equal("missing/stt", host.GetSetting<string>("selectedTranscriptionModel"));
    }

    [Fact]
    public async Task ActivateAsync_UsesOpenRouterFreeAsDefaultWhenSelectionUnset()
    {
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "openrouter-key" } };

        var sut = new OpenRouterPlugin();
        await sut.ActivateAsync(host);

        Assert.Equal("openrouter/free", sut.SelectedLlmModelId);
        Assert.Equal("openrouter/free", sut.SupportedModels[0].Id);
        Assert.Equal("openrouter/free", host.GetSetting<string>("selectedLlmModel"));
    }

    [Fact]
    public async Task ActivateAsync_MigratesLegacyFallbackDefaultToOpenRouterFree()
    {
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "openrouter-key" } };
        host.SetSetting("selectedLlmModel", "openai/gpt-4o");

        var sut = new OpenRouterPlugin();
        await sut.ActivateAsync(host);

        Assert.Equal("openrouter/free", sut.SelectedLlmModelId);
        Assert.Equal("openrouter/free", host.GetSetting<string>("selectedLlmModel"));
    }

    [Fact]
    public async Task ActivateAsync_PreservesExplicitlySelectedLegacyDefaultAcrossRestart()
    {
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "openrouter-key" } };
        var firstRun = new OpenRouterPlugin();
        await firstRun.ActivateAsync(host);
        firstRun.SelectLlmModel("openai/gpt-4o");

        var sut = new OpenRouterPlugin();
        await sut.ActivateAsync(host);

        Assert.Equal("openai/gpt-4o", sut.SelectedLlmModelId);
        Assert.Equal("openai/gpt-4o", host.GetSetting<string>("selectedLlmModel"));
        Assert.True(host.GetSetting<bool?>("userSelectedLlmModel"));
    }

    [Fact]
    public async Task ActivateAsync_MigratesBlankSelectionEvenWhenMarkedAsUserSelected()
    {
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "openrouter-key" } };
        host.SetSetting("selectedLlmModel", " ");
        host.SetSetting("userSelectedLlmModel", true);

        var sut = new OpenRouterPlugin();
        await sut.ActivateAsync(host);

        Assert.Equal("openrouter/free", host.GetSetting<string>("selectedLlmModel"));
        Assert.False(host.GetSetting<bool?>("userSelectedLlmModel"));
    }

    [Fact]
    public async Task ActivateAsync_PreservesUnmarkedSavedSelectionAndBackfillsUserFlag()
    {
        // Fork-specific deviation from upstream `4865959`: upstream's
        // verbatim guard migrated any saved selection that lacked the new
        // userSelectedLlmModel marker, which would silently downgrade a
        // pre-1.1.0 fork user's explicit choice (anthropic/claude-sonnet-4,
        // google/gemini-2.5-flash, meta-llama/llama-4-scout — the entire
        // catalog the pre-1.1.0 plugin offered) to openrouter/free. The
        // fork only migrates null/blank or the explicit legacy openai/
        // gpt-4o default; everything else is preserved and the user-flag
        // is backfilled so the next activate doesn't re-migrate it.
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "openrouter-key" } };
        host.SetSetting("selectedLlmModel", "openrouter/owl-alpha");

        var sut = new OpenRouterPlugin();
        await sut.ActivateAsync(host);

        Assert.Equal("openrouter/owl-alpha", sut.SelectedLlmModelId);
        Assert.Equal("openrouter/owl-alpha", host.GetSetting<string>("selectedLlmModel"));
        Assert.True(host.GetSetting<bool?>("userSelectedLlmModel"));
    }

    [Theory]
    [InlineData("anthropic/claude-sonnet-4")]
    [InlineData("google/gemini-2.5-flash")]
    [InlineData("meta-llama/llama-4-scout")]
    public async Task ActivateAsync_PreservesPreviousForkCatalogSelectionOnUpgrade(string savedSelection)
    {
        // The three models the fork's pre-1.1.0 OpenRouter plugin
        // hard-coded. Any of these can be a real saved selection from an
        // earlier install; they must survive the catalog/migration
        // rewrite untouched.
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "openrouter-key" } };
        host.SetSetting("selectedLlmModel", savedSelection);

        var sut = new OpenRouterPlugin();
        await sut.ActivateAsync(host);

        Assert.Equal(savedSelection, sut.SelectedLlmModelId);
        Assert.Equal(savedSelection, host.GetSetting<string>("selectedLlmModel"));
        Assert.True(host.GetSetting<bool?>("userSelectedLlmModel"));
    }

    [Fact]
    public async Task ActivateAsync_RestoresFetchedModelsAndKeepsTheSavedSelection()
    {
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "openrouter-key" } };
        host.SetSetting("fetchedModels", new List<OpenRouterFetchedModel>
        {
            new("z/model", "Z Model", "0.000002", "0.000003"),
            new("a/model", "A Model", "0", "0"),
        });
        host.SetSetting("selectedLlmModel", "missing/model");

        var sut = new OpenRouterPlugin();
        await sut.ActivateAsync(host);

        Assert.Equal("openrouter/free", sut.SelectedLlmModelId);
        Assert.Equal(
            ["openrouter/free", "a/model", "z/model"],
            sut.SupportedModels.Select(m => m.Id).ToArray());
        Assert.Equal("missing/model", host.GetSetting<string>("selectedLlmModel"));
    }

    [Fact]
    public async Task ActivateAsync_PreservesMarkedUserSelection()
    {
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "openrouter-key" } };
        host.SetSetting("selectedLlmModel", "selected/model");
        host.SetSetting("userSelectedLlmModel", true);

        var sut = new OpenRouterPlugin();
        await sut.ActivateAsync(host);

        Assert.Equal("selected/model", sut.SelectedLlmModelId);
        Assert.Equal("selected/model", host.GetSetting<string>("selectedLlmModel"));
    }

    [Theory]
    [InlineData("text->text", "openai/gpt-4o", true)]
    [InlineData("text+image->text", "anthropic/claude-sonnet-4", true)]
    [InlineData("text->image", "image/model", false)]
    [InlineData("", "openai/gpt-4o", true)]
    [InlineData("", "openai/text-embedding-3-small", false)]
    [InlineData("", "openai/whisper-1", false)]
    [InlineData("", "stability/stable-diffusion-xl", false)]
    public void IsTextLlm_FiltersByModalityAndModelId(string modality, string modelId, bool expected)
    {
        Assert.Equal(expected, OpenRouterPlugin.IsTextLlm(modality, modelId));
    }

    [Fact]
    public async Task ValidateApiKeyAsync_UsesOpenRouterAuthKeyEndpoint()
    {
        var handler = new CapturingHandler((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("https://openrouter.ai/api/v1/auth/key", request.RequestUri?.ToString());
            Assert.Equal("Bearer openrouter-key", request.Headers.Authorization?.ToString());
            return JsonResponse("""{ "data": { "limit_remaining": 12.5 } }""");
        });

        using var httpClient = new HttpClient(handler);
        httpClient.Timeout = TimeSpan.FromSeconds(5);
        var sut = new OpenRouterPlugin(httpClient);

        Assert.True(await sut.ValidateApiKeyAsync("openrouter-key"));
    }

    [Fact]
    public async Task FetchModelsAsync_FiltersTextModelsSortsByNameAndKeepsPricing()
    {
        var handler = new CapturingHandler((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("https://openrouter.ai/api/v1/models", request.RequestUri?.ToString());
            Assert.Equal("Bearer openrouter-key", request.Headers.Authorization?.ToString());
            return JsonResponse("""
                {
                  "data": [
                    {
                      "id": "openai/text-embedding-3-small",
                      "name": "Embedding",
                      "pricing": { "prompt": "0.00000002", "completion": "0" },
                      "architecture": { "modality": "text->text" }
                    },
                    {
                      "id": "z/model",
                      "name": "Zulu",
                      "pricing": { "prompt": "0.000002", "completion": "0.000003" },
                      "architecture": { "modality": "text->text" }
                    },
                    {
                      "id": "a/model",
                      "name": "Alpha",
                      "pricing": { "prompt": "0", "completion": "0" },
                      "architecture": { "modality": "text+image->text" }
                    },
                    {
                      "id": "image/model",
                      "name": "Image",
                      "pricing": { "prompt": "0", "completion": "0" },
                      "architecture": { "modality": "text->image" }
                    }
                  ]
                }
                """);
        });

        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "openrouter-key" } };
        using var httpClient = new HttpClient(handler);
        httpClient.Timeout = TimeSpan.FromSeconds(5);
        var sut = new OpenRouterPlugin(httpClient);
        await sut.ActivateAsync(host);

        var models = await sut.FetchModelsAsync();

        Assert.Equal(["openrouter/free", "a/model", "z/model"], models.Select(m => m.Id).ToArray());
        Assert.Equal("OpenRouter: Free Models Router (free)", models[0].Name);
        Assert.Equal("Free", models[0].FormattedPricing("Free"));
        Assert.Equal("Alpha", models[1].Name);
        Assert.Equal("Free", models[1].FormattedPricing("Free"));
        Assert.Equal("$2.00/$3.00 per 1M", models[2].FormattedPricing("Free"));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"data":null}""")]
    public async Task FetchModelsAsync_ReturnsEmptyOnDegradedResponseInsteadOfThrowing(string responseBody)
    {
        // A 200 with `{}` or `{"data":null}` (schema drift / error-shaped
        // body) deserializes into OpenRouterModelsResponse with a null
        // Data list. Without the explicit null guard the LINQ chain would
        // dereference null *outside* the caught JsonException path,
        // crashing the user's Validate click instead of degrading to the
        // cached/fallback catalog — exactly the failure mode this code
        // is trying to tolerate.
        var handler = new CapturingHandler((_, _) => JsonResponse(responseBody));
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "openrouter-key" } };
        using var httpClient = new HttpClient(handler);
        httpClient.Timeout = TimeSpan.FromSeconds(5);
        var sut = new OpenRouterPlugin(httpClient);
        await sut.ActivateAsync(host);

        var llmModels = await sut.FetchModelsAsync();
        var transcriptionModels = await sut.FetchTranscriptionModelsAsync();

        Assert.Empty(llmModels);
        Assert.Empty(transcriptionModels);
    }

    [Fact]
    public void FormattedPricing_TreatsEffectivelyZeroPricesAsFree()
    {
        var sut = new OpenRouterFetchedModel(
            "tiny/free",
            "Tiny Free",
            "0.0000000000000001",
            "0");

        Assert.Equal("Free", sut.FormattedPricing("Free"));
    }

    [Fact]
    public async Task FetchTranscriptionModelsAsync_UsesOutputModalitiesFilterAndSortsModels()
    {
        var handler = new CapturingHandler((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            if (request.RequestUri?.AbsolutePath == "/api/v1/audio/transcriptions/models")
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            Assert.Equal(
                "https://openrouter.ai/api/v1/models?output_modalities=transcription",
                request.RequestUri?.ToString());
            Assert.Equal("Bearer openrouter-key", request.Headers.Authorization?.ToString());
            return JsonResponse("""
                {
                  "data": [
                    {
                      "id": "openai/whisper-large-v3-turbo",
                      "name": "OpenAI: Whisper Large V3 Turbo",
                      "pricing": { "prompt": "0.000001", "completion": "0" },
                      "architecture": { "modality": "audio->text" }
                    },
                    {
                      "id": "google/chirp-3",
                      "name": "Google: Chirp 3",
                      "pricing": { "prompt": "0", "completion": "0" },
                      "architecture": { "modality": "audio->text" }
                    }
                  ]
                }
                """);
        });

        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "openrouter-key" } };
        using var httpClient = new HttpClient(handler);
        httpClient.Timeout = TimeSpan.FromSeconds(5);
        var sut = new OpenRouterPlugin(httpClient);
        await sut.ActivateAsync(host);

        var models = await sut.FetchTranscriptionModelsAsync();

        Assert.Equal(["google/chirp-3", "openai/whisper-large-v3-turbo"], models.Select(m => m.Id).ToArray());
        Assert.Equal("Google: Chirp 3", models[0].Name);
        Assert.Equal("$1.00/$0.00 per 1M", models[1].FormattedPricing("Free"));
    }

    [Fact]
    public async Task FetchCreditsAsync_ParsesLimitMinusUsage()
    {
        var handler = new CapturingHandler((request, _) =>
        {
            Assert.Equal("https://openrouter.ai/api/v1/auth/key", request.RequestUri?.ToString());
            return JsonResponse("""{ "data": { "limit": 20.0, "usage": 7.25 } }""");
        });

        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "openrouter-key" } };
        using var httpClient = new HttpClient(handler);
        httpClient.Timeout = TimeSpan.FromSeconds(5);
        var sut = new OpenRouterPlugin(httpClient);
        await sut.ActivateAsync(host);

        Assert.Equal(12.75, await sut.FetchCreditsAsync());
    }

    [Fact]
    public async Task FetchCreditsAsync_ParsesLimitRemaining()
    {
        var handler = new CapturingHandler((_, _) =>
            JsonResponse("""{ "data": { "limit_remaining": 4.5 } }"""));

        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "openrouter-key" } };
        using var httpClient = new HttpClient(handler);
        httpClient.Timeout = TimeSpan.FromSeconds(5);
        var sut = new OpenRouterPlugin(httpClient);
        await sut.ActivateAsync(host);

        Assert.Equal(4.5, await sut.FetchCreditsAsync());
    }

    [Fact]
    public async Task FetchCreditsAsync_PrefersLimitRemaining()
    {
        var handler = new CapturingHandler((request, _) =>
        {
            Assert.Equal("https://openrouter.ai/api/v1/auth/key", request.RequestUri?.ToString());
            return JsonResponse("""{"data":{"limit":10,"usage":100,"limit_remaining":7.5}}""");
        });
        using var sut = new OpenRouterPlugin(new HttpClient(handler));
        await sut.ActivateAsync(new TestPluginHostServices { Secrets = { ["api-key"] = "openrouter-key" } });

        Assert.Equal(7.5, await sut.FetchCreditsAsync());
    }

    [Theory]
    [InlineData("openai/whisper-1", true)]
    [InlineData("google/chirp-3", false)]
    [InlineData("groq/whisper-large-v3", true)]
    [InlineData("together/whisper-large-v3", true)]
    [InlineData("openai/gpt-4o-transcribe", false)]
    [InlineData("openai/gpt-4o-mini-transcribe", false)]
    [InlineData("openai/gpt-transcribe", false)]
    [InlineData("openai", false)]
    public async Task TranscribeAsync_RequestsAndPreservesSupportedTimestamps(string model, bool timed)
    {
        var handler = new CapturingHandler((_, body) =>
        {
            using var doc = JsonDocument.Parse(body!);
            Assert.Equal(model, doc.RootElement.GetProperty("model").GetString());
            Assert.Equal(timed, doc.RootElement.TryGetProperty("response_format", out var format));
            Assert.Equal(timed, doc.RootElement.TryGetProperty("timestamp_granularities", out var granularities));
            // ReSharper disable once InvertIf -- the assertions belong before the shared response; inverting would duplicate the return.
            if (timed)
            {
                Assert.Equal("verbose_json", format.GetString());
                Assert.Equal(["segment"], granularities.EnumerateArray().Select(item => item.GetString()!).ToArray());
            }

            return JsonResponse("""{"text":" Hello ","usage":{"seconds":1.25},"segments":[{"text":"Hello","start":0,"end":1.25,"no_speech_prob":0.1},{"text":"bad","start":3,"end":1},{"text":"nan","start":"x","end":2}]}""");
        });
        using var sut = new OpenRouterPlugin(new HttpClient(handler));
        await sut.ActivateAsync(new TestPluginHostServices { Secrets = { ["api-key"] = "openrouter-key" } });
        sut.SetFetchedTranscriptionModels([new OpenRouterFetchedModel(model, model, "0", "0")]);
        sut.SelectModel(model);

        var result = await sut.TranscribeAsync([1], null, false, null, CancellationToken.None);

        Assert.Equal("Hello", result.Text);
        Assert.Equal(1.25, result.DurationSeconds);
        Assert.Null(result.DetectedLanguage);
        var segment = Assert.Single(result.Segments);
        Assert.Equal("Hello", segment.Text);
        Assert.Equal(0, segment.Start);
        Assert.Equal(1.25, segment.End);
        Assert.Equal(0.1f, segment.NoSpeechProbability);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("42")]
    [InlineData("{}")]
    [InlineData("{\"text\":42,\"start\":0,\"end\":1}")]
    [InlineData("{\"text\":\"bad\",\"start\":-1,\"end\":1}")]
    [InlineData("{\"text\":\"bad\",\"start\":1e400,\"end\":1e400}")]
    [InlineData("{\"text\":\"bad\",\"start\":0,\"end\":1e400}")]
    [InlineData("{\"text\":\"bad\",\"start\":0,\"end\":\"1\"}")]
    public async Task TranscribeAsync_DropsInvalidSegments(string segmentJson)
    {
        var handler = new CapturingHandler((_, _) =>
            JsonResponse($$"""{"text":"Hello","duration":2,"segments":[{{segmentJson}}]}"""));
        using var sut = new OpenRouterPlugin(new HttpClient(handler));
        await sut.ActivateAsync(new TestPluginHostServices { Secrets = { ["api-key"] = "openrouter-key" } });

        var result = await sut.TranscribeAsync([1], null, false, null, CancellationToken.None);

        Assert.Empty(result.Segments);
        Assert.Equal(2, result.DurationSeconds);
    }

    private const string FishAudioFreeModel = "fish-audio/transcribe-2-pro:free";

    [Theory]
    [InlineData("<|speaker:0|> [voice from the audio] The meeting starts at 9.", "The meeting starts at 9.")]
    [InlineData("<|speaker:0|> Die Besprechung beginnt um 9 Uhr.", "Die Besprechung beginnt um 9 Uhr.")]
    [InlineData("<|speaker:0|> Hello. <|speaker:1|> [laughing] Hi. <|speaker:12|> Bye.", "Hello. Hi. Bye.")]
    [InlineData("<|speaker:0|>Hello.<|speaker:1|>[laughing]Hi.<|speaker:0|>Bye.", "Hello. Hi. Bye.")]
    [InlineData("<|speaker:0|> [music] [door closes][laughing]  Hello", "Hello")]
    [InlineData("One <|speaker:0|> [music] <|speaker:1|> two", "One two")]
    [InlineData("One two <|speaker:1|> [music]", "One two")]
    [InlineData("<|speaker:0|>会议九点开始。 <|speaker:1|> [笑声] 好的<|speaker:0|>谢谢", "会议九点开始。好的谢谢")]
    [InlineData("<|speaker:0|>会議は九時です<|speaker:1|> はい、𠮷 <|speaker:0|> 𠮷", "会議は九時ですはい、𠮷𠮷")]
    [InlineData("会议<|speaker:1|>OK<|speaker:0|>好的", "会议 OK 好的")]
    [InlineData("안녕하세요.<|speaker:1|>네", "안녕하세요. 네")]
    [InlineData("<|speaker:0|> One\n\ntwo  three\n<|speaker:1|> four <|speaker:0|>\r\nfive", "One\n\ntwo  three\nfour\r\nfive")]
    [InlineData("One\n<|speaker:0|> [music]\ntwo", "One\n\ntwo")]
    [InlineData("One <|speaker:0|>\n[TODO] two", "One\n[TODO] two")]
    [InlineData("<|speaker:0|> Use [TODO] here and array[0].", "Use [TODO] here and array[0].")]
    [InlineData("[TODO] <b>bold</b> a < b |> c <|speaker|> <|speaker:x|>", "[TODO] <b>bold</b> a < b |> c <|speaker|> <|speaker:x|>")]
    [InlineData("<|speaker:0|> [open bracket", "[open bracket")]
    [InlineData("<|speaker:0|>", "")]
    [InlineData(" <|speaker:0|> [silence] ", "")]
    public async Task TranscribeAsync_RemovesFishAudioSpeakerMarkers(string text, string expected)
    {
        var result = await TranscribeAsync(FishAudioFreeModel, new { text });

        Assert.Equal(expected, result.Text);
    }

    [Theory]
    [InlineData("fish-audio/transcribe-1", true)]
    [InlineData("fish-audio/transcribe-1:free", true)]
    [InlineData("fish-audio/transcribe-1-pro", true)]
    [InlineData("fish-audio/transcribe-2-pro", true)]
    [InlineData("openai/whisper-large-v3-turbo", false)]
    [InlineData("other/fish-audio/transcribe-1", false)]
    [InlineData("fish-audio-tools/transcribe", false)]
    public async Task TranscribeAsync_RemovesSpeakerMarkersOnlyForFishAudioModels(string model, bool removed)
    {
        const string text = "<|speaker:0|> [music] Hello";

        var result = await TranscribeAsync(model, new
        {
            text,
            segments = new[]
            {
                new { text, start = 0, end = 1 },
                new { text = "<|speaker:1|> [music]", start = 1, end = 2 },
                new { text = " Use [TODO]", start = 2, end = 3 },
            },
        });

        Assert.Equal(removed ? "Hello" : text, result.Text);
        Assert.Equal(
            removed ? ["Hello", " Use [TODO]"] : [text, "<|speaker:1|> [music]", " Use [TODO]"],
            result.Segments.Select(segment => segment.Text));
    }

    [Fact]
    public async Task TranscribeAsync_FishAudioTextStartsSpokenCommandsAgain()
    {
        var command = await TranscribeAsync(
            FishAudioFreeModel, new { text = "<|speaker:0|> [voice from the audio] TypeWhisper, write a reply." });
        var cancel = await TranscribeAsync(FishAudioFreeModel, new { text = "<|speaker:0|> Cancel." });
        var lineBreak = await TranscribeAsync(FishAudioFreeModel, new { text = "<|speaker:0|> New line hello" });

        Assert.True(SpokenCommandKeyphrase.TryStrip(command.Text, "TypeWhisper", out var instruction));
        Assert.Equal("write a reply.", instruction);
        Assert.True(VoiceCommandParser.Parse(cancel.Text).CancelInsertion);
        var processed = await new PostProcessingPipeline().ProcessAsync(
            lineBreak.Text, new PipelineOptions { NormalizeSpokenLineBreaks = true });
        Assert.Equal("\nhello", processed.Text);
    }

    private static async Task<PluginTranscriptionResult> TranscribeAsync(string model, object response)
    {
        using var httpClient = new HttpClient(new CapturingHandler((_, _) => JsonResponse(JsonSerializer.Serialize(response))));
        using var sut = new OpenRouterPlugin(httpClient);
        await sut.ActivateAsync(new TestPluginHostServices { Secrets = { ["api-key"] = "openrouter-key" } });
        sut.SetFetchedTranscriptionModels([new OpenRouterFetchedModel(model, model, "0", "0")]);
        sut.SelectModel(model);

        return await sut.TranscribeAsync([1], null, false, null, CancellationToken.None);
    }

    [Theory]
    [InlineData("\"de\"", "de")]
    [InlineData("\"German\"", "de")]
    [InlineData("\" german \"", "de")]
    [InlineData("\" de \"", "de")]
    [InlineData("\"haitian creole\"", "ht")]
    [InlineData("\"haw\"", "haw")]
    [InlineData("\"en-US\"", "en-US")]
    [InlineData("\"zh_TW\"", "zh_TW")]
    [InlineData("\"zh-Hant-TW\"", "zh-Hant-TW")]
    [InlineData("\"unknown\"", null)]
    [InlineData("\"Klingon\"", null)]
    [InlineData("\"auto\"", null)]
    [InlineData("\"\"", null)]
    [InlineData("\" \"", null)]
    [InlineData("\"d\"", null)]
    [InlineData("\"de-\"", null)]
    [InlineData("42", null)]
    [InlineData("null", null)]
    [InlineData("{}", null)]
    public async Task TranscribeAsync_PassesOnOnlyAReportedLanguage(string reportedJson, string? expected)
    {
        var json = $$"""{"text":"Guten Morgen","language":{{reportedJson}},"duration":1}""";

        foreach (var chosenLanguage in (string?[])[null, "de"])
        {
            var result = await TranscribeAnswerAsync(json, chosenLanguage);

            Assert.Equal(expected, result.DetectedLanguage);
            Assert.Equal("Guten Morgen", result.Text);
        }
    }

    [Theory]
    [InlineData("{}", "")]
    [InlineData("null", "")]
    [InlineData("[]", "")]
    [InlineData("""{"text":null}""", "")]
    [InlineData("""{"text":42}""", "")]
    [InlineData("""{"error":"overloaded"}""", "")]
    [InlineData("""{"error":{"message":42}}""", "")]
    [InlineData("""{"error":{"message":" "}}""", "")]
    [InlineData("""{"error":{"message":"Provider\n  overloaded"}}""", " Provider error: Provider overloaded")]
    [InlineData("""{"text":null,"error":{"message":"Bad key openrouter-key"}}""", " Provider error: Bad key [redacted]")]
    public async Task TranscribeAsync_AnswerWithoutText_IsAnIncompleteAnswer(string json, string providerError)
    {
        var error = await Assert.ThrowsAsync<PluginRequestException>(() => TranscribeAnswerAsync(json));

        Assert.Equal(PluginRequestFailureKind.OutputIncomplete, error.FailureKind);
        Assert.Equal(
            "Invalid OpenRouter transcription response: required field 'text' must be a string." + providerError,
            error.Message);
    }

    [Fact]
    public async Task TranscribeAsync_RedactsTheKeyBeforeShorteningALongProviderError()
    {
        // The key crosses the 300 character limit.
        var json = JsonSerializer.Serialize(new
        {
            error = new { message = new string('x', 290) + "openrouter-key" + new string('y', 50) },
        });

        var error = await Assert.ThrowsAsync<PluginRequestException>(() => TranscribeAnswerAsync(json));

        Assert.DoesNotContain("openr", error.Message);
        Assert.EndsWith("x[redacted…", error.Message);
    }

    [Fact]
    public async Task TranscribeAsync_DoesNotCutALongProviderErrorInsideAnEmoji()
    {
        var filler = new string('x', 298);

        var error = await Assert.ThrowsAsync<PluginRequestException>(
            () => TranscribeAnswerAsync($$$"""{"error":{"message":"{{{filler}}}😀xx"}}"""));

        Assert.EndsWith($" {filler}…", error.Message);
    }

    [Theory]
    [InlineData("""{"text":""}""")]
    [InlineData("""{"text":" ","error":{"message":"ignored"}}""")]
    public async Task TranscribeAsync_EmptyText_StaysSilence(string json) =>
        Assert.Equal("", (await TranscribeAnswerAsync(json)).Text);

    private static async Task<PluginTranscriptionResult> TranscribeAnswerAsync(string json, string? language = null)
    {
        using var sut = new OpenRouterPlugin(new HttpClient(new CapturingHandler((_, _) => JsonResponse(json))));
        await sut.ActivateAsync(new TestPluginHostServices { Secrets = { ["api-key"] = "openrouter-key" } });
        return await sut.TranscribeAsync([1], language, false, null, CancellationToken.None);
    }

    [Fact]
    public async Task TranscribeAsync_PostsBase64WavToOpenRouterTranscriptionsEndpoint()
    {
        var handler = new CapturingHandler((request, body) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(
                "https://openrouter.ai/api/v1/audio/transcriptions",
                request.RequestUri?.ToString());
            Assert.Equal("Bearer openrouter-key", request.Headers.Authorization?.ToString());
            Assert.Equal("application/json", request.Content?.Headers.ContentType?.MediaType);

            using var doc = JsonDocument.Parse(body ?? throw new InvalidOperationException("Missing body"));
            Assert.Equal("openai/whisper-large-v3-turbo", doc.RootElement.GetProperty("model").GetString());
            Assert.Equal("de", doc.RootElement.GetProperty("language").GetString());
            var audio = doc.RootElement.GetProperty("input_audio");
            Assert.Equal("wav", audio.GetProperty("format").GetString());
            Assert.Equal(Convert.ToBase64String([1, 2, 3]), audio.GetProperty("data").GetString());

            return JsonResponse("""{ "text": "Hallo Welt", "usage": { "seconds": 1.25 } }""");
        });

        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "openrouter-key" } };
        using var httpClient = new HttpClient(handler);
        httpClient.Timeout = TimeSpan.FromSeconds(5);
        var sut = new OpenRouterPlugin(httpClient);
        await sut.ActivateAsync(host);

        var result = await sut.TranscribeAsync(
            [1, 2, 3],
            "de",
            translate: false,
            prompt: "ignored",
            CancellationToken.None);

        Assert.Equal("Hallo Welt", result.Text);
        Assert.Null(result.DetectedLanguage);
        Assert.Equal(1.25, result.DurationSeconds);
        Assert.Empty(result.Segments);
    }

    [Fact]
    public async Task TranscribeAsync_OmitsUnspecifiedLanguageAndRejectsTranslation()
    {
        var handler = new CapturingHandler((request, body) =>
        {
            using var doc = JsonDocument.Parse(body ?? throw new InvalidOperationException("Missing body"));
            Assert.NotNull(request);
            Assert.False(doc.RootElement.TryGetProperty("language", out _));
            return JsonResponse("""{ "text": "auto", "usage": { "seconds": 0.5 } }""");
        });

        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "openrouter-key" } };
        using var httpClient = new HttpClient(handler);
        httpClient.Timeout = TimeSpan.FromSeconds(5);
        var sut = new OpenRouterPlugin(httpClient);
        await sut.ActivateAsync(host);

        await sut.TranscribeAsync([1], null, translate: false, prompt: null, CancellationToken.None);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.TranscribeAsync([1], "en", translate: true, prompt: null, CancellationToken.None));
        Assert.Contains("does not support translation", ex.Message);
    }

    [Fact]
    public async Task ProcessAsync_UsesOpenRouterFreeDefaultWhenCallerDoesNotOverride()
    {
        var handler = new CapturingHandler((_, body) =>
        {
            using var doc = JsonDocument.Parse(body ?? throw new InvalidOperationException("Missing body"));
            Assert.Equal("openrouter/free", doc.RootElement.GetProperty("model").GetString());
            return JsonResponse("""{ "choices": [ { "message": { "content": "default" } } ] }""");
        });

        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "openrouter-key" } };
        using var httpClient = new HttpClient(handler);
        httpClient.Timeout = TimeSpan.FromSeconds(5);
        var sut = new OpenRouterPlugin(httpClient);
        await sut.ActivateAsync(host);

        var result = await sut.ProcessAsync("system", "user", "", CancellationToken.None);

        Assert.Equal("default", result);
    }

    [Fact]
    public async Task ProcessAsync_UsesSelectedModelAndOmitsTemperatureForProviderDefault()
    {
        var handler = new CapturingHandler((request, body) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://openrouter.ai/api/v1/chat/completions", request.RequestUri?.ToString());
            using var doc = JsonDocument.Parse(body ?? throw new InvalidOperationException("Missing body"));
            Assert.Equal("selected/model", doc.RootElement.GetProperty("model").GetString());
            Assert.False(doc.RootElement.TryGetProperty("temperature", out _));
            return JsonResponse("""{ "choices": [ { "message": { "content": "done" } } ] }""");
        });

        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "openrouter-key" } };
        host.SetSetting("selectedLlmModel", "selected/model");
        host.SetSetting("userSelectedLlmModel", true);
        using var httpClient = new HttpClient(handler);
        httpClient.Timeout = TimeSpan.FromSeconds(5);
        var sut = new OpenRouterPlugin(httpClient);
        await sut.ActivateAsync(host);

        var result = await sut.ProcessAsync("system", "user", "", CancellationToken.None);

        Assert.Equal("done", result);
    }

    [Fact]
    public async Task ProcessAsync_UsesCallerModelAndCustomTemperature()
    {
        var handler = new CapturingHandler((_, body) =>
        {
            using var doc = JsonDocument.Parse(body ?? throw new InvalidOperationException("Missing body"));
            Assert.Equal("override/model", doc.RootElement.GetProperty("model").GetString());
            Assert.Equal(1.2, doc.RootElement.GetProperty("temperature").GetDouble(), precision: 3);
            return JsonResponse("""{ "choices": [ { "message": { "content": "custom" } } ] }""");
        });

        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "openrouter-key" } };
        host.SetSetting("llmTemperatureMode", "custom");
        host.SetSetting("llmTemperatureValue", 1.2);
        using var httpClient = new HttpClient(handler);
        httpClient.Timeout = TimeSpan.FromSeconds(5);
        var sut = new OpenRouterPlugin(httpClient);
        await sut.ActivateAsync(host);

        var result = await sut.ProcessAsync("system", "user", "override/model", CancellationToken.None);

        Assert.Equal("custom", result);
    }

    [Fact]
    public async Task ProcessStreamingAsync_StreamsDeltas_OmitsTemperatureForProviderDefault()
    {
        string? capturedBody = null;
        var sse = string.Join(
            "\n",
            "data: {\"choices\":[{\"delta\":{\"content\":\"Hel\"}}]}",
            "",
            "data: {\"choices\":[{\"delta\":{\"content\":\"lo\"}}]}",
            "",
            "data: [DONE]",
            "",
            "");
        var handler = new CapturingHandler((request, body) =>
        {
            capturedBody = body;
            Assert.Equal(
                "https://openrouter.ai/api/v1/chat/completions",
                request.RequestUri?.ToString());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
            };
        });

        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "openrouter-key" } };
        using var httpClient = new HttpClient(handler);
        httpClient.Timeout = TimeSpan.FromSeconds(5);
        var sut = new OpenRouterPlugin(httpClient);
        await sut.ActivateAsync(host);

        var chunks = new List<string>();
        await foreach (var chunk in sut.ProcessStreamingAsync("system", "user", "", CancellationToken.None))
            chunks.Add(chunk);

        Assert.Equal(["Hel", "lo"], chunks);
        using var doc = JsonDocument.Parse(capturedBody!);
        Assert.True(doc.RootElement.GetProperty("stream").GetBoolean());
        Assert.Equal("openrouter/free", doc.RootElement.GetProperty("model").GetString());
        Assert.Equal(LlmOutputTokenBudget.CalculateWithReasoningReserve("system", "user"), doc.RootElement.GetProperty("max_tokens").GetInt32());
        Assert.False(doc.RootElement.TryGetProperty("temperature", out _));
    }

    [Fact]
    public async Task ProcessStreamingAsync_StreamsWithCustomTemperature()
    {
        string? capturedBody = null;
        var handler = new CapturingHandler((_, body) =>
        {
            capturedBody = body;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "data: {\"choices\":[{\"delta\":{\"content\":\"x\"}}]}\n\ndata: [DONE]\n\n",
                    Encoding.UTF8, "text/event-stream"),
            };
        });

        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "openrouter-key" } };
        host.SetSetting("llmTemperatureMode", "custom");
        host.SetSetting("llmTemperatureValue", 1.2);
        using var httpClient = new HttpClient(handler);
        httpClient.Timeout = TimeSpan.FromSeconds(5);
        var sut = new OpenRouterPlugin(httpClient);
        await sut.ActivateAsync(host);

        var chunks = new List<string>();
        await foreach (var chunk in sut.ProcessStreamingAsync("system", "user", "override/model", CancellationToken.None))
            chunks.Add(chunk);

        Assert.Equal(["x"], chunks);
        using var doc = JsonDocument.Parse(capturedBody!);
        Assert.Equal("override/model", doc.RootElement.GetProperty("model").GetString());
        Assert.Equal(1.2, doc.RootElement.GetProperty("temperature").GetDouble(), precision: 3);
    }

    [Fact]
    public async Task ProcessStreamingAsync_ToggleOff_YieldsSingleBulkChunk()
    {
        var handler = new CapturingHandler((_, _) =>
            JsonResponse("""{ "choices": [ { "message": { "content": "bulk" } } ] }"""));

        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "openrouter-key" } };
        host.SetSetting("streamResponses", false);
        using var httpClient = new HttpClient(handler);
        httpClient.Timeout = TimeSpan.FromSeconds(5);
        var sut = new OpenRouterPlugin(httpClient);
        await sut.ActivateAsync(host);

        var chunks = new List<string>();
        await foreach (var chunk in sut.ProcessStreamingAsync("system", "user", "", CancellationToken.None))
            chunks.Add(chunk);

        Assert.Single(chunks);
        Assert.Equal("bulk", chunks[0]);
    }

    // Fork-specific: IPluginSettingsProvider coverage (the WPF settings view
    // tests upstream had don't port — fork uses metadata-driven settings).

    [Fact]
    public async Task GetSettingDefinitions_ExposesApiKeyModelsAndTemperatureControls()
    {
        var host = new TestPluginHostServices();
        var sut = new OpenRouterPlugin();
        await sut.ActivateAsync(host);

        var keys = sut.GetSettingDefinitions().Select(d => d.Key).ToArray();

        Assert.Equal(
            [
                "api-key",
                "selectedTranscriptionModel",
                "selectedLlmModel",
                "llmTemperatureMode",
                "llmTemperatureValue",
                "streamResponses",
            ],
            keys);
    }

    [Fact]
    public async Task SetSettingValueAsync_PersistsLlmModelAndMarksUserSelection()
    {
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "openrouter-key" } };
        var sut = new OpenRouterPlugin();
        await sut.ActivateAsync(host);

        await sut.SetSettingValueAsync("selectedLlmModel", "anthropic/claude-sonnet-4");

        Assert.Equal("anthropic/claude-sonnet-4", sut.SelectedLlmModelId);
        Assert.Equal("anthropic/claude-sonnet-4", await sut.GetSettingValueAsync("selectedLlmModel"));
        Assert.True(host.GetSetting<bool?>("userSelectedLlmModel"));
    }

    [Fact]
    public async Task SetSettingValueAsync_PersistsTemperatureModeAndValueWithInvariantCulture()
    {
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "openrouter-key" } };
        var sut = new OpenRouterPlugin();
        await sut.ActivateAsync(host);

        await sut.SetSettingValueAsync("llmTemperatureMode", "custom");
        await sut.SetSettingValueAsync("llmTemperatureValue", "1.7");

        Assert.Equal("custom", sut.TemperatureMode);
        Assert.Equal(1.7, sut.TemperatureValue);
        Assert.Equal("custom", await sut.GetSettingValueAsync("llmTemperatureMode"));
        Assert.Equal("1.7", await sut.GetSettingValueAsync("llmTemperatureValue"));
    }

    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    public async Task SetSettingValueAsync_RejectsNonFiniteTemperatureValues(string value)
    {
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "openrouter-key" } };
        var sut = new OpenRouterPlugin();
        await sut.ActivateAsync(host);

        var initial = sut.TemperatureValue;
        await sut.SetSettingValueAsync("llmTemperatureValue", value);

        // Initial default is 0.3; the non-finite input must not have replaced it.
        Assert.Equal(initial, sut.TemperatureValue);
        Assert.False(double.IsNaN(sut.TemperatureValue));
        Assert.True(double.IsFinite(sut.TemperatureValue));
    }

    [Fact]
    public async Task SetSettingValueAsync_ClampsTemperatureToZeroTwoRange()
    {
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "openrouter-key" } };
        var sut = new OpenRouterPlugin();
        await sut.ActivateAsync(host);

        await sut.SetSettingValueAsync("llmTemperatureValue", "10");
        Assert.Equal(2.0, sut.TemperatureValue);

        await sut.SetSettingValueAsync("llmTemperatureValue", "-3");
        Assert.Equal(0.0, sut.TemperatureValue);
    }

    [Fact]
    public async Task ValidateAsync_ReportsFailureWhenApiKeyIsAbsent()
    {
        var host = new TestPluginHostServices();
        var sut = new OpenRouterPlugin();
        await sut.ActivateAsync(host);

        var result = await sut.ValidateAsync();

        Assert.NotNull(result);
        Assert.False(result.IsSuccess);
        Assert.Contains("API key", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ValidateAsync_FetchesCatalogsAndCreditsAndPersistsSelection()
    {
        var handler = new CapturingHandler((request, _) =>
        {
            var url = request.RequestUri?.ToString();
            return url switch
            {
                "https://openrouter.ai/api/v1/auth/key" =>
                    JsonResponse("""{ "data": { "limit": 10.0, "usage": 2.5 } }"""),
                "https://openrouter.ai/api/v1/models" =>
                    JsonResponse("""
                        {
                          "data": [
                            {
                              "id": "anthropic/claude-sonnet-4",
                              "name": "Claude Sonnet 4",
                              "pricing": { "prompt": "0.000003", "completion": "0.000015" },
                              "architecture": { "modality": "text->text" }
                            }
                          ]
                        }
                        """),
                "https://openrouter.ai/api/v1/models?output_modalities=transcription" =>
                    JsonResponse("""
                        {
                          "data": [
                            {
                              "id": "openai/whisper-large-v3-turbo",
                              "name": "OpenAI: Whisper Large V3 Turbo",
                              "pricing": { "prompt": "0", "completion": "0" },
                              "architecture": { "modality": "audio->text" }
                            }
                          ]
                        }
                        """),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
        });

        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "openrouter-key" } };
        using var httpClient = new HttpClient(handler);
        httpClient.Timeout = TimeSpan.FromSeconds(5);
        var sut = new OpenRouterPlugin(httpClient);
        await sut.ActivateAsync(host);

        var result = await sut.ValidateAsync();

        Assert.NotNull(result);
        Assert.True(result.IsSuccess);
        Assert.Contains("Fetched 2 LLM model(s)", result.Message, StringComparison.Ordinal);
        Assert.Contains("Fetched 1 transcription model(s)", result.Message, StringComparison.Ordinal);
        Assert.Contains("$7.50", result.Message, StringComparison.Ordinal);
        Assert.Equal(
            ["openrouter/free", "anthropic/claude-sonnet-4"],
            sut.SupportedModels.Select(m => m.Id).ToArray());
        Assert.Equal(
            ["openai/whisper-large-v3-turbo"],
            sut.TranscriptionModels.Select(m => m.Id).ToArray());
    }

    [Fact]
    public async Task ValidateAsync_RefreshFailureKeepsSavedCatalogAndSelection()
    {
        var handler = new CapturingHandler((request, _) => request.RequestUri?.AbsolutePath switch
        {
            "/api/v1/models" => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            "/api/v1/auth/key" => JsonResponse("""{"data":{"limit_remaining":7.5}}"""),
            _ => throw new InvalidOperationException("Unexpected request"),
        });
        var host = new TestPluginHostServices { Secrets = { ["api-key"] = "openrouter-key" } };
        host.SetSetting("fetchedModels", new List<OpenRouterFetchedModel>
        {
            new("anthropic/claude-sonnet-4", "Saved LLM", "1", "2"),
        });
        host.SetSetting("selectedLlmModel", "anthropic/claude-sonnet-4");
        host.SetSetting("userSelectedLlmModel", true);
        host.SetSetting("fetchedTranscriptionModels", new List<OpenRouterFetchedModel>
        {
            new("google/chirp-3", "Saved STT", "3", "0"),
        });
        host.SetSetting("selectedTranscriptionModel", "google/chirp-3");
        using var sut = new OpenRouterPlugin(new HttpClient(handler));
        await sut.ActivateAsync(host);
        var models = sut.FetchedModels.ToArray();
        var transcriptionModels = sut.FetchedTranscriptionModels.ToArray();

        var result = await sut.ValidateAsync();

        Assert.True(result!.IsSuccess);
        Assert.Equal(models, sut.FetchedModels);
        Assert.Equal(transcriptionModels, sut.FetchedTranscriptionModels);
        Assert.Equal("anthropic/claude-sonnet-4", sut.SelectedLlmModelId);
        Assert.Equal("google/chirp-3", sut.SelectedModelId);
        Assert.Equal("anthropic/claude-sonnet-4", host.GetSetting<string>("selectedLlmModel"));
        Assert.Equal(models.Where(model => model.Id != "openrouter/free"),
            host.GetSetting<List<OpenRouterFetchedModel>>("fetchedModels"));
        Assert.Equal(transcriptionModels, host.GetSetting<List<OpenRouterFetchedModel>>("fetchedTranscriptionModels"));
        Assert.Equal(0, host.NotifyCapabilitiesChangedCount);
    }

    [Fact]
    public async Task SetApiKeyAsync_NotifiesOnlyWhenConfigurationStateChanges()
    {
        var host = new TestPluginHostServices();
        var sut = new OpenRouterPlugin();
        await sut.ActivateAsync(host);

        await sut.SetApiKeyAsync("openrouter-key");
        await sut.SetApiKeyAsync("openrouter-key");
        await sut.SetApiKeyAsync("");

        Assert.Equal(2, host.NotifyCapabilitiesChangedCount);
        Assert.False(host.Secrets.ContainsKey("api-key"));
    }

    private static JsonElement LoadManifest()
    {
        var basePath = Path.GetFullPath(AppContext.BaseDirectory);
        var manifestPath = Path.GetFullPath(
            Path.Join("..", "..", "..", "..", "..",
                "plugins", "TypeWhisper.Plugin.OpenRouter", "manifest.json"),
            basePath);
        using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
        return doc.RootElement.Clone();
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

    private sealed class CapturingHandler(
        Func<HttpRequestMessage, string?, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            return responder(request, body);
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

        public void SetSetting<T>(string key, T value) =>
            _settings[key] = JsonSerializer.SerializeToElement(value, s_jsonOptions);

        public string PluginDataDirectory => Path.GetTempPath();
        public string? ActiveAppProcessName => null;
        public string? ActiveAppName => null;
        public IPluginEventBus EventBus { get; } = new TestPluginEventBus();
        public IReadOnlyList<string> AvailableProfileNames => [];
        public void Log(PluginLogLevel level, string message) { }
        public void NotifyCapabilitiesChanged() => NotifyCapabilitiesChangedCount++;
        public IPluginLocalization Localization { get; } = new TestPluginLocalization();
    }

    // Resolve from the plugin's real en.json (source tree) so validation
    // messages come back in English with format args applied — mirroring the
    // host's PluginLocalization in production, instead of echoing raw keys.
    private sealed class TestPluginLocalization : IPluginLocalization
    {
        private static readonly PluginLocalization s_en = new(
            Path.GetFullPath(
                Path.Join("..", "..", "..", "..", "..", "plugins", "TypeWhisper.Plugin.OpenRouter"),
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
}
